using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using NovelEngine.Domain;
using NovelEngine.Runtime;
using NovelEngine.Storage;

namespace NovelEngine.Presentation;

public sealed partial class StoryView : UserControl
{
    private Bitmap? background;
    private (string Root, AssetDefinition Asset)? displayedAsset;

    public StoryView() => InitializeComponent();

    public event EventHandler? AdvanceRequested;
    public event EventHandler<Guid>? OptionChosen;

    public IReadOnlyList<Diagnostic> Diagnostics { get; private set; } = [];

    public void ShowSnapshot(RuntimeSnapshot snapshot, string root, IReadOnlyDictionary<Guid, AssetDefinition> assets)
    {
        var backgroundDiagnostic = ShowBackground(snapshot, root, assets);
        Diagnostics = backgroundDiagnostic is null ? snapshot.Diagnostics : [.. snapshot.Diagnostics, backgroundDiagnostic];
        DiagnosticsText.Text = string.Join(Environment.NewLine, Diagnostics.Select(diagnostic => diagnostic.Message));
        DiagnosticsPanel.IsVisible = Diagnostics.Count > 0;

        StoryPanel.IsVisible = true;
        StatusText.Text = snapshot.Status switch
        {
            RuntimeStatus.Ended => "История окончена.",
            RuntimeStatus.Faulted => "История остановлена.",
            _ => null
        };
        StatusText.IsVisible = StatusText.Text is not null;
        DialogueText.Text = snapshot.Dialogue?.Text;
        DialogueText.IsVisible = snapshot.Dialogue is not null;
        AdvanceButton.IsVisible = snapshot.Status == RuntimeStatus.Waiting && snapshot.Dialogue is not null;

        OptionsPanel.Children.Clear();
        OptionsPanel.IsVisible = snapshot.Options.Count > 0;
        foreach (var option in snapshot.Options)
        {
            var button = new Button
            {
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                Content = new TextBlock { Text = option.Text, TextWrapping = TextWrapping.Wrap }
            };
            button.Click += (_, _) => OptionChosen?.Invoke(this, option.Id);
            OptionsPanel.Children.Add(button);
        }
    }

    public void Clear()
    {
        ReleaseBackground();
        StoryPanel.IsVisible = false;
        DiagnosticsPanel.IsVisible = false;
        Diagnostics = [];
        DiagnosticsText.Text = null;
        DialogueText.Text = null;
        StatusText.Text = null;
        OptionsPanel.Children.Clear();
    }

    private void RequestAdvance(object? sender, RoutedEventArgs args) => AdvanceRequested?.Invoke(this, EventArgs.Empty);

    private Diagnostic? ShowBackground(RuntimeSnapshot snapshot, string root,
        IReadOnlyDictionary<Guid, AssetDefinition> assets)
    {
        if (snapshot.Stage.BackgroundAssetId is not { } id)
        {
            ReleaseBackground();
            return null;
        }

        if (!assets.TryGetValue(id, out var asset))
        {
            ReleaseBackground();
            return Report("missing-background", $"Фон {id:D} отсутствует в каталоге.");
        }

        var key = (root, asset);
        if (displayedAsset == key)
        {
            return null;
        }

        ReleaseBackground();
        try
        {
            if (asset.Kind != ImageAssetFiles.Kind)
            {
                throw new InvalidDataException("Ресурс должен быть изображением PNG или JPEG.");
            }

            using var file = File.OpenRead(ProjectStore.ResolveAssetPath(root, asset));
            if (AssetFileContent.IsLfsPointer(file))
            {
                return Report("lfs-background-unavailable", "Изображение Git LFS недоступно в этой копии проекта.");
            }
            background = ImageAssetFiles.Read(file, Path.GetExtension(asset.RelativePath));
            BackgroundImage.Source = background;
            displayedAsset = key;
            return null;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return Report("missing-background-file", $"Фон {id:D} не найден.");
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return Report("invalid-background", $"Фон {id:D} не удалось открыть. {exception.Message}");
        }

        Diagnostic Report(string code, string message) => new(code, message, snapshot.SceneId, snapshot.CommandId);
    }

    private void ReleaseBackground()
    {
        BackgroundImage.Source = null;
        background?.Dispose();
        background = null;
        displayedAsset = null;
    }
}
