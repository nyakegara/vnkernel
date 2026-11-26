using NovelEngine.Domain;

namespace NovelEngine.Runtime;

public sealed class StorySession
{
    private const int StepLimit = 10_000;
    private readonly IReadOnlyList<Diagnostic> projectDiagnostics;
    private readonly Dictionary<Guid, SceneDocument> scenes;
    private readonly HashSet<Guid> assetIds;
    private readonly Dictionary<Guid, VariableValue> defaults;
    private Dictionary<Guid, VariableValue> variables;
    private Guid sceneId;
    private int commandIndex;
    private StageState stage = new(null, []);
    private RuntimeSnapshot? current;

    public StorySession(ProjectSnapshot project, IReadOnlyDictionary<Guid, VariableValue>? initialValues = null)
    {
        ArgumentNullException.ThrowIfNull(project);

        projectDiagnostics = ProjectValidation.Validate(project);
        scenes = projectDiagnostics.Count == 0 ? CopyScenes(project.Scenes) : [];
        assetIds = project.Assets.Keys.ToHashSet();
        defaults = project.Variables.Where(entry => entry.Value.DefaultValue is VariableValue.Number or VariableValue.Flag)
            .OrderBy(entry => entry.Key)
            .ToDictionary(entry => entry.Key, entry => entry.Value.DefaultValue);
        variables = CreateVariables(initialValues, nameof(initialValues));
        sceneId = project.Manifest.EntrySceneId;
    }

    /// <summary>Starts a new session at the entry scene. A session can be started only once.</summary>
    public RuntimeSnapshot Start()
    {
        if (current is not null)
        {
            throw new InvalidOperationException("Сессия уже начата. Для новой игры создайте новую сессию.");
        }

        return projectDiagnostics.Count == 0
            ? RunUntilWait()
            : Publish(RuntimeStatus.Faulted, diagnostics: projectDiagnostics);
    }

    /// <summary>Continues past the waiting dialogue. While at a choice, returns the current snapshot.</summary>
    public RuntimeSnapshot Advance()
    {
        var waiting = RequireWaiting();
        if (waiting.Dialogue is null)
        {
            return waiting;
        }

        commandIndex++;
        return RunUntilWait();
    }

    /// <summary>Follows an available option at the current choice. An unavailable option leaves the session unchanged.</summary>
    public RuntimeSnapshot Choose(Guid optionId)
    {
        var waiting = RequireWaiting();
        if (waiting.Options.Count == 0)
        {
            throw new InvalidOperationException("Сессия не ожидает выбора ответа.");
        }

        if (!waiting.Options.Any(option => option.Id == optionId))
        {
            throw new ArgumentException($"Вариант {optionId:D} недоступен в текущем выборе.", nameof(optionId));
        }

        var choice = (ChoiceCommand)scenes[sceneId].Commands[commandIndex];
        sceneId = choice.Options.First(option => option.Id == optionId).TargetSceneId;
        commandIndex = 0;
        return RunUntilWait();
    }

    /// <summary>Returns the immutable state after Start or Restore, including terminal states.</summary>
    public RuntimeSnapshot Capture() => current ?? throw new InvalidOperationException("Сессия ещё не начата.");

    /// <summary>Loads a waiting snapshot into a fresh or waiting session without replaying commands.</summary>
    public RuntimeSnapshot Restore(RuntimeSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        RejectTerminalState();
        if (projectDiagnostics.Count != 0)
        {
            throw new InvalidOperationException($"Проект содержит ошибки. {projectDiagnostics[0].Message}");
        }

        if (snapshot.Status != RuntimeStatus.Waiting || snapshot.CommandId is not { } waitingId || snapshot.Diagnostics.Count != 0)
        {
            throw new ArgumentException("Сохранённое состояние должно указывать на точку ожидания без ошибок.", nameof(snapshot));
        }

        if (!scenes.TryGetValue(snapshot.SceneId, out var scene))
        {
            throw new ArgumentException($"Сцена {snapshot.SceneId:D} отсутствует. Требуется перенос сохранения.", nameof(snapshot));
        }

        var index = 0;
        while (index < scene.Commands.Count && scene.Commands[index].Id != waitingId)
        {
            index++;
        }

        if (index == scene.Commands.Count)
        {
            throw new ArgumentException($"Команда {waitingId:D} отсутствует в сохранённой сцене. Требуется перенос сохранения.", nameof(snapshot));
        }

        if (snapshot.Stage.BackgroundAssetId is { } background && !assetIds.Contains(background))
        {
            throw new ArgumentException($"Ресурс сохранённого фона {background:D} отсутствует.", nameof(snapshot));
        }

        if (snapshot.Stage.Actors.Count != 0)
        {
            throw new ArgumentException("Загрузка сохранённых персонажей пока недоступна.", nameof(snapshot));
        }

        var restoredVariables = CreateVariables(snapshot.Variables, nameof(snapshot));
        var restored = RestoreWait(snapshot, scene.Commands[index], restoredVariables);

        sceneId = scene.Id;
        commandIndex = index;
        stage = snapshot.Stage;
        variables = restoredVariables;
        return current = restored;
    }

    private RuntimeSnapshot RunUntilWait()
    {
        for (var step = 1; ; step++)
        {
            var scene = scenes[sceneId];
            if (commandIndex == scene.Commands.Count)
            {
                return Publish(RuntimeStatus.Ended);
            }

            var command = scene.Commands[commandIndex];
            var nextIndex = commandIndex + 1;
            if (IsMet(command.Condition, variables))
            {
                switch (command)
                {
                    case SayCommand say:
                        return Publish(RuntimeStatus.Waiting, say.Id, new DialogueState(say.TextId, say.Text));
                    case ChoiceCommand choice:
                        var options = VisibleOptions(choice, variables);
                        return options.Length == 0
                            ? Fault("no-visible-choice", "У выбора нет доступных вариантов.", scene.Id, choice.Id)
                            : Publish(RuntimeStatus.Waiting, choice.Id, options: options);
                    case SetNumberCommand setNumber:
                        variables[setNumber.VariableId] = new VariableValue.Number(setNumber.Value);
                        break;
                    case AddNumberCommand add:
                        try
                        {
                            variables[add.VariableId] = add.Apply((VariableValue.Number)variables[add.VariableId]);
                        }
                        catch (OverflowException)
                        {
                            return Fault("number-overflow", $"Результат сложения для переменной {add.VariableId:D} выходит за допустимые пределы.", scene.Id, add.Id);
                        }
                        break;
                    case SetFlagCommand setFlag:
                        variables[setFlag.VariableId] = new VariableValue.Flag(setFlag.Value);
                        break;
                    case SetBackgroundCommand background:
                        stage = new StageState(background.AssetId, stage.Actors);
                        break;
                    case JumpCommand jump:
                        sceneId = jump.TargetSceneId;
                        nextIndex = 0;
                        break;
                    case EndCommand:
                        return Publish(RuntimeStatus.Ended);
                    default:
                        return Fault("unknown-command", "Тип команды не поддерживается.", scene.Id, command.Id);
                }
            }

            commandIndex = nextIndex;
            if (step == StepLimit)
            {
                return Fault("step-limit", "Выполнено 10 000 команд подряд без ожидания ввода.", scene.Id, command.Id);
            }
        }
    }

    private RuntimeSnapshot Fault(string code, string message, Guid faultSceneId, Guid commandId) =>
        Publish(RuntimeStatus.Faulted, diagnostics: [new Diagnostic(code, message, faultSceneId, commandId)]);

    private RuntimeSnapshot Publish(RuntimeStatus status, Guid? commandId = null, DialogueState? dialogue = null,
        IReadOnlyList<ChoiceOptionState>? options = null, IReadOnlyList<Diagnostic>? diagnostics = null) =>
        current = new RuntimeSnapshot(sceneId, commandId, variables, dialogue, options ?? [], stage, status, diagnostics ?? []);

    private RuntimeSnapshot RequireWaiting()
    {
        var waiting = Capture();
        RejectTerminalState();
        return waiting;
    }

    private void RejectTerminalState()
    {
        switch (current?.Status)
        {
            case RuntimeStatus.Ended:
                throw new InvalidOperationException("История завершена. Для продолжения создайте новую сессию.");
            case RuntimeStatus.Faulted:
                throw new InvalidOperationException("Сессия остановлена из-за ошибки. Для продолжения создайте новую сессию.");
        }
    }

    private Dictionary<Guid, VariableValue> CreateVariables(IReadOnlyDictionary<Guid, VariableValue>? values, string parameterName)
    {
        var result = new Dictionary<Guid, VariableValue>(defaults);
        if (values is null)
        {
            return result;
        }

        foreach (var (id, value) in values)
        {
            if (!result.TryGetValue(id, out var defaultValue))
            {
                throw new ArgumentException($"В проекте нет переменной {id:D} с допустимым начальным значением.", parameterName);
            }

            if (value is null || value.GetType() != defaultValue.GetType())
            {
                throw new ArgumentException($"У переменной {id:D} неверный тип значения.", parameterName);
            }

            result[id] = value;
        }

        return result;
    }

    private static RuntimeSnapshot RestoreWait(RuntimeSnapshot snapshot, StoryCommand command,
        IReadOnlyDictionary<Guid, VariableValue> restoredVariables)
    {
        if (IsMet(command.Condition, restoredVariables))
        {
            if (command is SayCommand say && snapshot.Dialogue?.TextId == say.TextId
                && snapshot.Dialogue.Text is not null && snapshot.Options.Count == 0)
            {
                return new RuntimeSnapshot(snapshot.SceneId, say.Id, restoredVariables, new DialogueState(say.TextId, say.Text),
                    [], snapshot.Stage, RuntimeStatus.Waiting, []);
            }

            if (command is ChoiceCommand choice && snapshot.Dialogue is null && snapshot.Options.Count != 0)
            {
                var options = VisibleOptions(choice, restoredVariables);
                var identities = options.Select(option => (option.Id, option.TextId)).ToHashSet();
                if (snapshot.Options.All(option => option?.Text is not null && identities.Remove((option.Id, option.TextId)))
                    && identities.Count == 0)
                {
                    return new RuntimeSnapshot(snapshot.SceneId, choice.Id, restoredVariables, null, options,
                        snapshot.Stage, RuntimeStatus.Waiting, []);
                }
            }
        }

        throw new ArgumentException($"Сохранённая точка ожидания не соответствует команде {command.Id:D}. Требуется перенос сохранения.", nameof(snapshot));
    }

    private static bool IsMet(Condition? condition, IReadOnlyDictionary<Guid, VariableValue> values) =>
        condition?.Evaluate(values) ?? true;

    private static ChoiceOptionState[] VisibleOptions(ChoiceCommand choice, IReadOnlyDictionary<Guid, VariableValue> values) =>
        choice.Options.Where(option => IsMet(option.Condition, values))
            .Select(option => new ChoiceOptionState(option.Id, option.TextId, option.Text))
            .ToArray();

    private static Dictionary<Guid, SceneDocument> CopyScenes(IReadOnlyDictionary<Guid, SceneDocument> scenes) =>
        scenes.ToDictionary(entry => entry.Key, entry => entry.Value with
        {
            Commands = entry.Value.Commands.Select(CopyCommand).ToArray()
        });

    private static StoryCommand CopyCommand(StoryCommand command)
    {
        if (command is ChoiceCommand choice)
        {
            command = choice with
            {
                Options = choice.Options.Select(option => option with { Condition = CopyCondition(option.Condition) }).ToArray()
            };
        }

        return command with { Condition = CopyCondition(command.Condition) };
    }

    private static Condition? CopyCondition(Condition? condition) => condition switch
    {
        AllCondition all => new AllCondition(all.Conditions.Select(child => CopyCondition(child)!).ToArray()),
        AnyCondition any => new AnyCondition(any.Conditions.Select(child => CopyCondition(child)!).ToArray()),
        _ => condition
    };
}
