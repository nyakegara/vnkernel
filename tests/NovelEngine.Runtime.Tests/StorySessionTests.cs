using System.Text.Json;
using NovelEngine.Domain;

namespace NovelEngine.Runtime.Tests;

public sealed class StorySessionTests
{
    [Fact]
    public void ChoiceChangesRouteAndFlags()
    {
        var flag = Flag();
        var conditionalLine = Say("Ты выбрал свет маяка.", IsTrue(flag));
        var lighthouse = Scene(new SetFlagCommand(Guid.NewGuid(), flag.Id, true), conditionalLine);
        var bay = Scene(Say("Ты выбрал бухту."));
        var toLighthouse = Option("К маяку", lighthouse);
        var toBay = Option("В бухту", bay);
        var choice = Choice(toLighthouse, toBay);
        var entry = Scene(Say("Куда идти?"), Say("Этот текст скрыт.", IsTrue(flag)), choice);
        var project = Project(entry, [flag], [lighthouse, bay]);
        var session = new StorySession(project);

        Assert.NotNull(session.Start().Dialogue);
        var waiting = session.Advance();
        Assert.Equal(choice.Id, waiting.CommandId);
        Assert.Equal(new[] { toLighthouse.Id, toBay.Id }, waiting.Options.Select(option => option.Id));

        var chosen = session.Choose(toLighthouse.Id);
        Assert.Equal(lighthouse.Id, chosen.SceneId);
        Assert.Equal(conditionalLine.TextId, chosen.Dialogue?.TextId);
        Assert.Equal(new VariableValue.Flag(true), chosen.Variables[flag.Id]);
        Assert.Equal(new VariableValue.Flag(false), waiting.Variables[flag.Id]);

        var replay = new StorySession(project);
        replay.Start();
        replay.Advance();
        Assert.Equal(JsonSerializer.Serialize(chosen), JsonSerializer.Serialize(replay.Choose(toLighthouse.Id)));
    }

    [Fact]
    public void AdvanceDoesNotSkipChoice()
    {
        var route = Scene(Say("Ты на берегу."));
        var entry = Scene(Choice(Option("На берег", route)), new EndCommand(Guid.NewGuid()));
        var session = new StorySession(Project(entry, otherScenes: [route]));

        var waiting = session.Start();

        Assert.Equal(RuntimeStatus.Waiting, waiting.Status);
        Assert.Same(waiting, session.Advance());
        Assert.Same(waiting, session.Capture());
    }

    [Fact]
    public void UnknownOptionDoesNotMutateState()
    {
        var flag = Flag();
        var route = Scene(new SetFlagCommand(Guid.NewGuid(), flag.Id, true));
        var disabled = Option("Скрытый путь", route, IsTrue(flag));
        var visible = Option("Открытый путь", route);
        var entry = Scene(Choice(disabled, visible));
        var session = new StorySession(Project(entry, [flag], [route]));
        var waiting = session.Start();

        Assert.Equal(visible.Id, Assert.Single(waiting.Options).Id);
        Assert.Throws<ArgumentException>(() => session.Choose(Guid.NewGuid()));
        Assert.Throws<ArgumentException>(() => session.Choose(disabled.Id));
        Assert.Same(waiting, session.Capture());
    }

    [Fact]
    public void NoVisibleChoiceProducesDiagnostic()
    {
        var flag = Flag();
        var route = Scene();
        var choice = Choice(Option("Закрытый путь", route, IsTrue(flag)));
        var entry = Scene(choice);
        var session = new StorySession(Project(entry, [flag], [route]));

        var faulted = session.Start();

        Assert.Equal(RuntimeStatus.Faulted, faulted.Status);
        var diagnostic = Assert.Single(faulted.Diagnostics);
        Assert.Equal(("no-visible-choice", entry.Id, choice.Id), (diagnostic.Code, diagnostic.SceneId, diagnostic.CommandId));
        Assert.Empty(faulted.Options);
        Assert.Throws<InvalidOperationException>(() => session.Advance());
        Assert.Throws<InvalidOperationException>(() => session.Choose(Guid.NewGuid()));
        Assert.Same(faulted, session.Capture());
    }

    [Fact]
    public void NonInteractiveLoopStops()
    {
        var number = Number();
        var sceneId = Guid.NewGuid();
        var jump = new JumpCommand(Guid.NewGuid(), sceneId);
        var entry = new SceneDocument(sceneId, "Петля", [new AddNumberCommand(Guid.NewGuid(), number.Id, 1), jump]);
        var session = new StorySession(Project(entry, [number]));

        var faulted = session.Start();

        Assert.Equal(RuntimeStatus.Faulted, faulted.Status);
        Assert.Equal(new VariableValue.Number(5_000), faulted.Variables[number.Id]);
        var diagnostic = Assert.Single(faulted.Diagnostics);
        Assert.Equal(("step-limit", entry.Id, jump.Id), (diagnostic.Code, diagnostic.SceneId, diagnostic.CommandId));
    }

    [Fact]
    public void RestoreChoiceDoesNotRepeatAddNumberAndUsesCurrentText()
    {
        var number = Number();
        var flag = Flag();
        var background = new AssetDefinition(Guid.NewGuid(), "assets/shore.jpg", "image");
        var route = Scene(new AddNumberCommand(Guid.NewGuid(), number.Id, 1), Say("На берегу"));
        var option = Option("На берег", route);
        var choice = Choice(option);
        var add = new AddNumberCommand(Guid.NewGuid(), number.Id, 4);
        var setBackground = new SetBackgroundCommand(Guid.NewGuid(), background.Id);
        var entry = Scene(add, setBackground, choice);
        var saved = new StorySession(Project(entry, [number], [route], [background])).Start();
        var deserialized = Assert.IsType<RuntimeSnapshot>(
            JsonSerializer.Deserialize<RuntimeSnapshot>(JsonSerializer.Serialize(saved)));
        var edited = entry with
        {
            Name = "Переименованная сцена",
            Commands = [add, setBackground, choice with { Options = [option with { Text = "К морю" }] }]
        };
        var session = new StorySession(Project(edited, [number, flag], [route], [background]));

        var restored = session.Restore(deserialized);

        Assert.Equal(entry.Id, restored.SceneId);
        Assert.Equal(choice.Id, restored.CommandId);
        Assert.Equal("К морю", Assert.Single(restored.Options).Text);
        Assert.Equal(new VariableValue.Number(4), restored.Variables[number.Id]);
        Assert.Equal(flag.DefaultValue, restored.Variables[flag.Id]);
        Assert.Equal(background.Id, restored.Stage.BackgroundAssetId);
        Assert.Empty(restored.Stage.Actors);
        Assert.Equal(new VariableValue.Number(5), session.Choose(option.Id).Variables[number.Id]);
    }

    [Fact]
    public void RestoreDialogueResumesAfterTheWaitingCommand()
    {
        var flag = Flag(true);
        var first = Say("Первая реплика");
        var second = Say("Следующая реплика");
        var entry = Scene(first, second);
        var project = Project(entry, [flag]);
        var saved = new StorySession(project).Start();
        var deserialized = Assert.IsType<RuntimeSnapshot>(
            JsonSerializer.Deserialize<RuntimeSnapshot>(JsonSerializer.Serialize(saved)));
        var edited = entry with { Commands = [first with { Text = "Обновлённая реплика" }, second] };
        var session = new StorySession(Project(edited, [flag]));
        session.Start();
        Assert.Equal(second.Id, session.Advance().CommandId);

        var restored = session.Restore(deserialized);

        Assert.Equal(first.TextId, restored.Dialogue?.TextId);
        Assert.Equal("Обновлённая реплика", restored.Dialogue?.Text);
        Assert.Equal(new VariableValue.Flag(true), restored.Variables[flag.Id]);
        Assert.Equal(second.TextId, session.Advance().Dialogue?.TextId);
        Assert.Equal(RuntimeStatus.Ended, session.Advance().Status);
    }

    [Theory]
    [InlineData("scene")]
    [InlineData("command")]
    [InlineData("line")]
    [InlineData("condition")]
    [InlineData("type")]
    [InlineData("variable")]
    [InlineData("background")]
    [InlineData("actors")]
    [InlineData("status")]
    public void InvalidRestoreLeavesSessionUnchanged(string invalidField)
    {
        var flag = Flag(true);
        var first = Say("Первая реплика", IsTrue(flag));
        var second = Say("Следующая реплика");
        var entry = Scene(first, second);
        var session = new StorySession(Project(entry, [flag]));
        var saved = session.Start();
        var current = session.Advance();
        var variables = new Dictionary<Guid, VariableValue>(saved.Variables);
        if (invalidField == "type")
        {
            variables[flag.Id] = new VariableValue.Number(1);
        }

        if (invalidField == "condition")
        {
            variables[flag.Id] = new VariableValue.Flag(false);
        }

        if (invalidField == "variable")
        {
            variables.Add(Guid.NewGuid(), new VariableValue.Flag(false));
        }
        var malformed = new RuntimeSnapshot(
            invalidField == "scene" ? Guid.NewGuid() : saved.SceneId,
            invalidField == "command" ? Guid.NewGuid() : saved.CommandId,
            variables,
            invalidField == "line" ? new DialogueState(Guid.NewGuid(), "Чужая реплика") : saved.Dialogue,
            saved.Options,
            new StageState(invalidField == "background" ? Guid.NewGuid() : saved.Stage.BackgroundAssetId,
                invalidField == "actors" ? [new ActorState(Guid.NewGuid())] : []),
            invalidField == "status" ? RuntimeStatus.Ended : saved.Status,
            saved.Diagnostics);

        Assert.Throws<ArgumentException>(() => session.Restore(malformed));

        Assert.Same(current, session.Capture());
        Assert.Equal(RuntimeStatus.Ended, session.Advance().Status);
    }

    [Fact]
    public void SnapshotsOwnTheirCollections()
    {
        var variableId = Guid.NewGuid();
        var values = new Dictionary<Guid, VariableValue> { [variableId] = new VariableValue.Number(1) };
        var options = new List<ChoiceOptionState> { new(Guid.NewGuid(), Guid.NewGuid(), "К маяку") };
        var actors = new List<ActorState> { new(Guid.NewGuid()) };
        var diagnostics = new List<Diagnostic> { new("test", "Проверка") };
        var snapshot = new RuntimeSnapshot(Guid.NewGuid(), Guid.NewGuid(), values, null, options,
            new StageState(null, actors), RuntimeStatus.Waiting, diagnostics);

        values[variableId] = new VariableValue.Number(42);
        options.Clear();
        actors.Clear();
        diagnostics.Clear();

        Assert.Equal(new VariableValue.Number(1), snapshot.Variables[variableId]);
        Assert.Single(snapshot.Options);
        Assert.Single(snapshot.Stage.Actors);
        Assert.Single(snapshot.Diagnostics);
        Assert.Throws<NotSupportedException>(() => ((IDictionary<Guid, VariableValue>)snapshot.Variables).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<ChoiceOptionState>)snapshot.Options).Clear());
    }

    [Fact]
    public void SessionKeepsItsProjectWhenTheCallerEditsTheOriginalCollections()
    {
        var flag = Flag(true);
        var target = Scene(Say("Ты на берегу."));
        var conditions = new List<Condition> { IsTrue(flag) };
        var option = Option("На берег", target, new AllCondition(conditions));
        var options = new List<ChoiceOption> { option };
        var choice = new ChoiceCommand(Guid.NewGuid(), options);
        var commands = new List<StoryCommand> { choice };
        var entry = new SceneDocument(Guid.NewGuid(), "Развилка", commands);
        var project = Project(entry, [flag], [target]);
        var session = new StorySession(project);

        conditions.Add(new AnyCondition([]));
        options.Clear();
        commands.Clear();
        ((IDictionary<Guid, SceneDocument>)project.Scenes).Clear();

        Assert.Equal(option.Id, Assert.Single(session.Start().Options).Id);
        Assert.Equal(target.Id, session.Choose(option.Id).SceneId);
    }

    [Fact]
    public void InitialOverridesAreCopiedAndTypeChecked()
    {
        var number = Number();
        var flag = Flag();
        var project = Project(Scene(Say("Начало")), [number, flag]);
        var overrides = new Dictionary<Guid, VariableValue> { [number.Id] = new VariableValue.Number(7) };
        var session = new StorySession(project, overrides);

        overrides[number.Id] = new VariableValue.Flag(true);
        Assert.Throws<ArgumentException>(() => new StorySession(project, overrides));
        Assert.Throws<ArgumentException>(() => new StorySession(project,
            new Dictionary<Guid, VariableValue> { [Guid.NewGuid()] = new VariableValue.Flag(true) }));
        Assert.Throws<ArgumentException>(() => new StorySession(project,
            new Dictionary<Guid, VariableValue> { [number.Id] = new MutableVariableValue() }));

        var started = session.Start();
        Assert.Equal(new VariableValue.Number(7), started.Variables[number.Id]);
        Assert.Equal(flag.DefaultValue, started.Variables[flag.Id]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnsupportedDefaultsFaultWithoutExposingTheValue(bool nullValue)
    {
        var invalid = new VariableDefinition(Guid.NewGuid(), "Черновик", nullValue ? null! : new MutableVariableValue());
        var valid = Number();
        var line = Say("Реплика");
        var entry = Scene(line);
        var project = Project(entry, [invalid, valid]);

        var diagnostic = Assert.Single(ProjectValidation.Validate(project));
        var faulted = new StorySession(project).Start();

        Assert.Equal("unsupported-variable-value", diagnostic.Code);
        Assert.Contains(invalid.Id.ToString("D"), diagnostic.Message);
        Assert.Equal(RuntimeStatus.Faulted, faulted.Status);
        Assert.Equal(diagnostic, Assert.Single(faulted.Diagnostics));
        Assert.False(faulted.Variables.ContainsKey(invalid.Id));
        Assert.Equal(valid.DefaultValue, faulted.Variables[valid.Id]);
        Assert.Null(faulted.Dialogue);
        Assert.NotEmpty(JsonSerializer.Serialize(faulted));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SnapshotsRejectUnsupportedVariableValues(bool nullValue)
    {
        var variables = new Dictionary<Guid, VariableValue>
        {
            [Guid.NewGuid()] = nullValue ? null! : new MutableVariableValue()
        };

        Assert.Throws<ArgumentException>(() => new RuntimeSnapshot(Guid.NewGuid(), Guid.NewGuid(), variables,
            new DialogueState(Guid.NewGuid(), "Реплика"), [], new StageState(null, []), RuntimeStatus.Waiting, []));
    }

    [Fact]
    public void ProjectValidationRunsBeforeStoryCommands()
    {
        var flag = Flag();
        var jump = new JumpCommand(Guid.NewGuid(), Guid.NewGuid());
        var entry = Scene(new SetFlagCommand(Guid.NewGuid(), flag.Id, true), jump);
        var session = new StorySession(Project(entry, [flag]));

        var faulted = session.Start();

        Assert.Equal(RuntimeStatus.Faulted, faulted.Status);
        Assert.Equal(flag.DefaultValue, faulted.Variables[flag.Id]);
        var diagnostic = Assert.Single(faulted.Diagnostics);
        Assert.Equal(("missing-scene", entry.Id, jump.Id), (diagnostic.Code, diagnostic.SceneId, diagnostic.CommandId));
    }

    [Fact]
    public void OverflowFaultsWithoutAssigningTheInvalidValue()
    {
        var number = Number();
        var add = new AddNumberCommand(Guid.NewGuid(), number.Id, 1);
        var entry = Scene(new SetNumberCommand(Guid.NewGuid(), number.Id, long.MaxValue), add, Say("Дальше"));
        var session = new StorySession(Project(entry, [number]));

        var faulted = session.Start();

        Assert.Equal(RuntimeStatus.Faulted, faulted.Status);
        Assert.Equal(new VariableValue.Number(long.MaxValue), faulted.Variables[number.Id]);
        var diagnostic = Assert.Single(faulted.Diagnostics);
        Assert.Equal(("number-overflow", entry.Id, add.Id), (diagnostic.Code, diagnostic.SceneId, diagnostic.CommandId));
    }

    [Fact]
    public void SessionLifecycleProtectsTerminalState()
    {
        var project = Project(Scene(Say("Конец"), new EndCommand(Guid.NewGuid()), Say("Пропуск")));
        var session = new StorySession(project);
        Assert.Throws<InvalidOperationException>(() => session.Capture());
        Assert.Throws<InvalidOperationException>(() => session.Advance());
        Assert.Throws<InvalidOperationException>(() => session.Choose(Guid.NewGuid()));
        var waiting = session.Start();
        Assert.Throws<InvalidOperationException>(() => session.Start());
        Assert.Throws<InvalidOperationException>(() => session.Choose(Guid.NewGuid()));
        var ended = session.Advance();

        Assert.Equal(RuntimeStatus.Ended, ended.Status);
        Assert.Null(ended.CommandId);
        Assert.Null(ended.Dialogue);
        Assert.Empty(ended.Options);
        Assert.Throws<InvalidOperationException>(() => session.Start());
        Assert.Throws<InvalidOperationException>(() => session.Advance());
        Assert.Throws<InvalidOperationException>(() => session.Choose(Guid.NewGuid()));
        Assert.Throws<InvalidOperationException>(() => session.Restore(waiting));
        Assert.Same(ended, session.Capture());
    }

    private static VariableDefinition Flag(bool value = false) => new(Guid.NewGuid(), "Флаг", new VariableValue.Flag(value));

    private static VariableDefinition Number() => new(Guid.NewGuid(), "Счёт", new VariableValue.Number(0));

    private static Condition IsTrue(VariableDefinition flag) =>
        new CompareCondition(flag.Id, ComparisonOperator.Equal, new VariableValue.Flag(true));

    private static SayCommand Say(string text, Condition? condition = null) => new(Guid.NewGuid(), Guid.NewGuid(), text, condition);

    private static ChoiceCommand Choice(params ChoiceOption[] options) => new(Guid.NewGuid(), options);

    private static ChoiceOption Option(string text, SceneDocument target, Condition? condition = null) =>
        new(Guid.NewGuid(), Guid.NewGuid(), text, target.Id, condition);

    private static SceneDocument Scene(params StoryCommand[] commands) => new(Guid.NewGuid(), "Сцена", commands);

    private static ProjectSnapshot Project(SceneDocument entry, VariableDefinition[]? variables = null,
        SceneDocument[]? otherScenes = null, AssetDefinition[]? assets = null) => new(
        new ProjectDocument(Guid.NewGuid(), "Сахарный мыс", entry.Id, 1, "1.0"),
        (otherScenes ?? []).Append(entry).ToDictionary(scene => scene.Id),
        (variables ?? []).ToDictionary(variable => variable.Id),
        (assets ?? []).ToDictionary(asset => asset.Id));

    private sealed record MutableVariableValue() : VariableValue(new VariableValue.Number(0))
    {
        public List<string> Items { get; } = [];
    }
}
