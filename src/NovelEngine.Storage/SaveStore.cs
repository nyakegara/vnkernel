using System.Text.Json;
using NovelEngine.Runtime;

namespace NovelEngine.Storage;

public sealed record SaveEnvelope(Guid ProjectId, int SaveFormatVersion, string StoryVersion, RuntimeSnapshot State);

public sealed class SaveStore
{
    public const int CurrentSaveFormatVersion = 1;
    public const string ManualSlotId = "manual";

    private readonly ProjectFileSystem files;

    public SaveStore() : this(new ProjectFileSystem())
    {
    }

    internal SaveStore(ProjectFileSystem files) => this.files = files;

    public static string ResolveProfileRoot(Guid projectId)
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(appData))
        {
            throw new InvalidOperationException("Не удалось найти локальную папку данных пользователя.");
        }

        return Path.Combine(appData, "NovelEngine", "Games", projectId.ToString("D"));
    }

    public async Task WriteAsync(string profileRoot, string slotId, SaveEnvelope save, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(save);
        if (!SaveCompatibility.IsWaitingState(save.State))
        {
            throw new ArgumentException(SaveCompatibility.InvalidWaitMessage, nameof(save));
        }

        CheckFormatVersion(save.SaveFormatVersion);
        var path = GetSlotPath(profileRoot, slotId);
        var lockPath = CheckFilePath(path + ".lock");
        var draft = CheckFilePath(path + ".tmp");
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var lease = await files.OpenLockAsync(lockPath, write: true, ct);

        var previous = await files.ReadIfExistsAsync(path, ct);
        bool? generation = null;
        if (previous is not null && GetNextBackupGeneration(previous) is { } nextGeneration)
        {
            // The current file selects its backup. Stage into the other generation until the new file is published.
            generation = nextGeneration;
            var backup = CheckFilePath($"{path}.{(nextGeneration ? 1 : 0)}.bak");
            var backupDraft = CheckFilePath(backup + ".tmp");
            File.Delete(backupDraft);
            await files.WriteNewAsync(backupDraft, previous, ct);
            ct.ThrowIfCancellationRequested();
            files.ReplaceFile(backupDraft, backup);
        }

        var bytes = ProjectJson.Write(new SaveFile(save.ProjectId, save.SaveFormatVersion, save.StoryVersion, save.State, generation));
        File.Delete(draft);
        await files.WriteNewAsync(draft, bytes, ct);
        ct.ThrowIfCancellationRequested();
        files.ReplaceFile(draft, path);
    }

    public async Task<SaveEnvelope> ReadAsync(string profileRoot, string slotId, CancellationToken ct = default)
    {
        var bytes = await files.ReadAsync(GetSlotPath(profileRoot, slotId), ct);
        CheckFormatVersion(ProjectJson.Read<SaveFormatHeader>(bytes).SaveFormatVersion);
        return ProjectJson.Read<SaveEnvelope>(bytes);
    }

    internal static string UnsupportedFormatMessage(int version) => $"Формат сохранения версии {version} не поддерживается.";

    private static bool? GetNextBackupGeneration(byte[] previous)
    {
        try
        {
            CheckFormatVersion(ProjectJson.Read<SaveFormatHeader>(previous).SaveFormatVersion);
            var file = ProjectJson.Read<SaveFile>(previous);
            return SaveCompatibility.IsWaitingState(file.State) ? file.BackupGeneration != true : null;
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or ArgumentException)
        {
            // A damaged save cannot select a backup reliably. Leave both backup files intact.
            return null;
        }
    }

    private static void CheckFormatVersion(int version)
    {
        if (version != CurrentSaveFormatVersion)
        {
            throw new NotSupportedException(UnsupportedFormatMessage(version));
        }
    }

    private static string GetSlotPath(string profileRoot, string slotId)
    {
        ArgumentNullException.ThrowIfNull(slotId);
        if (slotId.Length is < 1 or > 64 || !slotId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            throw new ArgumentException("Недопустимый идентификатор слота сохранения.", nameof(slotId));
        }

        var root = new DirectoryInfo(Path.GetFullPath(profileRoot));
        for (DirectoryInfo? directory = root; directory is not null; directory = directory.Parent)
        {
            ProjectPaths.TryGetSafeAttributes(directory.FullName);
        }

        return CheckFilePath(Path.Combine(root.FullName, $"slot-{slotId}.json"));
    }

    private static string CheckFilePath(string path)
    {
        ProjectPaths.TryGetSafeAttributes(path);
        return path;
    }

    private sealed record SaveFormatHeader(int SaveFormatVersion);

    private sealed record SaveFile(Guid ProjectId, int SaveFormatVersion, string StoryVersion, RuntimeSnapshot State,
        bool? BackupGeneration = null);
}
