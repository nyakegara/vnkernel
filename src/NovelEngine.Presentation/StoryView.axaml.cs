using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NovelEngine.Domain;
using NovelEngine.Runtime;
using NovelEngine.Storage;

namespace NovelEngine.Presentation;

public sealed partial class StoryView : UserControl
{
    private Bitmap? background;
    private (string Root, AssetDefinition Asset)? displayedAsset;
    private RuntimeSnapshot? snapshot;
    private IReadOnlyList<DialogueState> dialogueHistory = [];
    private DisplayMode displayMode;
    private readonly string? appearancePath;
    private StoryPanelAppearance appearance;
    private StoryPanelAppearance savedAppearance;

    public StoryView() : this(StoryPanelAppearance.ResolvePath())
    {
    }

    internal StoryView(string? appearancePath)
    {
        InitializeComponent();
        this.appearancePath = appearancePath;
        savedAppearance = appearance = StoryPanelAppearance.Load(appearancePath);
        foreach (var color in new[] { LightPanelColor, SmokePanelColor, DarkPanelColor, BluePanelColor })
        {
            color.IsChecked = string.Equals(color.Tag as string, appearance.Palette.ToString(), StringComparison.Ordinal);
            color.IsCheckedChanged += ChangePanelColor;
        }

        PanelOpacity.Value = appearance.Opacity;
        PanelOpacity.ValueChanged += ChangePanelOpacity;
        AppearanceButton.Flyout!.Closed += SavePanelAppearance;
        ApplyPanelAppearance();

        StageFrame.AttachedToVisualTree += (_, _) => FocusStage();
        StageFrame.PointerReleased += OnStageClick;
        StageFrame.AddHandler(KeyDownEvent, OnStageKeyDown, RoutingStrategies.Tunnel);
        StageFrame.AddHandler(PointerWheelChangedEvent, OnStageWheel, RoutingStrategies.Tunnel);
    }

    public event EventHandler? AdvanceRequested;
    public event EventHandler<Guid>? OptionChosen;

    public IReadOnlyList<Diagnostic> Diagnostics { get; private set; } = [];

    public void ShowSnapshot(RuntimeSnapshot snapshot, string root, IReadOnlyDictionary<Guid, AssetDefinition> assets,
        IReadOnlyList<DialogueState>? dialogueHistory = null)
    {
        this.snapshot = snapshot;
        StageFrame.Focusable = true;
        this.dialogueHistory = dialogueHistory ?? (snapshot.Dialogue is { } dialogue ? [dialogue] : []);
        var backgroundDiagnostic = ShowBackground(snapshot, root, assets);
        Diagnostics = backgroundDiagnostic is null ? snapshot.Diagnostics : [.. snapshot.Diagnostics, backgroundDiagnostic];
        DiagnosticsText.Text = string.Join(Environment.NewLine, Diagnostics.Select(diagnostic => diagnostic.Message));
        SetDisplayMode(DisplayMode.Dialogue);

        StatusText.Text = snapshot.Status switch
        {
            RuntimeStatus.Ended => "История окончена.",
            RuntimeStatus.Faulted => "История остановлена.",
            _ => null
        };
        StatusText.IsVisible = StatusText.Text is not null;
        DialogueText.Text = snapshot.Dialogue?.Text;
        DialogueText.IsVisible = snapshot.Dialogue is not null;

        OptionsPanel.Children.Clear();
        OptionsPanel.IsVisible = snapshot.Options.Count > 0;
        foreach (var option in snapshot.Options)
        {
            var button = new Button
            {
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                Theme = (ControlTheme)Resources["StoryChoiceButton"]!,
                Content = new TextBlock { Text = option.Text, TextWrapping = TextWrapping.Wrap }
            };
            button.Click += (_, args) =>
            {
                args.Handled = true;
                FocusStage();
                OptionChosen?.Invoke(this, option.Id);
            };
            OptionsPanel.Children.Add(button);
        }
    }

    public void Clear()
    {
        snapshot = null;
        StageFrame.Focusable = false;
        dialogueHistory = [];
        ReleaseBackground();
        SetDisplayMode(DisplayMode.Dialogue);
        Diagnostics = [];
        DiagnosticsText.Text = null;
        DialogueText.Text = null;
        HistoryText.Text = null;
        StatusText.Text = null;
        OptionsPanel.Children.Clear();
    }

    internal void FocusStage()
    {
        if (snapshot is not null)
        {
            StageFrame.Focus();
        }
    }

    private void OnStageClick(object? sender, PointerReleasedEventArgs args)
    {
        if (args.InitialPressMouseButton == MouseButton.Left && !IsControlInput(args.Source) && snapshot is not null)
        {
            args.Handled = true;
            FocusStage();
            RestoreOrAdvance();
        }
    }

    private void OnStageKeyDown(object? sender, KeyEventArgs args)
    {
        if (snapshot is null)
        {
            return;
        }

        if (args.Key == Key.Escape && displayMode != DisplayMode.Dialogue)
        {
            args.Handled = true;
            SetDisplayMode(DisplayMode.Dialogue);
        }
        else if (args.Key is Key.Space or Key.Enter && !IsControlInput(args.Source))
        {
            args.Handled = true;
            RestoreOrAdvance();
        }
    }

    private void OnStageWheel(object? sender, PointerWheelEventArgs args)
    {
        if (snapshot is null || args.Delta.Y == 0)
        {
            return;
        }

        if (args.Delta.Y < 0)
        {
            args.Handled = true;
            SetDisplayMode(DisplayMode.Background);
        }
        else if (displayMode != DisplayMode.History)
        {
            args.Handled = true;
            SetDisplayMode(DisplayMode.History);
        }
    }

    private void RestoreOrAdvance()
    {
        if (displayMode != DisplayMode.Dialogue)
        {
            SetDisplayMode(DisplayMode.Dialogue);
        }
        else if (snapshot is { Status: RuntimeStatus.Waiting, Dialogue: not null })
        {
            AdvanceRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OpenHistory(object? sender, RoutedEventArgs args) => SetDisplayMode(DisplayMode.History);

    private void CloseHistory(object? sender, RoutedEventArgs args) => SetDisplayMode(DisplayMode.Dialogue);

    private void HideDialogue(object? sender, RoutedEventArgs args) => SetDisplayMode(DisplayMode.Background);

    private void SetDisplayMode(DisplayMode mode)
    {
        if (mode != DisplayMode.Dialogue || snapshot is null)
        {
            AppearanceButton.Flyout!.Hide();
        }

        StoryPanel.IsVisible = snapshot is not null && mode == DisplayMode.Dialogue;
        DiagnosticsPanel.IsVisible = StoryPanel.IsVisible && Diagnostics.Count > 0;
        HistoryPanel.IsVisible = snapshot is not null && mode == DisplayMode.History;
        if (HistoryPanel.IsVisible)
        {
            HistoryText.Text = dialogueHistory.Count == 0
                ? "Пока нет реплик."
                : string.Join(Environment.NewLine + Environment.NewLine, dialogueHistory.Select(dialogue => dialogue.Text));
            Dispatcher.UIThread.Post(() =>
            {
                if (HistoryPanel.IsVisible)
                {
                    HistoryScroll.ScrollToEnd();
                }
            }, DispatcherPriority.Loaded);
        }

        if (mode != displayMode)
        {
            FocusStage();
        }

        displayMode = mode;
    }

    private void ChangePanelColor(object? sender, RoutedEventArgs args)
    {
        if (sender is RadioButton { IsChecked: true, Tag: string palette }
            && Enum.TryParse<StoryPanelPalette>(palette, out var selected))
        {
            appearance = appearance with { Palette = selected };
            ApplyPanelAppearance();
        }
    }

    private void ChangePanelOpacity(object? sender, RangeBaseValueChangedEventArgs args)
    {
        appearance = appearance with { Opacity = (int)Math.Round(args.NewValue) };
        ApplyPanelAppearance();
    }

    private void SavePanelAppearance(object? sender, EventArgs args)
    {
        if (appearance != savedAppearance)
        {
            appearance.Save(appearancePath);
            savedAppearance = appearance;
        }

        FocusStage();
    }

    private void ApplyPanelAppearance()
    {
        var (fill, isDark) = appearance.Palette switch
        {
            StoryPanelPalette.Smoke => (Color.Parse("#E5E9EE"), false),
            StoryPanelPalette.Dark => (Color.Parse("#11151C"), true),
            StoryPanelPalette.Blue => (Color.Parse("#091728"), true),
            _ => (Color.Parse("#FFF4DE"), false)
        };
        var foreground = isDark ? Color.Parse("#FFFDF8") : Color.Parse("#28242A");
        var outline = isDark ? Color.Parse("#EE10121A") : Color.Parse("#FAFFFDF6");
        var choice = isDark ? Color.Parse("#D41A202B") : Color.Parse("#DCFFF7E9");
        var pressed = isDark ? Color.Parse("#F1333C4B") : Color.Parse("#F3FFFFFF");
        var choicePressed = isDark ? Color.Parse("#FF4A566A") : Color.Parse("#FFFFF1D9");
        var rule = isDark ? Color.Parse("#57E4D6BA") : Color.Parse("#554D4030");
        StoryPanelTheme.RequestedThemeVariant = isDark ? ThemeVariant.Dark : ThemeVariant.Light;
        DialogueSurface.Background = new LinearGradientBrush
        {
            StartPoint = Avalonia.RelativePoint.TopLeft,
            EndPoint = new Avalonia.RelativePoint(0, 1, Avalonia.RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(Tint(0), 0),
                new GradientStop(Tint(0.52), 0.18),
                new GradientStop(Tint(0.87), 0.46),
                new GradientStop(Tint(1), 1)
            ]
        };
        StoryPanel.Resources["StoryTextBrush"] = new SolidColorBrush(foreground);
        StoryPanel.Resources["StoryTextEdge"] = new DropShadowEffect
        {
            Color = outline, BlurRadius = 2, OffsetX = 0, OffsetY = 0
        };
        StoryPanel.Resources["StoryChoiceBrush"] = new SolidColorBrush(choice);
        StoryPanel.Resources["StoryPressedBrush"] = new SolidColorBrush(pressed);
        StoryPanel.Resources["StoryChoicePressedBrush"] = new SolidColorBrush(choicePressed);
        StoryPanel.Resources["StoryRuleBrush"] = new SolidColorBrush(rule);
        PanelOpacityText.Text = $"{appearance.Opacity}%";

        Color Tint(double strength) => Color.FromArgb((byte)Math.Round(appearance.Opacity * 255 / 100d * strength),
            fill.R, fill.G, fill.B);
    }

    private static bool IsControlInput(object? source) =>
        source is Avalonia.Visual visual && visual.GetSelfAndVisualAncestors().Any(target => target is Button or ScrollBar);

    private enum DisplayMode
    {
        Dialogue,
        History,
        Background
    }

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
