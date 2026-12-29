using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kaeo.LlmProxy.Module.WebBrowsing.Core;

/// <summary>
/// One allow/deny entry: the host pattern it matches and whether it is in force. A disabled rule is
/// kept on the list but skipped by the guard, so an operator can park a pattern without losing it.
/// </summary>
/// <remarks>
/// Stored and exchanged as <c>{"pattern":"example.com","isEnabled":true}</c>. Older builds stored a
/// bare string per entry, and a hand-edited row still reads as one, so the converter accepts both —
/// a string means an enabled rule.
/// </remarks>
[JsonConverter(typeof(DomainRuleJsonConverter))]
public sealed record DomainRule
{
    /// <summary>The host pattern: <c>example.com</c>, <c>*.example.com</c> or <c>*</c>.</summary>
    public required string Pattern { get; init; }

    /// <summary>False parks the rule: the guard skips it until it is ticked back on.</summary>
    public bool IsEnabled { get; init; } = true;

    /// <summary>Reads a legacy bare-string entry as an enabled rule.</summary>
    public static implicit operator DomainRule(string pattern) => new() { Pattern = pattern, IsEnabled = true };
}

/// <summary>
/// Reads a rule from either wire form and always writes the object form. Property names are written
/// literally rather than through the serializer's naming policy, because the dashboard's record rows
/// are keyed by exactly these names and the module's storage options carry no policy.
/// </summary>
public sealed class DomainRuleJsonConverter : JsonConverter<DomainRule>
{
    public override DomainRule Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return new DomainRule { Pattern = reader.GetString() ?? string.Empty, IsEnabled = true };

        if (reader.TokenType == JsonTokenType.StartObject)
        {
            string? pattern = null;
            bool enabled = true;

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                string name = reader.GetString() ?? string.Empty;
                if (!reader.Read()) break;

                if (name.Equals("pattern", StringComparison.OrdinalIgnoreCase)
                    && reader.TokenType == JsonTokenType.String)
                {
                    pattern = reader.GetString();
                }
                else if (name.Equals("isEnabled", StringComparison.OrdinalIgnoreCase)
                    && reader.TokenType is JsonTokenType.True or JsonTokenType.False)
                {
                    enabled = reader.GetBoolean();
                }
                else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    reader.Skip();
                }
            }

            return new DomainRule { Pattern = pattern ?? string.Empty, IsEnabled = enabled };
        }

        throw new JsonException("A domain rule must be a host pattern string or an object with a pattern.");
    }

    public override void Write(Utf8JsonWriter writer, DomainRule value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("pattern", value.Pattern);
        writer.WriteBoolean("isEnabled", value.IsEnabled);
        writer.WriteEndObject();
    }
}