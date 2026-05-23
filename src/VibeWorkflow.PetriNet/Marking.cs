using System;
using System.Collections.Generic;
using System.Linq;

namespace VibeWorkflow.PetriNet;

/// <summary>
/// The mutable state of a Petri net execution: the distribution of tokens across places.
///
/// A Petri net is formally a pair (N, M) of a static net structure N and a marking M.
/// This type is M. It holds all token state, leaving <see cref="Place"/>, <see cref="Transition"/>,
/// and <see cref="Arc"/> as immutable topology that can be shared across many concurrent
/// executions without cloning.
///
/// Thread-safe: token production during a concurrent firing step may add tokens to multiple
/// places in parallel, so all access is guarded by an internal lock.
/// </summary>
public sealed class Marking
{
    private readonly Dictionary<Place, List<Token>> _tokens = new();
    private readonly object _lock = new();

    /// <summary>Number of tokens currently in the given place.</summary>
    public int CountAt(Place place)
    {
        ArgumentNullException.ThrowIfNull(place);
        lock (_lock)
            return _tokens.TryGetValue(place, out var list) ? list.Count : 0;
    }

    /// <summary>True if the place holds at least one token.</summary>
    public bool HasTokens(Place place) => CountAt(place) > 0;

    /// <summary>
    /// Snapshot of the tokens in a place. Returns a copy, so callers can iterate freely
    /// while the marking is mutated by concurrent firing.
    /// </summary>
    public IReadOnlyList<Token> TokensAt(Place place)
    {
        ArgumentNullException.ThrowIfNull(place);
        lock (_lock)
            return _tokens.TryGetValue(place, out var list)
                ? list.ToList()
                : Array.Empty<Token>();
    }

    /// <summary>Add a specific token to a place, honoring the place's capacity.</summary>
    public void Add(Place place, Token token)
    {
        ArgumentNullException.ThrowIfNull(place);
        ArgumentNullException.ThrowIfNull(token);
        lock (_lock)
        {
            if (!_tokens.TryGetValue(place, out var list))
            {
                list = new List<Token>();
                _tokens[place] = list;
            }

            if (place.Capacity > 0 && list.Count + 1 > place.Capacity)
                throw new InvalidOperationException(
                    $"Cannot add token to place '{place.Id}': would exceed capacity {place.Capacity}");

            list.Add(token);
        }
    }

    /// <summary>Add <paramref name="count"/> fresh anonymous tokens to a place.</summary>
    public void AddTokens(Place place, int count)
    {
        if (count < 0)
            throw new ArgumentException("Cannot add negative tokens", nameof(count));
        for (int i = 0; i < count; i++)
            Add(place, new Token());
    }

    /// <summary>Remove a specific token from a place. Returns false if it was not present.</summary>
    public bool Remove(Place place, Token token)
    {
        ArgumentNullException.ThrowIfNull(place);
        ArgumentNullException.ThrowIfNull(token);
        lock (_lock)
            return _tokens.TryGetValue(place, out var list) && list.Remove(token);
    }

    /// <summary>Remove <paramref name="count"/> tokens (oldest first) from a place.</summary>
    public void RemoveTokens(Place place, int count)
    {
        ArgumentNullException.ThrowIfNull(place);
        if (count < 0)
            throw new ArgumentException("Cannot remove negative tokens", nameof(count));
        lock (_lock)
        {
            var available = _tokens.TryGetValue(place, out var list) ? list.Count : 0;
            if (count > available)
                throw new InvalidOperationException(
                    $"Cannot remove {count} tokens from place '{place.Id}': only {available} available");
            for (int i = 0; i < count; i++)
                list!.RemoveAt(0);
        }
    }

    /// <summary>Remove all tokens from a place (reset-arc semantics).</summary>
    public void Clear(Place place)
    {
        ArgumentNullException.ThrowIfNull(place);
        lock (_lock)
            if (_tokens.TryGetValue(place, out var list))
                list.Clear();
    }

    /// <summary>
    /// Remove every token from every place, leaving an empty marking.
    /// Used by snapshot restore to repair the marking in place during recovery.
    /// </summary>
    public void ClearAll()
    {
        lock (_lock)
            _tokens.Clear();
    }

    /// <summary>Places that currently hold at least one token.</summary>
    public IReadOnlyList<Place> OccupiedPlaces()
    {
        lock (_lock)
            return _tokens.Where(kv => kv.Value.Count > 0).Select(kv => kv.Key).ToList();
    }

    /// <summary>
    /// Token counts by place id for every place that holds tokens.
    /// Pass through <see cref="PetriNet.GetMarking(Marking)"/> to include zero-count places.
    /// </summary>
    public IReadOnlyDictionary<string, int> ToCountMap()
    {
        lock (_lock)
            return _tokens
                .Where(kv => kv.Value.Count > 0)
                .ToDictionary(kv => kv.Key.Id, kv => kv.Value.Count);
    }

    /// <summary>Copy of this marking. Token instances are shared between the two markings.</summary>
    public Marking Clone()
    {
        var copy = new Marking();
        lock (_lock)
            foreach (var (place, list) in _tokens)
                copy._tokens[place] = new List<Token>(list);
        return copy;
    }
}
