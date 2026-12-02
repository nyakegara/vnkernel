using System.Reflection;
using NovelEngine.Collaboration.Credentials;
using NovelEngine.Collaboration.Git;
using NovelEngine.Collaboration.GitHub;
using NovelEngine.Collaboration.Reviews;
using NovelEngine.Editor.Scenes;
using NovelEngine.Presentation;

namespace NovelEngine.Editor.Collaboration;

public sealed class ChangesViewModel : IDisposable
{
    private readonly SceneEditorViewModel document;
    private readonly GitWorkspace git;
    private readonly GitHubSession session;
    private readonly PullRequestClient requests;
    private readonly ReviewWorkspace reviews;

    internal ChangesViewModel(SceneEditorViewModel document, IGitHubCredentialStore credentials)
    {
        this.document = document;
        var clientId = typeof(ChangesViewModel).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "NovelEngineGitHubClientId")?.Value;
        session = new GitHubSession(clientId, credentials);
        git = new GitWorkspace(Options());
        requests = new PullRequestClient(session);
        reviews = new ReviewWorkspace(requests, git);
    }

    public ReviewRevision? Revision { get; private set; }
    public bool IsGitHubConfigured => session.IsConfigured;
    public UserIdentity? GetSignedInUser() => session.GetSignedInUser();
    public Task<DeviceAuthorization> BeginSignInAsync(CancellationToken ct) => session.BeginSignInAsync(ct);
    public Task<UserIdentity> CompleteSignInAsync(DeviceAuthorization authorization, CancellationToken ct) =>
        session.CompleteSignInAsync(authorization, ct);
    public Task<WorkspaceStatus> GetStatusAsync(CancellationToken ct) => git.GetStatusAsync(document.Root, ct);
    public Task BeginChangeAsync(string title, CancellationToken ct) => git.BeginChangeAsync(document.Root, title, ct);

    public async Task<CommitId> CommitAsync(string message, CancellationToken ct)
    {
        if (document.IsDirty)
            throw new InvalidOperationException("Сначала сохраните проект.");
        await git.GetChangeBranchAsync(document.Root, ct);
        return await new GitWorkspace(CommitOptions()).CommitAsync(document.Root, message, ct);
    }

    public async Task PushAsync(CancellationToken ct)
    {
        await GetPublicRepositoryAsync(ct);
        await git.PushAsync(document.Root, ct);
    }

    public async Task<PullRequestInfo> CreateAsync(string title, string body, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        var repository = await GetPublicRepositoryAsync(ct);
        var head = await git.GetPublishedChangeBranchAsync(document.Root, ct);
        return await requests.CreateAsync(repository.Id, head, repository.DefaultBranch, title, body, ct);
    }

    public async Task<IReadOnlyList<PullRequestInfo>> ListAsync(CancellationToken ct)
    {
        var repository = await GetPublicRepositoryAsync(ct);
        return await requests.ListAsync(repository.Id, ct);
    }

    public async Task OpenAsync(int number, CancellationToken ct)
    {
        var repository = await GetPublicRepositoryAsync(ct);
        var next = await reviews.OpenAsync(repository.Id, number, ct);
        Revision?.Dispose();
        Revision = next;
    }

    public Task<IReadOnlyList<PullRequestComment>> ListCommentsAsync(CancellationToken ct)
    {
        var revision = RequireRevision();
        return requests.ListCommentsAsync(revision.Repository, revision.Request.Number, ct);
    }

    public Task AddCommentAsync(string body, CancellationToken ct)
    {
        var revision = RequireRevision();
        return requests.AddCommentAsync(revision.Repository, revision.Request.Number, body, ct);
    }

    public Task<MergeResult> AcceptAsync(CancellationToken ct) => reviews.AcceptAsync(RequireRevision(), ct);

    public StoryPlayback Preview()
    {
        var revision = RequireRevision();
        return new StoryPlayback(revision.Project, revision.PreviewRoot,
            Path.Combine(revision.PreviewRoot, ".preview-saves"));
    }

    public void Dispose()
    {
        Revision?.Dispose();
        session.Dispose();
    }

    private ReviewRevision RequireRevision() => Revision ?? throw new InvalidOperationException("Откройте запрос для просмотра.");

    private async Task<RepositoryInfo> GetPublicRepositoryAsync(CancellationToken ct)
    {
        if (!session.IsConfigured)
            throw new GitHubException(GitHubError.NotConfigured);
        var origin = await git.GetOriginRepositoryAsync(document.Root, ct);
        var repository = await requests.GetRepositoryAsync(origin, ct);
        if (repository.IsPrivate)
            throw new InvalidOperationException("Для совместной работы нужен публичный репозиторий GitHub.");
        return repository;
    }

    private static GitWorkspaceOptions Options() => new(
        GitHubCredentialHelperPath: Environment.ProcessPath is { } path &&
            string.Equals(Path.GetFileNameWithoutExtension(path), "NovelEngine.Editor", StringComparison.OrdinalIgnoreCase)
            ? path : null);

    private GitWorkspaceOptions CommitOptions()
    {
        var options = Options();
        // A broken or expired Windows credential must not block local Git.
        try
        {
            if (session.GetSignedInUser() is { } account)
                return options with
                {
                    AuthorName = account.Login, AuthorEmail = $"{account.Id}+{account.Login}@users.noreply.github.com"
                };
        }
        catch (GitHubException exception) when (exception.Error == GitHubError.CredentialStoreUnavailable) { }
        return options;
    }
}
