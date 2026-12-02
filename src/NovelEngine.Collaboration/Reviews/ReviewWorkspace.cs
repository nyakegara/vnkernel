using System.Collections.Frozen;
using System.Text.Json;
using NovelEngine.Collaboration.Git;
using NovelEngine.Collaboration.GitHub;
using NovelEngine.Domain;
using NovelEngine.Storage;

namespace NovelEngine.Collaboration.Reviews;

public sealed class ReviewRevision : IDisposable
{
    private DirectoryInfo? directory;

    internal ReviewRevision(DirectoryInfo directory, RepositoryId repository, PullRequestInfo request,
        ProjectSnapshot project, IReadOnlyList<EntityChange> changes, string? mergeBlockReason)
    {
        this.directory = directory;
        Repository = repository;
        Request = request;
        Project = project;
        Changes = changes;
        MergeBlockReason = mergeBlockReason;
    }

    public RepositoryId Repository { get; }
    public PullRequestInfo Request { get; }
    public CommitId BaseSha => Request.BaseSha;
    public CommitId HeadSha => Request.HeadSha;
    public ProjectSnapshot Project { get; }
    public IReadOnlyList<EntityChange> Changes { get; }
    public string? MergeBlockReason { get; }
    public string PreviewRoot => Path.Combine(CacheRoot, "head");
    internal string CacheRoot => directory?.FullName ?? throw new ObjectDisposedException(nameof(ReviewRevision));

    public void Dispose()
    {
        if (directory is { } cache)
        {
            directory = null;
            RemoveCache(cache);
        }
    }

    internal static void RemoveCache(DirectoryInfo cache)
    {
        try
        {
            cache.Delete(recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

public sealed class ReviewWorkspace
{
    private readonly PullRequestClient requests;
    private readonly GitWorkspace git;
    private readonly string? localOrigin;
    private readonly ProjectStore projects = new();

    public ReviewWorkspace(PullRequestClient requests, GitWorkspace git) : this(requests, git, null) { }

    internal ReviewWorkspace(PullRequestClient requests, GitWorkspace git, string? localOrigin)
    {
        this.requests = requests;
        this.git = git;
        this.localOrigin = localOrigin;
    }

    public async Task<ReviewRevision> OpenAsync(RepositoryId repo, int number, CancellationToken ct)
    {
        var pull = await requests.GetAsync(repo, number, ct);
        var cache = Directory.CreateTempSubdirectory("NovelEngine-Review-");
        try
        {
            var (comparisonFolder, reason) = await git.FetchReviewAsync(cache.FullName, repo, pull.BaseSha, pull.HeadSha, localOrigin, ct);
            var target = await projects.LoadAsync(Path.Combine(cache.FullName, "base"), ct);
            var before = comparisonFolder == "base" ? target : await projects.LoadAsync(Path.Combine(cache.FullName, comparisonFolder), ct);
            var after = await projects.LoadAsync(Path.Combine(cache.FullName, "head"), ct);
            reason ??= await CheckMergeAsync(target, after, Path.Combine(cache.FullName, "merged"), ct);
            return new ReviewRevision(cache, repo, pull, Freeze(after), SceneDiff.Compare(before, after), reason);
        }
        catch
        {
            ReviewRevision.RemoveCache(cache);
            throw;
        }
    }

    public async Task<MergeResult> AcceptAsync(ReviewRevision reviewed, CancellationToken ct)
    {
        _ = reviewed.CacheRoot;
        // Re-read every time, including after an ambiguous failure of the previous merge request.
        var pull = await requests.GetAsync(reviewed.Repository, reviewed.Request.Number, ct);
        if (!SameSha(pull.HeadSha, reviewed.HeadSha))
            throw new GitHubException(GitHubError.HeadChanged);
        if (pull.Merged)
            return new MergeResult(true, null);
        if (!SameSha(pull.BaseSha, reviewed.BaseSha))
            throw new GitHubException(GitHubError.BaseChanged);
        if (reviewed.MergeBlockReason is not null || pull.State != "open" || pull.Mergeable != true)
            throw new GitHubException(GitHubError.MergeUnavailable);
        return await requests.MergeAsync(reviewed.Repository, pull.Number, reviewed.HeadSha, ct);
    }

    private async Task<string?> CheckMergeAsync(ProjectSnapshot before, ProjectSnapshot after, string root, CancellationToken ct)
    {
        if (before.Manifest.Id != after.Manifest.Id)
            return "В запросе изменён ID проекта. Автоматическое объединение недоступно.";
        try
        {
            var merged = await projects.LoadAsync(root, ct);
            var diagnostics = ProjectValidation.Validate(merged);
            if (diagnostics.Count > 0)
                return $"Объединённый проект содержит ошибки. {diagnostics[0].Message}";
            if (merged.Assets.Values.Any(asset => !File.Exists(ProjectStore.ResolveAssetPath(root, asset))))
                return "В объединённом проекте отсутствует файл ресурса.";
            return null;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or NotSupportedException)
        {
            return "Не удалось прочитать результат проверки объединения.";
        }
    }

    private static bool SameSha(CommitId first, CommitId second) =>
        string.Equals(first.Sha, second.Sha, StringComparison.OrdinalIgnoreCase);

    private static ProjectSnapshot Freeze(ProjectSnapshot project) => project with
    {
        Scenes = project.Scenes.ToFrozenDictionary(entry => entry.Key, entry => entry.Value with
        {
            Commands = Array.AsReadOnly(entry.Value.Commands.Select(FreezeCommand).ToArray())
        }),
        Variables = project.Variables.ToFrozenDictionary(),
        Assets = project.Assets.ToFrozenDictionary()
    };

    private static StoryCommand FreezeCommand(StoryCommand command) => command switch
    {
        ChoiceCommand choice => choice with
        {
            Condition = FreezeCondition(choice.Condition),
            Options = Array.AsReadOnly(choice.Options.Select(option => option is null ? option! :
                option with { Condition = FreezeCondition(option.Condition) }).ToArray())
        },
        null => command!,
        _ => command with { Condition = FreezeCondition(command.Condition) }
    };

    private static Condition? FreezeCondition(Condition? condition) => condition switch
    {
        AllCondition all => all with { Conditions = Array.AsReadOnly(all.Conditions.Select(child => FreezeCondition(child)!).ToArray()) },
        AnyCondition any => any with { Conditions = Array.AsReadOnly(any.Conditions.Select(child => FreezeCondition(child)!).ToArray()) },
        _ => condition
    };
}
