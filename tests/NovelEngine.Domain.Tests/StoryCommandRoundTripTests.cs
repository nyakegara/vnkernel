using System.Text.Json;
using System.Text.Json.Nodes;
using NovelEngine.Storage;

namespace NovelEngine.Domain.Tests;

public sealed class StoryCommandRoundTripTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("NovelEngine-Commands-").FullName;
    private readonly ProjectStore store = new();

    [Fact]
    public async Task KnownCommandsRoundTripInAuthoredOrderWithStableBytes()
    {
        var number = new VariableDefinition(Guid.NewGuid(), "Счёт", new VariableValue.Number(0));
        var flag = new VariableDefinition(Guid.NewGuid(), "Встреча", new VariableValue.Flag(false));
        var backgroundId = Guid.NewGuid();
        var target = new SceneDocument(Guid.NewGuid(), "Дорога", []);
        var comparison = new CompareCondition(number.Id, ComparisonOperator.LessThan, new VariableValue.Number(long.MaxValue));
        var flagComparison = new CompareCondition(flag.Id, ComparisonOperator.NotEqual, new VariableValue.Flag(true));
        var choice = new ChoiceOption(Guid.NewGuid(), Guid.NewGuid(), "На мыс", target.Id, flagComparison);
        var say = new SayCommand(Guid.NewGuid(), Guid.NewGuid(), "За поворотом — берег.", comparison);
        var setNumber = new SetNumberCommand(Guid.NewGuid(), number.Id, long.MinValue, flagComparison);
        var add = new AddNumberCommand(Guid.NewGuid(), number.Id, 42, comparison);
        var setFlag = new SetFlagCommand(Guid.NewGuid(), flag.Id, true, comparison);
        var select = new ChoiceCommand(Guid.NewGuid(), [choice], new AnyCondition([new AllCondition([comparison, flagComparison])]));
        var jump = new JumpCommand(Guid.NewGuid(), target.Id, flagComparison);
        var background = new SetBackgroundCommand(Guid.NewGuid(), backgroundId, flagComparison);
        var end = new EndCommand(Guid.NewGuid());
        var project = StoryValidationTests.CreateProject(say, setNumber, add, setFlag, select, jump, background, end);
        var sceneId = project.Manifest.EntrySceneId;
        project = project with
        {
            Scenes = new Dictionary<Guid, SceneDocument> { [sceneId] = project.Scenes[sceneId], [target.Id] = target },
            Variables = new Dictionary<Guid, VariableDefinition> { [number.Id] = number, [flag.Id] = flag },
            Assets = new Dictionary<Guid, AssetDefinition> { [backgroundId] = new(backgroundId, $"assets/{backgroundId:D}.png", "image") }
        };

        await store.SaveAsync(root, project);
        var sceneFile = Path.Combine(root, "scenes", $"{sceneId:D}.json");
        var original = await File.ReadAllBytesAsync(sceneFile);
        var loaded = await store.LoadAsync(root);

        Assert.Empty(ProjectValidator.Validate(loaded));
        Assert.Collection(loaded.Scenes[sceneId].Commands,
            command => Assert.Equal(say, command),
            command => Assert.Equal(setNumber, command),
            command => Assert.Equal(add, command),
            command => Assert.Equal(setFlag, command),
            command =>
            {
                var loadedChoice = Assert.IsType<ChoiceCommand>(command);
                Assert.Equal(select.Id, loadedChoice.Id);
                Assert.Equal(choice, Assert.Single(loadedChoice.Options));
                var any = Assert.IsType<AnyCondition>(loadedChoice.Condition);
                var all = Assert.IsType<AllCondition>(Assert.Single(any.Conditions));
                Assert.Equal(new Condition[] { comparison, flagComparison }, all.Conditions);
            },
            command => Assert.Equal(jump, command),
            command => Assert.Equal(background, command),
            command => Assert.Equal(end, command));

        await store.SaveAsync(root, loaded);
        Assert.Equal(original, await File.ReadAllBytesAsync(sceneFile));
    }

    [Theory]
    [InlineData("\"notEqual, lessThan\"")]
    [InlineData("\"LessThan\"")]
    [InlineData("\" lessThan \"")]
    [InlineData("\"unsupported\"")]
    [InlineData("2")]
    public async Task InvalidComparisonOperatorIsRejectedOnLoad(string operatorJson)
    {
        var number = new VariableDefinition(Guid.NewGuid(), "Счёт", new VariableValue.Number(5));
        var condition = new CompareCondition(number.Id, ComparisonOperator.LessThan, new VariableValue.Number(5));
        var project = StoryValidationTests.CreateProject(new EndCommand(Guid.NewGuid(), condition)) with
        {
            Variables = new Dictionary<Guid, VariableDefinition> { [number.Id] = number }
        };
        await store.SaveAsync(root, project);
        var sceneFile = Path.Combine(root, "scenes", $"{project.Manifest.EntrySceneId:D}.json");
        var scene = JsonNode.Parse(await File.ReadAllTextAsync(sceneFile))!;
        scene["commands"]![0]!["condition"]!["operator"] = JsonNode.Parse(operatorJson);
        await File.WriteAllTextAsync(sceneFile, scene.ToJsonString());

        await Assert.ThrowsAsync<JsonException>(() => store.LoadAsync(root));
    }

    [Fact]
    public async Task UnknownDiscriminatorRetainsOpaquePayloadAndBlocksExecution()
    {
        var project = StoryValidationTests.CreateProject();
        var sceneId = project.Manifest.EntrySceneId;
        var commandId = Guid.NewGuid();
        await store.SaveAsync(root, project);
        var sceneFile = Path.Combine(root, "scenes", $"{sceneId:D}.json");
        var scene = JsonNode.Parse(await File.ReadAllTextAsync(sceneFile))!.AsObject();
        var payload = JsonNode.Parse($$"""
            {"id":"{{commandId:D}}","type":"panCamera","condition":{"type":"futureCondition"},
            "text":"Новый ракурс","coordinates":[2.5,null,{"axis":"x"}]}
            """)!;
        scene["commands"] = new JsonArray(payload);
        await File.WriteAllTextAsync(sceneFile, scene.ToJsonString());

        var loaded = await store.LoadAsync(root);
        var command = Assert.IsType<OpaqueCommand>(Assert.Single(loaded.Scenes[sceneId].Commands));
        Assert.Equal(commandId, command.Id);
        Assert.Equal("panCamera", command.Discriminator);
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(payload), command.RawJson));
        var diagnostic = Assert.Single(ProjectValidator.Validate(loaded));
        Assert.Equal(("unknown-command", sceneId, commandId), (diagnostic.Code, diagnostic.SceneId, diagnostic.CommandId));

        await store.SaveAsync(root, loaded);
        var saved = JsonNode.Parse(await File.ReadAllTextAsync(sceneFile))!;
        Assert.True(JsonNode.DeepEquals(payload, saved["commands"]![0]));
        var canonical = await File.ReadAllBytesAsync(sceneFile);
        await store.SaveAsync(root, await store.LoadAsync(root));
        Assert.Equal(canonical, await File.ReadAllBytesAsync(sceneFile));
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
