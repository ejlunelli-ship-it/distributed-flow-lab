using System.Globalization;
using System.Text.Json;

using DistributedFlowLab.Domain.Exceptions;

namespace DistributedFlowLab.Infrastructure.Engine;

/// <summary>
/// Typed reads from a node/edge <c>config</c> bag. Values arrive either as CLR
/// primitives (scenarios built in-process) or as <see cref="JsonElement"/>s
/// (scenarios deserialized from <c>POST /api/v1/scenarios</c>); both are accepted.
/// A present-but-invalid value throws <see cref="InvalidScenarioException"/>
/// naming the owner and key, rather than silently falling back to a default.
/// </summary>
public static class ConfigValues
{
    public static int ReadInt(
        IReadOnlyDictionary<string, object?> config, string key, int defaultValue, int min, int max, string ownerId)
    {
        if (!config.TryGetValue(key, out var raw) || raw is null || IsJsonNull(raw))
        {
            return defaultValue;
        }

        var value = raw switch
        {
            int i => i,
            long l and >= int.MinValue and <= int.MaxValue => (int)l,
            double d when d == Math.Floor(d) && d is >= int.MinValue and <= int.MaxValue => (int)d,
            string s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            JsonElement { ValueKind: JsonValueKind.Number } e when e.TryGetInt32(out var parsed) => parsed,
            JsonElement { ValueKind: JsonValueKind.String } e
                when int.TryParse(e.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => (int?)null,
        };

        if (value is null || value < min || value > max)
        {
            throw new InvalidScenarioException($"'{ownerId}': config '{key}' must be an integer between {min} and {max}.");
        }

        return value.Value;
    }

    /// <summary>Returns the string value, or null when the key is absent or null.</summary>
    public static string? ReadString(IReadOnlyDictionary<string, object?> config, string key, string ownerId)
    {
        if (!config.TryGetValue(key, out var raw) || raw is null || IsJsonNull(raw))
        {
            return null;
        }

        return raw switch
        {
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
            _ => throw new InvalidScenarioException($"'{ownerId}': config '{key}' must be a string."),
        };
    }

    /// <summary>Reads a flat string→string object (e.g. headers / binding arguments); empty when absent.</summary>
    public static IReadOnlyDictionary<string, string> ReadStringMap(
        IReadOnlyDictionary<string, object?> config, string key, string ownerId)
    {
        if (!config.TryGetValue(key, out var raw) || raw is null || IsJsonNull(raw))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        var error = $"'{ownerId}': config '{key}' must be an object of string values.";
        return raw switch
        {
            IReadOnlyDictionary<string, string> map => map,
            IEnumerable<KeyValuePair<string, object?>> pairs => pairs.ToDictionary(
                p => p.Key,
                p => p.Value as string ?? throw new InvalidScenarioException(error),
                StringComparer.Ordinal),
            JsonElement { ValueKind: JsonValueKind.Object } e => e.EnumerateObject().ToDictionary(
                p => p.Name,
                p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : throw new InvalidScenarioException(error),
                StringComparer.Ordinal),
            _ => throw new InvalidScenarioException(error),
        };
    }

    private static bool IsJsonNull(object raw)
        => raw is JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined };
}