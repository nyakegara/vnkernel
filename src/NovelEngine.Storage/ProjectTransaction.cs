namespace NovelEngine.Storage;

internal sealed class ProjectTransaction(ProjectPaths paths, ProjectFileSystem files)
{
    private const string WorkDirectory = ProjectPaths.MetadataDirectory + "/transaction";
    private const string JournalFile = WorkDirectory + "/journal.json";
    private const string DraftJournalFile = WorkDirectory + "/journal.tmp";
    private const string RestoreFile = WorkDirectory + "/restore.tmp";
    private const int JournalVersion = 1;

    internal bool HasJournal => ProjectPaths.TryGetSafeAttributes(paths.Get(JournalFile)) is not null;

    internal async Task SaveAsync(IReadOnlyList<Change> changes, CancellationToken ct)
    {
        if (changes.Count == 0)
        {
            return;
        }

        PrepareWorkspace();
        var entries = new List<JournalEntry>(changes.Count);
        for (var index = 0; index < changes.Count; index++)
        {
            var change = changes[index];
            if (change.Previous is not null)
            {
                await files.WriteNewAsync(paths.Get(BackupPath(index)), change.Previous, ct);
            }

            if (change.Next is not null)
            {
                await files.WriteNewAsync(paths.Get(StagedPath(index)), change.Next, ct);
            }

            entries.Add(new JournalEntry(change.RelativePath, change.Previous is not null));
        }

        await files.WriteNewAsync(paths.Get(DraftJournalFile), ProjectJson.Write(new Journal(JournalVersion, entries)), ct);
        ct.ThrowIfCancellationRequested();

        // The journal is published only after all backups have been written. It is retained if any change fails.
        files.ReplaceFile(paths.Get(DraftJournalFile), paths.Get(JournalFile));
        for (var index = 0; index < changes.Count; index++)
        {
            var change = changes[index];
            var destination = paths.Get(change.RelativePath);
            if (change.Next is null)
            {
                File.Delete(destination);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                files.ReplaceFile(paths.Get(StagedPath(index)), destination);
            }
        }

        Finish();
    }

    internal async Task RecoverAsync()
    {
        if (!HasJournal)
        {
            return;
        }

        var journal = ProjectJson.Read<Journal>(await files.ReadAsync(paths.Get(JournalFile), CancellationToken.None));
        ValidateJournal(journal);

        var restorePath = paths.Get(RestoreFile);
        File.Delete(restorePath);
        for (var index = 0; index < journal.Entries.Count; index++)
        {
            var entry = journal.Entries[index];
            var destination = paths.Get(entry.RelativePath);
            if (entry.Existed)
            {
                var previous = await files.ReadAsync(paths.Get(BackupPath(index)), CancellationToken.None);
                var current = await files.ReadIfExistsAsync(destination, CancellationToken.None);
                if (current is not null && previous.AsSpan().SequenceEqual(current))
                {
                    continue;
                }

                await files.WriteNewAsync(restorePath, previous, CancellationToken.None);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                files.ReplaceFile(restorePath, destination);
            }
            else if (ProjectPaths.TryGetSafeAttributes(destination) is not null)
            {
                File.Delete(destination);
            }
        }

        Finish();
    }

    private void ValidateJournal(Journal journal)
    {
        if (journal.Version != JournalVersion)
        {
            throw new InvalidDataException($"Версия журнала проекта {journal.Version} не поддерживается.");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < journal.Entries.Count; index++)
        {
            var entry = journal.Entries[index];
            if (entry is null || !ProjectPaths.IsProjectDocument(entry.RelativePath) || !seen.Add(entry.RelativePath))
            {
                throw new InvalidDataException("Журнал содержит недопустимый или повторяющийся путь документа.");
            }

            if (Directory.Exists(paths.Get(entry.RelativePath))
                || (entry.Existed && !File.Exists(paths.Get(BackupPath(index)))))
            {
                throw new InvalidDataException($"Журнал не может восстановить документ {entry.RelativePath}.");
            }
        }
    }

    private void PrepareWorkspace()
    {
        var workPath = paths.Get(WorkDirectory);
        Directory.CreateDirectory(workPath);
        ClearWorkspace(workPath);
    }

    private void Finish()
    {
        // Removing the journal commits the new snapshot or completes the rollback.
        File.Delete(paths.Get(JournalFile));
        try
        {
            var workPath = paths.Get(WorkDirectory);
            ClearWorkspace(workPath);
            Directory.Delete(workPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Remaining work files are ignored and can be cleared before a later transaction.
        }
    }

    private static void ClearWorkspace(string directory)
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            var attributes = ProjectPaths.TryGetSafeAttributes(path);
            if ((attributes & FileAttributes.Directory) == FileAttributes.Directory)
            {
                throw new InvalidDataException("Рабочая папка журнала содержит вложенную папку.");
            }

            File.Delete(path);
        }
    }

    private static string BackupPath(int index) => $"{WorkDirectory}/{index}.bak";

    private static string StagedPath(int index) => $"{WorkDirectory}/{index}.new";

    internal sealed record Change(string RelativePath, byte[]? Previous, byte[]? Next);

    private sealed record Journal(int Version, IReadOnlyList<JournalEntry> Entries);

    private sealed record JournalEntry(string RelativePath, bool Existed);
}
