using System.Collections.ObjectModel;
using NovelEngine.Domain;
using NovelEngine.Presentation;
using NovelEngine.Storage;

namespace NovelEngine.Editor.Scenes;

public sealed class SceneEditorViewModel
{
    private readonly ProjectStore store = new();
    private readonly Dictionary<Guid, AssetDefinition> pendingImports = [];
    private ProjectSnapshot? project;
    private ProjectSnapshot? savedProject;
    private Guid sceneId;

    public SceneEditorViewModel(string root) => Root = Path.GetFullPath(root);

    public string Root { get; }
    public ProjectSnapshot Project => project ?? throw new InvalidOperationException("Откройте проект.");
    public SceneDocument? SelectedScene => Project.Scenes.GetValueOrDefault(sceneId);
    public SceneDocument Scene => SelectedScene ?? throw new InvalidOperationException("Откройте сцену.");
    public bool IsDirty => !ReferenceEquals(project, savedProject);

    public static async Task<SceneEditorViewModel> CreateAsync(string root, string title, CancellationToken ct = default)
    {
        var editor = new SceneEditorViewModel(root);
        if (Directory.Exists(editor.Root) && Directory.EnumerateFileSystemEntries(editor.Root).Any())
        {
            throw new IOException("Для нового проекта выберите пустую папку.");
        }

        var scene = new SceneDocument(Guid.NewGuid(), "Начало", []);
        var manifest = new ProjectDocument(Guid.NewGuid(), RequireName(title), scene.Id,
            ProjectStore.CurrentFormatVersion, "0.1.0");
        editor.Open(new ProjectSnapshot(manifest,
            new ReadOnlyDictionary<Guid, SceneDocument>(new Dictionary<Guid, SceneDocument> { [scene.Id] = scene }),
            ReadOnlyDictionary<Guid, VariableDefinition>.Empty, ReadOnlyDictionary<Guid, AssetDefinition>.Empty), scene.Id);
        await editor.SaveAsync(ct);
        return editor;
    }

    public static async Task<SceneEditorViewModel> LoadAsync(string root, CancellationToken ct = default)
    {
        var editor = new SceneEditorViewModel(root);
        var snapshot = await editor.store.LoadAsync(editor.Root, ct);
        var firstScene = snapshot.Scenes.ContainsKey(snapshot.Manifest.EntrySceneId)
            ? snapshot.Manifest.EntrySceneId
            : snapshot.Scenes.Keys.FirstOrDefault();
        editor.Open(snapshot, firstScene);
        return editor;
    }

    public void Open(ProjectSnapshot project, Guid sceneId)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (!project.Scenes.ContainsKey(sceneId) && !(sceneId == Guid.Empty && project.Scenes.Count == 0))
        {
            throw new ArgumentException("Сцена отсутствует в проекте.", nameof(sceneId));
        }

        if (!ReferenceEquals(this.project, project))
        {
            this.project = project;
            savedProject = project;
        }

        this.sceneId = sceneId;
    }

    public SceneDocument AddScene(string name)
    {
        var scene = new SceneDocument(Guid.NewGuid(), RequireName(name), []);
        project = Project with { Scenes = Add(Project.Scenes, scene.Id, scene) };
        return scene;
    }

    public void SetEntryScene()
    {
        if (Project.Manifest.EntrySceneId != sceneId)
        {
            project = Project with { Manifest = Project.Manifest with { EntrySceneId = sceneId } };
        }
    }

    public VariableDefinition AddVariable(string name, VariableValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var variable = new VariableDefinition(Guid.NewGuid(), RequireName(name), value);
        project = Project with { Variables = Add(Project.Variables, variable.Id, variable) };
        return variable;
    }

    public void AddCommand(StoryCommand command) => SetCommands([.. Scene.Commands, command]);

    public void ApplyEdit(StoryCommand replacement)
    {
        var commands = Scene.Commands.ToArray();
        var index = FindCommand(replacement.Id, commands);
        if (commands[index] != replacement)
        {
            commands[index] = replacement;
            SetCommands(commands);
        }
    }

    public void RemoveCommand(Guid id)
    {
        var commands = Scene.Commands.ToList();
        commands.RemoveAt(FindCommand(id, commands));
        SetCommands(commands.ToArray());
    }

    public void MoveCommand(Guid id, int position)
    {
        if (position < 0 || position >= Scene.Commands.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(position));
        }

        var commands = Scene.Commands.ToList();
        var previousPosition = FindCommand(id, commands);
        if (position != previousPosition)
        {
            var command = commands[previousPosition];
            commands.RemoveAt(previousPosition);
            commands.Insert(position, command);
            SetCommands(commands.ToArray());
        }
    }

    public async Task<AssetDefinition> ImportBackgroundAsync(string source, CancellationToken ct = default)
    {
        _ = Project;
        await using var input = File.OpenRead(source);
        var extension = ImageAssetFiles.Validate(input, Path.GetExtension(source));
        var id = Guid.NewGuid();
        var asset = new AssetDefinition(id, $"assets/{id:D}{extension}", ImageAssetFiles.Kind);
        var destination = ProjectStore.ResolveAssetPath(Root, asset);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

        var created = false;
        try
        {
            await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            created = true;
            await input.CopyToAsync(output, ct);
            await output.FlushAsync(ct);
        }
        catch
        {
            if (created)
            {
                File.Delete(destination);
            }

            throw;
        }

        project = Project with { Assets = Add(Project.Assets, id, asset) };
        pendingImports.Add(id, asset);
        return asset;
    }

    public async Task SaveAsync(CancellationToken ct = default)
    {
        var snapshot = Project;
        await store.SaveAsync(Root, snapshot, ct);
        savedProject = snapshot;
        foreach (var id in pendingImports.Keys.Where(snapshot.Assets.ContainsKey).ToArray())
        {
            pendingImports.Remove(id);
        }
    }

    public async Task DiscardPendingImportsAsync(CancellationToken ct = default)
    {
        if (pendingImports.Count == 0)
        {
            return;
        }

        // Loading recovers an interrupted project save before we inspect its published catalog.
        var published = await store.LoadAsync(Root, ct);
        foreach (var (id, asset) in pendingImports.ToArray())
        {
            ct.ThrowIfCancellationRequested();
            if (!published.Assets.ContainsKey(id))
            {
                File.Delete(ProjectStore.ResolveAssetPath(Root, asset));
            }

            pendingImports.Remove(id);
        }
    }

    public StoryPlayback StartPreview()
    {
        var preview = Project with { Manifest = Project.Manifest with { EntrySceneId = sceneId } };
        var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NovelEngine", "Preview", preview.Manifest.Id.ToString("D"));
        return new StoryPlayback(preview, Root, profile);
    }

    private static string RequireName(string name) => string.IsNullOrWhiteSpace(name)
        ? throw new ArgumentException("Введите название.")
        : name.Trim();

    private static int FindCommand(Guid id, IReadOnlyList<StoryCommand> commands)
    {
        for (var index = 0; index < commands.Count; index++)
        {
            if (commands[index].Id == id)
            {
                return index;
            }
        }

        throw new ArgumentException("Команда отсутствует в открытой сцене.", nameof(id));
    }

    private void SetCommands(StoryCommand[] commands) =>
        SetScene(Scene with { Commands = Array.AsReadOnly(commands) });

    private void SetScene(SceneDocument scene)
    {
        if (Scene != scene)
        {
            project = Project with { Scenes = Add(Project.Scenes, scene.Id, scene) };
        }
    }

    private static IReadOnlyDictionary<Guid, T> Add<T>(IReadOnlyDictionary<Guid, T> source, Guid id, T value) =>
        new ReadOnlyDictionary<Guid, T>(new Dictionary<Guid, T>(source) { [id] = value });
}

public enum CommandKind
{
    Say,
    Choice,
    SetNumber,
    AddNumber,
    SetFlag,
    Jump,
    SetBackground,
    End
}
