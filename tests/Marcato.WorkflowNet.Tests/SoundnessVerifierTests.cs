using FluentAssertions;
using Marcato.PetriNet;
using Xunit;

namespace Marcato.WorkflowNet.Tests;

/// <summary>
/// Tests for <see cref="SoundnessVerifier"/> (van der Aalst Definition 7). Structured workflows
/// from the fluent builder must verify Sound; the Decision case specifically proves the
/// XOR/AND firing bridge (guarded outputs are exclusive, so a Decision does NOT behave like a
/// Fork and improperly co-mark its branches). Hand-built malformed nets must verify Unsound, and
/// an unbounded net must verify Inconclusive rather than loop.
/// </summary>
public class SoundnessVerifierTests
{
    // ---- Structured builder output is sound by construction ----

    [Fact]
    public void Sequential_workflow_is_sound()
    {
        var workflow = new ActivityWorkflowBuilder("seq")
            .Start()
            .Activity(new LogActivity("a"))
            .Activity(new LogActivity("b"))
            .Activity(new LogActivity("c"))
            .End()
            .Build();

        var report = workflow.VerifySoundness();

        report.Verdict.Should().Be(SoundnessVerdict.Sound);
        report.Issues.Should().BeEmpty();
        report.DeadTransitions.Should().BeEmpty();
    }

    [Fact]
    public void Fork_join_workflow_is_sound()
    {
        var workflow = new ActivityWorkflowBuilder("fork")
            .Start()
            .Fork(f => f
                .Branch(b => b.Activity(new LogActivity("left")))
                .Branch(b => b.Activity(new LogActivity("right"))))
            .Activity(new LogActivity("merge"))
            .End()
            .Build();

        var report = workflow.VerifySoundness();

        report.Verdict.Should().Be(SoundnessVerdict.Sound, because: string.Join("; ", report.Issues));
    }

    [Fact]
    public void Decision_workflow_is_sound_proving_xor_not_and()
    {
        // If the verifier treated the guarded decision outputs as an AND-split (as the raw
        // Transition.Fire does), firing the split would co-mark both branches and the two
        // branch-merges would drop two tokens into the join -> improper completion -> Unsound.
        // A Sound verdict here is the proof that guarded outputs are handled as XOR alternatives.
        var workflow = new ActivityWorkflowBuilder("decision")
            .Start()
            .Decision("route", d => d
                .Then(ctx => ctx.ContainsKey("vip"), b => b.Activity(new LogActivity("premium")))
                .Else(b => b.Activity(new LogActivity("standard"))))
            .Activity(new LogActivity("after"))
            .End()
            .Build();

        var report = workflow.VerifySoundness();

        report.Verdict.Should().Be(SoundnessVerdict.Sound, because: string.Join("; ", report.Issues));
    }

    [Fact]
    public void Repeat_loop_is_sound_and_terminates()
    {
        var workflow = new ActivityWorkflowBuilder("loop")
            .Start()
            .Activity(new LogActivity("init"))
            .Repeat("count", iter => iter
                .While(
                    ctx => ctx.TryGetValue("counter", out var c) && (int)c < 3,
                    body => body.Activity(new LogActivity("iterate"))))
            .Activity(new LogActivity("done"))
            .End()
            .Build();

        // The loop back-edge is abstracted as free choice; the control places stay 1-bounded, so
        // the marking set is finite and the analysis terminates.
        var report = workflow.VerifySoundness();

        report.Verdict.Should().Be(SoundnessVerdict.Sound, because: string.Join("; ", report.Issues));
    }

    // ---- Hand-built malformed nets ----

    [Fact]
    public void Lack_of_synchronization_is_unsound_improper_completion()
    {
        // AND-split into two branches that each flow straight to the sink with no join:
        // start -> split -> {p1, p2}; p1 -> t1 -> sink; p2 -> t2 -> sink.
        // Both branches deposit a token in the sink -> two tokens in the sink (improper completion).
        var net = new WorkflowNet { Name = "no-sync" };
        net.AddPlace<SourcePlace>("start");
        net.AddPlace<NormalPlace>("p1");
        net.AddPlace<NormalPlace>("p2");
        net.AddPlace<SinkPlace>("end");
        net.AddTransition<AutomaticTransition>("split");
        net.AddTransition<AutomaticTransition>("t1");
        net.AddTransition<AutomaticTransition>("t2");
        net.AddArc<NormalArc>("start", "split");
        net.AddArc<NormalArc>("split", "p1"); // unguarded -> AND
        net.AddArc<NormalArc>("split", "p2");
        net.AddArc<NormalArc>("p1", "t1");
        net.AddArc<NormalArc>("t1", "end");
        net.AddArc<NormalArc>("p2", "t2");
        net.AddArc<NormalArc>("t2", "end");

        var report = net.VerifySoundness();

        report.Verdict.Should().Be(SoundnessVerdict.Unsound);
        report.Issues.Should().Contain(i => i.Contains("Improper completion") || i.Contains("Deadlock"));
    }

    [Fact]
    public void Unfireable_and_join_is_unsound_with_dead_transition()
    {
        // start -> t1 -> p1; join needs p1 AND p2 -> end; p2 is only produced by join itself,
        // so join can never fire: a deadlock at {p1} and a dead 'join' transition. p2 is still
        // statically on a path source->sink, so the net passes the structural check.
        var net = new WorkflowNet { Name = "stuck-join" };
        net.AddPlace<SourcePlace>("start");
        net.AddPlace<NormalPlace>("p1");
        net.AddPlace<NormalPlace>("p2");
        net.AddPlace<SinkPlace>("end");
        net.AddTransition<AutomaticTransition>("t1");
        net.AddTransition<AutomaticTransition>("join");
        net.AddArc<NormalArc>("start", "t1");
        net.AddArc<NormalArc>("t1", "p1");
        net.AddArc<NormalArc>("p1", "join");
        net.AddArc<NormalArc>("p2", "join"); // p2 never gets an initial token
        net.AddArc<NormalArc>("join", "end");
        net.AddArc<NormalArc>("join", "p2"); // p2's only producer is the join it gates

        var report = net.VerifySoundness();

        report.Verdict.Should().Be(SoundnessVerdict.Unsound);
        report.DeadTransitions.Should().Contain("join");
        report.Issues.Should().Contain(i => i.Contains("Deadlock"));
    }

    // ---- Boundedness limit ----

    [Fact]
    public void Unbounded_net_is_inconclusive_within_state_cap()
    {
        // 'grow' consumes one token from p and produces two back -> p is unbounded.
        var net = new WorkflowNet { Name = "unbounded" };
        net.AddPlace<SourcePlace>("start");
        net.AddPlace<NormalPlace>("p");
        net.AddPlace<SinkPlace>("end");
        net.AddTransition<AutomaticTransition>("seed");
        net.AddTransition<AutomaticTransition>("grow");
        net.AddTransition<AutomaticTransition>("finish");
        net.AddArc<NormalArc>("start", "seed");
        net.AddArc<NormalArc>("seed", "p");
        net.AddArc<NormalArc>("p", "grow");
        net.AddArc<NormalArc>("grow", "p", weight: 2); // net +1 token in p per fire
        net.AddArc<NormalArc>("p", "finish");
        net.AddArc<NormalArc>("finish", "end");

        var report = net.VerifySoundness(maxStates: 200);

        report.Verdict.Should().Be(SoundnessVerdict.Inconclusive);
        report.Issues.Should().Contain(i => i.Contains("unbounded"));
    }

    [Fact]
    public void Structurally_invalid_net_reports_unsound_with_structural_issue()
    {
        // Two sink places -> not a structural WF-net.
        var net = new WorkflowNet { Name = "two-sinks" };
        net.AddPlace<SourcePlace>("start");
        net.AddPlace<SinkPlace>("end1");
        net.AddPlace<SinkPlace>("end2");
        net.AddTransition<AutomaticTransition>("t");
        net.AddArc<NormalArc>("start", "t");
        net.AddArc<NormalArc>("t", "end1");
        net.AddArc<NormalArc>("t", "end2");

        var report = net.VerifySoundness();

        report.Verdict.Should().Be(SoundnessVerdict.Unsound);
        report.Issues.Should().Contain(i => i.Contains("structurally valid WF-net"));
    }
}
