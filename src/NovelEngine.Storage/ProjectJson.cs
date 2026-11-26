using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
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
        AllowOutOfOrderMetadataProperties = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { ConfigureConditions } },
        Converters =
        {
            new VariableValueConverter(),
            new StoryCommandConverter(),
            new ComparisonOperatorConverter()
        }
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

    private static void ConfigureConditions(JsonTypeInfo typeInfo)
    {
        if (typeInfo.Type == typeof(Condition))
        {
            typeInfo.PolymorphismOptions = new JsonPolymorphismOptions
            {
                TypeDiscriminatorPropertyName = "type",
                DerivedTypes =
                {
                    new JsonDerivedType(typeof(CompareCondition), "compare"),
                    new JsonDerivedType(typeof(AllCondition), "all"),
                    new JsonDerivedType(typeof(AnyCondition), "any")
                }
            };
        }
    }

    private sealed class StoryCommandConverter : JsonConverter<StoryCommand>
    {
        private static readonly Dictionary<string, Type> CommandTypes = new(StringComparer.Ordinal)
        {
            ["say"] = typeof(SayCommand),
            ["setNumber"] = typeof(SetNumberCommand),
            ["addNumber"] = typeof(AddNumberCommand),
            ["setFlag"] = typeof(SetFlagCommand),
            ["choice"] = typeof(ChoiceCommand),
            ["jump"] = typeof(JumpCommand),
            ["setBackground"] = typeof(SetBackgroundCommand),
            ["end"] = typeof(EndCommand)
        };

        public override StoryCommand Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            var command = document.RootElement;
            if (command.ValueKind != JsonValueKind.Object
                || !command.TryGetProperty("type", out var type)
                || type.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(type.GetString()))
            {
                throw new JsonException("У команды отсутствует строковое поле type.");
            }

            var discriminator = type.GetString()!;
            if (CommandTypes.TryGetValue(discriminator, out var commandType))
            {
                return (StoryCommand)command.Deserialize(commandType, options)!;
            }

            if (!command.TryGetProperty("id", out var id)
                || id.ValueKind != JsonValueKind.String
                || !id.TryGetGuid(out var commandId))
            {
                throw new JsonException("У неизвестной команды отсутствует корректный ID.");
            }

            return new OpaqueCommand(commandId, discriminator, command.Clone());
        }

        public override void Write(Utf8JsonWriter writer, StoryCommand value, JsonSerializerOptions options)
        {
            if (value is OpaqueCommand opaque)
            {
                opaque.RawJson.WriteTo(writer);
                return;
            }

            var commandType = value.GetType();
            var discriminator = CommandTypes.FirstOrDefault(entry => entry.Value == commandType).Key;
            if (discriminator is null)
            {
                throw new JsonException("Неизвестный тип команды.");
            }

            writer.WriteStartObject();
            writer.WriteString("type", discriminator);
            var command = JsonSerializer.SerializeToElement(value, commandType, options);
            foreach (var property in command.EnumerateObject())
            {
                property.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
    }

    private sealed class ComparisonOperatorConverter : JsonConverter<ComparisonOperator>
    {
        private static readonly Dictionary<string, ComparisonOperator> Operators =
            Enum.GetValues<ComparisonOperator>().ToDictionary(FormatOperator, StringComparer.Ordinal);

        public override ComparisonOperator Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String && Operators.TryGetValue(reader.GetString()!, out var value))
            {
                return value;
            }

            throw new JsonException("Поле operator должно содержать одну поддерживаемую операцию сравнения.");
        }

        public override void Write(Utf8JsonWriter writer, ComparisonOperator value, JsonSerializerOptions options) =>
            writer.WriteStringValue(FormatOperator(value));

        private static string FormatOperator(ComparisonOperator value) => JsonNamingPolicy.CamelCase.ConvertName(
            Enum.GetName(value) ?? throw new JsonException("Неизвестная операция сравнения."));
    }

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
