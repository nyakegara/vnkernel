using System.Text.Json;
using NovelEngine.Domain;

namespace NovelEngine.Storage;

public sealed class ProjectStore
{
    public const int CurrentFormatVersion = 1;

    private readonly ProjectFileSystem files;

    public ProjectStore() : this(new ProjectFileSystem())
    {
    }

    internal ProjectStore(ProjectFileSystem files) => this.files = files;

    public async Task<ProjectSnapshot> LoadAsync(string root, CancellationToken ct = default)
    {
        var paths = new ProjectPaths(root);
        var transaction = new ProjectTransaction(paths, files);

        while (true)
        {
            var lockPath = paths.Get(ProjectPaths.LockFile);
            using var lease = await files.OpenLockAsync(lockPath, write: false, ct);
            if (lease is null)
            {
                try
                {
                    var snapshot = await ReadSnapshotAsync(paths, ct);
                    if (!File.Exists(lockPath))
                    {
                        if (transaction.HasJournal)
                        {
                            throw new InvalidDataException("У журнала проекта отсутствует файл блокировки.");
                        }

                        return snapshot;
                    }
                }
                catch (Exception exception) when (IsProjectReadError(exception) && File.Exists(lockPath))
                {
                    // A first save may have started while opening a clean checkout. Retry under its lock.
                }

                continue;
            }

            if (!transaction.HasJournal)
            {
                return await ReadSnapshotAsync(paths, ct);
            }

            break;
        }

        using var recoveryLease = await files.OpenLockAsync(paths.Get(ProjectPaths.LockFile), write: true, ct);
        await CheckExistingFormatAsync(paths, ct);
        await transaction.RecoverAsync();
        return await ReadSnapshotAsync(paths, ct);
    }

    public async Task SaveAsync(string root, ProjectSnapshot project, CancellationToken ct = default)
    {
        CheckFormatVersion(project.Manifest.FormatVersion);
        var paths = new ProjectPaths(root);
        var documents = SerializeSnapshot(paths, project);
        ct.ThrowIfCancellationRequested();

        await CheckExistingFormatAsync(paths, ct);
        Directory.CreateDirectory(paths.Get(ProjectPaths.MetadataDirectory));
        using var lease = await files.OpenLockAsync(paths.Get(ProjectPaths.LockFile), write: true, ct);
        await CheckExistingFormatAsync(paths, ct);
        await EnsureMetadataIgnoredAsync(paths, ct);
        var transaction = new ProjectTransaction(paths, files);
        await transaction.RecoverAsync();

        var changes = await FindChangesAsync(paths, documents, ct);
        await transaction.SaveAsync(changes, ct);
    }

    public static string ResolveAssetPath(string root, AssetDefinition asset) =>
        new ProjectPaths(root).GetAssetPath(asset);

    private async Task<ProjectSnapshot> ReadSnapshotAsync(ProjectPaths paths, CancellationToken ct)
    {
        var manifestBytes = await files.ReadAsync(paths.Get(ProjectPaths.ManifestFile), ct);
        CheckFormatVersion(ProjectJson.ReadFormatVersion(manifestBytes));
        var manifest = ProjectJson.Read<ProjectDocument>(manifestBytes);
        var variables = ProjectJson.Read<VariableDefinition[]>(await files.ReadAsync(paths.Get(ProjectPaths.VariablesFile), ct));
        var assets = IndexCatalog(
            ProjectJson.Read<AssetDefinition[]>(await files.ReadAsync(paths.Get(ProjectPaths.AssetsFile), ct)),
            asset => asset.Id);

        var scenes = new Dictionary<Guid, SceneDocument>();
        foreach (var path in paths.EnumerateSceneFiles())
        {
            var scene = ProjectJson.Read<SceneDocument>(await files.ReadAsync(paths.Get(path), ct));
            if (path != ProjectPaths.SceneFile(scene.Id))
            {
                throw new InvalidDataException($"ID сцены не совпадает с именем файла {path}.");
            }

            scenes.Add(scene.Id, scene);
        }

        foreach (var asset in assets.Values)
        {
            paths.GetAssetPath(asset);
        }

        return new ProjectSnapshot(manifest, scenes, IndexCatalog(variables, variable => variable.Id), assets);
    }

    private async Task EnsureMetadataIgnoredAsync(ProjectPaths paths, CancellationToken ct)
    {
        var ignorePath = paths.Get(ProjectPaths.IgnoreFile);
        var existing = await files.ReadIfExistsAsync(ignorePath, ct);
        if (existing.AsSpan().SequenceEqual("*\n"u8))
        {
            return;
        }

        var draftPath = paths.Get(ProjectPaths.IgnoreFile + ".tmp");
        File.Delete(draftPath);
        await files.WriteNewAsync(draftPath, "*\n"u8.ToArray(), ct);
        files.ReplaceFile(draftPath, ignorePath);
    }

    private static Dictionary<string, byte[]> SerializeSnapshot(ProjectPaths paths, ProjectSnapshot project)
    {
        var variables = CatalogValues(project.Variables, variable => variable.Id);
        var assets = CatalogValues(project.Assets, asset => asset.Id);
        foreach (var asset in assets)
        {
            paths.GetAssetPath(asset);
        }

        var documents = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [ProjectPaths.ManifestFile] = ProjectJson.Write(project.Manifest),
            [ProjectPaths.VariablesFile] = ProjectJson.Write(variables),
            [ProjectPaths.AssetsFile] = ProjectJson.Write(assets)
        };
        foreach (var scene in CatalogValues(project.Scenes, scene => scene.Id))
        {
            documents.Add(ProjectPaths.SceneFile(scene.Id), ProjectJson.Write(scene));
        }

        return documents;
    }

    private async Task<List<ProjectTransaction.Change>> FindChangesAsync(
        ProjectPaths paths, Dictionary<string, byte[]> documents, CancellationToken ct)
    {
        var changes = new List<ProjectTransaction.Change>();
        var allPaths = documents.Keys.Union(paths.EnumerateSceneFiles(), StringComparer.Ordinal).Order(StringComparer.Ordinal);
        foreach (var relativePath in allPaths)
        {
            var previous = await files.ReadIfExistsAsync(paths.Get(relativePath), ct);
            documents.TryGetValue(relativePath, out var next);
            if (previous is null || next is null || !previous.AsSpan().SequenceEqual(next))
            {
                changes.Add(new ProjectTransaction.Change(relativePath, previous, next));
            }
        }

        return changes;
    }

    private async Task CheckExistingFormatAsync(ProjectPaths paths, CancellationToken ct)
    {
        var existing = await files.ReadIfExistsAsync(paths.Get(ProjectPaths.ManifestFile), ct);
        if (existing is not null)
        {
            CheckFormatVersion(ProjectJson.ReadFormatVersion(existing));
        }
    }

    private static void CheckFormatVersion(int version)
    {
        if (version != CurrentFormatVersion)
        {
            throw new NotSupportedException($"Версия формата проекта {version} не поддерживается.");
        }
    }

    private static bool IsProjectReadError(Exception exception) =>
        exception is IOException or JsonException or InvalidDataException or NotSupportedException;

    private static T[] CatalogValues<T>(IReadOnlyDictionary<Guid, T> catalog, Func<T, Guid> id)
    {
        foreach (var entry in catalog)
        {
            if (entry.Value is null || entry.Key != id(entry.Value))
            {
                throw new InvalidDataException($"Ключ каталога не совпадает с ID записи {entry.Key:D}.");
            }
        }

        return catalog.OrderBy(entry => entry.Key).Select(entry => entry.Value).ToArray();
    }

    private static Dictionary<Guid, T> IndexCatalog<T>(T[] entries, Func<T, Guid> id)
    {
        var catalog = new Dictionary<Guid, T>();
        foreach (var entry in entries)
        {
            if (entry is null || !catalog.TryAdd(id(entry), entry))
            {
                throw new InvalidDataException("В каталоге есть пустая запись или повторяющийся ID.");
            }
        }

        return catalog;
    }
}
