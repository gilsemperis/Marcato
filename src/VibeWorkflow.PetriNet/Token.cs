using System;

namespace VibeWorkflow.PetriNet;

/// <summary>
/// Colored token that flows through the Petri net
/// </summary>
public class Token
{
    /// <summary>
    /// Unique identifier for this token
    /// </summary>
    public Guid Id { get; init; } = Guid.NewGuid();

    /// <summary>
    /// Current place where the token resides
    /// </summary>
    public Place? CurrentPlace { get; internal set; }

    /// <summary>
    /// Data payload carried by this token
    /// </summary>
    public TokenData Data { get; init; } = new();

    /// <summary>
    /// When the token was created
    /// </summary>
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;

    /// <summary>
    /// When the token was last moved/updated
    /// </summary>
    public DateTime? UpdatedAt { get; internal set; }

    /// <summary>
    /// Create a new token with optional type name
    /// </summary>
    public Token(string? typeName = null)
    {
        if (typeName != null)
        {
            Data.TypeName = typeName;
        }
    }

    /// <summary>
    /// Create a clone of this token (new ID, cloned data)
    /// </summary>
    public Token Clone()
    {
        var clone = new Token(Data.TypeName);
        foreach (var key in Data.Keys)
            clone.Data.SetValue(key, Data.GetValue<object>(key));
        return clone;
    }

    public override string ToString()
    {
        var place = CurrentPlace?.Id ?? "detached";
        return $"Token({Id:N}@{place})";
    }
}
