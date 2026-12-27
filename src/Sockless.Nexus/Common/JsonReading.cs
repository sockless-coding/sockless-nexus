using System.Globalization;
using System.Text.Json;

namespace Sockless.Nexus.Common;

/// <summary>Reads answers of other systems, where a field may be missing, null, or a number written as text.</summary>
public static class JsonReading
{
    extension(JsonElement json)
    {
        public JsonElement? Field(string name) => json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;

        public string? Text(string name) => json.Field(name) switch
        {
            { ValueKind: JsonValueKind.String } value => value.GetString().OrNull(),
            { ValueKind: JsonValueKind.Number } value => value.GetRawText(),
            _ => null,
        };

        public long? Number(string name) => json.Field(name) switch
        {
            { ValueKind: JsonValueKind.True } => 1,
            { ValueKind: JsonValueKind.False } => 0,
            _ => double.TryParse(json.Text(name), CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) ? (long)number : null,
        };

        public bool Flag(string name) => json.Number(name) is 1 || json.Text(name) is "true";

        /// <summary>Nothing for anything but a list.</summary>
        public IEnumerable<JsonElement> Items() => json.ValueKind == JsonValueKind.Array ? json.EnumerateArray() : [];
        public IEnumerable<JsonElement> Items(string name) => json.Field(name) is { } value ? value.Items() : [];
    }
}
