using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Marcato.WorkflowNet;

/// <summary>
/// Shared <see cref="JsonSerializerOptions"/> used by every persistence/transport adapter that
/// crosses a real serialization boundary (Postgres, Kafka, future SQL/Redis). Configured for
/// two things:
///
/// 1. <see cref="ObjectValueConverter"/> — System.Text.Json deserializes any property typed as
///    <c>object</c> as <see cref="JsonElement"/>, which would break activity casts like
///    <c>(int)token.Data["quantity"]</c> after a round-trip. The converter reconstructs the
///    closest primitive (int → long → decimal → double; string; bool; null; object → Dictionary;
///    array → List). Writes defer to the runtime type so existing serialization stays unchanged.
///
/// 2. Polymorphic event discrimination — already declared via <c>[JsonPolymorphic]</c> on
///    <see cref="WorkflowEvent"/>, so derived events round-trip through the base type without
///    extra plumbing.
/// </summary>
public static class WorkflowJson
{
    public static readonly JsonSerializerOptions Options = Build();

    private static JsonSerializerOptions Build()
    {
        var opts = new JsonSerializerOptions
        {
            WriteIndented = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        opts.Converters.Add(new ObjectValueConverter());
        return opts;
    }
}

/// <summary>
/// Round-trips <c>object</c>-typed values through System.Text.Json without losing primitive
/// identity. Lives in core because every durable adapter needs it; the in-memory store never
/// hits this path so it doesn't have to care.
/// </summary>
public sealed class ObjectValueConverter : JsonConverter<object>
{
    public override object? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.True:   return true;
            case JsonTokenType.False:  return false;
            case JsonTokenType.Null:   return null!;
            case JsonTokenType.String: return reader.GetString();

            case JsonTokenType.Number:
                // Narrowest type that fits wins so casts in activities behave the same as in-memory.
                if (reader.TryGetInt32(out var i)) return i;
                if (reader.TryGetInt64(out var l)) return l;
                if (reader.TryGetDecimal(out var d)) return d;
                return reader.GetDouble();

            case JsonTokenType.StartObject:
                return JsonSerializer.Deserialize<Dictionary<string, object>>(ref reader, options)!;

            case JsonTokenType.StartArray:
                return JsonSerializer.Deserialize<List<object>>(ref reader, options)!;

            default:
                throw new JsonException($"Unexpected token {reader.TokenType} when reading object value.");
        }
    }

    public override void Write(Utf8JsonWriter writer, object value, JsonSerializerOptions options)
    {
        // Dispatch on the concrete runtime type so the serializer picks the right converter
        // (and we don't infinite-loop back into this method).
        JsonSerializer.Serialize(writer, value, value.GetType(), options);
    }
}
