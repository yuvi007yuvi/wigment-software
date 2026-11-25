using System.Text.Json;
using System.Text.Json.Serialization;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.ClientConfiguration;

/// <summary>
/// The JSON format for configuration profiles, used for local storage and cloud distribution.
/// Enums are written as names and weights as exact kilogram decimals, so the format is
/// readable and stable across releases.
/// </summary>
public static class ConfigurationJson
{
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    public static string Serialize(ClientConfigurationProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return JsonSerializer.Serialize(profile, Options);
    }

    public static ClientConfigurationProfile Deserialize(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);

        using (var document = JsonDocument.Parse(json))
        {
            if (!document.RootElement.TryGetProperty("schemaVersion", out var version)
                || version.ValueKind != JsonValueKind.Number
                || version.GetInt32() != ClientConfigurationProfile.CurrentSchemaVersion)
            {
                throw new DomainException(
                    "config.schema_version",
                    $"Unsupported configuration schema version. This application reads version {ClientConfigurationProfile.CurrentSchemaVersion}.");
            }
        }

        try
        {
            return JsonSerializer.Deserialize<ClientConfigurationProfile>(json, Options)
                ?? throw new DomainException("config.empty", "Configuration document is empty.");
        }
        catch (JsonException ex)
        {
            throw new DomainException("config.malformed", "Configuration document is malformed: " + ex.Message);
        }
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
        };
        options.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false));
        options.Converters.Add(new WeightJsonConverter());
        options.MakeReadOnly();
        return options;
    }

    private sealed class WeightJsonConverter : JsonConverter<Weight>
    {
        public override Weight Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            Weight.FromKilograms(reader.GetDecimal());

        public override void Write(Utf8JsonWriter writer, Weight value, JsonSerializerOptions options) =>
            writer.WriteNumberValue(value.Kilograms);
    }
}
