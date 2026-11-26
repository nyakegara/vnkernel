namespace NovelEngine.Domain;

public static class ProjectValidation
{
    public static IReadOnlyList<Diagnostic> Validate(ProjectSnapshot project) => new Validation(project).Run();

    private readonly record struct Location(Guid? SceneId, Guid? CommandId = null);

    private sealed class Validation(ProjectSnapshot project)
    {
        private readonly List<Diagnostic> diagnostics = [];
        private readonly HashSet<Guid> entityIds = [];

        internal IReadOnlyList<Diagnostic> Run()
        {
            RegisterId(project.Manifest.Id, default);
            if (!project.Scenes.ContainsKey(project.Manifest.EntrySceneId))
            {
                Report("missing-entry-scene", $"Начальная сцена {project.Manifest.EntrySceneId:D} отсутствует.");
            }

            foreach (var (key, variable) in project.Variables.OrderBy(entry => entry.Key))
            {
                RegisterCatalogId(key, variable.Id);
                if (variable.DefaultValue is not (VariableValue.Number or VariableValue.Flag))
                {
                    Report("unsupported-variable-value", $"У переменной {variable.Id:D} неподдерживаемое начальное значение.");
                }
            }

            foreach (var (key, asset) in project.Assets.OrderBy(entry => entry.Key))
            {
                RegisterCatalogId(key, asset.Id);
            }

            var scenes = project.Scenes.OrderBy(entry => entry.Key).ToArray();
            foreach (var (key, scene) in scenes)
            {
                RegisterCatalogId(key, scene.Id, new Location(scene.Id));
            }

            foreach (var (_, scene) in scenes)
            {
                foreach (var command in scene.Commands)
                {
                    if (command is null)
                    {
                        Report("empty-command", "В сцене есть пустая команда.", new Location(scene.Id));
                        continue;
                    }

                    ValidateCommand(command, new Location(scene.Id, command.Id));
                }
            }

            return diagnostics.AsReadOnly();
        }

        private void ValidateCommand(StoryCommand command, Location location)
        {
            RegisterId(command.Id, location);
            if (command.Condition is { } condition)
            {
                ValidateCondition(condition, location);
            }

            switch (command)
            {
                case SayCommand say:
                    RegisterId(say.TextId, location);
                    break;
                case SetNumberCommand setNumber:
                    ValidateVariableType(setNumber.VariableId, typeof(VariableValue.Number), location);
                    break;
                case AddNumberCommand addNumber:
                    ValidateVariableType(addNumber.VariableId, typeof(VariableValue.Number), location);
                    break;
                case SetFlagCommand setFlag:
                    ValidateVariableType(setFlag.VariableId, typeof(VariableValue.Flag), location);
                    break;
                case ChoiceCommand choice:
                    ValidateChoice(choice, location);
                    break;
                case JumpCommand jump:
                    ValidateTarget(jump.TargetSceneId, location);
                    break;
                case SetBackgroundCommand background:
                    if (!project.Assets.ContainsKey(background.AssetId))
                    {
                        Report("missing-asset", $"Ресурс фона {background.AssetId:D} отсутствует.", location);
                    }
                    break;
                case EndCommand:
                    break;
                case OpaqueCommand opaque:
                    Report("unknown-command", $"Команда типа «{opaque.Discriminator}» не поддерживается.", location);
                    break;
                default:
                    Report("unknown-command", "Тип команды не поддерживается.", location);
                    break;
            }
        }

        private void ValidateChoice(ChoiceCommand choice, Location location)
        {
            if (choice.Options.Count == 0)
            {
                Report("empty-choice", "У команды выбора нет вариантов ответа.", location);
            }

            foreach (var option in choice.Options)
            {
                if (option is null)
                {
                    Report("empty-option", "У команды выбора есть пустой вариант ответа.", location);
                    continue;
                }

                RegisterId(option.Id, location);
                RegisterId(option.TextId, location);
                ValidateTarget(option.TargetSceneId, location);
                if (option.Condition is { } condition)
                {
                    ValidateCondition(condition, location);
                }
            }
        }

        private void ValidateCondition(Condition? condition, Location location)
        {
            switch (condition)
            {
                case CompareCondition comparison:
                    if (comparison.Value is { } value)
                    {
                        ValidateVariableType(comparison.VariableId, value.GetType(), location);
                    }

                    if (!comparison.IsOperatorSupported())
                    {
                        Report("invalid-comparison", $"Операция сравнения недопустима для переменной {comparison.VariableId:D}.", location);
                    }
                    break;
                case AllCondition all:
                    foreach (var child in all.Conditions)
                    {
                        ValidateCondition(child, location);
                    }
                    break;
                case AnyCondition any:
                    foreach (var child in any.Conditions)
                    {
                        ValidateCondition(child, location);
                    }
                    break;
                default:
                    Report("invalid-condition", "Условие отсутствует или его тип не поддерживается.", location);
                    break;
            }
        }

        private void ValidateVariableType(Guid variableId, Type type, Location location)
        {
            if (!project.Variables.TryGetValue(variableId, out var variable))
            {
                Report("missing-variable", $"Переменная {variableId:D} отсутствует.", location);
            }
            else if (variable.DefaultValue?.GetType() != type)
            {
                Report("wrong-variable-type", $"У переменной {variableId:D} неверный тип.", location);
            }
        }

        private void ValidateTarget(Guid targetSceneId, Location location)
        {
            if (!project.Scenes.ContainsKey(targetSceneId))
            {
                Report("missing-scene", $"Сцена перехода {targetSceneId:D} отсутствует.", location);
            }
        }

        private void RegisterCatalogId(Guid key, Guid id, Location location = default)
        {
            if (key != id)
            {
                Report("catalog-id-mismatch", $"Ключ каталога не совпадает с ID записи {id:D}.", location);
            }

            RegisterId(id, location);
        }

        private void RegisterId(Guid id, Location location)
        {
            if (id == Guid.Empty)
            {
                Report("empty-id", "У записи отсутствует ID.", location);
            }
            else if (!entityIds.Add(id))
            {
                Report("duplicate-id", $"ID {id:D} используется повторно.", location);
            }
        }

        private void Report(string code, string message, Location location = default) =>
            diagnostics.Add(new Diagnostic(code, message, location.SceneId, location.CommandId));
    }
}
