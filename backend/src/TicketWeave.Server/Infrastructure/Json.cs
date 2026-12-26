using System.Text.Json;
using System.Text.Json.Serialization;

namespace TicketWeave.Server.Infrastructure;

public static class Json
{
    /// <summary>Strict: unknown, repeated and missing properties are rejected, not ignored.</summary>
    public static readonly JsonSerializerOptions Options = Configure(new JsonSerializerOptions(JsonSerializerDefaults.Web));

    public static JsonSerializerOptions Configure(JsonSerializerOptions o)
    {
        o.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
        o.AllowDuplicateProperties = false;
        o.RespectNullableAnnotations = true;
        o.RespectRequiredConstructorParameters = true;
        o.NumberHandling = JsonNumberHandling.Strict;
        o.MaxDepth = 16;
        o.Converters.Add(new ExactNames());
        return o;
    }

    /// <summary>The name of a choice as it is written in JSON, for example "inProgress".</summary>
    public static string Name(object choice) => JsonNamingPolicy.CamelCase.ConvertName(choice.ToString()!);

    /// <summary>
    /// One exact name for each choice. The converter that .NET brings along also takes numbers, any letter case and lists, and
    /// "high, low" would quietly become something that nobody chose.
    /// </summary>
    private sealed class ExactNames : JsonConverterFactory
    {
        public override bool CanConvert(Type type) => type.IsEnum;
        public override JsonConverter CreateConverter(Type type, JsonSerializerOptions options) => (JsonConverter)Activator.CreateInstance(typeof(ExactName<>).MakeGenericType(type))!;
    }

    private sealed class ExactName<T> : JsonConverter<T> where T : struct, Enum
    {
        private static readonly Dictionary<string, T> Values = Enum.GetValues<T>().ToDictionary(v => Name(v), StringComparer.Ordinal);

        public override T Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.String && Values.TryGetValue(reader.GetString()!, out var value) ? value : throw new JsonException();

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
            writer.WriteStringValue(Enum.IsDefined(value) ? Name(value) : throw new JsonException());
    }
}
