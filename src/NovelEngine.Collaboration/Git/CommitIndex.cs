namespace NovelEngine.Collaboration.Git;

/// <summary>Works on a copy while holding Git's own lock for the active index.</summary>
internal sealed class CommitIndex : IDisposable
{
    private readonly string indexPath;
    private readonly string lockPath;
    private readonly FileStream indexLock;

    private CommitIndex(string indexPath, string lockPath, FileStream indexLock)
    {
        this.indexPath = indexPath;
        this.lockPath = lockPath;
        this.indexLock = indexLock;
        TemporaryPath = Path.Combine(Path.GetDirectoryName(indexPath)!, $"novelengine-index-{Guid.NewGuid():N}");
    }

    internal string TemporaryPath { get; }

    internal static CommitIndex Lock(string root)
    {
        var indexPath = Path.Combine(root, ".git", "index");
        var lockPath = indexPath + ".lock";
        FileStream indexLock;
        try
        {
            indexLock = new FileStream(lockPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
        catch (IOException)
        {
            throw new GitWorkspaceException("Не удалось заблокировать индекс Git. Повторите операцию после завершения других действий Git.");
        }

        var index = new CommitIndex(indexPath, lockPath, indexLock);
        try
        {
            if (File.Exists(indexPath))
                File.Copy(indexPath, index.TemporaryPath);
            return index;
        }
        catch
        {
            index.Dispose();
            throw;
        }
    }

    internal void Publish(CommitId commit)
    {
        try
        {
            File.Move(TemporaryPath, indexPath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new GitWorkspaceException($"Коммит {commit.Sha} создан, но не удалось обновить индекс Git.")
            {
                CommittedCommit = commit
            };
        }
    }

    public void Dispose()
    {
        try
        {
            File.Delete(TemporaryPath);
            File.Delete(TemporaryPath + ".lock");
        }
        finally
        {
            indexLock.Dispose();
            File.Delete(lockPath);
        }
    }
}
