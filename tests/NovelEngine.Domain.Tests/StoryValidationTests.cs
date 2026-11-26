using NovelEngine.Storage;

namespace NovelEngine.Domain.Tests;

public sealed class StoryValidationTests
{
    [Fact]
    public void MissingJumpTargetIsReported()
    {
        var jump = new JumpCommand(Guid.NewGuid(), Guid.NewGuid());
        var project = CreateProject(jump);

        var diagnostic = Assert.Single(ProjectValidator.Validate(project));

        Assert.Equal("missing-scene", diagnostic.Code);
        Assert.Equal(project.Manifest.EntrySceneId, diagnostic.SceneId);
        Assert.Equal(jump.Id, diagnostic.CommandId);
    }

    [Fact]
    public void WrongVariableTypeIsRejected()
    {
        var flag = new VariableDefinition(Guid.NewGuid(), "Знакомство", new VariableValue.Flag(true));
        var mutation = new SetNumberCommand(Guid.NewGuid(), flag.Id, 1);
        var comparison = new CompareCondition(flag.Id, ComparisonOperator.Equal, new VariableValue.Number(1));
        var end = new EndCommand(Guid.NewGuid(), new AnyCondition([comparison]));
        var project = CreateProject(mutation, end) with
        {
            Variables = new Dictionary<Guid, VariableDefinition> { [flag.Id] = flag }
        };

        var diagnostics = ProjectValidator.Validate(project);

        Assert.Collection(diagnostics,
            diagnostic => Assert.Equal(("wrong-variable-type", mutation.Id), (diagnostic.Code, diagnostic.CommandId)),
            diagnostic => Assert.Equal(("wrong-variable-type", end.Id), (diagnostic.Code, diagnostic.CommandId)));
    }

    [Fact]
    public void DuplicateEntityIdIsRejected()
    {
        var first = new SayCommand(Guid.NewGuid(), Guid.NewGuid(), "На берегу");
        var second = new SayCommand(first.Id, first.TextId, "В бухте");
        var project = CreateProject(first, second);

        var diagnostics = ProjectValidator.Validate(project);

        Assert.Equal(2, diagnostics.Count);
        Assert.All(diagnostics, diagnostic =>
        {
            Assert.Equal("duplicate-id", diagnostic.Code);
            Assert.Equal(project.Manifest.EntrySceneId, diagnostic.SceneId);
            Assert.Equal(second.Id, diagnostic.CommandId);
        });
    }

    [Fact]
    public void ChoiceErrorsPointToTheOwningCommand()
    {
        var option = new ChoiceOption(Guid.NewGuid(), Guid.NewGuid(), "Вперёд", Guid.NewGuid(),
            new CompareCondition(Guid.NewGuid(), ComparisonOperator.Equal, new VariableValue.Flag(true)));
        var choice = new ChoiceCommand(Guid.NewGuid(), [option]);
        var project = CreateProject(choice);

        var diagnostics = ProjectValidator.Validate(project);

        Assert.Equal(new[] { "missing-scene", "missing-variable" }, diagnostics.Select(diagnostic => diagnostic.Code));
        Assert.All(diagnostics, diagnostic =>
        {
            Assert.Equal(project.Manifest.EntrySceneId, diagnostic.SceneId);
            Assert.Equal(choice.Id, diagnostic.CommandId);
        });
    }

    [Fact]
    public void MissingEntryAndBackgroundAreReported()
    {
        var background = new SetBackgroundCommand(Guid.NewGuid(), Guid.NewGuid());
        var project = CreateProject(background);
        project = project with { Manifest = project.Manifest with { EntrySceneId = Guid.NewGuid() } };

        var diagnostics = ProjectValidator.Validate(project);

        Assert.Collection(diagnostics,
            diagnostic => Assert.Equal("missing-entry-scene", diagnostic.Code),
            diagnostic => Assert.Equal(("missing-asset", background.Id), (diagnostic.Code, diagnostic.CommandId)));
    }

    [Fact]
    public void AllAndAnyEvaluateCorrectly()
    {
        var numberId = Guid.NewGuid();
        var flagId = Guid.NewGuid();
        var values = new Dictionary<Guid, VariableValue>
        {
            [numberId] = new VariableValue.Number(10),
            [flagId] = new VariableValue.Flag(false)
        };
        var numberMatches = new CompareCondition(numberId, ComparisonOperator.GreaterThanOrEqual, new VariableValue.Number(10));
        var flagMatches = new CompareCondition(flagId, ComparisonOperator.Equal, new VariableValue.Flag(true));

        Assert.True(new AllCondition([numberMatches, new AnyCondition([flagMatches, numberMatches])]).Evaluate(values));
        Assert.False(new AllCondition([numberMatches, flagMatches]).Evaluate(values));
        Assert.False(new AnyCondition([flagMatches, flagMatches]).Evaluate(values));
        Assert.True(new AllCondition([]).Evaluate(values));
        Assert.False(new AnyCondition([]).Evaluate(values));
    }

    [Fact]
    public void InvalidConditionEvaluationFailsWithoutCoercion()
    {
        var flagId = Guid.NewGuid();
        var values = new Dictionary<Guid, VariableValue> { [flagId] = new VariableValue.Flag(true) };
        var wrongType = new CompareCondition(flagId, ComparisonOperator.Equal, new VariableValue.Number(1));
        var wrongOperator = new CompareCondition(flagId, ComparisonOperator.GreaterThan, new VariableValue.Flag(false));
        var missing = new CompareCondition(Guid.NewGuid(), ComparisonOperator.Equal, new VariableValue.Flag(true));

        Assert.Throws<InvalidOperationException>(() => wrongType.Evaluate(values));
        Assert.Throws<InvalidOperationException>(() => wrongOperator.Evaluate(values));
        Assert.Throws<InvalidOperationException>(() => missing.Evaluate(values));
    }

    [Theory]
    [InlineData(long.MaxValue, 1)]
    [InlineData(long.MinValue, -1)]
    public void IntegerOverflowIsReported(long value, long amount)
    {
        var add = new AddNumberCommand(Guid.NewGuid(), Guid.NewGuid(), amount);
        var current = new VariableValue.Number(value);

        Assert.Throws<OverflowException>(() => add.Apply(current));
        Assert.Equal(value, current.Value);
        Assert.Equal(5 + amount, add.Apply(new VariableValue.Number(5)).Value);
    }

    internal static ProjectSnapshot CreateProject(params StoryCommand[] commands)
    {
        var scene = new SceneDocument(Guid.NewGuid(), "На берегу", commands);
        return new ProjectSnapshot(
            new ProjectDocument(Guid.NewGuid(), "Сахарный мыс", scene.Id, ProjectStore.CurrentFormatVersion, "1.0"),
            new Dictionary<Guid, SceneDocument> { [scene.Id] = scene },
            new Dictionary<Guid, VariableDefinition>(),
            new Dictionary<Guid, AssetDefinition>());
    }
}
