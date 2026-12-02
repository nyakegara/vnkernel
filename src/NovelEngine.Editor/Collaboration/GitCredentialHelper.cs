using System.Text;
using NovelEngine.Collaboration.Credentials;
using NovelEngine.Collaboration.GitHub;

namespace NovelEngine.Editor.Collaboration;

internal static class GitCredentialHelper
{
    internal static void Run(string[] args)
    {
        if (!OperatingSystem.IsWindows() || args is not ["--repository", var repository, "get"])
            return;

        try
        {
            using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { NewLine = "\n" };
            GitCredentialProtocol.Respond(repository, input, output, new WindowsCredentialStore());
        }
        catch (GitHubException) { }
        catch (IOException) { }
    }

}
