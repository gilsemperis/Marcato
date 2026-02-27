using System;
using System.Collections.Generic;
using System.Linq;

namespace VibeWorkflow.PetriNet;

/// <summary>
/// Abstract base class for places in a Petri net
/// </summary>
public abstract class Place : Node
{
    private readonly List<Token> _tokens = new();

    /// <summary>
    /// Maximum number of tokens this place can hold (0 = unlimited)
    /// </summary>
    public int Capacity { get; set; } = 0;

    /// <summary>
    /// Current number of tokens in this place
    /// </summary>
    public int TokenCount => _tokens.Count;

    /// <summary>
    /// Read-only collection of tokens currently in this place
    /// </summary>
    public IReadOnlyList<Token> Tokens => _tokens.AsReadOnly();

    /// <summary>
    /// Check if this place has any tokens
    /// </summary>
    public bool HasTokens() => _tokens.Count > 0;

    /// <summary>
    /// Check if this place can accept the specified number of tokens
    /// </summary>
    public virtual bool CanAcceptTokens(int count)
    {
        if (count < 0)
        {
            throw new ArgumentException("Token count cannot be negative", nameof(count));
        }

        // No capacity limit
        if (Capacity == 0)
        {
            return true;
        }

        // Check if adding tokens would exceed capacity
        return TokenCount + count <= Capacity;
    }

    /// <summary>
    /// Add tokens to this place
    /// </summary>
    public void AddTokens(int count)
    {
        if (count < 0)
        {
            throw new ArgumentException("Cannot add negative tokens", nameof(count));
        }

        if (!CanAcceptTokens(count))
        {
            throw new InvalidOperationException(
                $"Cannot add {count} tokens to place '{Id}': would exceed capacity {Capacity}");
        }

        for (int i = 0; i < count; i++)
        {
            var token = new Token();
            AddToken(token);
        }
    }

    /// <summary>
    /// Add a specific token to this place
    /// </summary>
    public void AddToken(Token token)
    {
        ArgumentNullException.ThrowIfNull(token);

        if (!CanAcceptTokens(1))
        {
            throw new InvalidOperationException(
                $"Cannot add token to place '{Id}': would exceed capacity {Capacity}");
        }

        if (token.CurrentPlace != null && token.CurrentPlace != this)
        {
            throw new InvalidOperationException(
                $"Token {token.Id} is already in place '{token.CurrentPlace.Id}'");
        }

        _tokens.Add(token);
        token.CurrentPlace = this;
        token.UpdatedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Remove tokens from this place
    /// </summary>
    public void RemoveTokens(int count)
    {
        if (count < 0)
        {
            throw new ArgumentException("Cannot remove negative tokens", nameof(count));
        }

        if (count > TokenCount)
        {
            throw new InvalidOperationException(
                $"Cannot remove {count} tokens from place '{Id}': only {TokenCount} available");
        }

        for (int i = 0; i < count; i++)
        {
            var token = _tokens[0];
            RemoveToken(token);
        }
    }

    /// <summary>
    /// Remove a specific token from this place
    /// </summary>
    public bool RemoveToken(Token token)
    {
        ArgumentNullException.ThrowIfNull(token);

        if (_tokens.Remove(token))
        {
            token.CurrentPlace = null;
            token.UpdatedAt = DateTime.UtcNow;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Remove all tokens from this place
    /// </summary>
    public void Clear()
    {
        foreach (var token in _tokens.ToList())
        {
            RemoveToken(token);
        }
    }

    /// <summary>
    /// Get tokens matching a predicate
    /// </summary>
    public IEnumerable<Token> GetTokensWhere(Func<Token, bool> predicate)
    {
        return _tokens.Where(predicate);
    }

    /// <summary>
    /// Get tokens of a specific type
    /// </summary>
    public IEnumerable<Token> GetTokensOfType(string typeName)
    {
        return _tokens.Where(t => t.Data.TypeName == typeName);
    }

    public override string ToString()
    {
        return $"{GetType().Name}({Id}, tokens={TokenCount})";
    }
}

/// <summary>
/// Standard place for holding tokens
/// </summary>
public class NormalPlace : Place
{
    // Inherits default behavior
}

/// <summary>
/// Source place - initial place in a workflow net (no incoming arcs)
/// </summary>
public class SourcePlace : Place
{
    public bool IsWFNetSource()
    {
        return !IncomingArcs.Any();
    }
}

/// <summary>
/// Sink place - final place in a workflow net (no outgoing arcs)
/// </summary>
public class SinkPlace : Place
{
    public bool IsWFNetSink()
    {
        return !OutgoingArcs.Any();
    }
}

/// <summary>
/// Implicit place - auto-generated for workflow patterns
/// </summary>
public class ImplicitPlace : Place
{
    /// <summary>
    /// Context describing why this place was created
    /// </summary>
    public string? PatternContext { get; set; }
}
