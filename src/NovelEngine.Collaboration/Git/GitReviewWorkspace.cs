using NovelEngine.Collaboration.GitHub;

namespace NovelEngine.Collaboration.Git;

public sealed partial class GitWorkspace
{
    public async Task<RepositoryId> GetOriginRepositoryAsync(string root, CancellationToken ct)
    {
        var remote = ValidateOrigin(await OpenAsync(root, ct));
        if (remote.GitHubPath is not { } path)
            throw new GitWorkspaceException("В origin должен быть указан репозиторий GitHub.");
        var separator = path.IndexOf('/');
        return new RepositoryId(path[..separator], path[(separator + 1)..^4]);
    }

    public async Task<string> GetChangeBranchAsync(string root, CancellationToken ct)
    {
        var repository = await OpenAsync(root, ct);
        var branch = await GetBranchAsync(repository.Root, LocalSettings(GitToolState.LfsUnavailable), ct);
        if (branch is null || !ChangeBranchPattern().IsMatch(branch))
            throw new GitWorkspaceException("Создайте или откройте ветку изменений.");
        return branch;
    }

    public async Task<string> GetPublishedChangeBranchAsync(string root, CancellationToken ct)
    {
        var repository = await OpenAsync(root, ct);
        var remote = ValidateOrigin(repository);
        var branch = await GetChangeBranchAsync(root, ct);
        var reference = "refs/heads/" + branch;
        var settings = NetworkSettings(remote, GitToolState.LfsUnavailable);
        var head = await RunGitAsync(repository.Root, ["rev-parse", "--verify", reference], settings,
            "чтение коммита ветки", ct);
        var published = await RunGitAsync(repository.Root, ["ls-remote", "--refs", "--", remote.Url, reference], settings,
            "проверка отправленной ветки", ct);
        if (!string.Equals(published.Output.TrimEnd('\r', '\n'), $"{head.Output.Trim()}\t{reference}", StringComparison.Ordinal))
            throw new GitWorkspaceException("Сначала отправьте текущий коммит ветки на GitHub.");
        return branch;
    }

    internal async Task<(string ComparisonFolder, string? MergeBlockReason)> FetchReviewAsync(
        string cache, RepositoryId repository, CommitId baseSha, CommitId headSha, string? localOrigin, CancellationToken ct)
    {
        var url = localOrigin ?? $"https://github.com/{repository.Owner}/{repository.Name}.git";
        var remote = ValidateOrigin(new Repository(cache, url));
        if (baseSha.Sha.Length != headSha.Sha.Length)
            throw new GitHubException(GitHubError.InvalidResponse);
        var settings = NetworkSettings(remote, GitToolState.LfsUnavailable);
        var objectFormat = baseSha.Sha.Length == 64 ? "sha256" : "sha1";
        await RunGitAsync(cache, ["init", "--template=", "--object-format=" + objectFormat], settings,
            "подготовка папки просмотра", ct);
        var hashes = new[] { baseSha.Sha, headSha.Sha }.Distinct(StringComparer.OrdinalIgnoreCase);
        await RunGitAsync(cache, ["fetch", "--no-tags", "--no-recurse-submodules", "--no-auto-maintenance", "--no-write-fetch-head",
            "--", remote.Url, .. hashes], settings, "получение просмотренных ревизий", ct);

        await MaterializeReviewAsync(cache, "base", baseSha.Sha, settings, ct);
        await MaterializeReviewAsync(cache, "head", headSha.Sha, settings, ct);
        var ancestorResult = await process.RunGitAsync(cache, ["merge-base", baseSha.Sha, headSha.Sha], settings, ct);
        if (ancestorResult.ExitCode == 1)
            return ("base", "У веток нет общей истории. Автоматическое объединение недоступно.");
        var ancestor = ReadObjectId(ancestorResult.RequireSuccess("поиск общего коммита").Output, baseSha.Sha.Length);
        var comparisonFolder = "base";
        if (!ancestor.Equals(baseSha.Sha, StringComparison.OrdinalIgnoreCase))
        {
            comparisonFolder = "ancestor";
            await MaterializeReviewAsync(cache, comparisonFolder, ancestor, settings, ct);
        }

        // The trial merge uses text merging for project data and never loads project merge drivers.
        var info = Directory.CreateDirectory(Path.Combine(cache, ".git", "info"));
        await File.WriteAllTextAsync(Path.Combine(info.FullName, "attributes"), "* merge=text\n", ct);
        var trial = await process.RunGitAsync(cache, ["merge-tree", "--write-tree", baseSha.Sha, headSha.Sha], settings, ct);
        if (trial.ExitCode != 0)
            return (comparisonFolder, trial.ExitCode == 1
                ? "В правках есть конфликт. Объединение в редакторе недоступно."
                : "Git не смог проверить результат объединения.");
        var tree = ReadObjectId(trial.Output, baseSha.Sha.Length);
        await MaterializeReviewAsync(cache, "merged", tree, settings, ct);
        return (comparisonFolder, null);
    }

    private static string ReadObjectId(string output, int length)
    {
        var id = output.Trim();
        return id.Length == length && id.All(char.IsAsciiHexDigit) ? id
            : throw new GitWorkspaceException("Git вернул некорректный идентификатор объекта.");
    }

    private async Task MaterializeReviewAsync(string cache, string folder, string sha, IReadOnlyList<string> settings,
        CancellationToken ct)
    {
        var root = Directory.CreateDirectory(Path.Combine(cache, folder));
        var indexPath = Path.Combine(cache, $".git/{folder}.index");
        var tree = await RunGitAsync(cache, ["ls-tree", "-r", "-z", sha], settings, "чтение состава ревизии", ct);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<string>();
        foreach (var line in tree.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = line.IndexOf('\t');
            var path = line[(tab + 1)..];
            // Only project data is materialized. Attributes, metadata, extensions and submodules stay in the object database.
            if (path is ".gitignore" or ".gitattributes" || !IsProjectPath(path))
                continue;
            if (tab < 0 || !line.StartsWith("100644 blob ", StringComparison.Ordinal)
                && !line.StartsWith("100755 blob ", StringComparison.Ordinal) || !paths.Add(path))
                throw new GitWorkspaceException("В ревизии найдены ссылки или совпадающие имена файлов проекта.");
            entries.Add(line);
        }

        if (entries.Count == 0)
            return;
        await RunGitAsync(cache, ["update-index", "-z", "--index-info"], settings,
            "подготовка файлов просмотра", ct, NullSeparated(entries), indexPath);
        var prefix = root.FullName.Replace('\\', '/') + "/";
        await RunGitAsync(cache, ["checkout-index", "--prefix=" + prefix, "-z", "--stdin"], settings,
            "извлечение файлов просмотра", ct, NullSeparated(paths), indexPath);
    }
}
