using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.Extensions.Logging;
using Marcato.PetriNet;

namespace Marcato.WorkflowNet;

/// <summary>
/// Runtime context provided to activities during execution
/// </summary>
public class ActivityContext : IActivityContext
{
    public string WorkflowInstanceId { get; init; }

    public string? WorkflowName { get; init; }

    public IReadOnlyDictionary<string, object> WorkflowVariables { get; init; }

    public IServiceProvider ServiceProvider { get; init; }

    public ILogger Logger { get; init; }

    public CancellationToken CancellationToken { get; init; }

    public IReadOnlyDictionary<string, object> Config { get; init; }

    private static readonly IReadOnlyDictionary<string, object> EmptyConfig =
        new Dictionary<string, object>();

    public ActivityContext(
        string workflowInstanceId,
        string? workflowName,
        IReadOnlyDictionary<string, object> workflowVariables,
        IServiceProvider serviceProvider,
        ILogger logger,
        IReadOnlyDictionary<string, object>? config = null,
        CancellationToken cancellationToken = default)
    {
        WorkflowInstanceId = workflowInstanceId ?? throw new ArgumentNullException(nameof(workflowInstanceId));
        WorkflowName = workflowName;
        WorkflowVariables = workflowVariables ?? throw new ArgumentNullException(nameof(workflowVariables));
        ServiceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
        Logger = logger ?? throw new ArgumentNullException(nameof(logger));
        Config = config ?? EmptyConfig;
        CancellationToken = cancellationToken;
    }
}

/// <summary>
/// Wrapper for PetriNet.Token to implement IToken interface
/// </summary>
public class TokenAdapter : IToken
{
    private readonly PetriNet.Token _token;

    public TokenAdapter(PetriNet.Token token)
    {
        _token = token ?? throw new ArgumentNullException(nameof(token));
    }

    public IDictionary<string, object> Data => new TokenDataDictionary(_token.Data);

    /// <summary>
    /// Wrapper to make TokenData look like a dictionary
    /// </summary>
    private class TokenDataDictionary : IDictionary<string, object>
    {
        private readonly TokenData _data;

        public TokenDataDictionary(TokenData data)
        {
            _data = data;
        }

        public object this[string key]
        {
            get => _data.GetValue<object>(key);
            set => _data.SetValue(key, value);
        }

        public ICollection<string> Keys => _data.Keys.ToList();
        public ICollection<object> Values => _data.Keys.Select(k => _data.GetValue<object>(k)).ToList();
        public int Count => _data.Count;
        public bool IsReadOnly => false;

        public void Add(string key, object value) => _data.SetValue(key, value);
        public void Add(KeyValuePair<string, object> item) => _data.SetValue(item.Key, item.Value);
        public void Clear() => _data.Clear();
        public bool Contains(KeyValuePair<string, object> item) => ContainsKey(item.Key);
        public bool ContainsKey(string key) => _data.HasValue(key);
        public void CopyTo(KeyValuePair<string, object>[] array, int arrayIndex) { }
        public IEnumerator<KeyValuePair<string, object>> GetEnumerator() => _data.Keys.Select(k => new KeyValuePair<string, object>(k, _data.GetValue<object>(k))).GetEnumerator();
        public bool Remove(string key) => _data.RemoveValue(key);
        public bool Remove(KeyValuePair<string, object> item) => _data.RemoveValue(item.Key);
        public bool TryGetValue(string key, out object value)
        {
            if (_data.HasValue(key))
            {
                value = _data.GetValue<object>(key);
                return true;
            }
            value = null!;
            return false;
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}

