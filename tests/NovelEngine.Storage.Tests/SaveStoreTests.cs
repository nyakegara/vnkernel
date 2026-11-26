using NovelEngine.Domain;
using NovelEngine.Runtime;

namespace NovelEngine.Storage.Tests;

public sealed class SaveStoreTests : IDisposable
{
    private const string Slot = "manual";
    private static readonly Guid ProjectId = Guid.NewGuid();
    private static readonly Guid EntryId = Guid.NewGuid();
    private static readonly Guid DestinationId = Guid.NewGuid();
    private static readonly Guid NumberId = Guid.NewGuid();
    private static readonly Guid FlagId = Guid.NewGuid();
    private static readonly Guid BackgroundId = Guid.NewGuid();
    private static readonly Guid BackgroundCommandId = Guid.NewGuid();
    private static readonly Guid AddId = Guid.NewGuid();
    private static readonly Guid ChoiceId = Guid.NewGuid();
    private static readonly Guid OptionId = Guid.NewGuid();
    private static readonly Guid OptionTextId = Guid.NewGuid();
    private static readonly Guid SayId = Guid.NewGuid();
    private static readonly Guid SayTextId = Guid.NewGuid();

    private readonly string root = Directory.CreateTempSubdirectory("novelengine-save-").FullName;
    private readonly SaveStore store = new();

    [Fact]
    public async Task RestoreChoiceDoesNotRepeatAddNumber()
    {
        var project = CreateProject();
        await store.WriteAsync(root, Slot, Capture(project));

        var save = await new SaveStore().ReadAsync(root, Slot);
        Assert.Equal(ProjectId, save.ProjectId);
        Assert.Equal(1, save.SaveFormatVersion);
        Assert.Equal("1", save.StoryVersion);
        Assert.Equal(CompatibilityStatus.Compatible, SaveCompatibility.Check(project, save).Status);
        var session = new StorySession(project);
        Assert.Equal(ChoiceId, session.Restore(save.State).CommandId);
        var next = session.Choose(OptionId);
        Assert.Equal(DestinationId, next.SceneId);
        Assert.Equal(SayId, next.CommandId);
        Assert.Equal(new VariableValue.Number(7), next.Variables[NumberId]);
        Assert.Equal(new VariableValue.Flag(true), next.Variables[FlagId]);
        Assert.Equal(BackgroundId, next.Stage.BackgroundAssetId);
    }

    [Fact]
    public async Task TextEditAndSceneRenameKeepSaveValid()
    {
        await store.WriteAsync(root, Slot, Capture(CreateProject()));
        var edited = CreateProject(revised: true);
        var save = await store.ReadAsync(root, Slot);

        Assert.Equal(CompatibilityStatus.Compatible, SaveCompatibility.Check(edited, save).Status);
        var session = new StorySession(edited);
        Assert.Equal("Новый выбор", Assert.Single(session.Restore(save.State).Options).Text);
    }

    [Fact]
    public void DifferentProjectSaveIsRejected()
    {
        var project = CreateProject();
        var save = Capture(project) with { ProjectId = Guid.NewGuid() };

        Assert.Equal(CompatibilityStatus.DifferentProject, SaveCompatibility.Check(project, save).Status);
    }

    [Fact]
    public void DeletedCommandRequiresMigration()
    {
        var save = Capture(CreateProject());
        var edited = CreateProject(deleteChoice: true);

        var result = SaveCompatibility.Check(edited, save);

        Assert.Equal(CompatibilityStatus.MigrationRequired, result.Status);
        Assert.Contains(ChoiceId.ToString("D"), result.Message);
    }

    [Fact]
    public async Task InterruptedWriteKeepsPreviousSave()
    {
        var project = CreateProject();
        var original = Capture(project);
        await store.WriteAsync(root, Slot, original);
        var interrupted = new SaveStore(new InterruptFileSystem());
        var next = Capture(project, number: 11);

        await Assert.ThrowsAsync<IOException>(() => interrupted.WriteAsync(root, Slot, next));

        var saved = await store.ReadAsync(root, Slot);
        Assert.Equal(new VariableValue.Number(7), saved.State.Variables[NumberId]);
        await store.WriteAsync(root, Slot, next);
        Assert.Equal(new VariableValue.Number(15), (await store.ReadAsync(root, Slot)).State.Variables[NumberId]);
        var backup = Assert.Single(Directory.GetFiles(root, "*.bak"));
        Assert.Equal(new VariableValue.Number(7), ProjectJson.Read<SaveEnvelope>(await File.ReadAllBytesAsync(backup)).State.Variables[NumberId]);
    }

    [Fact]
    public async Task UnsupportedFormatIsReportedBeforeReadingItsState()
    {
        var project = CreateProject();
        var save = Capture(project) with { SaveFormatVersion = 2 };
        Assert.Equal(CompatibilityStatus.UnsupportedFormat, SaveCompatibility.Check(project, save).Status);
        await store.WriteAsync(root, Slot, Capture(project));
        var path = Assert.Single(Directory.GetFiles(root, "*.json"));
        await File.WriteAllTextAsync(path, """{"saveFormatVersion":2,"state":"new format"}""");

        var error = await Assert.ThrowsAsync<NotSupportedException>(() => store.ReadAsync(root, Slot));

        Assert.Contains("2", error.Message);
    }

    [Fact]
    public void ChangedVariableTypeRequiresMigrationWithoutChangingSession()
    {
        var project = CreateProject();
        var original = Capture(project);
        var state = original.State;
        var variables = new Dictionary<Guid, VariableValue>(state.Variables) { [NumberId] = new VariableValue.Flag(false) };
        var wrongType = new RuntimeSnapshot(state.SceneId, state.CommandId, variables, state.Dialogue, state.Options,
            state.Stage, state.Status, state.Diagnostics);
        var session = new StorySession(project);
        var waiting = session.Start();

        Assert.Equal(CompatibilityStatus.MigrationRequired, SaveCompatibility.Check(project, original with { State = wrongType }).Status);
        Assert.Throws<ArgumentException>(() => session.Restore(wrongType));
        Assert.Same(waiting, session.Capture());
    }

    [Fact]
    public async Task SlotCannotEscapeProfile()
    {
        var profile = Path.Combine(root, "profile");
        var save = Capture(CreateProject());

        await Assert.ThrowsAsync<ArgumentException>(() => store.WriteAsync(profile, "../outside", save));
        await Assert.ThrowsAsync<ArgumentException>(() => store.ReadAsync(profile, "../outside"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(root));
    }

    [Fact]
    public void ProfileRootIsPerProjectInLocalAppData()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        Assert.Equal(Path.Combine(localAppData, "NovelEngine", "Games", ProjectId.ToString("D")),
            SaveStore.ResolveProfileRoot(ProjectId));
    }

    public void Dispose() => Directory.Delete(root, recursive: true);

    private static SaveEnvelope Capture(ProjectSnapshot project, long number = 3)
    {
        var session = new StorySession(project, new Dictionary<Guid, VariableValue> { [NumberId] = new VariableValue.Number(number) });
        return new SaveEnvelope(project.Manifest.Id, 1, project.Manifest.StoryVersion, session.Start());
    }

    private static ProjectSnapshot CreateProject(bool revised = false, bool deleteChoice = false)
    {
        var commands = new List<StoryCommand>
        {
            new SetBackgroundCommand(BackgroundCommandId, BackgroundId),
            new AddNumberCommand(AddId, NumberId, 4)
        };
        if (!deleteChoice)
        {
            commands.Add(new ChoiceCommand(ChoiceId, [new ChoiceOption(OptionId, OptionTextId,
                revised ? "Новый выбор" : "Старый выбор", DestinationId)]));
        }

        return new ProjectSnapshot(
            new ProjectDocument(ProjectId, "Сахарный мыс", EntryId, 1, revised ? "2" : "1"),
            new Dictionary<Guid, SceneDocument>
            {
                [EntryId] = new(EntryId, revised ? "Новая сцена" : "Старая сцена", commands),
                [DestinationId] = new(DestinationId, "Следующая сцена", [new SayCommand(SayId, SayTextId, "Дальше")])
            },
            new Dictionary<Guid, VariableDefinition>
            {
                [NumberId] = new(NumberId, "Счёт", new VariableValue.Number(3)),
                [FlagId] = new(FlagId, "Флаг", new VariableValue.Flag(true))
            },
            new Dictionary<Guid, AssetDefinition> { [BackgroundId] = new(BackgroundId, $"assets/{BackgroundId:D}.png", "background") });
    }

    private sealed class InterruptFileSystem : ProjectFileSystem
    {
        internal override void ReplaceFile(string source, string destination)
        {
            if (Path.GetExtension(destination) == ".json")
            {
                throw new IOException("Simulated interruption before publishing the save.");
            }

            base.ReplaceFile(source, destination);
        }
    }
}
