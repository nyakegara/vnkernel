using System.Diagnostics;
using System.Text.Json.Nodes;
using NovelEngine.Domain;

namespace NovelEngine.Storage.Tests;

public sealed class ProjectStoreTests : IDisposable
{
    private static readonly Guid ProjectId = Guid.Parse("a1a1a1a1-1111-1111-1111-111111111111");
    private static readonly Guid SceneId = Guid.Parse("b2b2b2b2-2222-2222-2222-222222222222");
    private static readonly Guid OtherSceneId = Guid.Parse("b3b3b3b3-3333-3333-3333-333333333333");
    private static readonly Guid NumberId = Guid.Parse("c3c3c3c3-3333-3333-3333-333333333333");
    private static readonly Guid FlagId = Guid.Parse("d4d4d4d4-4444-4444-4444-444444444444");
    private static readonly Guid AssetId = Guid.Parse("e5e5e5e5-5555-5555-5555-555555555555");
    private readonly string temporary = Directory.CreateTempSubdirectory("NovelEngine-").FullName;
    private readonly ProjectStore store = new();

    private string Root => Path.Combine(temporary, "Сахарный мыс");

    [Fact]
    public async Task RoundTripPreservesIdsAndCyrillicText()
    {
        var project = CreateProject();

        await store.SaveAsync(Root, project, TestContext);
        var loaded = await store.LoadAsync(Root, TestContext);

        Assert.Equal(project.Manifest, loaded.Manifest);
        Assert.Equal("Сцена «На берегу»", loaded.Scenes[SceneId].Name);
        Assert.Equal(SceneId, loaded.Scenes[SceneId].Id);
        Assert.Empty(loaded.Scenes[SceneId].Commands);
        Assert.Equal(new VariableDefinition(NumberId, "Счёт", new VariableValue.Number(long.MaxValue)), loaded.Variables[NumberId]);
        Assert.Equal(new VariableDefinition(FlagId, "Встретились", new VariableValue.Flag(true)), loaded.Variables[FlagId]);
        Assert.Equal(new AssetDefinition(AssetId, $"assets/{AssetId:D}.png", "image"), loaded.Assets[AssetId]);
        Assert.Contains("\"id\": \"a1a1a1a1-1111-1111-1111-111111111111\"", await File.ReadAllTextAsync(Path.Combine(Root, "project.json"), TestContext));
        Assert.Contains("Сахарный мыс", await File.ReadAllTextAsync(Path.Combine(Root, "project.json"), TestContext));
        Assert.True(File.Exists(Path.Combine(Root, "scenes", "b2b2b2b2-2222-2222-2222-222222222222.json")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SecondSaveProducesNoDiff(bool incompleteIgnoreFile)
    {
        var project = CreateProject();
        await store.SaveAsync(Root, project, TestContext);
        await GitAsync("init", "--quiet");
        await GitAsync("add", "--", "project.json", "scenes", "variables.json", "assets.json");
        await GitAsync("-c", "user.name=Storage test", "-c", "user.email=storage@example.invalid",
            "-c", $"core.hooksPath={Path.Combine(temporary, "no-hooks")}", "-c", "commit.gpgSign=false",
            "commit", "--quiet", "-m", "Initial fixture");
        var before = CaptureDocuments();
        if (incompleteIgnoreFile)
        {
            await File.WriteAllBytesAsync(Path.Combine(Root, ".novelengine", ".gitignore"), [], TestContext);
        }

        await store.SaveAsync(Root, project with
        {
            Scenes = project.Scenes.Reverse().ToDictionary(),
            Variables = project.Variables.Reverse().ToDictionary()
        }, TestContext);

        AssertDocumentsEqual(before);
        Assert.Equal("", await GitAsync("status", "--porcelain", "--untracked-files=all"));
    }

    [Fact]
    public async Task InterruptedMultiFileSaveRecoversPreviousSnapshot()
    {
        var previous = CreateProject();
        await store.SaveAsync(Root, previous, TestContext);
        var before = CaptureDocuments();
        var next = CreateProject(revised: true);
        var interrupted = new ProjectStore(new InterruptFileSystem(Root, afterSuccessfulReplacements: 2));

        await Assert.ThrowsAsync<IOException>(() => interrupted.SaveAsync(Root, next, TestContext));
        Assert.Contains(CaptureDocuments(), file => !before.TryGetValue(file.Key, out var bytes) || !bytes.SequenceEqual(file.Value));

        var recovered = await new ProjectStore().LoadAsync(Root, TestContext);
        Assert.Equal(previous.Manifest, recovered.Manifest);
        Assert.Equal(previous.Scenes.Keys.Order(), recovered.Scenes.Keys.Order());
        AssertDocumentsEqual(before);

        await store.SaveAsync(Root, next, TestContext);
        Assert.Equal(next.Manifest, (await store.LoadAsync(Root, TestContext)).Manifest);
        Assert.False(File.Exists(Path.Combine(Root, "scenes", $"{OtherSceneId:D}.json")));
    }

    [Fact]
    public async Task RecoveryKeepsPreviousSceneThatIsStillOpenForReading()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var previous = CreateProject();
        await store.SaveAsync(Root, previous, TestContext);
        var before = CaptureDocuments();
        var retainedPath = Path.Combine(Root, "scenes", $"{OtherSceneId:D}.json");
        await using var reader = new FileStream(retainedPath, FileMode.Open, FileAccess.Read, FileShare.Read);

        await Assert.ThrowsAnyAsync<IOException>(() => store.SaveAsync(Root, CreateProject(revised: true), TestContext));
        Assert.NotEqual(before["project.json"], await File.ReadAllBytesAsync(Path.Combine(Root, "project.json"), TestContext));

        var recovered = await store.LoadAsync(Root, TestContext);
        Assert.Equal(previous.Scenes[OtherSceneId].Name, recovered.Scenes[OtherSceneId].Name);
        AssertDocumentsEqual(before);
    }

    [Fact]
    public async Task InterruptedFirstSaveRemovesPartialDocuments()
    {
        var interrupted = new ProjectStore(new InterruptFileSystem(Root, afterSuccessfulReplacements: 2));
        await Assert.ThrowsAsync<IOException>(() => interrupted.SaveAsync(Root, CreateProject(), TestContext));
        Assert.NotEmpty(CaptureDocuments());

        await Assert.ThrowsAsync<FileNotFoundException>(() => store.LoadAsync(Root, TestContext));
        Assert.Empty(CaptureDocuments());
    }

    [Fact]
    public async Task NewerFormatIsNotWritten()
    {
        var project = CreateProject();
        await store.SaveAsync(Root, project, TestContext);
        var manifestPath = Path.Combine(Root, "project.json");
        await File.WriteAllTextAsync(manifestPath, """{ "formatVersion": 999, "futureField": "Сохранить" }""", TestContext);
        var before = CaptureDocuments();

        await Assert.ThrowsAsync<NotSupportedException>(() => store.SaveAsync(Root, project, TestContext));
        await Assert.ThrowsAsync<NotSupportedException>(() => store.LoadAsync(Root, TestContext));

        AssertDocumentsEqual(before);
    }

    [Fact]
    public async Task NewerSnapshotIsRejectedBeforeCreatingProject()
    {
        var project = CreateProject();

        await Assert.ThrowsAsync<NotSupportedException>(() => store.SaveAsync(Root, project with
        {
            Manifest = project.Manifest with { FormatVersion = 999 }
        }, TestContext));

        Assert.False(Directory.Exists(Root));
    }

    [Theory]
    [InlineData("../escape.png")]
    [InlineData("assets/../escape.png")]
    [InlineData("assets\\..\\..\\escape.png")]
    [InlineData("C:\\escape.png")]
    [InlineData("C:escape.png")]
    [InlineData("/escape.png")]
    [InlineData("//server/share/escape.png")]
    [InlineData("assets/e5e5e5e5-5555-5555-5555-555555555555.png:escape")]
    public async Task AssetPathCannotEscapeProject(string relativePath)
    {
        var project = CreateProject();
        await store.SaveAsync(Root, project, TestContext);
        var before = CaptureDocuments();
        var invalidAsset = project.Assets[AssetId] with { RelativePath = relativePath };

        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(Root, project with
        {
            Assets = new Dictionary<Guid, AssetDefinition> { [AssetId] = invalidAsset }
        }, TestContext));
        AssertDocumentsEqual(before);

        var assetsPath = Path.Combine(Root, "assets.json");
        var assets = JsonNode.Parse(await File.ReadAllTextAsync(assetsPath, TestContext))!.AsArray();
        assets[0]!["relativePath"] = relativePath;
        await File.WriteAllTextAsync(assetsPath, assets.ToJsonString(), TestContext);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(Root, TestContext));
    }

    [Fact]
    public async Task AssetDirectoryLinkCannotEscapeProject()
    {
        var project = CreateProject();
        await store.SaveAsync(Root, project, TestContext);
        var external = Directory.CreateDirectory(Path.Combine(temporary, "external")).FullName;
        var link = Path.Combine(Root, "assets");
        if (OperatingSystem.IsWindows())
        {
            var junction = new ProcessStartInfo("powershell.exe") { UseShellExecute = false };
            junction.ArgumentList.Add("-NoProfile");
            junction.ArgumentList.Add("-Command");
            junction.ArgumentList.Add("New-Item -ErrorAction Stop -ItemType Junction -Path $env:NOVEL_TEST_LINK -Target $env:NOVEL_TEST_TARGET | Out-Null");
            junction.Environment["NOVEL_TEST_LINK"] = link;
            junction.Environment["NOVEL_TEST_TARGET"] = external;
            using var process = Process.Start(junction)!;
            await process.WaitForExitAsync(TestContext);
            Assert.Equal(0, process.ExitCode);
        }
        else
        {
            Directory.CreateSymbolicLink(link, external);
        }

        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(Root, TestContext));
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [Fact]
    public async Task NullAssetCatalogEntryIsRejectedAsInvalidData()
    {
        await store.SaveAsync(Root, CreateProject(), TestContext);
        await File.WriteAllTextAsync(Path.Combine(Root, "assets.json"), "[null]", TestContext);

        await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(Root, TestContext));
    }

    [Fact]
    public async Task LoadingCleanCheckoutDoesNotWriteLocalMetadata()
    {
        await store.SaveAsync(Root, CreateProject(), TestContext);
        Directory.Delete(Path.Combine(Root, ".novelengine"), recursive: true);

        Assert.Equal(ProjectId, (await store.LoadAsync(Root, TestContext)).Manifest.Id);
        Assert.False(Directory.Exists(Path.Combine(Root, ".novelengine")));
    }

    [Fact]
    public async Task RecoveryRejectsJournalPathOutsideProject()
    {
        await store.SaveAsync(Root, CreateProject(), TestContext);
        var interrupted = new ProjectStore(new InterruptFileSystem(Root, afterSuccessfulReplacements: 2));
        await Assert.ThrowsAsync<IOException>(() => interrupted.SaveAsync(Root, CreateProject(revised: true), TestContext));
        var journalPath = Assert.Single(Directory.GetFiles(Path.Combine(Root, ".novelengine"), "journal.json", SearchOption.AllDirectories));
        var journal = JsonNode.Parse(await File.ReadAllTextAsync(journalPath, TestContext))!;
        journal["entries"]![0]!["relativePath"] = "../outside.json";
        await File.WriteAllTextAsync(journalPath, journal.ToJsonString(), TestContext);
        var externalPath = Path.Combine(temporary, "outside.json");
        await File.WriteAllTextAsync(externalPath, "outside", TestContext);
        var before = CaptureDocuments();

        await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(Root, TestContext));

        Assert.Equal("outside", await File.ReadAllTextAsync(externalPath, TestContext));
        AssertDocumentsEqual(before);
    }

    public void Dispose()
    {
        var gitObjects = Path.Combine(Root, ".git", "objects");
        if (Directory.Exists(gitObjects))
        {
            foreach (var file in new DirectoryInfo(gitObjects).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                file.IsReadOnly = false;
            }
        }

        Directory.Delete(temporary, recursive: true);
    }

    private static CancellationToken TestContext => CancellationToken.None;

    private static ProjectSnapshot CreateProject(bool revised = false)
    {
        var scenes = new Dictionary<Guid, SceneDocument>
        {
            [SceneId] = new(SceneId, revised ? "Новая сцена" : "Сцена «На берегу»", [])
        };
        if (!revised)
        {
            scenes.Add(OtherSceneId, new SceneDocument(OtherSceneId, "Другой путь", []));
        }

        return new ProjectSnapshot(
            new ProjectDocument(ProjectId, revised ? "Новая глава" : "Сахарный мыс «Начало»", SceneId, 1, revised ? "2" : "1"),
            scenes,
            new Dictionary<Guid, VariableDefinition>
            {
                [NumberId] = new(NumberId, "Счёт", new VariableValue.Number(revised ? 15 : long.MaxValue)),
                [FlagId] = new(FlagId, "Встретились", new VariableValue.Flag(!revised))
            },
            new Dictionary<Guid, AssetDefinition>
            {
                [AssetId] = new(AssetId, $"assets/{AssetId:D}.png", revised ? "background" : "image")
            });
    }

    private Dictionary<string, byte[]> CaptureDocuments()
    {
        var files = new Dictionary<string, byte[]>();
        foreach (var name in new[] { "project.json", "variables.json", "assets.json" })
        {
            var path = Path.Combine(Root, name);
            if (File.Exists(path))
            {
                files.Add(name, File.ReadAllBytes(path));
            }
        }

        var scenes = Path.Combine(Root, "scenes");
        if (Directory.Exists(scenes))
        {
            foreach (var path in Directory.GetFiles(scenes, "*.json"))
            {
                files.Add(Path.GetRelativePath(Root, path), File.ReadAllBytes(path));
            }
        }

        return files;
    }

    private void AssertDocumentsEqual(Dictionary<string, byte[]> expected)
    {
        var actual = CaptureDocuments();
        Assert.Equal(expected.Keys.Order(), actual.Keys.Order());
        foreach (var (name, bytes) in expected)
        {
            Assert.Equal(bytes, actual[name]);
        }
    }

    private async Task<string> GitAsync(params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = Root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(temporary, "git-config");
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(TestContext);
        var error = process.StandardError.ReadToEndAsync(TestContext);
        await process.WaitForExitAsync(TestContext);
        Assert.True(process.ExitCode == 0, await error);
        return await output;
    }

    private sealed class InterruptFileSystem(string root, int afterSuccessfulReplacements) : ProjectFileSystem
    {
        internal override void ReplaceFile(string source, string destination)
        {
            if (!Path.GetRelativePath(root, destination).StartsWith(".novelengine", StringComparison.Ordinal)
                && afterSuccessfulReplacements-- == 0)
            {
                throw new IOException("Simulated interruption while replacing a project document.");
            }

            base.ReplaceFile(source, destination);
        }
    }
}
