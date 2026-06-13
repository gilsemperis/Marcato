using System;
using System.Collections.Generic;
using System.Linq;
using Marcato.PetriNet;

namespace Marcato.WorkflowNet;

/// <summary>
/// Static soundness analysis for a <see cref="WorkflowNet"/>, per van der Aalst's Definition 7
/// (see SEMANTICS.md). Soundness asks three behavioural questions a structural WF-net check
/// (<see cref="WorkflowNet.ValidateWorkflowNet"/>) cannot answer:
///
/// <list type="number">
/// <item><b>Proper option to complete</b> — from every reachable marking, the proper end
///   marking <c>[sink]</c> is still reachable (no deadlock, no livelock).</item>
/// <item><b>Proper completion</b> — no reachable marking puts a token in the sink while tokens
///   remain elsewhere (no orphaned tokens at completion).</item>
/// <item><b>No dead transitions</b> — every transition fires in some reachable marking.</item>
/// </list>
///
/// <para><b>Method.</b> The verifier enumerates the reachability graph of the <i>control-flow</i>
/// net by single-transition (interleaving) firing over token-count markings. It uses no
/// activities, no engine, and no I/O — only the net topology and arc semantics — so it is a pure
/// static check.</para>
///
/// <para><b>Data abstraction (what a verdict means).</b> Token data and guard predicates cannot
/// be evaluated statically, so every guarded XOR-split is treated as a <i>free choice</i>: the
/// analysis explores <i>all</i> branch resolutions. Consequently a <see cref="SoundnessVerdict.Sound"/>
/// verdict is trustworthy — no data outcome can deadlock or leave orphan tokens — while an
/// <see cref="SoundnessVerdict.Unsound"/> verdict (and any dead-transition report) <i>may</i> be a
/// false alarm if the offending marking is only reachable through a branch combination that real
/// data never produces. The bias is deliberate: no false "all clear", possible false "look here".</para>
///
/// <para><b>The XOR-vs-AND bridge.</b> In the raw net an XOR-split (<c>Decision</c>) and an
/// AND-split (<c>Fork</c>) are both one transition with several output arcs; the only difference is
/// that XOR output arcs carry a <see cref="Arc.Guard"/>. The core <see cref="Transition.Fire"/>
/// ignores that and produces on <i>every</i> output (always AND), because the XOR routing lives in
/// the engine. This verifier instead reads the guards: guarded outputs are exclusive alternatives
/// (one successor marking per branch), unguarded outputs are produced together.</para>
///
/// <para><b>Limits.</b> The reachability graph is finite only for bounded nets; exploration is
/// capped (<c>maxStates</c>) and returns <see cref="SoundnessVerdict.Inconclusive"/> if the cap is
/// hit (e.g. an unbounded loop). Reset and inhibitor arcs (used by <c>CancelScope</c> and forward
/// cancellation) make boundedness undecidable in general; when present the report carries a caveat
/// and the verdict is best-effort within the explored bound. Guard <i>exhaustiveness</i> (a token
/// stuck because no branch guard matched at runtime) is a data property and is out of scope.</para>
/// </summary>
public sealed class SoundnessVerifier
{
    /// <summary>Default ceiling on distinct markings explored before declaring the result inconclusive.</summary>
    public const int DefaultMaxStates = 50_000;

    /// <summary>
    /// Analyse <paramref name="net"/> for WF-net soundness.
    /// </summary>
    /// <param name="net">The workflow net to verify.</param>
    /// <param name="maxStates">Ceiling on distinct markings to explore. Hitting it yields an
    /// <see cref="SoundnessVerdict.Inconclusive"/> verdict rather than looping forever.</param>
    public SoundnessReport Verify(WorkflowNet net, int maxStates = DefaultMaxStates)
    {
        ArgumentNullException.ThrowIfNull(net);
        if (maxStates < 1) throw new ArgumentOutOfRangeException(nameof(maxStates));

        // A net that isn't structurally a WF-net has no well-defined soundness — report the
        // structural issues and stop. (Single source/sink, no dangling nodes, etc.)
        var structural = net.ValidateWorkflowNet();
        if (!structural.IsValid)
        {
            return new SoundnessReport
            {
                Verdict = SoundnessVerdict.Unsound,
                Issues = structural.Issues
                    .Select(i => $"Not a structurally valid WF-net: {i}")
                    .ToList(),
            };
        }

        var source = net.SourcePlace!;
        var sink = net.SinkPlace!;
        var transitions = net.Transitions.ToList();
        var hasResetOrInhibitor = net.Arcs.Any(a => a is ResetArc or InhibitorArc);

        // Marking = token count per place id (omit zero counts). Canonical string key for the
        // visited set / edge map.
        var initial = new Dictionary<string, int> { [source.Id] = 1 };
        var properEndKey = Key(new Dictionary<string, int> { [sink.Id] = 1 });

        var visited = new HashSet<string>();
        var predecessors = new Dictionary<string, List<string>>(); // key -> markings that step INTO it (reverse edges)
        var deadEnds = new List<Dictionary<string, int>>();         // reachable markings with no enabled transition
        var improperCompletions = new List<Dictionary<string, int>>(); // sink occupied while tokens remain elsewhere
        var firedTransitions = new HashSet<string>();

        var queue = new Queue<Dictionary<string, int>>();
        var initialKey = Key(initial);
        visited.Add(initialKey);
        queue.Enqueue(initial);

        var capExceeded = false;

        while (queue.Count > 0)
        {
            var marking = queue.Dequeue();
            var fromKey = Key(marking);

            // Proper completion (Definition 7-ii): a token in the sink must mean the marking is
            // exactly [sink] — nothing left behind.
            if (Count(marking, sink.Id) > 0 && !KeyEquals(fromKey, properEndKey))
                improperCompletions.Add(marking);

            var enabled = transitions.Where(t => IsEnabled(t, marking)).ToList();
            if (enabled.Count == 0)
            {
                // Dead end. The proper end marking is the only acceptable one.
                if (!KeyEquals(fromKey, properEndKey))
                    deadEnds.Add(marking);
                continue;
            }

            foreach (var t in enabled)
            {
                firedTransitions.Add(t.Id);
                foreach (var successor in Fire(t, marking))
                {
                    var toKey = Key(successor);

                    if (!predecessors.TryGetValue(toKey, out var preds))
                        predecessors[toKey] = preds = new List<string>();
                    preds.Add(fromKey);

                    if (visited.Add(toKey))
                    {
                        if (visited.Count > maxStates)
                        {
                            capExceeded = true;
                            queue.Clear();
                            break;
                        }
                        queue.Enqueue(successor);
                    }
                }
                if (capExceeded) break;
            }
        }

        if (capExceeded)
        {
            return new SoundnessReport
            {
                Verdict = SoundnessVerdict.Inconclusive,
                StatesExplored = visited.Count,
                Issues = new[]
                {
                    $"State-space exploration exceeded {maxStates} markings; the net may be " +
                    "unbounded (e.g. an unbounded loop or an unmatched parallel split). " +
                    "Soundness could not be decided — raise maxStates or simplify the model.",
                },
                ResetOrInhibitorPresent = hasResetOrInhibitor,
            };
        }

        var issues = new List<string>();

        // (i) Proper option to complete: every reachable marking must be able to reach [sink].
        // Compute the set that CAN reach [sink] by reverse BFS from [sink] over recorded edges,
        // then any reachable marking outside that set is a livelock/deadlock witness.
        var canComplete = BackwardReachable(properEndKey, predecessors, visited);
        if (!visited.Contains(properEndKey))
        {
            issues.Add("The proper end marking [sink] is not reachable from the start — the " +
                       "workflow can never complete.");
        }
        var cannotComplete = visited.Where(k => !canComplete.Contains(k)).ToList();

        // Surface concrete dead-end witnesses first (most actionable), then any remaining
        // can't-complete markings (livelocks — stuck in a cycle that never reaches the sink).
        foreach (var dead in deadEnds.Take(5))
            issues.Add($"Deadlock: reachable marking {Describe(dead)} has no enabled transition " +
                       "and is not the proper end marking.");

        var deadEndKeys = deadEnds.Select(Key).ToHashSet();
        var livelocks = cannotComplete.Where(k => !deadEndKeys.Contains(k) && !KeyEquals(k, properEndKey)).ToList();
        if (livelocks.Count > 0)
            issues.Add($"Livelock: {livelocks.Count} reachable marking(s) can keep firing but can " +
                       "never reach the proper end marking [sink].");

        // (ii) Proper completion.
        foreach (var bad in improperCompletions.Take(5))
            issues.Add($"Improper completion: marking {Describe(bad)} has a token in the sink while " +
                       "tokens remain elsewhere (orphaned tokens at completion).");

        // (iii) No dead transitions.
        var deadTransitions = transitions
            .Where(t => !firedTransitions.Contains(t.Id))
            .Select(t => t.Id)
            .ToList();
        foreach (var id in deadTransitions)
            issues.Add($"Dead transition: '{id}' is never enabled in any reachable marking.");

        var verdict = issues.Count == 0 ? SoundnessVerdict.Sound : SoundnessVerdict.Unsound;

        return new SoundnessReport
        {
            Verdict = verdict,
            StatesExplored = visited.Count,
            Issues = issues,
            DeadTransitions = deadTransitions,
            ResetOrInhibitorPresent = hasResetOrInhibitor,
        };
    }

    // ----- Enabling (mirrors Transition.IsEnabled, over a count marking) -----

    private static bool IsEnabled(Transition t, IReadOnlyDictionary<string, int> marking)
    {
        var hasTrigger = false;
        foreach (var arc in t.IncomingArcs)
        {
            if (arc.Source is not Place p) continue;
            var count = Count(marking, p.Id);

            switch (arc)
            {
                case ResetArc:
                    continue; // never gates enabling
                case NormalArc or ReadArc:
                    hasTrigger = true;
                    if (count < arc.Weight) return false;
                    break;
                case InhibitorArc inh:
                    if (count > inh.InhibitorThreshold) return false;
                    break;
            }
        }
        return hasTrigger;
    }

    // ----- Firing (XOR/AND-aware; mirrors Transition.Fire but branches on guarded outputs) -----

    private static IEnumerable<Dictionary<string, int>> Fire(Transition t, IReadOnlyDictionary<string, int> marking)
    {
        // Consume inputs.
        var consumed = new Dictionary<string, int>(marking);
        foreach (var arc in t.IncomingArcs)
        {
            if (arc.Source is not Place p) continue;
            switch (arc)
            {
                case NormalArc:
                    Adjust(consumed, p.Id, -arc.Weight);
                    break;
                case ResetArc:
                    consumed.Remove(p.Id); // drain place entirely
                    break;
                // Read / Inhibitor do not consume.
            }
        }

        // Production: only normal output arcs produce tokens (matches Transition.Fire).
        var outputs = t.OutgoingArcs.OfType<NormalArc>().Where(a => a.Target is Place).ToList();
        var unguarded = outputs.Where(a => a.Guard == null).ToList();
        var guarded = outputs.Where(a => a.Guard != null).ToList();

        // Base successor: consume + every unguarded output (AND / sequential production).
        var baseSuccessor = new Dictionary<string, int>(consumed);
        foreach (var arc in unguarded)
            Adjust(baseSuccessor, ((Place)arc.Target).Id, +arc.Weight);

        if (guarded.Count == 0)
        {
            yield return Normalize(baseSuccessor);
            yield break;
        }

        // Guarded outputs are exclusive alternatives (XOR): one successor per branch, each adding
        // exactly that branch's token on top of the unguarded base.
        foreach (var arc in guarded)
        {
            var branch = new Dictionary<string, int>(baseSuccessor);
            Adjust(branch, ((Place)arc.Target).Id, +arc.Weight);
            yield return Normalize(branch);
        }
    }

    // ----- Reachability helpers -----

    private static HashSet<string> BackwardReachable(
        string target,
        IReadOnlyDictionary<string, List<string>> predecessors,
        HashSet<string> universe)
    {
        var result = new HashSet<string>();
        if (!universe.Contains(target)) return result;

        var stack = new Stack<string>();
        result.Add(target);
        stack.Push(target);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (!predecessors.TryGetValue(cur, out var preds)) continue;
            foreach (var p in preds)
                if (result.Add(p))
                    stack.Push(p);
        }
        return result;
    }

    // ----- Marking utilities -----

    private static int Count(IReadOnlyDictionary<string, int> marking, string placeId)
        => marking.TryGetValue(placeId, out var n) ? n : 0;

    private static void Adjust(Dictionary<string, int> marking, string placeId, int delta)
    {
        var next = Count(marking, placeId) + delta;
        if (next <= 0) marking.Remove(placeId);
        else marking[placeId] = next;
    }

    private static Dictionary<string, int> Normalize(Dictionary<string, int> marking)
    {
        // Drop any non-positive entries that slipped through (defensive).
        foreach (var key in marking.Where(kv => kv.Value <= 0).Select(kv => kv.Key).ToList())
            marking.Remove(key);
        return marking;
    }

    private static string Key(IReadOnlyDictionary<string, int> marking)
        => string.Join("|", marking.Where(kv => kv.Value > 0)
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => $"{kv.Key}:{kv.Value}"));

    private static bool KeyEquals(string a, string b) => string.Equals(a, b, StringComparison.Ordinal);

    private static string Describe(IReadOnlyDictionary<string, int> marking)
    {
        var occupied = marking.Where(kv => kv.Value > 0)
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => kv.Value == 1 ? kv.Key : $"{kv.Key}×{kv.Value}");
        var body = string.Join(", ", occupied);
        return body.Length == 0 ? "[empty]" : $"[{body}]";
    }
}

/// <summary>Outcome of a <see cref="SoundnessVerifier"/> run.</summary>
public enum SoundnessVerdict
{
    /// <summary>The control-flow net is sound for every branch resolution (trustworthy).</summary>
    Sound,

    /// <summary>At least one soundness violation was found. May be a false alarm under real data
    /// (see <see cref="SoundnessVerifier"/> remarks on data abstraction).</summary>
    Unsound,

    /// <summary>Soundness could not be decided — the state space exceeded the exploration cap
    /// (possible unboundedness).</summary>
    Inconclusive,
}

/// <summary>Result of soundness analysis: a verdict plus diagnostic detail.</summary>
public sealed class SoundnessReport
{
    /// <summary>The overall verdict.</summary>
    public SoundnessVerdict Verdict { get; init; }

    /// <summary>Convenience: true only when <see cref="Verdict"/> is <see cref="SoundnessVerdict.Sound"/>.</summary>
    public bool IsSound => Verdict == SoundnessVerdict.Sound;

    /// <summary>Human-readable violations (deadlocks, livelocks, improper completion, dead transitions).</summary>
    public IReadOnlyList<string> Issues { get; init; } = Array.Empty<string>();

    /// <summary>Ids of transitions never enabled in any reachable marking, if any.</summary>
    public IReadOnlyList<string> DeadTransitions { get; init; } = Array.Empty<string>();

    /// <summary>Number of distinct markings explored.</summary>
    public int StatesExplored { get; init; }

    /// <summary>True if the net uses reset or inhibitor arcs, for which the verdict is best-effort
    /// within the explored bound (boundedness is undecidable for such nets in general).</summary>
    public bool ResetOrInhibitorPresent { get; init; }
}
