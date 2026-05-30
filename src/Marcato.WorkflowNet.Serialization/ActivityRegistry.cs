using System;
using System.Collections.Generic;

namespace Marcato.WorkflowNet.Serialization;

/// <summary>
/// Allow-list mapping the activity names that appear in a definition to concrete
/// <see cref="Activity"/> types. A serialized definition is untrusted input, so the loader will
/// only ever instantiate a type the host has explicitly registered here — never an arbitrary type
/// named in the file. Activities are constructed parameterless; their config arrives via
/// <see cref="IActivityContext.Config"/>, so no constructor arguments come from the definition.
/// </summary>
public sealed class ActivityRegistry
{
    private readonly Dictionary<string, Func<Activity>> _factories =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Register <typeparamref name="T"/> under its type name.</summary>
    public ActivityRegistry Register<T>() where T : Activity, new()
        => Register(typeof(T).Name, () => new T());

    /// <summary>Register <typeparamref name="T"/> under an explicit name (alias).</summary>
    public ActivityRegistry Register<T>(string name) where T : Activity, new()
        => Register(name, () => new T());

    /// <summary>Register a factory under <paramref name="name"/> — for activities with host-injected deps.</summary>
    public ActivityRegistry Register(string name, Func<Activity> factory)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Activity name is required", nameof(name));
        ArgumentNullException.ThrowIfNull(factory);
        _factories[name] = factory;
        return this;
    }

    /// <summary>True if <paramref name="name"/> is on the allow-list.</summary>
    public bool IsRegistered(string name) => _factories.ContainsKey(name);

    /// <summary>
    /// Instantiate the activity registered under <paramref name="name"/>.
    /// Throws <see cref="WorkflowDefinitionException"/> if the name is not on the allow-list.
    /// </summary>
    public Activity Create(string name)
    {
        if (!_factories.TryGetValue(name, out var factory))
            throw new WorkflowDefinitionException(
                $"Activity '{name}' is not registered. Add it to the ActivityRegistry allow-list before loading definitions that reference it.");
        return factory();
    }
}
