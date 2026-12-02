using Avalonia.Media.Imaging;

namespace NovelEngine.Presentation;

public static class ImageAssetFiles
{
    public const string Kind = "image";

    public static string Validate(Stream input, string extension)
    {
        using var bitmap = Read(input, extension);
        input.Position = 0;
        return extension.ToLowerInvariant();
    }

    internal static Bitmap Read(Stream input, string extension)
    {
        ReadOnlySpan<byte> signature = extension.ToLowerInvariant() switch
        {
            ".png" => [137, 80, 78, 71, 13, 10, 26, 10],
            ".jpg" or ".jpeg" => [255, 216, 255],
            _ => throw new InvalidDataException("Выберите изображение PNG или JPEG.")
        };

        Span<byte> header = stackalloc byte[signature.Length];
        if (input.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) != header.Length
            || !header.SequenceEqual(signature))
        {
            throw new InvalidDataException("Содержимое файла не соответствует формату PNG или JPEG.");
        }

        input.Position = 0;
        try
        {
            return new Bitmap(input);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            throw new InvalidDataException("Не удалось прочитать изображение.", exception);
        }
    }
}
