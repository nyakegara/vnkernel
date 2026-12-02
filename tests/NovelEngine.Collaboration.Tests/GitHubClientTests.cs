using System.Net;
using System.Text;
using System.Text.Json;
using NovelEngine.Collaboration.Credentials;
using NovelEngine.Collaboration.Git;
using NovelEngine.Collaboration.GitHub;

namespace NovelEngine.Collaboration.Tests;

public sealed class GitHubClientTests
{
    private const string Token = "fixture-secret-token";
    private const string DeviceCode = "fixture-secret-device-code";
    private const string Head = "abcd1234abcd1234abcd1234abcd1234abcd1234";
    private const string Base = "0123012301230123012301230123012301230123";
    private static readonly RepositoryId Repository = new("owner", "novel");
    private static readonly UserIdentity User = new(7, "writer");

    [Fact]
    public async Task DeviceFlowHonorsPollIntervalAndSlowDown()
    {
        var fixture = new Fixture();
        fixture.Enqueue(HttpMethod.Post, "https://github.com/login/device/code", DeviceResponse(), request =>
        {
            Assert.Equal("application/json", request.Headers.Accept.Single().MediaType);
            Assert.Equal("client_id=client&scope=public_repo", ReadBody(request));
        });
        foreach (var (time, response) in new[]
        {
            (2, Json("""{"error":"authorization_pending"}""")),
            (4, Json("""{"error":"slow_down","interval":9}""")),
            (13, TokenResponse())
        })
        {
            fixture.Enqueue(HttpMethod.Post, "https://github.com/login/oauth/access_token", response, request =>
            {
                Assert.Equal(DateTimeOffset.UnixEpoch.AddSeconds(time), fixture.Clock.GetUtcNow());
                Assert.Equal($"client_id=client&device_code={DeviceCode}&grant_type=urn%3Aietf%3Aparams%3Aoauth%3Agrant-type%3Adevice_code", ReadBody(request));
            });
        }
        fixture.Enqueue(HttpMethod.Get, "https://api.github.com/user", Json("""{"id":7,"login":"writer"}"""), AssertApiHeaders);
        using var session = fixture.Session();

        var authorization = await session.BeginSignInAsync(default);
        Assert.Equal("ABCD-1234", authorization.UserCode);
        Assert.Equal(new Uri("https://github.com/login/device"), authorization.VerificationUri);
        var identity = await session.CompleteSignInAsync(authorization, default);

        Assert.Equal(User, identity);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddSeconds(73), fixture.Store.Read()!.ExpiresAt);
        fixture.VerifyComplete();
    }

    [Theory]
    [InlineData("access_denied", GitHubError.SignInDenied)]
    [InlineData("expired_token", GitHubError.SignInExpired)]
    [InlineData("token_expired", GitHubError.SignInExpired)]
    [InlineData(null, GitHubError.SignInExpired)]
    public async Task DeniedOrExpiredLoginLeavesNoCredential(string? error, GitHubError expected)
    {
        var fixture = new Fixture();
        fixture.Enqueue(HttpMethod.Post, "https://github.com/login/device/code", DeviceResponse(error is null ? 1 : 90));
        if (error is not null)
            fixture.Enqueue(HttpMethod.Post, "https://github.com/login/oauth/access_token", Json($$"""{"error":"{{error}}"}"""));
        using var session = fixture.Session();
        var authorization = await session.BeginSignInAsync(default);

        var exception = await Assert.ThrowsAsync<GitHubException>(() => session.CompleteSignInAsync(authorization, default));
        Assert.Equal(expected, exception.Error);
        Assert.Null(fixture.Store.Read());
        fixture.VerifyComplete();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExpiredOrRevokedTokenRequiresSignInAgain(bool alreadyExpired)
    {
        var fixture = new Fixture();
        fixture.Store.Write(new GitHubCredential(Token, User, alreadyExpired ? DateTimeOffset.UnixEpoch : null));
        if (!alreadyExpired)
            fixture.Enqueue(HttpMethod.Get, "https://api.github.com/repos/owner/novel/pulls/3", Json("{}", HttpStatusCode.Unauthorized), AssertApiHeaders);
        using var session = fixture.Session();

        var exception = await Assert.ThrowsAsync<GitHubException>(() => new PullRequestClient(session).GetAsync(Repository, 3, default));

        Assert.Equal(GitHubError.SignInRequired, exception.Error);
        Assert.Null(session.GetSignedInUser());
        Assert.Null(fixture.Store.Read());
        fixture.VerifyComplete();
    }

    [Fact]
    public async Task PullRequestsFollowPagination()
    {
        var fixture = new Fixture();
        fixture.SignIn();
        var first = Json($"[{PullRequest(3)}]");
        first.Headers.TryAddWithoutValidation("Link", "<https://api.github.com/repos/owner/novel/pulls?page=2>; rel=\"next\", <https://api.github.com/repos/owner/novel/pulls?page=3>; rel=\"last\"");
        fixture.Enqueue(HttpMethod.Get, "https://api.github.com/repos/owner/novel/pulls?state=open&per_page=100", first, AssertApiHeaders);
        fixture.Enqueue(HttpMethod.Get, "https://api.github.com/repos/owner/novel/pulls?page=2", Json($"[{PullRequest(4)}]"), AssertApiHeaders);
        using var session = fixture.Session();

        var result = await new PullRequestClient(session).ListAsync(Repository, default);

        Assert.Equal(new[] { 3, 4 }, result.Select(pr => pr.Number));
        Assert.Equal(new CommitId(Base), result[0].BaseSha);
        Assert.Equal(new CommitId(Head), result[0].HeadSha);
        Assert.Null(result[0].Mergeable);
        fixture.VerifyComplete();
    }

    [Theory]
    [InlineData("https://example.test/repos/owner/novel/pulls?page=2")]
    [InlineData("https://api.github.com:444/repos/owner/novel/pulls?page=2")]
    [InlineData("https://api.github.com/repos/owner/novel/pulls?state=open&per_page=100")]
    public async Task PaginationRejectsForeignOrRepeatedLinks(string next)
    {
        var fixture = new Fixture();
        fixture.SignIn();
        var first = Json("[]");
        first.Headers.TryAddWithoutValidation("Link", $"<{next}>; rel=\"next\"");
        fixture.Enqueue(HttpMethod.Get, "https://api.github.com/repos/owner/novel/pulls?state=open&per_page=100", first, AssertApiHeaders);
        using var session = fixture.Session();

        var exception = await Assert.ThrowsAsync<GitHubException>(() => new PullRequestClient(session).ListAsync(Repository, default));

        Assert.Equal(GitHubError.InvalidResponse, exception.Error);
        fixture.VerifyComplete();
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, null)]
    [InlineData(HttpStatusCode.Conflict, GitHubError.HeadChanged)]
    [InlineData(HttpStatusCode.MethodNotAllowed, GitHubError.MergeUnavailable)]
    public async Task MergePassesReviewedHeadSha(HttpStatusCode status, GitHubError? failure)
    {
        var fixture = new Fixture();
        fixture.SignIn();
        fixture.Enqueue(HttpMethod.Put, "https://api.github.com/repos/owner/novel/pulls/3/merge",
            Json($$"""{"sha":"{{Base}}","merged":true,"message":"Pull Request successfully merged"}""", status), request =>
            {
                AssertApiHeaders(request);
                using var payload = JsonDocument.Parse(ReadBody(request));
                Assert.Equal(Head, payload.RootElement.GetProperty("sha").GetString());
            });
        using var session = fixture.Session();
        var client = new PullRequestClient(session);

        if (failure is null)
            Assert.Equal(new MergeResult(true, new CommitId(Base)), await client.MergeAsync(Repository, 3, new CommitId(Head), default));
        else
            Assert.Equal(failure, (await Assert.ThrowsAsync<GitHubException>(() => client.MergeAsync(Repository, 3, new CommitId(Head), default))).Error);
        fixture.VerifyComplete();
    }

    [Fact]
    public async Task LogsNeverContainCredentials()
    {
        var fixture = new Fixture();
        fixture.SignIn();
        fixture.Enqueue(HttpMethod.Get, "https://api.github.com/repos/owner/novel/pulls/3",
            Json($$"""{"message":"{{Token}} {{DeviceCode}}"}""", HttpStatusCode.Forbidden), AssertApiHeaders);
        using var session = fixture.Session();

        var failure = await Assert.ThrowsAsync<GitHubException>(() => new PullRequestClient(session).GetAsync(Repository, 3, default));

        Assert.Equal(GitHubError.Forbidden, failure.Error);
        Assert.DoesNotContain(Token, failure.ToString());
        Assert.DoesNotContain(DeviceCode, failure.ToString());
        Assert.DoesNotContain(Token, fixture.Store.Read()!.ToString());
        Assert.DoesNotContain(Token, JsonSerializer.Serialize(fixture.Store.Read()));
        Assert.Equal(User, session.GetSignedInUser());
        fixture.VerifyComplete();
    }

    [Fact]
    public async Task MissingClientIdReturnsSetupStatusWithoutHttp()
    {
        var fixture = new Fixture();
        fixture.SignIn();
        using var session = fixture.Session(clientId: null);
        var exception = await Assert.ThrowsAsync<GitHubException>(() => session.BeginSignInAsync(default));
        Assert.Equal(GitHubError.NotConfigured, exception.Error);
        Assert.Equal("Подключение GitHub не настроено", exception.Message);
        Assert.Null(session.GetSignedInUser());
        var remoteException = await Assert.ThrowsAsync<GitHubException>(() => new PullRequestClient(session).ListAsync(Repository, default));
        Assert.Equal(GitHubError.NotConfigured, remoteException.Error);
        Assert.NotNull(fixture.Store.Read());
        fixture.VerifyComplete();
    }

    [Fact]
    public async Task CancelledDeviceFlowCannotReuseAuthorization()
    {
        var fixture = new Fixture();
        fixture.Enqueue(HttpMethod.Post, "https://github.com/login/device/code", DeviceResponse());
        using var session = fixture.Session();
        using var cancellation = new CancellationTokenSource();
        var authorization = await session.BeginSignInAsync(default);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.CompleteSignInAsync(authorization, cancellation.Token));

        var exception = await Assert.ThrowsAsync<GitHubException>(() => session.CompleteSignInAsync(authorization, default));

        Assert.Equal(GitHubError.InvalidAuthorization, exception.Error);
        Assert.Null(fixture.Store.Read());
        fixture.VerifyComplete();
    }

    [Fact]
    public async Task RateLimitedResponseRetainsCredentialAndExposesRetryTime()
    {
        var fixture = new Fixture();
        fixture.SignIn();
        var response = Json("{}", HttpStatusCode.Forbidden);
        response.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0");
        response.Headers.TryAddWithoutValidation("X-RateLimit-Reset", "30");
        fixture.Enqueue(HttpMethod.Get, "https://api.github.com/repos/owner/novel/pulls/3", response, AssertApiHeaders);
        using var session = fixture.Session();

        var exception = await Assert.ThrowsAsync<GitHubException>(() => new PullRequestClient(session).GetAsync(Repository, 3, default));

        Assert.Equal(GitHubError.RateLimited, exception.Error);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddSeconds(30), exception.RetryAt);
        Assert.Equal(User, session.GetSignedInUser());
        fixture.VerifyComplete();
    }

    [Fact]
    public async Task FailedNewSignInPreservesPreviousCredential()
    {
        var fixture = new Fixture();
        fixture.SignIn();
        fixture.Enqueue(HttpMethod.Post, "https://github.com/login/device/code", DeviceResponse());
        fixture.Enqueue(HttpMethod.Post, "https://github.com/login/oauth/access_token", Json("""{"access_token":"other-secret","token_type":"bearer","scope":""}"""));
        fixture.Enqueue(HttpMethod.Get, "https://api.github.com/user", Json("""{"id":8,"login":"other"}"""));
        using var session = fixture.Session();
        var authorization = await session.BeginSignInAsync(default);
        Assert.DoesNotContain(DeviceCode, authorization.ToString());

        var exception = await Assert.ThrowsAsync<GitHubException>(() => session.CompleteSignInAsync(authorization, default));

        Assert.Equal(GitHubError.InsufficientScope, exception.Error);
        Assert.Equal(User, session.GetSignedInUser());
        fixture.VerifyComplete();
    }

    [Fact]
    public async Task RepositoryAndCommentsUseTheRepositoryDefaultAndIssueRoutes()
    {
        var fixture = new Fixture();
        fixture.SignIn();
        fixture.Enqueue(HttpMethod.Get, "https://api.github.com/repos/owner/novel",
            Json("""{"default_branch":"trunk","private":false}"""), AssertApiHeaders);
        fixture.Enqueue(HttpMethod.Post, "https://api.github.com/repos/owner/novel/pulls",
            Json(PullRequest(3), HttpStatusCode.Created), request =>
            {
                using var body = JsonDocument.Parse(ReadBody(request));
                Assert.Equal("trunk", body.RootElement.GetProperty("base").GetString());
                Assert.Equal("writer/chapter", body.RootElement.GetProperty("head").GetString());
            });
        var comments = Json("[]");
        comments.Headers.TryAddWithoutValidation("Link", "</repos/owner/novel/issues/3/comments?page=2>; rel=\"next\"");
        fixture.Enqueue(HttpMethod.Get, "https://api.github.com/repos/owner/novel/issues/3/comments?per_page=100", comments);
        fixture.Enqueue(HttpMethod.Get, "https://api.github.com/repos/owner/novel/issues/3/comments?page=2",
            Json("""[{"id":11,"body":"Comment","user":{"id":7,"login":"writer"},"created_at":"2026-03-01T10:00:00Z"}]"""));
        fixture.Enqueue(HttpMethod.Post, "https://api.github.com/repos/owner/novel/issues/3/comments",
            Json("{}", HttpStatusCode.Created), request =>
            {
                using var body = JsonDocument.Parse(ReadBody(request));
                Assert.Equal("Reply", body.RootElement.GetProperty("body").GetString());
            });
        using var session = fixture.Session();
        var client = new PullRequestClient(session);

        var repository = await client.GetRepositoryAsync(Repository, default);
        var created = await client.CreateAsync(Repository, "writer/chapter", repository.DefaultBranch, "Title", "Body", default);
        var comment = Assert.Single(await client.ListCommentsAsync(Repository, created.Number, default));
        await client.AddCommentAsync(Repository, created.Number, "Reply", default);

        Assert.Equal("trunk", created.BaseBranch);
        Assert.Equal("writer", created.Author?.Login);
        Assert.Equal(User, comment.Author);
        Assert.Equal("Comment", comment.Body);
        fixture.VerifyComplete();
    }

    [Fact]
    public async Task UnexpectedIdentityStatusDoesNotPersistCredential()
    {
        var fixture = new Fixture();
        fixture.Enqueue(HttpMethod.Post, "https://github.com/login/device/code", DeviceResponse());
        fixture.Enqueue(HttpMethod.Post, "https://github.com/login/oauth/access_token", TokenResponse());
        fixture.Enqueue(HttpMethod.Get, "https://api.github.com/user",
            Json("""{"id":7,"login":"writer"}""", HttpStatusCode.Accepted));
        using var session = fixture.Session();
        var authorization = await session.BeginSignInAsync(default);

        var failure = await Assert.ThrowsAsync<GitHubException>(() => session.CompleteSignInAsync(authorization, default));
        Assert.Equal(GitHubError.InvalidResponse, failure.Error);
        Assert.Null(fixture.Store.Read());
        fixture.VerifyComplete();
    }

    [Theory]
    [InlineData(3, false)]
    [InlineData(4, true)]
    public async Task PullRequestDetailRequiresMatchingNumberAndMergeState(int number, bool includeMerged)
    {
        var fixture = new Fixture();
        fixture.SignIn();
        var content = PullRequest(number).TrimEnd();
        if (includeMerged)
            content = content[..^1] + ",\"merged\":false}";
        fixture.Enqueue(HttpMethod.Get, "https://api.github.com/repos/owner/novel/pulls/3", Json(content));
        using var session = fixture.Session();

        var failure = await Assert.ThrowsAsync<GitHubException>(() => new PullRequestClient(session).GetAsync(Repository, 3, default));
        Assert.Equal(GitHubError.InvalidResponse, failure.Error);
        fixture.VerifyComplete();
    }

    [Fact]
    public async Task CommentAcceptedWithoutCreationIsNotReportedAsPublished()
    {
        var fixture = new Fixture();
        fixture.SignIn();
        fixture.Enqueue(HttpMethod.Post, "https://api.github.com/repos/owner/novel/issues/3/comments",
            Json("{}", HttpStatusCode.Accepted));
        using var session = fixture.Session();

        var failure = await Assert.ThrowsAsync<GitHubException>(
            () => new PullRequestClient(session).AddCommentAsync(Repository, 3, "Reply", default));
        Assert.Equal(GitHubError.InvalidResponse, failure.Error);
        fixture.VerifyComplete();
    }

    private static string PullRequest(int number) => $$"""
        {"number":{{number}},"title":"Title","body":"Body","user":{"id":7,"login":"writer"},"base":{"ref":"trunk","sha":"{{Base}}"},"head":{"ref":"writer/chapter","sha":"{{Head}}"},"state":"open"}
        """;

    private static HttpResponseMessage DeviceResponse(int expires = 90) => Json($$"""
        {"device_code":"{{DeviceCode}}","user_code":"ABCD-1234","verification_uri":"https://github.com/login/device","interval":2,"expires_in":{{expires}}}
        """);

    private static HttpResponseMessage TokenResponse() => Json($$"""
        {"access_token":"{{Token}}","token_type":"bearer","scope":"public_repo","expires_in":60}
        """);

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private static string ReadBody(HttpRequestMessage request) => request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();

    private static void AssertApiHeaders(HttpRequestMessage request)
    {
        Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
        Assert.Equal(Token, request.Headers.Authorization?.Parameter);
        Assert.Equal("application/vnd.github+json", request.Headers.Accept.Single().MediaType);
        Assert.Equal("2026-03-10", Assert.Single(request.Headers.GetValues("X-GitHub-Api-Version")));
        Assert.NotEmpty(request.Headers.UserAgent);
    }

    private sealed class Fixture : HttpMessageHandler
    {
        private readonly Queue<(HttpMethod Method, string Uri, HttpResponseMessage Response, Action<HttpRequestMessage>? Check)> requests = new();
        internal readonly MemoryStore Store = new();
        internal readonly Clock Clock = new();

        internal GitHubSession Session(string? clientId = "client") => new(clientId, Store, this, Clock, Advance);

        internal void SignIn() => Store.Write(new GitHubCredential(Token, User, null));

        internal void VerifyComplete() => Assert.Empty(requests);

        internal void Enqueue(HttpMethod method, string uri, HttpResponseMessage response, Action<HttpRequestMessage>? check = null) =>
            requests.Enqueue((method, uri, response, check));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.NotEmpty(requests);
            var expected = requests.Dequeue();
            Assert.Equal(expected.Method, request.Method);
            Assert.Equal(expected.Uri, request.RequestUri!.AbsoluteUri);
            expected.Check?.Invoke(request);
            return Task.FromResult(expected.Response);
        }

        private Task Advance(TimeSpan delay, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Clock.Advance(delay);
            return Task.CompletedTask;
        }
    }

    private sealed class MemoryStore : IGitHubCredentialStore
    {
        private GitHubCredential? credential;
        public GitHubCredential? Read() => credential;
        public void Write(GitHubCredential value) => credential = value;
        public void Delete() => credential = null;
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => now;
        internal void Advance(TimeSpan delay) => now += delay;
    }
}
