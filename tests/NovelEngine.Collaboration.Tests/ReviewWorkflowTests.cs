using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using NovelEngine.Collaboration.Credentials;
using NovelEngine.Collaboration.Git;
using NovelEngine.Collaboration.GitHub;
using NovelEngine.Collaboration.Reviews;
using NovelEngine.Domain;
using NovelEngine.Storage;

namespace NovelEngine.Collaboration.Tests;

public sealed class ReviewWorkflowTests
{
    private static readonly RepositoryId Repository = new("owner", "novel");
    private static readonly Guid SceneId = Guid.Parse("36c797ae-8fa4-422f-8719-c43f87afb553");
    private static readonly Guid CommandId = Guid.Parse("e2d9dcb8-15f8-43fe-a27b-58eac1d17075");
    private static readonly Guid TextId = Guid.Parse("92132d9b-28d9-4c64-85c1-5b13d0e18fbf");
    private static readonly Guid AssetId = Guid.Parse("f14448b0-e632-4d1f-928e-b0807d602663");
    private const string AssetPath = "assets/f14448b0-e632-4d1f-928e-b0807d602663.png";
    private const string Pointer = "version https://git-lfs.github.com/spec/v1\noid sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\nsize 100\n";

    [Fact]
    public async Task ReviewPreviewLeavesDirtyWorktreeUntouched()
    {
        using var fixture = await ReviewFixture.CreateAsync();
        await new ProjectStore().SaveAsync(fixture.Author, Snapshot("Черновик"));
        var before = fixture.Git(fixture.Author, "status", "--porcelain=v1");
        var index = File.ReadAllBytes(Path.Combine(fixture.Author, ".git", "index"));
        using var revision = await fixture.Reviews.OpenAsync(Repository, 3, default);

        Assert.Equal(fixture.Head, revision.HeadSha.Sha);
        Assert.Equal("Из запроса", Text(revision.Project));
        Assert.Equal("Черновик", Text(await new ProjectStore().LoadAsync(fixture.Author)));
        Assert.Equal(before, fixture.Git(fixture.Author, "status", "--porcelain=v1"));
        Assert.Equal(index, File.ReadAllBytes(Path.Combine(fixture.Author, ".git", "index")));
    }

    [Fact]
    public async Task ChangedHeadRequiresReviewAgain()
    {
        using var fixture = await ReviewFixture.CreateAsync();
        using var revision = await fixture.Reviews.OpenAsync(Repository, 3, default);
        fixture.Http.Head = new string('b', 40);

        var error = await Assert.ThrowsAsync<GitHubException>(() => fixture.Reviews.AcceptAsync(revision, default));
        Assert.Equal(GitHubError.HeadChanged, error.Error);
        Assert.Null(fixture.Http.MergedHead);
    }

    [Fact]
    public async Task ChangedBaseRechecksMergeability()
    {
        using var fixture = await ReviewFixture.CreateAsync();
        using var revision = await fixture.Reviews.OpenAsync(Repository, 3, default);
        fixture.Http.Base = new string('b', 40);
        fixture.Http.Mergeable = true;

        var error = await Assert.ThrowsAsync<GitHubException>(() => fixture.Reviews.AcceptAsync(revision, default));
        Assert.Equal(GitHubError.BaseChanged, error.Error);
        Assert.Null(fixture.Http.MergedHead);
        Assert.Equal(2, fixture.Http.Reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task MergeRequiresConfirmedMergeability(bool? mergeable)
    {
        using var fixture = await ReviewFixture.CreateAsync();
        using var revision = await fixture.Reviews.OpenAsync(Repository, 3, default);
        fixture.Http.Mergeable = mergeable;

        var error = await Assert.ThrowsAsync<GitHubException>(() => fixture.Reviews.AcceptAsync(revision, default));
        Assert.Equal(GitHubError.MergeUnavailable, error.Error);
        Assert.Null(fixture.Http.MergedHead);
    }

    [Fact]
    public async Task NetworkFailureDoesNotLoseDraft()
    {
        using var fixture = await ReviewFixture.CreateAsync();
        using var revision = await fixture.Reviews.OpenAsync(Repository, 3, default);
        await new ProjectStore().SaveAsync(fixture.Author, Snapshot("Черновик"));
        fixture.Http.FailMerge = true;

        var error = await Assert.ThrowsAsync<GitHubException>(() => fixture.Reviews.AcceptAsync(revision, default));
        Assert.Equal(GitHubError.Network, error.Error);
        Assert.Equal("Из запроса", Text(revision.Project));
        Assert.Equal("Черновик", Text(await new ProjectStore().LoadAsync(fixture.Author)));

        fixture.Http.FailMerge = false;
        var accepted = await fixture.Reviews.AcceptAsync(revision, default);
        Assert.True(accepted.Merged);
        Assert.Equal(fixture.Head, fixture.Http.MergedHead);
        Assert.Equal(3, fixture.Http.Reads);
    }

    [Fact]
    public async Task StructurallyInvalidMergeIsBlockedEvenWhenGitHubReportsNoConflicts()
    {
        using var fixture = await ReviewFixture.CreateAsync(diverged: true);
        using var revision = await fixture.Reviews.OpenAsync(Repository, 3, default);
        Assert.Contains("отсутствует", revision.MergeBlockReason);
        var error = await Assert.ThrowsAsync<GitHubException>(() => fixture.Reviews.AcceptAsync(revision, default));
        Assert.Equal(GitHubError.MergeUnavailable, error.Error);
        Assert.Null(fixture.Http.MergedHead);
    }

    [Fact]
    public async Task DiffOmitsChangesMadeOnlyOnTheTargetBranch()
    {
        using var fixture = await ReviewFixture.CreateAsync(diverged: true);
        using var revision = await fixture.Reviews.OpenAsync(Repository, 3, default);

        Assert.Equal(fixture.Http.Base, revision.BaseSha.Sha);
        Assert.DoesNotContain(revision.Changes, change => change.Entity == ReviewEntity.Scene);
        Assert.Contains(revision.Changes, change => change.Entity == ReviewEntity.Command && change.Kind == EntityChangeKind.Added);
    }

    [Fact]
    public void DiffUsesIdsNotNames()
    {
        var before = Snapshot("Было", "Первая");
        var after = Snapshot("Стало", "Вторая");
        var changes = SceneDiff.Compare(before, after);

        Assert.Collection(changes,
            change =>
            {
                Assert.Equal(ReviewEntity.Scene, change.Entity);
                Assert.Equal(EntityChangeKind.Modified, change.Kind);
                Assert.Equal(SceneId, change.Id);
            },
            change =>
            {
                Assert.Equal(ReviewEntity.Text, change.Entity);
                Assert.Equal(EntityChangeKind.Modified, change.Kind);
                Assert.Equal(TextId, change.Id);
                Assert.Equal("Было", change.Before);
                Assert.Equal("Стало", change.After);
            });
    }

    [Fact]
    public async Task LfsPointerIsNotPassedToImageDecoder()
    {
        using var fixture = await ReviewFixture.CreateAsync();
        using var revision = await fixture.Reviews.OpenAsync(Repository, 3, default);
        var asset = revision.Project.Assets[AssetId];

        Assert.Equal(Pointer, await File.ReadAllTextAsync(ProjectStore.ResolveAssetPath(revision.PreviewRoot, asset)));
        using var input = File.OpenRead(ProjectStore.ResolveAssetPath(revision.PreviewRoot, asset));
        Assert.True(AssetFileContent.IsLfsPointer(input));
        Assert.Equal(0, input.Position);
    }

    private static string Text(ProjectSnapshot project) => ((SayCommand)project.Scenes[SceneId].Commands[0]).Text;

    private static ProjectSnapshot Snapshot(string text, string name = "Сцена") =>
        new(new ProjectDocument(Guid.Parse("8379e362-f079-40c1-bc18-74cc385e8c85"), "Новелла", SceneId, 1, "1"),
            new Dictionary<Guid, SceneDocument> { [SceneId] = new(SceneId, name, [new SayCommand(CommandId, TextId, text)]) },
            new Dictionary<Guid, VariableDefinition>(),
            new Dictionary<Guid, AssetDefinition> { [AssetId] = new(AssetId, AssetPath, "image") });

    private sealed class ReviewFixture : IDisposable
    {
        private readonly string root = Directory.CreateTempSubdirectory("NovelEngine-Review-Test-").FullName;
        private readonly GitHubSession session;

        private ReviewFixture()
        {
            Author = Path.Combine(root, "first");
            session = new GitHubSession("client", new TestCredentials(), Http, TimeProvider.System, Task.Delay);
            var origin = Path.Combine(root, "origin.git");
            var git = GitWorkspace.ForLocalTests(root, new GitWorkspaceOptions());
            Reviews = new ReviewWorkspace(new PullRequestClient(session), git, origin);
        }

        internal string Author { get; }
        internal GitHubFixture Http { get; } = new();
        internal ReviewWorkspace Reviews { get; }
        internal string Head { get; private set; } = null!;

        internal static async Task<ReviewFixture> CreateAsync(bool diverged = false)
        {
            var fixture = new ReviewFixture();
            try
            {
                await fixture.PrepareAsync(diverged);
                return fixture;
            }
            catch
            {
                fixture.Dispose();
                throw;
            }
        }

        private async Task PrepareAsync(bool diverged)
        {
            var origin = Path.Combine(root, "origin.git");
            var second = Path.Combine(root, "second");
            Git(root, "init", "--bare", "--initial-branch=trunk", origin);
            Git(root, "clone", origin, Author);
            var store = new ProjectStore();
            var target = new SceneDocument(Guid.NewGuid(), "Цель", []);
            var initial = Snapshot("Исходный текст");
            if (diverged)
                initial = initial with { Scenes = initial.Scenes.Append(KeyValuePair.Create(target.Id, target)).ToDictionary() };
            await store.SaveAsync(Author, initial);
            Directory.CreateDirectory(Path.Combine(Author, "assets"));
            await File.WriteAllTextAsync(Path.Combine(Author, AssetPath), Pointer);
            Http.Base = Commit(Author, "Base");
            Git(Author, "push", "origin", "trunk");
            Git(root, "clone", origin, second);
            Git(second, "switch", "-c", "review");
            var proposed = Snapshot("Из запроса");
            if (diverged)
            {
                var scene = proposed.Scenes[SceneId];
                proposed = proposed with
                {
                    Scenes = new Dictionary<Guid, SceneDocument>
                    {
                        [SceneId] = scene with { Commands = [.. scene.Commands, new JumpCommand(Guid.NewGuid(), target.Id)] },
                        [target.Id] = target
                    }
                };
                await store.SaveAsync(Author, Snapshot("Исходный текст"));
                Http.Base = Commit(Author, "Remove unused scene");
                Git(Author, "push", "origin", "trunk");
            }
            await store.SaveAsync(second, proposed);
            Http.Head = Head = Commit(second, "Review");
            Git(second, "push", "origin", "HEAD:refs/pull/3/head");
        }

        private string Commit(string directory, string title)
        {
            Git(directory, "add", ".");
            Git(directory, "-c", "user.name=Author", "-c", "user.email=author@example.invalid", "commit", "-m", title);
            return Git(directory, "rev-parse", "HEAD");
        }

        internal string Git(string directory, params string[] arguments)
        {
            var info = new ProcessStartInfo("git")
            {
                WorkingDirectory = directory, UseShellExecute = false, RedirectStandardError = true,
                RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var key in info.Environment.Keys.Where(key => key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
                info.Environment.Remove(key);
            info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            info.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(root, "empty-config");
            info.Environment["GIT_TERMINAL_PROMPT"] = "0";
            foreach (var argument in arguments)
                info.ArgumentList.Add(argument);
            using var process = Process.Start(info)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, errors.GetAwaiter().GetResult());
            return output.GetAwaiter().GetResult().Trim();
        }

        public void Dispose()
        {
            session.Dispose();
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class GitHubFixture : HttpMessageHandler
    {
        internal string? Base { get; set; }
        internal string? Head { get; set; }
        internal bool? Mergeable { get; set; } = true;
        internal bool FailMerge { get; set; }
        internal string? MergedHead { get; private set; }
        internal int Reads { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            const string pull = "/repos/owner/novel/pulls/3";
            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == pull)
            {
                Reads++;
                return Json(new
                {
                    number = 3, title = "Изменение", body = "Описание", user = new { id = 1, login = "author" },
                    @base = new { @ref = "trunk", sha = Base }, head = new { @ref = "review", sha = Head },
                    state = MergedHead is null ? "open" : "closed", mergeable = Mergeable, merged = MergedHead is not null
                });
            }
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Equal(pull + "/merge", request.RequestUri?.AbsolutePath);
            if (FailMerge)
                throw new HttpRequestException("Test network interruption");
            var content = await request.Content!.ReadFromJsonAsync<Dictionary<string, string>>(ct);
            MergedHead = content!["sha"];
            return Json(new { merged = true, sha = new string('a', 40) });
        }

        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }

    private sealed class TestCredentials : IGitHubCredentialStore
    {
        public GitHubCredential? Read() => new("fixture-access-token", new UserIdentity(1, "author"), null);
        public void Write(GitHubCredential credential) => throw new NotSupportedException();
        public void Delete() => throw new NotSupportedException();
    }
}
