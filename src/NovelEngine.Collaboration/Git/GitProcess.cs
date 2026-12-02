using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace NovelEngine.Collaboration.Git;

internal sealed class GitProcess(GitWorkspaceOptions options)
{
    private readonly string? git = FindTool(options.GitPath, "git");
    private readonly string? lfs = FindTool(options.GitLfsPath, "git-lfs");

    internal string? LfsPath => lfs;

    internal async Task<GitResult> ReadLocalConfigAsync(string configPath, CancellationToken ct)
    {
        var executable = RequireGit();
        return await RunAsync(executable, Path.GetDirectoryName(executable)!,
            ["config", "--file", configPath, "--no-includes", "--null", "--list"], [], ct);
    }

    internal Task<GitResult> RunGitAsync(
        string directory, IReadOnlyList<string> arguments, IReadOnlyList<string> settings, CancellationToken ct,
        string? input = null, string? indexPath = null, string? objectDirectory = null) =>
        RunAsync(RequireGit(), directory, arguments, settings, ct, input, bindRepository: true, indexPath, objectDirectory);

    internal Task<GitResult> RunLfsAsync(
        string directory, IReadOnlyList<string> arguments, IReadOnlyList<string> settings, CancellationToken ct) =>
        RunAsync(lfs ?? throw ToolUnavailable(GitToolState.LfsUnavailable), directory, arguments, settings, ct,
            bindRepository: true);

    internal string RequireGit() => git ?? throw ToolUnavailable(GitToolState.GitUnavailable);

    internal static GitWorkspaceException ToolUnavailable(GitToolState state) => new(
        state == GitToolState.GitUnavailable
            ? "Git недоступен. Укажите путь к исполняемому файлу Git в настройках."
            : "Git LFS недоступен. Укажите путь к исполняемому файлу Git LFS в настройках.",
        state);

    internal static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private async Task<GitResult> RunAsync(string executable, string directory, IReadOnlyList<string> arguments,
        IReadOnlyList<string> settings, CancellationToken ct, string? input = null, bool bindRepository = false,
        string? indexPath = null, string? objectDirectory = null)
    {
        ct.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var key in info.Environment.Keys.Where(key =>
                     key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)
                     || key.StartsWith("GCM_", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(key);
        info.Environment.Remove("SSH_ASKPASS");
        info.Environment.Remove("SSH_ASKPASS_REQUIRE");
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        info.Environment["GIT_ATTR_NOSYSTEM"] = "1";
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        info.Environment["GIT_LFS_SKIP_SMUDGE"] = "1";
        info.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        if (bindRepository)
        {
            info.Environment["GIT_DIR"] = Path.Combine(directory, ".git");
            info.Environment["GIT_WORK_TREE"] = directory;
        }
        if (indexPath is not null)
            info.Environment["GIT_INDEX_FILE"] = indexPath;
        if (objectDirectory is not null)
            info.Environment["GIT_OBJECT_DIRECTORY"] = objectDirectory;
        // Child Git commands opened by LFS must inherit the same executable and configuration.
        info.Environment["PATH"] = Path.GetDirectoryName(RequireGit()) + Path.PathSeparator
            + Environment.GetEnvironmentVariable("PATH");
        info.Environment["GIT_CONFIG_COUNT"] = settings.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        for (var index = 0; index < settings.Count; index++)
        {
            var assignment = settings[index];
            var separator = assignment.IndexOf('=');
            info.Environment["GIT_CONFIG_KEY_" + index] = assignment[..separator];
            info.Environment["GIT_CONFIG_VALUE_" + index] = assignment[(separator + 1)..];
        }
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = info };
        try
        {
            process.Start();
        }
        catch (Win32Exception)
        {
            throw ToolUnavailable(executable == git ? GitToolState.GitUnavailable : GitToolState.LfsUnavailable);
        }
        var output = process.StandardOutput.ReadToEndAsync();
        // Git and helper diagnostics can contain remote-controlled text or credentials.
        var error = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        try
        {
            try
            {
                if (input is not null)
                    await process.StandardInput.WriteAsync(input.AsMemory(), ct);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // Git can exit before it reads stdin. The exit code still describes the operation.
            }
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
            }
            await process.WaitForExitAsync();
            await Task.WhenAll(output, error);
            throw;
        }
        await error;
        return new GitResult(process.ExitCode, await output);
    }

    private static string? FindTool(string? configuredPath, string name)
    {
        if (configuredPath is not null)
            return Path.IsPathFullyQualified(configuredPath) && File.Exists(configuredPath)
                ? Path.GetFullPath(configuredPath) : null;
        var fileName = OperatingSystem.IsWindows() ? name + ".exe" : name;
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        return path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => directory.Trim('"'))
            .Where(Path.IsPathFullyQualified)
            .Select(directory => Path.Combine(directory, fileName))
            .FirstOrDefault(File.Exists);
    }
}

internal readonly record struct GitResult(int ExitCode, string Output)
{
    internal GitResult RequireSuccess(string operation)
    {
        if (ExitCode != 0)
            throw new GitWorkspaceException($"Операция Git «{operation}» не выполнена (код {ExitCode}).");
        return this;
    }
}
