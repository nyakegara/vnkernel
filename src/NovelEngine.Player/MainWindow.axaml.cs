using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using NovelEngine.Presentation;
using NovelEngine.Storage;

namespace NovelEngine.Player;

public sealed partial class MainWindow : Window
{
    private readonly string? initialRoot;

    public MainWindow() : this(null) { }

    public MainWindow(string? root)
    {
        InitializeComponent();
        initialRoot = root ?? (File.Exists(Path.Combine(AppContext.BaseDirectory, "story", "project.json"))
            ? Path.Combine(AppContext.BaseDirectory, "story")
            : null);
        Opened += OpenInitialProject;
        Closed += (_, _) => Playback.ShowPlayback(null);
    }

    public async Task OpenProjectAsync(string root, string? profileRoot = null)
    {
        var fullPath = Path.GetFullPath(root);
        var project = await new ProjectStore().LoadAsync(fullPath);
        var playback = new StoryPlayback(project, fullPath, profileRoot);
        Playback.ShowPlayback(playback);
        Title = project.Manifest.Title;
        ProjectStatus.IsVisible = false;
    }

    private async void OpenInitialProject(object? sender, EventArgs args)
    {
        if (initialRoot is not null)
        {
            await TryOpenAsync(() => Task.FromResult<string?>(initialRoot));
        }
    }

    private async void ChooseProject(object? sender, RoutedEventArgs args) => await TryOpenAsync(async () =>
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Открыть папку проекта"
        });
        return folders.FirstOrDefault()?.TryGetLocalPath();
    });

    private async Task TryOpenAsync(Func<Task<string?>> choose)
    {
        OpenButton.IsEnabled = false;
        Playback.IsEnabled = false;
        try
        {
            if (await choose() is { } root)
            {
                await OpenProjectAsync(root);
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException or System.Text.Json.JsonException)
        {
            ProjectStatus.Text = $"Не удалось открыть проект. {exception.Message}";
            ProjectStatus.IsVisible = true;
        }
        finally
        {
            OpenButton.IsEnabled = true;
            Playback.IsEnabled = true;
        }
    }
}
