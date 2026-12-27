using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common;

/// <summary>How facts are stored as JSON.</summary>
public static class NetworkJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        AllowOutOfOrderMetadataProperties = true, // PostgreSQL sorts the properties of jsonb
        Converters = { new JsonStringEnumConverter(), new AddressConverter(), new MacConverter() },
    };

    private sealed class AddressConverter : JsonConverter<IPAddress>
    {
        public override IPAddress Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => IPAddress.Parse(reader.GetString()!);
        public override void Write(Utf8JsonWriter writer, IPAddress value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
    }

    private sealed class MacConverter : JsonConverter<PhysicalAddress>
    {
        public override PhysicalAddress Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => MacAddress.Parse(reader.GetString()) ?? throw new JsonException();
        public override void Write(Utf8JsonWriter writer, PhysicalAddress value, JsonSerializerOptions options) => writer.WriteStringValue(MacAddress.Format(value));
    }
}
