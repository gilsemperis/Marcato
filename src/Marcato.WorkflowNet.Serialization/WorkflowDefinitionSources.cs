using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Marcato.WorkflowNet.Serialization;

/// <summary>
/// One serialized definition read from somewhere, paired with a human-readable <see cref="Origin"/>
/// (a file path, a string index) so parse/build errors can name the offending document.
/// </summary>
public readonly record struct WorkflowDefinitionDocument(string Origin, string Yaml);

/// <summary>
/// A source of serialized workflow definitions. Implementations are pure I/O — they yield raw YAML
/// documents; parsing, dependency ordering, and building belong to <see cref="WorkflowRegistryBuilder"/>.
/// Keeping the filesystem behind this interface lets core stay I/O-free while a directory of
/// definitions can still feed the builder in any order.
/// </summary>
public interface IWorkflowDefinitionSource
{
    /// <summary>Read every definition document this source provides.</summary>
    IEnumerable<WorkflowDefinitionDocument> Read();
}

/// <summary>
/// In-memory source: one or more YAML documents supplied directly as strings. Handy for tests and
/// for definitions embedded as resources rather than loose files.
/// </summary>
public sealed class StringWorkflowDefinitionSource : IWorkflowDefinitionSource
{
    private readonly IReadOnlyList<string> _documents;
    private readonly string _label;

    /// <param name="yamlDocuments">The YAML documents. Each becomes one definition.</param>
    public StringWorkflowDefinitionSource(params string[] yamlDocuments)
        : this("string", yamlDocuments) { }

    /// <param name="label">Origin label prefix, e.g. <c>config</c> → <c>config[0]</c>.</param>
    /// <param name="yamlDocuments">The YAML documents. Each becomes one definition.</param>
    public StringWorkflowDefinitionSource(string label, IReadOnlyList<string> yamlDocuments)
    {
        _label = string.IsNullOrWhiteSpace(label) ? "string" : label;
        _documents = yamlDocuments ?? throw new ArgumentNullException(nameof(yamlDocuments));
    }

    public IEnumerable<WorkflowDefinitionDocument> Read()
    {
        for (var i = 0; i < _documents.Count; i++)
            yield return new WorkflowDefinitionDocument($"{_label}[{i}]", _documents[i]);
    }
}

/// <summary>
/// Filesystem source: every <c>*.yaml</c> / <c>*.yml</c> file in a directory (optionally recursive),
/// read in deterministic (ordinal path) order. The order files are read does not matter for
/// sub-workflow resolution — <see cref="WorkflowRegistryBuilder"/> topologically sorts by dependency
/// before building.
/// </summary>
public sealed class DirectoryWorkflowDefinitionSource : IWorkflowDefinitionSource
{
    private static readonly string[] Extensions = { ".yaml", ".yml" };

    private readonly string _path;
    private readonly bool _recursive;

    /// <param name="path">Directory to scan.</param>
    /// <param name="recursive">When true, descend into subdirectories.</param>
    public DirectoryWorkflowDefinitionSource(string path, bool recursive = false)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Directory path is required.", nameof(path));
        _path = path;
        _recursive = recursive;
    }

    public IEnumerable<WorkflowDefinitionDocument> Read()
    {
        if (!Directory.Exists(_path))
            throw new WorkflowDefinitionException($"Workflow definition directory not found: {_path}");

        var option = _recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        var files = Directory.EnumerateFiles(_path, "*.*", option)
            .Where(f => Extensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.Ordinal);

        foreach (var file in files)
            yield return new WorkflowDefinitionDocument(file, File.ReadAllText(file));
    }
}
