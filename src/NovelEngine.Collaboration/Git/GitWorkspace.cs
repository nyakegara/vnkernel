using System.Text.RegularExpressions;

namespace NovelEngine.Collaboration.Git;

/// <summary>Trusted editor settings for tools, credentials and commit author identity.</summary>
public sealed record GitWorkspaceOptions(
    string? GitPath = null,
    string? GitLfsPath = null,
    string? GitHubCredentialHelperPath = null,
    string? AuthorName = null,
    string? AuthorEmail = null);

public enum GitToolState
{
    Ready,
    GitUnavailable,
    LfsUnavailable
}

public sealed record WorkspaceStatus(string? Branch, bool IsDirty, GitToolState ToolState);

public sealed record CommitId(string Sha);

public sealed class GitWorkspaceException(string message, GitToolState? toolState = null) : InvalidOperationException(message)
{
    public GitToolState? ToolState { get; } = toolState;

    /// <summary>The commit already written to Git when the index could not be published.</summary>
    public CommitId? CommittedCommit { get; internal init; }
}

public sealed partial class GitWorkspace
{
    private static readonly SemaphoreSlim Operations = new(1, 1);
    private static readonly HashSet<string> AllowedSettings = new(StringComparer.Ordinal)
    {
        "core.repositoryformatversion", "core.filemode", "core.bare", "core.logallrefupdates",
        "core.symlinks", "core.ignorecase", "core.precomposeunicode", "core.autocrlf",
        "core.hookspath", "core.fsmonitor", "user.name", "user.email",
        "remote.origin.url", "remote.origin.fetch",
        "filter.lfs.clean", "filter.lfs.smudge", "filter.lfs.process", "filter.lfs.required",
        "lfs.repositoryformatversion", "extensions.objectformat"
    };

    private readonly GitWorkspaceOptions options;
    private readonly GitProcess process;
    private readonly string? testRemoteDirectory;

    public GitWorkspace(GitWorkspaceOptions? options = null) : this(options ?? new(), null) { }

    private GitWorkspace(GitWorkspaceOptions options, string? testRemoteDirectory)
    {
        this.options = options;
        this.testRemoteDirectory = testRemoteDirectory;
        process = new GitProcess(options);
    }

    internal static GitWorkspace ForLocalTests(string testRemoteDirectory, GitWorkspaceOptions options) =>
        new(options, Path.GetFullPath(testRemoteDirectory));

    public async Task<WorkspaceStatus> GetStatusAsync(string root, CancellationToken ct)
    {
        await Operations.WaitAsync(ct);
        try
        {
            var repository = await OpenAsync(root, ct);
            var toolState = await GetLfsStateAsync(repository, ct);
            var settings = LocalSettings(toolState);
            var branch = await GetBranchAsync(repository.Root, settings, ct);
            var paths = await GetChangedPathsAsync(repository.Root, settings, ct);
            return new WorkspaceStatus(branch, paths.Length != 0, toolState);
        }
        catch (GitWorkspaceException exception) when (exception.ToolState == GitToolState.GitUnavailable)
        {
            return new WorkspaceStatus(null, false, GitToolState.GitUnavailable);
        }
        finally
        {
            Operations.Release();
        }
    }

    public async Task BeginChangeAsync(string root, string title, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        if (title.Contains('\0'))
            throw new ArgumentException("Название изменения содержит недопустимый символ.", nameof(title));
        await Operations.WaitAsync(ct);
        try
        {
            var repository = await OpenAsync(root, ct);
            var settings = LocalSettings(GitToolState.LfsUnavailable);
            var branch = $"changes/{Guid.NewGuid():N}";
            var branchDescription = $"branch.{branch}.description";
            await RunGitAsync(repository.Root,
                ["config", "--local", "--", branchDescription, title], settings, "сохранение названия изменения", ct);
            try
            {
                await RunGitAsync(repository.Root, ["switch", "--no-guess", "-c", branch], settings, "создание ветки", ct);
            }
            catch
            {
                await process.RunGitAsync(repository.Root,
                    ["config", "--local", "--unset-all", branchDescription], settings, CancellationToken.None);
                throw;
            }
        }
        finally
        {
            Operations.Release();
        }
    }

    public async Task<CommitId> CommitAsync(string root, string message, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        await Operations.WaitAsync(ct);
        try
        {
            var repository = await OpenAsync(root, ct);
            var toolState = await GetLfsStateAsync(repository, ct);
            var settings = LocalSettings(toolState);
            using var index = CommitIndex.Lock(repository.Root);
            var paths = await GetChangedPathsAsync(repository.Root, settings, ct);
            var projectPaths = paths.Where(path => IsProjectPath(path.Name)).ToArray();
            if (projectPaths.Length == 0)
                throw new GitWorkspaceException("В проекте нет изменений для коммита.");

            EnsureNoLink(Path.Combine(repository.Root, "scenes"));
            EnsureNoLink(Path.Combine(repository.Root, "assets"));
            foreach (var path in projectPaths)
            {
                var fullPath = Path.Combine(repository.Root, path.Name);
                EnsureNoLink(fullPath);
                if (Directory.Exists(fullPath))
                    throw new GitWorkspaceException($"Путь «{path.Name}» должен быть файлом проекта.");
            }
            await ValidateLfsPathsAsync(repository.Root, projectPaths, settings, toolState, ct);
            var untracked = projectPaths.Where(path => path.IsUntracked).Select(path => path.Name).ToArray();
            if (untracked.Length > 0)
                await RunGitAsync(repository.Root, ["add", "--intent-to-add", "--pathspec-from-file=-", "--pathspec-file-nul"],
                    settings, "подготовка новых файлов", ct, ExactPathspecs(untracked), index.TemporaryPath);

            // Once Git can publish HEAD, let both the commit and index publication finish.
            ct.ThrowIfCancellationRequested();
            await RunGitAsync(repository.Root,
                ["commit", "--only", "--no-verify", "--no-gpg-sign", "-m", message, "--pathspec-from-file=-", "--pathspec-file-nul"],
                settings, "создание коммита", CancellationToken.None,
                ExactPathspecs(projectPaths.Select(path => path.Name)), index.TemporaryPath);
            var head = await RunGitAsync(repository.Root, ["rev-parse", "--verify", "HEAD"], settings,
                "чтение идентификатора коммита", CancellationToken.None);
            var commit = new CommitId(head.Output.Trim());
            index.Publish(commit);
            return commit;
        }
        finally
        {
            Operations.Release();
        }
    }

    public async Task PushAsync(string root, CancellationToken ct)
    {
        await Operations.WaitAsync(ct);
        try
        {
            var repository = await OpenAsync(root, ct);
            var remote = ValidateOrigin(repository);
            var toolState = await GetLfsStateAsync(repository, ct);
            if (toolState != GitToolState.Ready)
                throw GitProcess.ToolUnavailable(toolState);
            var settings = NetworkSettings(remote, toolState);
            var branch = await GetBranchAsync(repository.Root, settings, ct);
            if (branch is null || !ChangeBranchPattern().IsMatch(branch))
                throw new GitWorkspaceException("Для отправки создайте или откройте ветку изменений.");

            await EnsureNoProjectLfsConfigAsync(repository.Root, settings, ct);
            var reference = "refs/heads/" + branch;
            (await process.RunLfsAsync(repository.Root, ["push", "origin", reference], settings, ct))
                .RequireSuccess("отправка ресурсов Git LFS");
            await RunGitAsync(repository.Root, ["push", "--no-verify", "--", remote.Url, reference + ":" + reference],
                settings, "отправка ветки изменений", ct);
        }
        finally
        {
            Operations.Release();
        }
    }

    public async Task FetchAsync(string root, CancellationToken ct)
    {
        await Operations.WaitAsync(ct);
        try
        {
            var repository = await OpenAsync(root, ct);
            var remote = ValidateOrigin(repository);
            var settings = NetworkSettings(remote, GitToolState.LfsUnavailable);
            await RunGitAsync(repository.Root,
                ["fetch", "--no-tags", "--no-recurse-submodules", "--no-auto-maintenance", "--no-write-fetch-head",
                    "--", remote.Url, "+refs/heads/*:refs/remotes/origin/*"],
                settings, "получение веток origin", ct);
        }
        finally
        {
            Operations.Release();
        }
    }

    private async Task<Repository> OpenAsync(string root, CancellationToken ct)
    {
        process.RequireGit();
        var fullRoot = Path.GetFullPath(root);
        var metadata = Path.Combine(fullRoot, ".git");
        var configPath = Path.Combine(metadata, "config");
        EnsureNoLink(fullRoot);
        EnsureNoLink(metadata);
        if (!Directory.Exists(metadata) || !File.Exists(configPath)
            || File.Exists(Path.Combine(metadata, "commondir"))
            || File.Exists(Path.Combine(metadata, "objects", "info", "alternates")))
            throw new GitWorkspaceException("Откройте корневую папку обычной рабочей копии Git.");
        EnsureSafeMetadata(metadata, ct);

        var config = (await process.ReadLocalConfigAsync(configPath, ct)).RequireSuccess("чтение настроек проекта");
        string? origin = null;
        foreach (var line in config.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var split = line.IndexOf('\n');
            var name = split == -1 ? line : line[..split];
            var value = split == -1 ? "" : line[(split + 1)..];
            if (!AllowedSettings.Contains(name) && !BranchSettingPattern().IsMatch(name))
                throw new GitWorkspaceException("Локальная конфигурация проекта содержит неподдерживаемую настройку Git.");
            if (name == "remote.origin.url")
            {
                if (origin is not null)
                    throw new GitWorkspaceException("У проекта должен быть единственный адрес origin.");
                origin = value;
            }
        }
        return new Repository(fullRoot, origin);
    }

    private Remote ValidateOrigin(Repository repository)
    {
        var value = repository.Origin;
        if (value is not null && GitHubOriginPattern().IsMatch(value))
        {
            const string authority = "https://github.com/";
            var path = value[authority.Length..];
            var name = path[(path.IndexOf('/') + 1)..];
            if (name is not ("." or ".." or ".git"))
            {
                if (!path.EndsWith(".git", StringComparison.Ordinal))
                    path += ".git";
                return new Remote(authority + path, path);
            }
        }
        if (testRemoteDirectory is not null && value is not null && Path.IsPathFullyQualified(value))
        {
            var path = Path.GetFullPath(value);
            var relative = Path.GetRelativePath(testRemoteDirectory, path);
            if (relative != "." && relative != ".." && !Path.IsPathRooted(relative)
                && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                for (var directory = path; !directory.Equals(testRemoteDirectory, comparison);
                     directory = Path.GetDirectoryName(directory)!)
                    EnsureNoLink(directory);
                return new Remote(path, null);
            }
        }
        throw new GitWorkspaceException("Укажите в origin адрес репозитория GitHub по HTTPS без учётных данных.");
    }

    private List<string> LocalSettings(GitToolState toolState)
    {
        var settings = new List<string>
        {
            "core.bare=false", "core.hooksPath=/dev/null", "core.fsmonitor=false", "core.untrackedCache=false",
            "core.askPass=", "core.attributesFile=/dev/null", "core.excludesFile=/dev/null",
            "core.quotePath=false", "commit.gpgSign=false", "maintenance.auto=false", "gc.auto=0",
            "credential.helper=", "credential.interactive=never", "credential.useHttpPath=true",
            "protocol.allow=never", "http.followRedirects=false", "http.sslVerify=true",
            "filter.lfs.clean=", "filter.lfs.smudge=", "filter.lfs.process=", "filter.lfs.required=false"
        };
        if (options.AuthorName is not null)
            settings.Add("user.name=" + options.AuthorName);
        if (options.AuthorEmail is not null)
            settings.Add("user.email=" + options.AuthorEmail);
        if (toolState == GitToolState.Ready)
        {
            settings.Add("filter.lfs.process=" + GitProcess.ShellQuote(process.LfsPath!) + " filter-process");
            settings.Add("filter.lfs.required=true");
        }
        return settings;
    }

    private List<string> NetworkSettings(Remote remote, GitToolState toolState)
    {
        var settings = LocalSettings(toolState);
        if (remote.GitHubPath is null)
        {
            settings.Add("protocol.file.allow=always");
            settings.Add("lfs.url=" + new Uri(remote.Url).AbsoluteUri);
            settings.Add("lfs.pushurl=" + new Uri(remote.Url).AbsoluteUri);
            return settings;
        }

        settings.Add("protocol.https.allow=always");
        settings.Add("lfs.url=" + remote.Url + "/info/lfs");
        settings.Add("lfs.pushurl=" + remote.Url + "/info/lfs");
        settings.Add("lfs.basictransfersonly=true");
        if (options.GitHubCredentialHelperPath is { } helper)
        {
            if (!Path.IsPathFullyQualified(helper) || !File.Exists(helper))
                throw new GitWorkspaceException("Укажите путь к помощнику учётных данных GitHub в настройках.");
            // Git supplies the action as the final argument and sends the credential context on stdin.
            settings.Add("credential.helper=!" + GitProcess.ShellQuote(Path.GetFullPath(helper))
                + " --repository " + GitProcess.ShellQuote(remote.GitHubPath));
        }
        return settings;
    }

    private async Task<GitToolState> GetLfsStateAsync(Repository repository, CancellationToken ct)
    {
        if (process.LfsPath is null)
            return GitToolState.LfsUnavailable;
        try
        {
            var result = await process.RunLfsAsync(repository.Root, ["version"], LocalSettings(GitToolState.LfsUnavailable), ct);
            return result.ExitCode == 0 && result.Output.StartsWith("git-lfs/", StringComparison.Ordinal)
                ? GitToolState.Ready : GitToolState.LfsUnavailable;
        }
        catch (GitWorkspaceException exception) when (exception.ToolState == GitToolState.LfsUnavailable)
        {
            return GitToolState.LfsUnavailable;
        }
    }

    private async Task ValidateLfsPathsAsync(string root, ChangedPath[] paths, IReadOnlyList<string> settings,
        GitToolState toolState, CancellationToken ct)
    {
        var existingPaths = paths.Select(path => path.Name)
            .Where(path => File.Exists(Path.Combine(root, path))).ToHashSet(StringComparer.Ordinal);
        await ValidateCommittedAssetAttributesAsync(root, paths, existingPaths, settings, ct);

        var filteredPaths = toolState == GitToolState.Ready ? existingPaths.Where(IsAsset).ToArray() : existingPaths.ToArray();
        if (filteredPaths.Length == 0)
            return;
        var workingLfsPaths = await GetLfsPathsAsync(root, filteredPaths, settings, ct);
        foreach (var path in filteredPaths)
        {
            var usesLfs = workingLfsPaths.Contains(path);
            if (IsAsset(path) && !usesLfs)
                throw new GitWorkspaceException($"Для ресурса «{path}» рабочие атрибуты Git должны сохранять filter=lfs.");
            if (usesLfs && toolState != GitToolState.Ready)
                throw GitProcess.ToolUnavailable(GitToolState.LfsUnavailable);
        }
    }

    private async Task ValidateCommittedAssetAttributesAsync(string root, ChangedPath[] paths, HashSet<string> existingPaths,
        IReadOnlyList<string> settings, CancellationToken ct)
    {
        var assets = existingPaths.Where(IsAsset).ToHashSet(StringComparer.Ordinal);
        var attributesChanged = paths.Any(path => path.Name == ".gitattributes");
        if (assets.Count == 0 && !attributesChanged)
            return;

        // Start from HEAD because the commit only takes managed paths from the working tree.
        // Separate Git metadata excludes the checkout's .git/info/attributes from check-attr.
        var directory = Directory.CreateTempSubdirectory("NovelEngine-Attributes-");
        try
        {
            var objectFormat = await RunGitAsync(root, ["rev-parse", "--show-object-format"], settings,
                "чтение формата объектов Git", ct);
            await RunGitAsync(directory.FullName, ["init", "--template=", "--object-format=" + objectFormat.Output.Trim()],
                settings, "подготовка проверки атрибутов Git", ct);
            var indexPath = Path.Combine(directory.FullName, ".git", "index");
            var head = await process.RunGitAsync(root, ["rev-parse", "--verify", "--quiet", "HEAD"], settings, ct);
            var tree = head.ExitCode == 1 ? "--empty" : head.RequireSuccess("чтение текущего коммита").Output.Trim();
            await RunGitAsync(root, ["read-tree", tree], settings, "чтение файлов текущего коммита", ct, indexPath: indexPath);

            if (attributesChanged)
            {
                var update = existingPaths.Contains(".gitattributes")
                    ? new[] { "add", "--force", "--", ".gitattributes" }
                    : new[] { "update-index", "--force-remove", "--", ".gitattributes" };
                await RunGitAsync(root, update, settings, "подготовка атрибутов коммита", ct, indexPath: indexPath);
            }

            var tracked = await RunGitAsync(root, ["ls-files", "--stage", "-z", "--", ".gitattributes",
                attributesChanged ? "assets/" : "assets/.gitattributes"], settings,
                "чтение списка файлов для проверки атрибутов", ct, indexPath: indexPath);
            var entries = tracked.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Select(entry => (Mode: entry[..6], Path: entry[(entry.IndexOf('\t') + 1)..])).ToArray();
            if (attributesChanged)
            {
                assets.UnionWith(entries.Select(entry => entry.Path).Where(path => IsAsset(path) && IsProjectPath(path)));
                assets.ExceptWith(paths.Select(path => path.Name).Where(path => !existingPaths.Contains(path)));
            }
            if (assets.Count == 0)
                return;

            // Index lookups can interpret the stored target of a symbolic link as attributes.
            var nonFileAttributes = entries.Where(entry => entry.Mode is not ("100644" or "100755")
                && entry.Path is ".gitattributes" or "assets/.gitattributes").Select(entry => entry.Path).ToArray();
            if (nonFileAttributes.Length > 0)
                await RunGitAsync(root, ["update-index", "--force-remove", "--", .. nonFileAttributes], settings,
                    "исключение ссылок из проверки атрибутов", ct, indexPath: indexPath);

            var objects = Path.Combine(root, ".git", "objects");
            var committedLfsPaths = await GetLfsPathsAsync(directory.FullName, assets, settings, ct, objects);
            foreach (var path in assets)
            {
                if (!committedLfsPaths.Contains(path))
                    throw new GitWorkspaceException($"Для ресурса «{path}» задайте filter=lfs в файле .gitattributes коммита.");
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private async Task<HashSet<string>> GetLfsPathsAsync(string root, IEnumerable<string> paths,
        IReadOnlyList<string> settings, CancellationToken ct, string? objectDirectory = null)
    {
        var arguments = objectDirectory is null
            ? new[] { "check-attr", "-z", "--stdin", "filter" }
            : new[] { "check-attr", "--cached", "-z", "--stdin", "filter" };
        var attributes = (await process.RunGitAsync(root, arguments, settings, ct, NullSeparated(paths),
            objectDirectory: objectDirectory)).RequireSuccess("проверка атрибутов ресурсов");
        var usesLfs = new HashSet<string>(StringComparer.Ordinal);
        var fields = attributes.Output.Split('\0');
        for (var index = 2; index < fields.Length; index += 3)
        {
            if (fields[index] == "lfs")
                usesLfs.Add(fields[index - 2]);
        }
        return usesLfs;
    }

    private async Task EnsureNoProjectLfsConfigAsync(string root, IReadOnlyList<string> settings, CancellationToken ct)
    {
        var knownPaths = await RunGitAsync(root, ["ls-files", "--with-tree=HEAD", "--", ".lfsconfig"],
            settings, "проверка настроек Git LFS", ct);
        if (File.Exists(Path.Combine(root, ".lfsconfig")) || knownPaths.Output.Length != 0)
            throw new GitWorkspaceException("Отправка недоступна с настройками Git LFS из файла .lfsconfig.");
    }

    private async Task<string?> GetBranchAsync(string root, IReadOnlyList<string> settings, CancellationToken ct)
    {
        var result = await process.RunGitAsync(root, ["symbolic-ref", "--quiet", "--short", "HEAD"], settings, ct);
        return result.ExitCode == 1 ? null : result.RequireSuccess("чтение рабочей ветки").Output.TrimEnd('\r', '\n');
    }

    private async Task<ChangedPath[]> GetChangedPathsAsync(string root, IReadOnlyList<string> settings, CancellationToken ct)
    {
        var result = await RunGitAsync(root,
            ["status", "--porcelain=v1", "-z", "--untracked-files=all", "--no-renames", "--ignore-submodules=all"],
            settings, "чтение состояния рабочей папки", ct);
        return result.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => new ChangedPath(line[3..], line.StartsWith("?? ", StringComparison.Ordinal))).ToArray();
    }

    private async Task<GitResult> RunGitAsync(string root, IReadOnlyList<string> arguments, IReadOnlyList<string> settings,
        string operation, CancellationToken ct, string? input = null, string? indexPath = null) =>
        (await process.RunGitAsync(root, arguments, settings, ct, input, indexPath)).RequireSuccess(operation);

    // Git treats even literal pathspecs as directory prefixes. Managed paths are individual files.
    private static string ExactPathspecs(IEnumerable<string> paths) =>
        NullSeparated(paths.SelectMany(path => new[] { ":(literal)" + path, ":(exclude,glob)" + path + "/**" }));

    private static string NullSeparated(IEnumerable<string> paths) => string.Join('\0', paths) + '\0';

    private static bool IsProjectPath(string path) =>
        path is "project.json" or "variables.json" or "assets.json" or ".gitattributes" or ".gitignore"
        || ProjectFilePattern().IsMatch(path);

    private static bool IsAsset(string path) => path.StartsWith("assets/", StringComparison.Ordinal);

    private static void EnsureSafeMetadata(string metadata, CancellationToken ct)
    {
        var pending = new Stack<string>();
        pending.Push(metadata);
        while (pending.TryPop(out var directory))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                EnsureNoLink(entry);
                if (Directory.Exists(entry))
                    pending.Push(entry);
            }
        }
    }

    private static void EnsureNoLink(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new GitWorkspaceException("Ссылки в управляемых путях проекта Git недопустимы.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    [GeneratedRegex(@"\Ahttps://github\.com/[A-Za-z0-9][A-Za-z0-9-]*/[A-Za-z0-9_.-]+\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex GitHubOriginPattern();

    [GeneratedRegex(@"\Abranch\.[^\r\n]+\.(?:remote|merge|description)\z", RegexOptions.CultureInvariant)]
    private static partial Regex BranchSettingPattern();

    [GeneratedRegex(@"\Achanges/[0-9a-f]{32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ChangeBranchPattern();

    [GeneratedRegex(@"\A(?:scenes/[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\.json|assets/[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\.[A-Za-z0-9]+)\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex ProjectFilePattern();

    private sealed record Repository(string Root, string? Origin);
    private sealed record Remote(string Url, string? GitHubPath);
    private sealed record ChangedPath(string Name, bool IsUntracked);
}
