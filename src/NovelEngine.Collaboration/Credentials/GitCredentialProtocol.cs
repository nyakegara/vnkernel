using System.Text.RegularExpressions;

namespace NovelEngine.Collaboration.Credentials;

public static partial class GitCredentialProtocol
{
    public static void Respond(string repository, TextReader input, TextWriter output, IGitHubCredentialStore credentials)
    {
        if (!RepositoryPath().IsMatch(repository))
            return;

        var context = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; ; index++)
        {
            var line = input.ReadLine();
            if (line is null or "")
                break;
            if (index >= 32 || line.Length > 4096)
                return;
            var separator = line.IndexOf('=');
            if (separator <= 0)
                return;
            var key = line[..separator];
            if (key == "url" || key is ("protocol" or "host" or "path") && !context.TryAdd(key, line[(separator + 1)..]))
                return;
        }

        if (context.GetValueOrDefault("protocol") != "https" ||
            context.GetValueOrDefault("host") != "github.com" ||
            !IsExpectedPath(repository, context.GetValueOrDefault("path")))
            return;

        if (credentials.Read() is not { } found || found.ExpiresAt is { } expires && expires <= DateTimeOffset.UtcNow)
            return;
        var token = found.GetAccessToken();
        if (string.IsNullOrEmpty(token) || token.Any(character => char.IsControl(character) || char.IsWhiteSpace(character)))
            return;

        output.WriteLine("username=x-access-token");
        output.WriteLine("password=" + token);
        output.WriteLine();
    }

    private static bool IsExpectedPath(string expected, string? actual) =>
        actual == expected || actual == expected + "/info/lfs";

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9-]*/[A-Za-z0-9_.-]+\.git\z", RegexOptions.CultureInvariant)]
    private static partial Regex RepositoryPath();
}
