using System;
using System.Collections.Generic;

namespace VibeWorkflow.PetriNet;

/// <summary>
/// Data payload carried by colored tokens
/// </summary>
public class TokenData
{
    private readonly Dictionary<string, object> _properties = new();

    /// <summary>
    /// Optional type name to categorize tokens
    /// </summary>
    public string? TypeName { get; set; }

    /// <summary>
    /// Get a typed value from the token data
    /// </summary>
    public T GetValue<T>(string key)
    {
        if (_properties.TryGetValue(key, out var value))
        {
            if (value is T typedValue)
            {
                return typedValue;
            }
            
            // Attempt conversion for compatible types
            try
            {
                return (T)Convert.ChangeType(value, typeof(T));
            }
            catch
            {
                throw new InvalidCastException(
                    $"Cannot cast property '{key}' of type {value.GetType().Name} to {typeof(T).Name}");
            }
        }

        throw new KeyNotFoundException($"Property '{key}' not found in token data");
    }

    /// <summary>
    /// Try to get a typed value from the token data
    /// </summary>
    public bool TryGetValue<T>(string key, out T value)
    {
        if (_properties.TryGetValue(key, out var objValue))
        {
            try
            {
                if (objValue is T typedValue)
                {
                    value = typedValue;
                    return true;
                }

                value = (T)Convert.ChangeType(objValue, typeof(T));
                return true;
            }
            catch
            {
                value = default!;
                return false;
            }
        }

        value = default!;
        return false;
    }

    /// <summary>
    /// Set a value in the token data
    /// </summary>
    public void SetValue(string key, object value)
    {
        ArgumentNullException.ThrowIfNull(key);
        _properties[key] = value;
    }

    /// <summary>
    /// Check if a property exists
    /// </summary>
    public bool HasValue(string key)
    {
        return _properties.ContainsKey(key);
    }

    /// <summary>
    /// Remove a property
    /// </summary>
    public bool RemoveValue(string key)
    {
        return _properties.Remove(key);
    }

    /// <summary>
    /// Get all property keys
    /// </summary>
    public IEnumerable<string> Keys => _properties.Keys;

    /// <summary>
    /// Get the number of properties
    /// </summary>
    public int Count => _properties.Count;

    /// <summary>
    /// Clear all properties
    /// </summary>
    public void Clear()
    {
        _properties.Clear();
    }

    /// <summary>
    /// Create a shallow copy of the token data
    /// </summary>
    public TokenData Clone()
    {
        var clone = new TokenData { TypeName = TypeName };
        foreach (var kvp in _properties)
        {
            clone._properties[kvp.Key] = kvp.Value;
        }
        return clone;
    }

    public override string ToString()
    {
        var props = string.Join(", ", _properties.Select(kvp => $"{kvp.Key}={kvp.Value}"));
        return string.IsNullOrEmpty(TypeName)
            ? $"TokenData({props})"
            : $"TokenData[{TypeName}]({props})";
    }
}
