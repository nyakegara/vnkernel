using NovelEngine.Domain;

namespace NovelEngine.Collaboration.Reviews;

public enum ReviewEntity { Scene, Command, Text }

public enum EntityChangeKind { Added, Removed, Modified }

public sealed record EntityChange(ReviewEntity Entity, EntityChangeKind Kind, Guid Id, Guid SceneId,
    string? Before, string? After);

public static class SceneDiff
{
    public static IReadOnlyList<EntityChange> Compare(ProjectSnapshot before, ProjectSnapshot after)
    {
        var previous = Index(before);
        var next = Index(after);
        var changes = new List<EntityChange>();
        foreach (var key in previous.Keys.Union(next.Keys).Order())
        {
            previous.TryGetValue(key, out var oldValue);
            next.TryGetValue(key, out var newValue);
            if (oldValue == newValue)
                continue;
            var kind = oldValue is null ? EntityChangeKind.Added
                : newValue is null ? EntityChangeKind.Removed : EntityChangeKind.Modified;
            changes.Add(new EntityChange(key.Entity, kind, key.Id, (newValue ?? oldValue!).SceneId,
                oldValue?.Description, newValue?.Description));
        }
        return changes.AsReadOnly();
    }

    private static Dictionary<(ReviewEntity Entity, Guid Id), EntityValue> Index(ProjectSnapshot project)
    {
        var entities = new Dictionary<(ReviewEntity, Guid), EntityValue>();
        foreach (var scene in project.Scenes.Values)
        {
            var label = scene.Id == project.Manifest.EntrySceneId ? $"{scene.Name} (начальная)" : scene.Name;
            Add(ReviewEntity.Scene, scene.Id, label);
            for (var index = 0; index < scene.Commands.Count; index++)
            {
                if (scene.Commands[index] is not { } command)
                    continue;
                var location = $"Позиция {index + 1} · сцена {scene.Id:D}";
                Add(ReviewEntity.Command, command.Id, $"{location}\n{Describe(command)}{Describe(command.Condition)}");
                switch (command)
                {
                    case SayCommand say:
                        Add(ReviewEntity.Text, say.TextId, say.Text);
                        break;
                    case ChoiceCommand choice:
                        foreach (var option in choice.Options.OfType<ChoiceOption>())
                            Add(ReviewEntity.Text, option.TextId, option.Text);
                        break;
                }
            }

            void Add(ReviewEntity entity, Guid id, string description)
            {
                if (!entities.TryAdd((entity, id), new EntityValue(scene.Id, description)))
                    throw new InvalidDataException($"В проекте повторяется ID {id:D}.");
            }
        }
        return entities;
    }

    private static string Describe(StoryCommand command) => command switch
    {
        SayCommand say => $"Реплика · текст {say.TextId:D}",
        SetNumberCommand number => $"Задать число {number.Value} · переменная {number.VariableId:D}",
        AddNumberCommand number => $"Прибавить {number.Amount} · переменная {number.VariableId:D}",
        SetFlagCommand flag => $"Задать «{(flag.Value ? "да" : "нет")}» · переменная {flag.VariableId:D}",
        ChoiceCommand choice => "Выбор\n" + string.Join('\n', choice.Options.OfType<ChoiceOption>().Select(option =>
            $"Вариант {option.Id:D} · текст {option.TextId:D} · переход {option.TargetSceneId:D}{Describe(option.Condition)}")),
        JumpCommand jump => $"Перейти к сцене {jump.TargetSceneId:D}",
        SetBackgroundCommand background => $"Установить фон {background.AssetId:D}",
        EndCommand => "Завершить историю",
        OpaqueCommand opaque => $"Неизвестная команда «{opaque.Discriminator}»\n{opaque.RawJson.GetRawText()}",
        _ => "Неизвестная команда"
    };

    private static string Describe(Condition? condition) => condition is null ? "" : $" · условие {Format(condition)}";

    private static string Format(Condition? condition) => condition switch
    {
        CompareCondition comparison => $"{comparison.VariableId:D} {Operator(comparison.Operator)} {Value(comparison.Value)}",
        AllCondition all => $"все ({string.Join("; ", all.Conditions.Select(Format))})",
        AnyCondition any => $"любое ({string.Join("; ", any.Conditions.Select(Format))})",
        _ => "неизвестное"
    };

    private static string Operator(ComparisonOperator comparison) => comparison switch
    {
        ComparisonOperator.Equal => "=",
        ComparisonOperator.NotEqual => "≠",
        ComparisonOperator.LessThan => "<",
        ComparisonOperator.LessThanOrEqual => "≤",
        ComparisonOperator.GreaterThan => ">",
        ComparisonOperator.GreaterThanOrEqual => "≥",
        _ => "?"
    };

    private static string Value(VariableValue value) => value switch
    {
        VariableValue.Number number => number.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
        VariableValue.Flag flag => flag.Value ? "да" : "нет",
        _ => "?"
    };

    private sealed record EntityValue(Guid SceneId, string Description);
}
