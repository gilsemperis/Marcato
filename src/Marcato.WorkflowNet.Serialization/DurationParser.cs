using System;
using System.Globalization;

namespace Marcato.WorkflowNet.Serialization;

/// <summary>
/// Parses a human-friendly duration scalar from a definition into a <see cref="TimeSpan"/>.
///
/// Accepts a number with a unit suffix: <c>ms</c>, <c>s</c>, <c>m</c>, <c>h</c>, <c>d</c>
/// (e.g. <c>500ms</c>, <c>30s</c>, <c>15m</c>, <c>24h</c>, <c>2d</c>). The number may be fractional
/// (<c>1.5h</c>). A bare number is rejected — the unit is required so intent is unambiguous.
/// </summary>
internal static class DurationParser
{
    public static TimeSpan Parse(string? text, string fieldContext)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new WorkflowDefinitionException($"{fieldContext}: a duration is required (e.g. '30s', '15m', '24h').");

        var trimmed = text.Trim();

        // Split into the numeric prefix and the unit suffix.
        var i = 0;
        while (i < trimmed.Length && (char.IsDigit(trimmed[i]) || trimmed[i] == '.' || trimmed[i] == '-'))
            i++;

        var number = trimmed[..i];
        var unit = trimmed[i..].Trim().ToLowerInvariant();

        if (number.Length == 0 || unit.Length == 0)
            throw new WorkflowDefinitionException(
                $"{fieldContext}: '{text}' is not a valid duration. Use a number plus a unit: ms, s, m, h, or d (e.g. '24h').");

        if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || value < 0)
            throw new WorkflowDefinitionException(
                $"{fieldContext}: '{text}' has an invalid or negative magnitude.");

        return unit switch
        {
            "ms" => TimeSpan.FromMilliseconds(value),
            "s"  => TimeSpan.FromSeconds(value),
            "m"  => TimeSpan.FromMinutes(value),
            "h"  => TimeSpan.FromHours(value),
            "d"  => TimeSpan.FromDays(value),
            _ => throw new WorkflowDefinitionException(
                $"{fieldContext}: unknown duration unit '{unit}' in '{text}'. Use one of: ms, s, m, h, d."),
        };
    }
}
