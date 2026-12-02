using NovelEngine.Collaboration.Credentials;
using NovelEngine.Collaboration.GitHub;

namespace NovelEngine.Collaboration.Tests;

public sealed class GitCredentialProtocolTests
{
    [Theory]
    [InlineData("http", "github.com", "owner/project.git")]
    [InlineData("https", "example.test", "owner/project.git")]
    [InlineData("https", "github.com:444", "owner/project.git")]
    [InlineData("https", "github.com", "other/project.git")]
    [InlineData("https", "github.com", "owner/project.git.evil")]
    [InlineData("https", "github.com", "owner/project.git/info/lfs/extra")]
    public void ForeignCredentialContextReceivesNoToken(string protocol, string host, string path)
    {
        var credentials = new CredentialFixture(null);
        Assert.Empty(Respond($"protocol={protocol}\nhost={host}\npath={path}\n\n", credentials));
        Assert.Equal(0, credentials.Reads);
    }

    [Theory]
    [InlineData("owner/project.git")]
    [InlineData("owner/project.git/info/lfs")]
    public void ExactGitHubContextReceivesActiveCredential(string path)
    {
        var response = Respond($"protocol=https\nhost=github.com\npath={path}\n\n", new CredentialFixture(null));
        Assert.Equal("username=x-access-token\npassword=fixture-token\n\n", response);
    }

    [Fact]
    public void ExpiredCredentialReceivesNoToken()
    {
        var response = Respond("protocol=https\nhost=github.com\npath=owner/project.git\n\n",
            new CredentialFixture(DateTimeOffset.UnixEpoch));
        Assert.Empty(response);
    }

    private static string Respond(string input, CredentialFixture credentials)
    {
        using var output = new StringWriter { NewLine = "\n" };
        GitCredentialProtocol.Respond("owner/project.git", new StringReader(input), output, credentials);
        return output.ToString();
    }

    private sealed class CredentialFixture(DateTimeOffset? expiresAt) : IGitHubCredentialStore
    {
        public int Reads { get; private set; }

        public GitHubCredential? Read()
        {
            Reads++;
            return new GitHubCredential("fixture-token", new UserIdentity(7, "author"), expiresAt);
        }

        public void Write(GitHubCredential credential) => throw new NotSupportedException();
        public void Delete() => throw new NotSupportedException();
    }
}
