namespace NovelEngine.Storage;

internal class ProjectFileSystem
{
    internal async Task<byte[]> ReadAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var bytes = new MemoryStream();
        await stream.CopyToAsync(bytes, ct);
        return bytes.ToArray();
    }

    internal async Task<byte[]?> ReadIfExistsAsync(string path, CancellationToken ct)
    {
        try
        {
            return await ReadAsync(path, ct);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    internal async Task WriteNewAsync(string path, byte[] bytes, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 4096, FileOptions.Asynchronous);
        await stream.WriteAsync(bytes, ct);
        stream.Flush(flushToDisk: true);
    }

    internal virtual void ReplaceFile(string source, string destination) =>
        File.Move(source, destination, overwrite: true);

    internal async Task<FileStream?> OpenLockAsync(string path, bool write, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return write
                    ? new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
                    : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            catch (FileNotFoundException) when (!write)
            {
                return null;
            }
            catch (DirectoryNotFoundException) when (!write)
            {
                return null;
            }
            catch (IOException exception) when ((exception.HResult & 0xffff) is 11 or 32 or 33)
            {
                // EAGAIN on Unix, ERROR_SHARING_VIOLATION or ERROR_LOCK_VIOLATION on Windows.
                await Task.Delay(25, ct);
            }
        }
    }
}
