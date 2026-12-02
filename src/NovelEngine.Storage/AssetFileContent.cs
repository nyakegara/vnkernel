namespace NovelEngine.Storage;

public static class AssetFileContent
{
    public static bool IsLfsPointer(Stream input)
    {
        ReadOnlySpan<byte> prefix = "version https://git-lfs.github.com/spec/v1"u8;
        Span<byte> header = stackalloc byte[prefix.Length + 1];
        var start = input.Position;
        try
        {
            return input.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length
                && header[..^1].SequenceEqual(prefix) && header[^1] is (byte)'\n' or (byte)'\r';
        }
        finally
        {
            input.Position = start;
        }
    }
}
