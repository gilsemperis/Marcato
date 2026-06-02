using System;
using System.Collections.Generic;
using System.Linq;

namespace Marcato.WorkflowNet.Serialization;

/// <summary>
/// Loads a set of serialized workflow definitions (from one or more <see cref="IWorkflowDefinitionSource"/>s)
/// into a populated <see cref="InMemoryWorkflowRegistry"/>.
///
/// The point of the builder over loading definitions one-by-one is <b>sub-workflow ordering</b>: a
/// <c>subWorkflow:</c> reference must resolve to an already-built child net at build time, so the
/// builder parses every definition first, computes the dependency graph, then builds leaf-first
/// (children before parents). Point it at a folder in any order and it sorts itself out — or fails
/// loudly on a dependency cycle or a reference no source provides.
/// </summary>
public sealed class WorkflowRegistryBuilder
{
    private readonly ActivityRegistry _activities;
    private readonly GuardCompiler? _guards;
    private readonly WorkflowEngine? _engine;
    private readonly List<IWorkflowDefinitionSource> _sources = new();

    /// <param name="activities">Activity allow-list shared by every definition.</param>
    /// <param name="guards">Guard compiler (defaults to a fresh <see cref="GuardCompiler"/>).</param>
    /// <param name="engine">Engine sub-workflows run on. Required only if any definition uses <c>subWorkflow:</c>.</param>
    public WorkflowRegistryBuilder(
        ActivityRegistry activities,
        GuardCompiler? guards = null,
        WorkflowEngine? engine = null)
    {
        _activities = activities ?? throw new ArgumentNullException(nameof(activities));
        _guards = guards;
        _engine = engine;
    }

    /// <summary>Add a definition source. Sources are read in the order added; build order is by dependency.</summary>
    public WorkflowRegistryBuilder AddSource(IWorkflowDefinitionSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _sources.Add(source);
        return this;
    }

    /// <summary>Add one or more YAML documents directly.</summary>
    public WorkflowRegistryBuilder AddYaml(params string[] yamlDocuments)
        => AddSource(new StringWorkflowDefinitionSource(yamlDocuments));

    /// <summary>Add every <c>*.yaml</c>/<c>*.yml</c> file in a directory.</summary>
    public WorkflowRegistryBuilder AddDirectory(string path, bool recursive = false)
        => AddSource(new DirectoryWorkflowDefinitionSource(path, recursive));

    /// <summary>
    /// Parse all sources, order them leaf-first by sub-workflow dependency, and build each into the
    /// returned registry. Throws <see cref="WorkflowDefinitionException"/> on a malformed document,
    /// a duplicate workflow name, a sub-workflow reference no source provides, or a dependency cycle.
    /// </summary>
    public InMemoryWorkflowRegistry Build()
    {
        var registry = new InMemoryWorkflowRegistry();
        // The loader holds a reference to the (mutable) registry; building leaf-first means a parent's
        // children are already Registered by the time the parent is built, so subWorkflow: resolves.
        var loader = new WorkflowDefinitionLoader(_activities, _guards, _engine, registry);

        // 1. Read + parse every document, keyed by workflow name.
        var definitions = new Dictionary<string, WorkflowDefinition>(StringComparer.Ordinal);
        var origins = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var source in _sources)
            foreach (var doc in source.Read())
            {
                var def = loader.Parse(doc.Yaml);
                if (string.IsNullOrWhiteSpace(def.Name))
                    throw new WorkflowDefinitionException(
                        $"Workflow definition from {doc.Origin} is missing a 'name'.");
                if (!definitions.TryAdd(def.Name, def))
                    throw new WorkflowDefinitionException(
                        $"Duplicate workflow name '{def.Name}' (from {doc.Origin} and {origins[def.Name]}). " +
                        "Each workflow name must be unique across all sources.");
                origins[def.Name] = doc.Origin;
            }

        if (definitions.Count == 0)
            throw new WorkflowDefinitionException("No workflow definitions found in the configured sources.");

        // 2. Build the dependency graph (workflow name -> child workflow names it calls).
        var dependencies = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (name, def) in definitions)
        {
            var refs = SubWorkflowReferences(def).Distinct(StringComparer.Ordinal).ToList();
            foreach (var childName in refs)
                if (!definitions.ContainsKey(childName))
                    throw new WorkflowDefinitionException(
                        $"Workflow '{name}' (from {origins[name]}) references sub-workflow '{childName}', " +
                        "which no source provides. Add its definition to a source.");
            dependencies[name] = refs;
        }

        // 3. Leaf-first topological order (children before parents); cycles throw.
        var order = TopologicalOrder(dependencies);

        // 4. Build and register in order.
        foreach (var name in order)
            registry.Register(loader.Build(definitions[name]));

        return registry;
    }

    // Walk the whole authoring tree collecting every subWorkflow reference.
    private static IEnumerable<string> SubWorkflowReferences(WorkflowDefinition def)
    {
        var refs = new List<string>();
        Walk(def.Steps);
        return refs;

        void Walk(IEnumerable<StepDefinition> steps)
        {
            foreach (var step in steps)
            {
                if (!string.IsNullOrWhiteSpace(step.SubWorkflow))
                    refs.Add(step.SubWorkflow!);

                Walk(step.Do);                              // repeat / recover bodies
                foreach (var branch in step.Branches)       // decision + fork branches
                    Walk(branch.Do);
                if (step.Else != null) Walk(step.Else.Do);
                if (step.OnReply != null) Walk(step.OnReply.Do);
                if (step.OnTimeout != null) Walk(step.OnTimeout.Do);
            }
        }
    }

    // DFS topological sort. Appends a node after its dependencies, so the result is leaf-first.
    // Detects cycles via a three-state mark and reports the offending path.
    private static List<string> TopologicalOrder(Dictionary<string, List<string>> dependencies)
    {
        const int Visiting = 1, Done = 2;
        var order = new List<string>(dependencies.Count);
        var state = new Dictionary<string, int>(StringComparer.Ordinal);
        var path = new List<string>();

        void Visit(string name)
        {
            if (state.TryGetValue(name, out var mark))
            {
                if (mark == Done) return;
                if (mark == Visiting)
                {
                    var cycle = path.Skip(path.IndexOf(name)).Append(name);
                    throw new WorkflowDefinitionException(
                        "Sub-workflow dependency cycle detected: " + string.Join(" -> ", cycle));
                }
            }

            state[name] = Visiting;
            path.Add(name);
            foreach (var dependency in dependencies[name])
                Visit(dependency);
            path.RemoveAt(path.Count - 1);
            state[name] = Done;
            order.Add(name);
        }

        // Deterministic iteration so build order is stable run-to-run.
        foreach (var name in dependencies.Keys.OrderBy(k => k, StringComparer.Ordinal))
            Visit(name);

        return order;
    }
}
