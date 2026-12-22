using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Kaeo.LlmProxy.Core.Modules;

/// <summary>
/// Shared JSON conventions and validation helpers for <see cref="IModuleSettingsJson"/>
/// implementations: camelCase, case-insensitive reads, string enums (integer values also
/// accepted), indented output so the dashboard's raw-JSON editor stays readable.
/// </summary>
public static class ModuleSettingsJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: true) },
    };

    /// <summary>Serializes a module settings object with the shared conventions.</summary>
    public static string Serialize<T>(T settings) => JsonSerializer.Serialize(settings, Options);

    /// <summary>
    /// Serializes to a mutable object so a module can add collections that live in their own tables
    /// (providers, repositories, channels) alongside the scalar settings. Write through
    /// <see cref="ToJson"/> so the conventions stay identical.
    /// </summary>
    public static JsonObject SerializeObject<T>(T settings) =>
        JsonSerializer.SerializeToNode(settings, Options)!.AsObject();

    /// <summary>Serializes a document built with <see cref="SerializeObject{T}"/>.</summary>
    public static string ToJson(JsonNode node) => node.ToJsonString(Options);

    /// <summary>
    /// Reads an array property from a settings document, or null when it is absent.
    /// </summary>
    /// <remarks>
    /// The distinction matters: a module keeps its collections in separate tables, so a document
    /// that does not mention one means "this save does not touch that table". Treating an absent
    /// property as an empty list would let a partial save wipe a module's providers, repositories or
    /// channels. A present-but-empty array is still an explicit "remove them all".
    /// </remarks>
    public static List<T>? ReadCollection<T>(string json, string property) where T : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
        if (!doc.RootElement.TryGetProperty(property, out var element))
        {
            // PropertyNameCaseInsensitive does not apply to TryGetProperty, so match by name too.
            element = default;
            bool found = false;
            foreach (JsonProperty p in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(p.Name, property, StringComparison.OrdinalIgnoreCase))
                {
                    element = p.Value;
                    found = true;
                    break;
                }
            }
            if (!found) return null;
        }
        if (element.ValueKind != JsonValueKind.Array) return null;
        return element.Deserialize<List<T>>(Options) ?? [];
    }

    /// <summary>True when the document carries the given property at all.</summary>
    public static bool HasProperty(string json, string property)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
        foreach (JsonProperty p in doc.RootElement.EnumerateObject())
        {
            if (string.Equals(p.Name, property, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>
    /// Deserializes a full settings object. Missing properties take the type's defaults, so
    /// callers should round-trip the object returned by <see cref="IModuleSettingsJson.GetSettingsJson"/>
    /// rather than sending partial patches. Throws <see cref="JsonException"/> on malformed JSON
    /// and <see cref="ArgumentException"/> on a null/non-object payload.
    /// </summary>
    public static T Deserialize<T>(string json) where T : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize<T>(json, Options)
            ?? throw new ArgumentException("Settings JSON must be a non-null object.");
    }

    /// <summary>Throws <see cref="ArgumentException"/> when <paramref name="value"/> is outside [min, max].</summary>
    public static void RequireRange(int value, int min, int max, string name)
    {
        if (value < min || value > max)
            throw new ArgumentException($"{name} must be between {min} and {max}.");
    }

    /// <summary>Throws <see cref="ArgumentException"/> when the enum value is not a defined member.</summary>
    public static void RequireDefinedEnum<T>(T value, string name) where T : struct, Enum
    {
        if (!Enum.IsDefined(value))
            throw new ArgumentException($"{name} is not a valid value.");
    }
}