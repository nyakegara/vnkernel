using System.Text.Json;
using System.Text.Json.Serialization;

namespace NovelEngine.Presentation;

internal enum StoryPanelPalette
{
    Light,
    Smoke,
    Dark,
    Blue
}

internal sealed record StoryPanelAppearance(StoryPanelPalette Palette, int Opacity)
{
    private const int MinimumOpacity = 60;
    private static readonly StoryPanelAppearance Default = new(StoryPanelPalette.Light, MinimumOpacity);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter<StoryPanelPalette>(allowIntegerValues: false) }
    };

    public static string? ResolvePath()
    {
        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrEmpty(localData) ? null : Path.Combine(localData, "NovelEngine", "story-panel.json");
    }

    public static StoryPanelAppearance Load(string? path)
    {
        if (path is null)
        {
            return Default;
        }

        try
        {
            var stored = JsonSerializer.Deserialize<StoryPanelAppearance>(File.ReadAllText(path), JsonOptions);
            return stored is { Opacity: >= MinimumOpacity and <= 100 }
                ? stored
                : Default with { Palette = stored?.Palette ?? Default.Palette };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return Default;
        }
    }

    public void Save(string? path)
    {
        if (path is null)
        {
            return;
        }

        var directory = Path.GetDirectoryName(path)!;
        var temporary = Path.Combine(directory, $".story-panel-{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception cleanupException) when (cleanupException is IOException or UnauthorizedAccessException)
            {
                // Reading preferences will keep using the last successfully saved file.
            }
        }
    }
}
