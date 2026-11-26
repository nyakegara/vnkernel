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
        ArgumentNullException.ThrowIfNull(save.State);
        CheckFormatVersion(save.SaveFormatVersion);
        var path = GetSlotPath(profileRoot, slotId);
        var bytes = ProjectJson.Write(save);
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var lease = await files.OpenLockAsync(path + ".lock", write: true, ct);
        var draft = path + ".tmp";
        var backup = path + ".bak";
        var backupDraft = backup + ".tmp";
        File.Delete(draft);
        File.Delete(backupDraft);

        await files.WriteNewAsync(draft, bytes, ct);
        var previous = await files.ReadIfExistsAsync(path, ct);
        if (previous is not null)
        {
            await files.WriteNewAsync(backupDraft, previous, ct);
            ct.ThrowIfCancellationRequested();
            files.ReplaceFile(backupDraft, backup);
        }

        // Publish only after the replacement and, when present, the previous save have reached disk.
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

        return Path.Combine(Path.GetFullPath(profileRoot), $"slot-{slotId}.json");
    }

    private sealed record SaveFormatHeader(int SaveFormatVersion);
}
