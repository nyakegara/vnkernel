using System.Diagnostics;
using System.Text;
using NovelEngine.Collaboration.Git;

namespace NovelEngine.Collaboration.Tests;

public sealed class GitWorkspaceTests
{
    [Fact]
    public async Task CyrillicAndSpacesPathsWork()
    {
        using var repository = new Repository();
        var workspace = repository.Workspace();
        await workspace.BeginChangeAsync(repository.First, "Встреча в саду", default);
        var branch = repository.Run(repository.First, "branch", "--show-current");
        Assert.Matches("^changes/[0-9a-f]{32}$", branch);
        Assert.Equal("Встреча в саду", repository.Run(repository.First, "config", $"branch.{branch}.description"));
        File.WriteAllText(Path.Combine(repository.First, "project.json"), "новый текст");

        var commit = await workspace.CommitAsync(repository.First, "Новая сцена", default);
        await workspace.PushAsync(repository.First, default);
        await workspace.FetchAsync(repository.Second, default);

        Assert.Equal(commit.Sha, repository.Run(repository.Second, "rev-parse", $"origin/{branch}"));
        Assert.False((await workspace.GetStatusAsync(repository.First, default)).IsDirty);
    }

    [Fact]
    public async Task OfflineCommitDoesNotRequireRemote()
    {
        using var repository = new Repository();
        repository.Run(repository.First, "remote", "remove", "origin");
        File.WriteAllText(Path.Combine(repository.First, "project.json"), "offline");

        var commit = await repository.Workspace().CommitAsync(repository.First, "Offline", default);

        Assert.Matches("^[0-9a-f]{40}$", commit.Sha);
        Assert.Equal(commit.Sha, repository.Run(repository.First, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task FetchDoesNotOverwriteDirtyFiles()
    {
        using var repository = new Repository();
        var workspace = repository.Workspace();
        await workspace.BeginChangeAsync(repository.First, "Partner changes", default);
        File.WriteAllText(Path.Combine(repository.First, "project.json"), "partner");
        var partnerCommit = await workspace.CommitAsync(repository.First, "Partner", default);
        await workspace.PushAsync(repository.First, default);
        var secondPath = Path.Combine(repository.Second, "project.json");
        File.WriteAllText(secondPath, "local edits");
        var previousHead = repository.Run(repository.Second, "rev-parse", "HEAD");

        await workspace.FetchAsync(repository.Second, default);

        Assert.Equal("local edits", File.ReadAllText(secondPath));
        Assert.Equal(previousHead, repository.Run(repository.Second, "rev-parse", "HEAD"));
        var partnerBranch = repository.Run(repository.First, "branch", "--show-current");
        Assert.Equal(partnerCommit.Sha, repository.Run(repository.Second, "rev-parse", $"origin/{partnerBranch}"));
    }

    [Fact]
    public async Task OnlyProjectFilesAreCommitted()
    {
        using var repository = new Repository();
        var workspace = repository.Workspace();
        File.WriteAllText(Path.Combine(repository.First, "project.json"), "changed");
        var scenes = Directory.CreateDirectory(Path.Combine(repository.First, "scenes"));
        File.WriteAllText(Path.Combine(scenes.FullName, "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa.json"), "{}");
        File.WriteAllText(Path.Combine(scenes.FullName, "scratch.json"), "{}");
        File.WriteAllText(Path.Combine(repository.First, "notes.txt"), "already staged");
        repository.Run(repository.First, "add", "notes.txt");

        await workspace.CommitAsync(repository.First, "Project files", default);

        var committed = repository.Run(repository.First, "diff-tree", "--no-commit-id", "--name-only", "-r", "HEAD");
        Assert.Equal(["project.json", "scenes/aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa.json"],
            committed.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        Assert.Equal("notes.txt", repository.Run(repository.First, "diff", "--cached", "--name-only"));
    }

    [Fact]
    public async Task ManagedFileReplacedByDirectoryLeavesItsStagedChildrenUntouched()
    {
        using var repository = new Repository();
        var path = Path.Combine(repository.First, "project.json");
        File.Delete(path);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "notes.txt"), "already staged");
        repository.Run(repository.First, "add", "-A", "--", "project.json");
        var head = repository.Run(repository.First, "rev-parse", "HEAD");

        var exception = await Assert.ThrowsAsync<GitWorkspaceException>(
            () => repository.Workspace().CommitAsync(repository.First, "Remove project file", default));

        Assert.Contains("project.json", exception.Message);
        Assert.Equal(head, repository.Run(repository.First, "rev-parse", "HEAD"));
        Assert.Contains("project.json/notes.txt", repository.Run(repository.First, "diff", "--cached", "--name-only"));
    }

    [Fact]
    public async Task FailedCommitLeavesTheOriginalIndexUntouched()
    {
        using var repository = new Repository();
        File.WriteAllText(Path.Combine(repository.First, "variables.json"), "{}");
        var index = Path.Combine(repository.First, ".git", "index");
        var originalIndex = File.ReadAllBytes(index);
        var workspace = GitWorkspace.ForLocalTests(repository.Root, new GitWorkspaceOptions(AuthorName: ""));

        await Assert.ThrowsAsync<GitWorkspaceException>(() => workspace.CommitAsync(repository.First, "Invalid author", default));

        Assert.Equal(originalIndex, File.ReadAllBytes(index));
    }

    [Fact]
    public async Task IndexPublicationFailureReportsAlreadyCommittedHead()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var repository = new Repository(localOnly: true);
        File.WriteAllText(Path.Combine(repository.First, "project.json"), "changed");
        var oldHead = repository.Run(repository.First, "rev-parse", "HEAD");
        var index = Path.Combine(repository.First, ".git", "index");
        using var reader = File.Open(index, FileMode.Open, FileAccess.Read, FileShare.Read);

        var exception = await Assert.ThrowsAsync<GitWorkspaceException>(
            () => repository.Workspace().CommitAsync(repository.First, "Committed before index error", default));

        var head = repository.Run(repository.First, "rev-parse", "HEAD");
        Assert.NotEqual(oldHead, head);
        Assert.Equal(new CommitId(head), exception.CommittedCommit);
        Assert.Contains(head, exception.Message);
        Assert.Equal("changed", repository.Run(repository.First, "show", "HEAD:project.json"));
        Assert.False(File.Exists(index + ".lock"));
    }

    [Fact]
    public async Task ManagedAssetMustBeConfiguredForLfs()
    {
        using var repository = new Repository();
        var assets = Directory.CreateDirectory(Path.Combine(repository.First, "assets"));
        File.WriteAllText(Path.Combine(assets.FullName, "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa.png"), "asset");

        var exception = await Assert.ThrowsAsync<GitWorkspaceException>(
            () => repository.Workspace().CommitAsync(repository.First, "Unconfigured asset", default));

        Assert.Contains(".gitattributes", exception.Message);
    }

    [Theory]
    [InlineData(".git/info/attributes", false)]
    [InlineData("assets/.gitattributes", false)]
    [InlineData("assets/.gitattributes", true)]
    public async Task ManagedAssetRejectsLfsRulesOutsideTheProposedCommit(string attributesPath, bool staged)
    {
        using var repository = new Repository(localOnly: true);
        var assets = Directory.CreateDirectory(Path.Combine(repository.First, "assets"));
        File.WriteAllText(Path.Combine(assets.FullName, "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa.png"), "asset");
        File.WriteAllText(Path.Combine(repository.First, attributesPath), "*.png filter=lfs\n");
        if (staged)
            repository.Run(repository.First, "add", "--", attributesPath);
        var head = repository.Run(repository.First, "rev-parse", "HEAD");

        var exception = await Assert.ThrowsAsync<GitWorkspaceException>(
            () => repository.Workspace().CommitAsync(repository.First, "Asset with local rule", default));

        Assert.Contains(".gitattributes", exception.Message);
        Assert.Equal(head, repository.Run(repository.First, "rev-parse", "HEAD"));
    }

    [Theory]
    [InlineData(".gitattributes", false)]
    [InlineData("assets/.gitattributes", true)]
    public async Task ManagedAssetAcceptsLfsRulesInTheProposedCommit(string attributesPath, bool committed)
    {
        using var repository = new Repository(localOnly: true);
        Directory.CreateDirectory(Path.Combine(repository.First, "assets"));
        File.WriteAllText(Path.Combine(repository.First, attributesPath), "*.png filter=lfs\n");
        if (committed)
        {
            repository.Run(repository.First, "add", "--", attributesPath);
            repository.Run(repository.First, "commit", "-m", "Add nested LFS policy");
        }
        const string assetPath = "assets/aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa.png";
        File.WriteAllText(Path.Combine(repository.First, assetPath), "asset");

        var commit = await repository.Workspace().CommitAsync(repository.First, "Portable asset", default);

        var pointer = repository.Run(repository.First, "show", $"{commit.Sha}:{assetPath}");
        Assert.StartsWith("version https://git-lfs.github.com/spec/v1", pointer);
        Assert.Contains("size 5", pointer);
        Assert.Equal("*.png filter=lfs", repository.Run(repository.First, "show", $"{commit.Sha}:{attributesPath}"));
    }

    [Fact]
    public async Task RemovingLfsRulesForAnExistingAssetIsRejected()
    {
        using var repository = new Repository(localOnly: true);
        var attributesPath = Path.Combine(repository.First, ".gitattributes");
        const string assetPath = "assets/aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa.png";
        Directory.CreateDirectory(Path.Combine(repository.First, "assets"));
        File.WriteAllText(attributesPath, "*.png filter=lfs\n");
        File.WriteAllText(Path.Combine(repository.First, assetPath),
            "version https://git-lfs.github.com/spec/v1\noid sha256:" + new string('a', 64) + "\nsize 5\n");
        repository.Run(repository.First, "add", "--", ".gitattributes", assetPath);
        repository.Run(repository.First, "commit", "-m", "Existing asset with LFS policy");
        var head = repository.Run(repository.First, "rev-parse", "HEAD");
        File.Delete(attributesPath);

        var exception = await Assert.ThrowsAsync<GitWorkspaceException>(
            () => repository.Workspace(Path.Combine(repository.Root, "missing-lfs.exe"))
                .CommitAsync(repository.First, "Remove LFS policy", default));

        Assert.Contains(assetPath, exception.Message);
        Assert.Equal(head, repository.Run(repository.First, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task SymbolicLinkDoesNotProvidePortableLfsRules()
    {
        using var repository = new Repository(localOnly: true);
        var linkTarget = Path.Combine(repository.Root, "link-target");
        File.WriteAllText(linkTarget, "*.png filter=lfs");
        var objectId = repository.Run(repository.First, "hash-object", "-w", linkTarget);
        repository.Run(repository.First, "update-index", "--add", "--cacheinfo", $"120000,{objectId},assets/.gitattributes");
        repository.Run(repository.First, "commit", "-m", "Add symbolic link");
        var head = repository.Run(repository.First, "rev-parse", "HEAD");
        Directory.CreateDirectory(Path.Combine(repository.First, "assets"));
        File.WriteAllText(Path.Combine(repository.First, "assets/aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa.png"), "asset");

        var exception = await Assert.ThrowsAsync<GitWorkspaceException>(
            () => repository.Workspace(Path.Combine(repository.Root, "missing-lfs.exe"))
                .CommitAsync(repository.First, "Asset with linked rules", default));

        Assert.Contains(".gitattributes", exception.Message);
        Assert.Equal(head, repository.Run(repository.First, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task LfsUnavailableProducesRecoverableStatus()
    {
        using var repository = new Repository();
        var workspace = repository.Workspace(Path.Combine(repository.Root, "missing-lfs.exe"));

        var status = await workspace.GetStatusAsync(repository.First, default);

        Assert.Equal(GitToolState.LfsUnavailable, status.ToolState);
        File.WriteAllText(Path.Combine(repository.First, "project.json"), "local text still works");
        Assert.NotEmpty((await workspace.CommitAsync(repository.First, "Text", default)).Sha);
        File.WriteAllText(Path.Combine(repository.First, ".gitattributes"), "assets/** filter=lfs diff=lfs merge=lfs -text\n");
        var assets = Directory.CreateDirectory(Path.Combine(repository.First, "assets"));
        File.WriteAllText(Path.Combine(assets.FullName, "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa.png"), "asset");
        var exception = await Assert.ThrowsAsync<GitWorkspaceException>(
            () => workspace.CommitAsync(repository.First, "LFS asset", default));
        Assert.Equal(GitToolState.LfsUnavailable, exception.ToolState);
    }

    [Fact]
    public async Task ProductionWorkspaceRejectsLocalRemote()
    {
        using var repository = new Repository();

        await Assert.ThrowsAsync<GitWorkspaceException>(
            () => new GitWorkspace().FetchAsync(repository.First, default));
    }

    [Fact]
    public async Task InvalidNestedRepositoryDoesNotUseTheParentCheckout()
    {
        using var repository = new Repository();
        var nested = Directory.CreateDirectory(Path.Combine(repository.First, "nested project"));
        var metadata = nested.CreateSubdirectory(".git");
        File.WriteAllText(Path.Combine(metadata.FullName, "config"), "[core]\n\trepositoryformatversion = 0\n");

        await Assert.ThrowsAsync<GitWorkspaceException>(
            () => repository.Workspace().BeginChangeAsync(nested.FullName, "Nested change", default));
        Assert.Equal("main", repository.Run(repository.First, "branch", "--show-current"));
    }

    [Fact]
    public async Task LinkedMetadataDirectoryIsRejected()
    {
        using var repository = new Repository();
        var target = Directory.CreateDirectory(Path.Combine(repository.Root, "external storage"));
        var link = Path.Combine(repository.First, ".git", "lfs");
        CreateDirectoryLink(link, target.FullName);
        try
        {
            await Assert.ThrowsAsync<GitWorkspaceException>(
                () => repository.Workspace().GetStatusAsync(repository.First, default));
        }
        finally
        {
            Directory.Delete(link, recursive: false);
        }
    }

    private static void CreateDirectoryLink(string path, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(path, target);
            return;
        }

        // Windows junctions do not depend on administrator privileges or Developer Mode.
        var startInfo = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add("New-Item -ItemType Junction -Path $env:NOVEL_ENGINE_TEST_LINK "
            + "-Target $env:NOVEL_ENGINE_TEST_LINK_TARGET -ErrorAction Stop | Out-Null");
        startInfo.Environment["NOVEL_ENGINE_TEST_LINK"] = path;
        startInfo.Environment["NOVEL_ENGINE_TEST_LINK_TARGET"] = target;
        using var process = Process.Start(startInfo)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    [Fact]
    public async Task UnknownProjectFilterIsRejectedBeforeGitUsesIt()
    {
        using var repository = new Repository();
        repository.Run(repository.First, "config", "filter.custom.clean", "cat");
        File.WriteAllText(Path.Combine(repository.First, ".gitattributes"), "project.json filter=custom\n");
        File.WriteAllText(Path.Combine(repository.First, "project.json"), "changed");

        await Assert.ThrowsAsync<GitWorkspaceException>(
            () => repository.Workspace().CommitAsync(repository.First, "Project files", default));
    }

    [Fact]
    public async Task LfsAssetUsesApplicationFilterAndReachesLocalOrigin()
    {
        using var repository = new Repository();
        var workspace = repository.Workspace();
        await workspace.BeginChangeAsync(repository.First, "With asset", default);
        File.WriteAllText(Path.Combine(repository.First, ".gitattributes"), "assets/** filter=lfs diff=lfs merge=lfs -text\n");
        var assets = Directory.CreateDirectory(Path.Combine(repository.First, "assets"));
        const string asset = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa.png";
        File.WriteAllText(Path.Combine(assets.FullName, asset), "sample asset contents");

        await workspace.CommitAsync(repository.First, "Add asset", default);
        var pointer = repository.Run(repository.First, "show", "HEAD:assets/" + asset);
        await workspace.PushAsync(repository.First, default);

        Assert.StartsWith("version https://git-lfs.github.com/spec/v1", pointer);
        Assert.Contains("size 21", pointer);
        Assert.Contains(Directory.EnumerateFiles(Path.Combine(repository.Origin, "lfs", "objects"), "*", SearchOption.AllDirectories),
            path => File.ReadAllText(path) == "sample asset contents");
    }

    [Fact]
    public async Task PushRejectsProjectLfsConfigurationBeforePublishing()
    {
        using var repository = new Repository();
        var workspace = repository.Workspace();
        await workspace.BeginChangeAsync(repository.First, "With local configuration", default);
        File.WriteAllText(Path.Combine(repository.First, "project.json"), "changed");
        await workspace.CommitAsync(repository.First, "Project", default);
        File.WriteAllText(Path.Combine(repository.First, ".lfsconfig"), "[lfs]\n\tlocksverify = false\n");

        await Assert.ThrowsAsync<GitWorkspaceException>(() => workspace.PushAsync(repository.First, default));
        Assert.Equal("main", repository.Run(repository.Origin, "for-each-ref", "--format=%(refname:short)", "refs/heads"));
    }

    private sealed class Repository : IDisposable
    {
        internal Repository(bool localOnly = false)
        {
            Root = Directory.CreateTempSubdirectory("NovelEngine-Git-").FullName;
            Origin = Path.Combine(Root, "исходный проект.git");
            First = Path.Combine(Root, "первый автор");
            Second = Path.Combine(Root, "второй автор");
            try
            {
                if (localOnly)
                    Run(Root, "init", "--initial-branch=main", First);
                else
                {
                    Run(Root, "init", "--bare", "--initial-branch=main", Origin);
                    Run(Root, "clone", "--no-hardlinks", Origin, First);
                }
                Run(First, "config", "user.name", "Test Author");
                Run(First, "config", "user.email", "author@example.invalid");
                File.WriteAllText(Path.Combine(First, "project.json"), "{}");
                Run(First, "add", "project.json");
                Run(First, "commit", "-m", "Initial project");
                if (!localOnly)
                {
                    Run(First, "push", "origin", "main");
                    Run(Root, "clone", "--no-hardlinks", Origin, Second);
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal string Root { get; }
        internal string Origin { get; }
        internal string First { get; }
        internal string Second { get; }

        internal GitWorkspace Workspace(string? gitLfsPath = null) =>
            GitWorkspace.ForLocalTests(Root, new GitWorkspaceOptions(GitLfsPath: gitLfsPath));

        internal string Run(string directory, params string[] arguments)
        {
            var info = new ProcessStartInfo("git")
            {
                WorkingDirectory = directory,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                StandardErrorEncoding = Encoding.UTF8,
                StandardOutputEncoding = Encoding.UTF8
            };
            foreach (var key in info.Environment.Keys.Where(key => key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
                info.Environment.Remove(key);
            info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            info.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(Root, "empty-config");
            info.Environment["GIT_TERMINAL_PROMPT"] = "0";
            foreach (var argument in arguments)
                info.ArgumentList.Add(argument);

            using var process = Process.Start(info)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, error.GetAwaiter().GetResult());
            return output.GetAwaiter().GetResult().Trim();
        }

        public void Dispose()
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var path in Directory.EnumerateFiles(Root, "*", options))
                File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
            Directory.Delete(Root, recursive: true);
        }
    }
}
