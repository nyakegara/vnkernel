using System.Text.Json;
using System.Text.Json.Serialization;

namespace NovelEngine.Domain;

internal sealed class VariableValueConverter : JsonConverter<VariableValue>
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
