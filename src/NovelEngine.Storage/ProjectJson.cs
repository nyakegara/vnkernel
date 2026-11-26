using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using NovelEngine.Domain;

namespace NovelEngine.Storage;

internal static class ProjectJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.BasicLatin, UnicodeRanges.Cyrillic),
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        NewLine = "\n",
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        Converters = { new VariableValueConverter() }
    };

    internal static T Read<T>(byte[] bytes) =>
        JsonSerializer.Deserialize<T>(bytes, Options)
        ?? throw new InvalidDataException("Документ JSON не содержит данных.");

    internal static int ReadFormatVersion(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("formatVersion", out var value)
            || value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt32(out var version))
        {
            throw new InvalidDataException("В манифесте отсутствует целочисленное поле formatVersion.");
        }

        return version;
    }

    internal static byte[] Write<T>(T document) => JsonSerializer.SerializeToUtf8Bytes(document, Options);

    private sealed class VariableValueConverter : JsonConverter<VariableValue>
    {
        public override VariableValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType switch
            {
                JsonTokenType.Number when reader.TryGetInt64(out var number) => new VariableValue.Number(number),
                JsonTokenType.True => new VariableValue.Flag(true),
                JsonTokenType.False => new VariableValue.Flag(false),
                _ => throw new JsonException("Значение переменной должно быть целым числом или флагом.")
            };

        public override void Write(Utf8JsonWriter writer, VariableValue value, JsonSerializerOptions options)
        {
            switch (value)
            {
                case VariableValue.Number number:
                    writer.WriteNumberValue(number.Value);
                    break;
                case VariableValue.Flag flag:
                    writer.WriteBooleanValue(flag.Value);
                    break;
                default:
                    throw new JsonException("Неизвестный тип значения переменной.");
            }
        }
    }
}
