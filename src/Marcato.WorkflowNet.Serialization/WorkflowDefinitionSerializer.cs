using System;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Marcato.WorkflowNet.Serialization;

/// <summary>
/// Serializes a <see cref="WorkflowDefinition"/> back to YAML — the inverse of
/// <see cref="WorkflowDefinitionLoader.Parse"/>. Output round-trips: feeding the result back to
/// <c>Parse</c> reproduces an equivalent definition.
///
/// This serializes the <b>authoring model</b>, not a <see cref="WorkflowNet"/>. There is
/// deliberately no net-to-YAML path: a built net is the expanded Petri net (synthetic places,
/// split/join/merge transitions, GUID-free but generated ids) and has discarded the authoring
/// structure — decisions, repeat loops, and fork branches are gone, flattened into arcs. Recovering
/// the original intent from the net is lossy and ambiguous, so the supported flow is to keep the
/// <see cref="WorkflowDefinition"/> as the source of truth and serialize that.
/// </summary>
public sealed class WorkflowDefinitionSerializer
{
    // Mirror the loader's deserializer: camelCase keys. Omit nulls, empty collections, and
    // type-default scalars so optional fields (decision-only branches, repeat-only while, zero
    // maxRetries, …) don't litter the output of a simple activity step.
    private static readonly ISerializer Yaml = new SerializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .ConfigureDefaultValuesHandling(
            DefaultValuesHandling.OmitNull |
            DefaultValuesHandling.OmitEmptyCollections |
            DefaultValuesHandling.OmitDefaults)
        .Build();

    /// <summary>Serialize <paramref name="definition"/> to a YAML document.</summary>
    public string Serialize(WorkflowDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return Yaml.Serialize(definition);
    }
}
