using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using NovelEngine.Collaboration.Credentials;

namespace NovelEngine.Collaboration.GitHub;

public sealed record UserIdentity(long Id, string Login);

public sealed class DeviceAuthorization
{
    private string? deviceCode;

    internal DeviceAuthorization(GitHubSession session, string deviceCode, string userCode, TimeSpan interval, DateTimeOffset expiresAt)
    {
        Session = session;
        this.deviceCode = deviceCode;
        UserCode = userCode;
        Interval = interval;
        ExpiresAt = expiresAt;
    }

    internal GitHubSession Session { get; }
    internal TimeSpan Interval { get; }
    public string UserCode { get; }
    public Uri VerificationUri { get; } = new("https://github.com/login/device");
    public DateTimeOffset ExpiresAt { get; }

    internal string TakeDeviceCode() => Interlocked.Exchange(ref deviceCode, null)
        ?? throw new GitHubException(GitHubError.InvalidAuthorization);
}

public enum GitHubError
{
    NotConfigured,
    SignInRequired,
    SignInDenied,
    SignInExpired,
    InvalidAuthorization,
    InsufficientScope,
    CredentialStoreUnavailable,
    Network,
    Forbidden,
    RateLimited,
    NotFound,
    ValidationFailed,
    HeadChanged,
    BaseChanged,
    MergeUnavailable,
    InvalidResponse,
    UnexpectedStatus
}

public sealed class GitHubException(
    GitHubError error,
    HttpStatusCode? statusCode = null,
    DateTimeOffset? retryAt = null) : InvalidOperationException(MessageFor(error))
{
    public GitHubError Error { get; } = error;
    public HttpStatusCode? StatusCode { get; } = statusCode;
    public DateTimeOffset? RetryAt { get; } = retryAt;

    private static string MessageFor(GitHubError error) => error switch
    {
        GitHubError.NotConfigured => "Подключение GitHub не настроено",
        GitHubError.SignInRequired => "Войдите в GitHub, чтобы продолжить",
        GitHubError.SignInDenied => "Вход в GitHub отклонён",
        GitHubError.SignInExpired => "Время подтверждения входа в GitHub истекло",
        GitHubError.InvalidAuthorization => "Начните вход в GitHub заново",
        GitHubError.InsufficientScope => "Для совместной работы разрешите доступ к публичным репозиториям GitHub",
        GitHubError.CredentialStoreUnavailable => "Учётные данные GitHub недоступны в хранилище Windows",
        GitHubError.Network => "Не удалось связаться с GitHub",
        GitHubError.Forbidden => "Недостаточно прав для действия на GitHub",
        GitHubError.RateLimited => "GitHub временно ограничил число запросов",
        GitHubError.NotFound => "Ресурс GitHub отсутствует или недоступен",
        GitHubError.ValidationFailed => "GitHub отклонил параметры запроса",
        GitHubError.HeadChanged => "Ветка запроса на слияние изменилась. Откройте её для повторного просмотра",
        GitHubError.BaseChanged => "Целевая ветка изменилась. Сравните изменения заново",
        GitHubError.MergeUnavailable => "GitHub сейчас не может объединить этот запрос",
        GitHubError.InvalidResponse => "GitHub вернул некорректный ответ",
        _ => "GitHub не смог выполнить запрос"
    };
}

public sealed class GitHubSession : IDisposable
{
    internal static readonly Uri ApiOrigin = new("https://api.github.com");
    private static readonly Uri DeviceCodeEndpoint = new("https://github.com/login/device/code");
    private static readonly Uri TokenEndpoint = new("https://github.com/login/oauth/access_token");
    private static readonly object CredentialLock = new();
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly string? clientId;
    private readonly IGitHubCredentialStore credentials;
    private readonly HttpClient http;
    private readonly TimeProvider clock;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;

    public GitHubSession(string? clientId, IGitHubCredentialStore credentials) : this(
        clientId, credentials, new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ActivityHeadersPropagator = null
        }, TimeProvider.System, Task.Delay)
    {
    }

    internal GitHubSession(
        string? clientId,
        IGitHubCredentialStore credentials,
        HttpMessageHandler handler,
        TimeProvider clock,
        Func<TimeSpan, CancellationToken, Task> delay)
    {
        this.clientId = string.IsNullOrWhiteSpace(clientId) ? null : clientId.Trim();
        this.credentials = credentials;
        this.clock = clock;
        this.delay = delay;
        http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
    }

    public bool IsConfigured => clientId is not null;

    public UserIdentity? GetSignedInUser() => IsConfigured ? ReadActiveCredential()?.User : null;

    public async Task<DeviceAuthorization> BeginSignInAsync(CancellationToken ct)
    {
        var id = RequireClientId();
        var started = clock.GetUtcNow();
        using var request = OAuthRequest(DeviceCodeEndpoint, new Dictionary<string, string>
        {
            ["client_id"] = id,
            ["scope"] = "public_repo"
        });
        using var response = await SendAsync(request, ct).ConfigureAwait(false);
        EnsureSuccess(response);
        var device = await ReadJsonAsync<DeviceCodeResponse>(response, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(device.DeviceCode) || string.IsNullOrWhiteSpace(device.UserCode) ||
            device.VerificationUri != "https://github.com/login/device" ||
            device.Interval is <= 0 || device.ExpiresIn is <= 0 or > 86400)
            throw new GitHubException(GitHubError.InvalidResponse);
        var expiresAt = started.AddSeconds(device.ExpiresIn);
        if (expiresAt <= clock.GetUtcNow())
            throw new GitHubException(GitHubError.SignInExpired);
        return new DeviceAuthorization(this, device.DeviceCode, device.UserCode, TimeSpan.FromSeconds(device.Interval), expiresAt);
    }

    public async Task<UserIdentity> CompleteSignInAsync(DeviceAuthorization authorization, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(authorization);
        var id = RequireClientId();
        if (authorization.Session != this)
            throw new GitHubException(GitHubError.InvalidAuthorization);

        var deviceCode = authorization.TakeDeviceCode();
        ct.ThrowIfCancellationRequested();
        var remaining = authorization.ExpiresAt - clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
            throw new GitHubException(GitHubError.SignInExpired);

        using var deadline = new CancellationTokenSource(remaining, clock);
        using var pollCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            return await PollAsync(id, deviceCode, authorization, pollCancellation.Token, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new GitHubException(GitHubError.SignInExpired);
        }
    }

    internal async Task<HttpResponseMessage> SendApiAsync(
        HttpMethod method, Uri uri, object? body, CancellationToken ct, bool merging = false)
    {
        ct.ThrowIfCancellationRequested();
        RequireClientId();
        if (!IsApiUri(uri))
            throw new GitHubException(GitHubError.InvalidResponse);
        var credential = ReadActiveCredential() ?? throw new GitHubException(GitHubError.SignInRequired);
        var accessToken = credential.GetAccessToken();
        var response = await SendApiRequestAsync(method, uri, accessToken, body, ct).ConfigureAwait(false);
        try
        {
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                lock (CredentialLock)
                {
                    if (credentials.Read()?.GetAccessToken() == accessToken)
                        credentials.Delete();
                }
            }
            EnsureSuccess(response, merging);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    internal static bool IsApiUri(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        string.Equals(uri.Host, ApiOrigin.Host, StringComparison.OrdinalIgnoreCase) &&
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;

    internal static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct).ConfigureAwait(false)
                ?? throw new GitHubException(GitHubError.InvalidResponse);
        }
        catch (JsonException)
        {
            throw new GitHubException(GitHubError.InvalidResponse);
        }
        catch (InvalidOperationException exception) when (exception is not GitHubException)
        {
            throw new GitHubException(GitHubError.InvalidResponse);
        }
    }

    public void Dispose() => http.Dispose();

    private async Task<UserIdentity> PollAsync(
        string id, string deviceCode, DeviceAuthorization authorization, CancellationToken pollCt, CancellationToken callerCt)
    {
        var interval = authorization.Interval;
        while (true)
        {
            var remaining = authorization.ExpiresAt - clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
                throw new GitHubException(GitHubError.SignInExpired);
            await delay(interval < remaining ? interval : remaining, pollCt).ConfigureAwait(false);
            pollCt.ThrowIfCancellationRequested();
            var started = clock.GetUtcNow();
            if (started >= authorization.ExpiresAt)
                throw new GitHubException(GitHubError.SignInExpired);

            using var request = OAuthRequest(TokenEndpoint, new Dictionary<string, string>
            {
                ["client_id"] = id,
                ["device_code"] = deviceCode,
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code"
            });
            using var response = await SendAsync(request, pollCt).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.BadRequest)
                EnsureSuccess(response);
            var result = await ReadJsonAsync<TokenResponse>(response, pollCt).ConfigureAwait(false);
            pollCt.ThrowIfCancellationRequested();
            switch (result.Error)
            {
                case "authorization_pending":
                    continue;
                case "slow_down":
                    interval = TimeSpan.FromSeconds(Math.Max(interval.TotalSeconds + 5, result.Interval ?? 0));
                    continue;
                case "access_denied":
                    throw new GitHubException(GitHubError.SignInDenied);
                case "expired_token":
                case "token_expired":
                    throw new GitHubException(GitHubError.SignInExpired);
                case "incorrect_client_credentials":
                case "device_flow_disabled":
                    throw new GitHubException(GitHubError.NotConfigured);
                case "incorrect_device_code":
                    throw new GitHubException(GitHubError.InvalidAuthorization);
                case null when response.IsSuccessStatusCode:
                    return await VerifyAndStoreAsync(result, started, callerCt).ConfigureAwait(false);
                default:
                    throw new GitHubException(GitHubError.InvalidResponse, response.StatusCode);
            }
        }
    }

    private async Task<UserIdentity> VerifyAndStoreAsync(TokenResponse token, DateTimeOffset started, CancellationToken ct)
    {
        if (!IsValidToken(token.AccessToken) ||
            !string.Equals(token.TokenType, "bearer", StringComparison.OrdinalIgnoreCase) || token.ExpiresIn is <= 0)
            throw new GitHubException(GitHubError.InvalidResponse);
        DateTimeOffset? expiresAt = token.ExpiresIn is int seconds ? started.AddSeconds(seconds) : null;
        using var response = await SendApiRequestAsync(HttpMethod.Get, new Uri(ApiOrigin, "/user"), token.AccessToken!, null, ct).ConfigureAwait(false);
        EnsureSuccess(response);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new GitHubException(GitHubError.InvalidResponse);
        var identity = await ReadJsonAsync<UserIdentity>(response, ct).ConfigureAwait(false);
        if (identity.Id <= 0 || string.IsNullOrWhiteSpace(identity.Login))
            throw new GitHubException(GitHubError.InvalidResponse);

        var granted = response.Headers.TryGetValues("X-OAuth-Scopes", out var scopes)
            ? HasPublicRepo(string.Join(",", scopes))
            : HasPublicRepo(token.Scope);
        if (!granted)
            throw new GitHubException(GitHubError.InsufficientScope);

        lock (CredentialLock)
        {
            ct.ThrowIfCancellationRequested();
            if (expiresAt <= clock.GetUtcNow())
                throw new GitHubException(GitHubError.SignInRequired);
            credentials.Write(new GitHubCredential(token.AccessToken!, identity, expiresAt));
        }
        return identity;
    }

    private static bool HasPublicRepo(string? scope) =>
        scope?.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains("public_repo", StringComparer.Ordinal) == true;

    private static bool IsValidToken(string? token) =>
        !string.IsNullOrEmpty(token) && token.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');

    private GitHubCredential? ReadActiveCredential()
    {
        lock (CredentialLock)
        {
            var credential = credentials.Read();
            if (credential is null)
                return null;
            if (credential.ExpiresAt <= clock.GetUtcNow() || !IsValidToken(credential.GetAccessToken()))
            {
                credentials.Delete();
                return null;
            }
            return credential;
        }
    }

    private string RequireClientId() => clientId ?? throw new GitHubException(GitHubError.NotConfigured);

    private static HttpRequestMessage OAuthRequest(Uri uri, Dictionary<string, string> fields)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new FormUrlEncodedContent(fields) };
        request.Headers.Accept.ParseAdd("application/json");
        return request;
    }

    private async Task<HttpResponseMessage> SendApiRequestAsync(
        HttpMethod method, Uri uri, string token, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("X-GitHub-Api-Version", "2026-03-10");
        if (body is not null)
            request.Content = JsonContent.Create(body, options: JsonOptions);
        return await SendAsync(request, ct).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        request.Headers.UserAgent.ParseAdd("NovelEngine");
        try
        {
            return await http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException)
        {
            throw new GitHubException(GitHubError.Network);
        }
    }

    private void EnsureSuccess(HttpResponseMessage response, bool merging = false)
    {
        if (response.IsSuccessStatusCode)
            return;

        var status = response.StatusCode;
        var retry = response.Headers.RetryAfter;
        var exhausted = response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.Contains("0");
        if (status == HttpStatusCode.TooManyRequests || status == HttpStatusCode.Forbidden && (retry is not null || exhausted))
        {
            var retryAt = retry?.Date;
            if (retry?.Delta is TimeSpan delta)
                retryAt = clock.GetUtcNow() + delta;
            else if (retryAt is null && exhausted && response.Headers.TryGetValues("X-RateLimit-Reset", out var reset) &&
                long.TryParse(reset.FirstOrDefault(), out var seconds) && seconds is >= 0 and <= 253402300799)
                retryAt = DateTimeOffset.FromUnixTimeSeconds(seconds);
            throw new GitHubException(GitHubError.RateLimited, status, retryAt);
        }

        var error = status switch
        {
            HttpStatusCode.Unauthorized => GitHubError.SignInRequired,
            HttpStatusCode.Forbidden => GitHubError.Forbidden,
            HttpStatusCode.NotFound or HttpStatusCode.Gone => GitHubError.NotFound,
            HttpStatusCode.Conflict when merging => GitHubError.HeadChanged,
            HttpStatusCode.MethodNotAllowed when merging => GitHubError.MergeUnavailable,
            HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity => GitHubError.ValidationFailed,
            _ => GitHubError.UnexpectedStatus
        };
        throw new GitHubException(error, status);
    }

    private sealed record DeviceCodeResponse(string DeviceCode, string UserCode, string VerificationUri, int Interval, int ExpiresIn);

    private sealed record TokenResponse(string? AccessToken, string? TokenType, string? Scope, int? ExpiresIn, string? Error, int? Interval);
}
