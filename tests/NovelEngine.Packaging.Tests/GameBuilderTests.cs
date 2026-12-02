using System.IO.Compression;
using System.Security.Cryptography;
using NovelEngine.Domain;
using NovelEngine.Storage;

namespace NovelEngine.Packaging.Tests;

public sealed class GameBuilderTests : IDisposable
{
    private static readonly Guid ProjectId = Guid.Parse("a40431df-1521-4aba-8e0e-9f95128cec5a");
    private static readonly Guid SceneId = Guid.Parse("9d5664c5-8741-4d3e-80f0-ed7e058fb2e4");
    private static readonly Guid AssetId = Guid.Parse("353d2680-de49-4c3b-8aae-95e3e5b0d7a9");

    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("NovelEngine Packaging ");
    private readonly BuildOptions options;
    private readonly GameBuilder builder;

    public GameBuilderTests()
    {
        var source = root.CreateSubdirectory("source").FullName;
        var player = root.CreateSubdirectory("trusted player").FullName;
        File.WriteAllText(Path.Combine(player, "NovelEngine.Player.exe"), "trusted player");
        options = new BuildOptions(source, Path.Combine(root.FullName, "output"), "1.2.3",
            "Сахарный мыс", "Авторы", null, Path.Combine(AppContext.BaseDirectory, "FakeIscc.exe"));
        builder = new GameBuilder(player);
    }

    [Fact]
    public async Task BuildExcludesGitSecretsAndSaves()
    {
        WriteSource(".git/config", "private config");
        WriteSource(".env", "secret token");
        WriteSource("saves/slot.json", "old saved session");
        WriteSource("project.json", "stale saved project");
        WriteSource("assets/orphan.png", "uncatalogued file");
        var result = await builder.BuildAsync(CreateProject(AddImage()), options);

        using var package = ZipFile.OpenRead(result.SetupPath);
        Assert.Equal(new[]
        {
            "Game.iss", "NovelEngine.Player.exe", "story/assets.json", $"story/assets/{AssetId:D}.png",
            "story/project.json", $"story/scenes/{SceneId:D}.json", "story/variables.json"
        }, package.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal));
        Assert.Equal(1, result.Report.AssetCount);
        Assert.Equal(ProjectId, result.ProjectId);
        Assert.Equal("1.2.3", result.Version);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(result.SetupPath))), result.Sha256);

        var unpacked = root.CreateSubdirectory("unpacked");
        package.ExtractToDirectory(unpacked.FullName);
        var loaded = await new ProjectStore().LoadAsync(Path.Combine(unpacked.FullName, "story"));
        Assert.Equal("Сахарный мыс", loaded.Manifest.Title);
    }

    [Fact]
    public async Task CyrillicQuotesAndNewlinesCannotInjectInstallerScript()
    {
        var result = await builder.BuildAsync(CreateProject(), options with
        {
            Name = "Мыс \"Сахарный\" {cmd}",
            Author = "Автор; [Run] #include"
        });
        var script = ReadScript(result);
        Assert.Contains("AppName=\"Мыс \"Сахарный\" {{cmd}\"", script);
        Assert.Contains("AppPublisher=\"Автор; [Run] #include\"", script);
        Assert.DoesNotContain("\n[Run]", script);
        Assert.StartsWith("#preproc builtin", script);

        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            builder.BuildAsync(CreateProject(), options with { Name = "Мыс\r\n[Run]\r\nFilename: foo" }));
        Assert.Contains("Имя", error.Message);
        Assert.Equal(result.SetupPath, Assert.Single(Directory.GetFiles(options.OutputDirectory)));
    }

    [Fact]
    public async Task AppIdIsStableAcrossVersions()
    {
        var first = await builder.BuildAsync(CreateProject(), options);
        var second = await builder.BuildAsync(CreateProject(), options with { Name = "Новое имя", Version = "2.0.0" });

        foreach (var script in new[] { ReadScript(first), ReadScript(second) })
        {
            Assert.Contains($"AppId=NovelEngine.{ProjectId:D}", script);
            Assert.Contains($"DefaultDirName={{localappdata}}\\Programs\\NovelEngine\\{ProjectId:D}", script);
            Assert.Contains("PrivilegesRequired=lowest", script);
        }
        Assert.NotEqual(first.SetupPath, second.SetupPath);
        Assert.Contains("AppVersion=2.0.0", ReadScript(second));
    }

    [Fact]
    public async Task ExistingOutputIsNotDestroyedOnFailure()
    {
        var good = await builder.BuildAsync(CreateProject(), options);
        var bytes = File.ReadAllBytes(good.SetupPath);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            builder.BuildAsync(CreateProject(), options with { Name = "Broken compiler" }));

        Assert.Contains("2", error.Message);
        Assert.Equal(bytes, File.ReadAllBytes(good.SetupPath));
        Assert.Equal(good.SetupPath, Assert.Single(Directory.GetFileSystemEntries(options.OutputDirectory)));
    }

    [Fact]
    public async Task PublishedVersionCannotBeReplacedWithDifferentContents()
    {
        var first = await builder.BuildAsync(CreateProject(), options);

        var error = await Assert.ThrowsAsync<IOException>(() =>
            builder.BuildAsync(CreateProject(), options with { Name = "Изменённая история" }));

        Assert.Contains(options.Version, error.Message);
        Assert.Equal(first.SetupPath, Assert.Single(Directory.GetFileSystemEntries(options.OutputDirectory)));
        Assert.Equal(first.Sha256, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(first.SetupPath))));
    }

    [Fact]
    public async Task RenamedGameReplacesOnlyItsOwnOldStartMenuShortcut()
    {
        var first = await builder.BuildAsync(CreateProject(), options);
        var renamed = await builder.BuildAsync(CreateProject(), options with { Name = "Новое имя", Version = "2.0.0" });

        Assert.Contains($"Name: \"{{autoprograms}}\\NovelEngine\\Сахарный мыс-{ProjectId:D}\"", ReadScript(first));
        var script = ReadScript(renamed);
        var deletion = $"Type: files; Name: \"{{autoprograms}}\\NovelEngine\\*-{ProjectId:D}.lnk\"";
        Assert.Contains(deletion, script);
        Assert.Contains($"Name: \"{{autoprograms}}\\NovelEngine\\Новое имя-{ProjectId:D}\"", script);
        Assert.True(script.IndexOf(deletion, StringComparison.Ordinal) < script.IndexOf("[Icons]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SourceProjectCannotProvideExecutableBuildSteps()
    {
        WriteSource("Directory.Build.targets",
            "<Project><Target Name=\"Malicious\" BeforeTargets=\"Build\"><Error Text=\"ran project step\" /></Target></Project>");
        WriteSource("NovelEngine.Player.csproj", "<Project><Import Project=\"Directory.Build.targets\" /></Project>");
        WriteSource("NovelEngine.Player.exe", "untrusted player");
        WriteSource("Build.ps1", "throw 'ran project script'");

        var result = await builder.BuildAsync(CreateProject(), options);

        using var package = ZipFile.OpenRead(result.SetupPath);
        using var player = new StreamReader(package.GetEntry("NovelEngine.Player.exe")!.Open());
        Assert.Equal("trusted player", player.ReadToEnd());
        Assert.DoesNotContain(package.Entries, entry => entry.FullName.EndsWith(".csproj")
            || entry.FullName.EndsWith(".targets") || entry.FullName.EndsWith(".ps1"));
    }

    [Fact]
    public async Task CompilerCannotBeSelectedFromSourceProject()
    {
        WriteSource("ISCC.exe", "untrusted compiler");

        await Assert.ThrowsAsync<ArgumentException>(() => builder.BuildAsync(CreateProject(), options with
        {
            IsccPath = Path.Combine(options.ProjectRoot, "ISCC.exe")
        }));

        Assert.False(Directory.Exists(options.OutputDirectory));
    }

    [Fact]
    public async Task CatalogCannotMarkAnExecutableForPackaging()
    {
        var asset = new AssetDefinition(AssetId, $"assets/{AssetId:D}.exe", "image");
        WriteSource(asset.RelativePath, "MZ");

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            builder.BuildAsync(CreateProject(asset), options));

        Assert.Contains(asset.RelativePath, error.Message);
        Assert.Empty(Directory.GetFileSystemEntries(options.OutputDirectory));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingAndUnfetchedAssetsBlockBuild(bool lfsPointer)
    {
        var asset = new AssetDefinition(AssetId, $"assets/{AssetId:D}.png", "image");
        if (lfsPointer)
        {
            WriteSource(asset.RelativePath, "version https://git-lfs.github.com/spec/v1\noid sha256:aaaaaaaa\nsize 100\n");
        }

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            builder.BuildAsync(CreateProject(asset), options));

        Assert.Contains(asset.RelativePath, error.Message);
        if (lfsPointer)
        {
            Assert.Contains("Git LFS", error.Message);
        }
        Assert.False(Directory.Exists(options.OutputDirectory) && Directory.EnumerateFiles(options.OutputDirectory).Any());
    }

    [Fact]
    public async Task ProjectValidationErrorsBlockBuild()
    {
        var project = CreateProject();
        project = project with { Manifest = project.Manifest with { EntrySceneId = Guid.NewGuid() } };

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => builder.BuildAsync(project, options));

        Assert.Contains("missing-entry-scene", error.Message);
        Assert.False(Directory.Exists(options.OutputDirectory));
    }

    private AssetDefinition AddImage()
    {
        var asset = new AssetDefinition(AssetId, $"assets/{AssetId:D}.png", "image");
        var path = Path.Combine(options.ProjectRoot, asset.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a0n0AAAAASUVORK5CYII="));
        return asset;
    }

    private void WriteSource(string file, string content)
    {
        var path = Path.Combine(options.ProjectRoot, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static ProjectSnapshot CreateProject(AssetDefinition? image = null)
    {
        var scene = new SceneDocument(SceneId, "Вступление", [new EndCommand(Guid.NewGuid())]);
        var assets = new Dictionary<Guid, AssetDefinition>();
        if (image is not null)
        {
            assets.Add(image.Id, image);
        }
        return new ProjectSnapshot(new ProjectDocument(ProjectId, "Сахарный мыс", SceneId, 1, "story-v1"),
            new Dictionary<Guid, SceneDocument> { [scene.Id] = scene }, new Dictionary<Guid, VariableDefinition>(), assets);
    }

    private static string ReadScript(BuildArtifact result)
    {
        using var package = ZipFile.OpenRead(result.SetupPath);
        using var script = new StreamReader(package.GetEntry("Game.iss")!.Open());
        return script.ReadToEnd();
    }

    public void Dispose() => root.Delete(recursive: true);
}
