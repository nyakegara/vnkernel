using System.Net;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using NovelEngine.Collaboration.Git;

namespace NovelEngine.Collaboration.GitHub;

public sealed record RepositoryId(string Owner, string Name);

public sealed record RepositoryInfo(RepositoryId Id, string DefaultBranch, bool IsPrivate);

public sealed record PullRequestInfo(
    int Number,
    string Title,
    string? Body,
    UserIdentity? Author,
    string BaseBranch,
    CommitId BaseSha,
    CommitId HeadSha,
    string State,
    bool? Mergeable,
    bool Merged);

public sealed record PullRequestComment(long Id, string Body, UserIdentity? Author, DateTimeOffset CreatedAt);

public sealed record MergeResult(bool Merged, CommitId? Sha);

public sealed partial class PullRequestClient(GitHubSession session)
{
    public async Task<RepositoryInfo> GetRepositoryAsync(RepositoryId repo, CancellationToken ct)
    {
        using var response = await session.SendApiAsync(HttpMethod.Get, RepositoryUri(repo), null, ct).ConfigureAwait(false);
        var result = await GitHubSession.ReadJsonAsync<RepositoryResponse>(response, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(result.DefaultBranch) || result.IsPrivate is null)
            throw new GitHubException(GitHubError.InvalidResponse);
        return new RepositoryInfo(repo, result.DefaultBranch, result.IsPrivate.Value);
    }

    public async Task<PullRequestInfo> CreateAsync(
        RepositoryId repo, string head, string baseBranch, string title, string body, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(head);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseBranch);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        using var response = await session.SendApiAsync(HttpMethod.Post, RepositoryUri(repo, "/pulls"),
            new { head, @base = baseBranch, title, body }, ct).ConfigureAwait(false);
        return MapPullRequest(await GitHubSession.ReadJsonAsync<PullRequestResponse>(response, ct).ConfigureAwait(false));
    }

    public Task<IReadOnlyList<PullRequestInfo>> ListAsync(RepositoryId repo, CancellationToken ct) =>
        ListPagesAsync<PullRequestResponse, PullRequestInfo>(
            RepositoryUri(repo, "/pulls?state=open&per_page=100"), MapPullRequest, ct);

    public async Task<PullRequestInfo> GetAsync(RepositoryId repo, int number, CancellationToken ct)
    {
        using var response = await session.SendApiAsync(HttpMethod.Get,
            RepositoryUri(repo, $"/pulls/{Number(number)}"), null, ct).ConfigureAwait(false);
        var result = await GitHubSession.ReadJsonAsync<PullRequestResponse>(response, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK || result.Number != number || result.Merged is null)
            throw new GitHubException(GitHubError.InvalidResponse);
        return MapPullRequest(result);
    }

    public Task<IReadOnlyList<PullRequestComment>> ListCommentsAsync(RepositoryId repo, int number, CancellationToken ct) =>
        ListPagesAsync<CommentResponse, PullRequestComment>(
            RepositoryUri(repo, $"/issues/{Number(number)}/comments?per_page=100"), MapComment, ct);

    public async Task AddCommentAsync(RepositoryId repo, int number, string body, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(body);
        using var response = await session.SendApiAsync(HttpMethod.Post,
            RepositoryUri(repo, $"/issues/{Number(number)}/comments"), new { body }, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Created)
            throw new GitHubException(GitHubError.InvalidResponse);
    }

    public async Task<MergeResult> MergeAsync(RepositoryId repo, int number, CommitId expectedHead, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(expectedHead);
        if (!IsCommitSha(expectedHead.Sha))
            throw new ArgumentException("Ожидается полный SHA просмотренного коммита.", nameof(expectedHead));
        using var response = await session.SendApiAsync(HttpMethod.Put,
            RepositoryUri(repo, $"/pulls/{Number(number)}/merge"), new { sha = expectedHead.Sha }, ct, merging: true).ConfigureAwait(false);
        var result = await GitHubSession.ReadJsonAsync<MergeResponse>(response, ct).ConfigureAwait(false);
        if (result.Merged is null || result.Merged.Value && !IsCommitSha(result.Sha))
            throw new GitHubException(GitHubError.InvalidResponse);
        return new MergeResult(result.Merged.Value, result.Merged.Value ? new CommitId(result.Sha!) : null);
    }

    private async Task<IReadOnlyList<TResult>> ListPagesAsync<TResponse, TResult>(
        Uri first, Func<TResponse, TResult> map, CancellationToken ct)
    {
        var visited = new HashSet<Uri>();
        var results = new List<TResult>();
        for (Uri? page = first; page is not null;)
        {
            if (!visited.Add(page))
                throw new GitHubException(GitHubError.InvalidResponse);
            using var response = await session.SendApiAsync(HttpMethod.Get, page, null, ct).ConfigureAwait(false);
            var entries = await GitHubSession.ReadJsonAsync<TResponse[]>(response, ct).ConfigureAwait(false);
            results.AddRange(entries.Select(map));
            page = NextPage(response, page);
        }
        return results.AsReadOnly();
    }

    private static Uri? NextPage(HttpResponseMessage response, Uri page)
    {
        if (!response.Headers.TryGetValues("Link", out var headers))
            return null;

        Uri? next = null;
        foreach (var header in headers)
        {
            foreach (Match link in LinkPattern().Matches(header))
            {
                if (!NextRelationPattern().IsMatch(link.Groups["parameters"].Value))
                    continue;
                if (next is not null ||
                    !Uri.TryCreate(page, link.Groups["target"].Value, out next) ||
                    !GitHubSession.IsApiUri(next))
                    throw new GitHubException(GitHubError.InvalidResponse);
            }
        }
        return next;
    }

    [GeneratedRegex(@"<(?<target>[^<>]+)>(?<parameters>[^<>]*)")]
    private static partial Regex LinkPattern();

    [GeneratedRegex(@"(?:^|;)\s*rel\s*=\s*(?:""[^""]*\bnext\b[^""]*""|next\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NextRelationPattern();

    private static Uri RepositoryUri(RepositoryId repo, string suffix = "")
    {
        ArgumentNullException.ThrowIfNull(repo);
        if (!IsRepositoryPart(repo.Owner) || !IsRepositoryPart(repo.Name))
            throw new ArgumentException("Ожидается владелец и имя репозитория GitHub.", nameof(repo));
        return new Uri(GitHubSession.ApiOrigin, $"/repos/{repo.Owner}/{repo.Name}{suffix}");
    }

    private static bool IsRepositoryPart(string? value) =>
        !string.IsNullOrEmpty(value) && value is not "." and not ".." &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');

    private static int Number(int number)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(number);
        return number;
    }

    private static bool IsCommitSha(string? value) =>
        value is { Length: 40 or 64 } && value.All(char.IsAsciiHexDigit);

    private static PullRequestInfo MapPullRequest(PullRequestResponse result)
    {
        if (result is null || result.Number <= 0 || result.Title is null ||
            result.State is not ("open" or "closed") || string.IsNullOrWhiteSpace(result.Base?.Ref) ||
            !IsCommitSha(result.Base.Sha) || !IsCommitSha(result.Head?.Sha))
            throw new GitHubException(GitHubError.InvalidResponse);
        return new PullRequestInfo(result.Number, result.Title, result.Body, result.User, result.Base.Ref,
            new CommitId(result.Base.Sha!), new CommitId(result.Head!.Sha!), result.State, result.Mergeable, result.Merged ?? false);
    }

    private static PullRequestComment MapComment(CommentResponse result)
    {
        if (result is null || result.Id <= 0 || result.Body is null || result.CreatedAt == default)
            throw new GitHubException(GitHubError.InvalidResponse);
        return new PullRequestComment(result.Id, result.Body, result.User, result.CreatedAt);
    }

    private sealed record RepositoryResponse(string? DefaultBranch, [property: JsonPropertyName("private")] bool? IsPrivate);

    private sealed record PullRequestResponse(
        int Number, string? Title, string? Body, UserIdentity? User, BranchResponse? Base,
        BranchResponse? Head, string? State, bool? Mergeable, bool? Merged);

    private sealed record BranchResponse(string? Ref, string? Sha);

    private sealed record CommentResponse(long Id, string? Body, UserIdentity? User, DateTimeOffset CreatedAt);

    private sealed record MergeResponse(bool? Merged, string? Sha);
}
