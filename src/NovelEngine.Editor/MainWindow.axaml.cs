using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using NovelEngine.Editor.Collaboration;
using NovelEngine.Editor.Scenes;

namespace NovelEngine.Editor;

public sealed partial class MainWindow : Window
{
    private bool projectOperation;
    private SceneEditorViewModel? currentDocument;
    private bool closingConfirmed;
    private bool closingPrompt;

    public MainWindow() : this(null) { }

    public MainWindow(string? root)
    {
        InitializeComponent();
        if (root is not null)
        {
            Opened += async (_, _) => await UseProjectAsync(() => Task.FromResult<string?>(root), SceneEditorViewModel.LoadAsync);
        }

        Closing += ConfirmClosing;
    }

    private async void CreateProject(object? sender, RoutedEventArgs args)
    {
        var title = ProjectName.Text;
        if (string.IsNullOrWhiteSpace(title))
        {
            ProjectStatus.Text = "Введите название нового проекта.";
            ProjectName.Focus();
            return;
        }

        await UseProjectAsync(
            () => ChooseFolderAsync("Выберите пустую папку нового проекта"),
            (root, ct) => SceneEditorViewModel.CreateAsync(root, title, ct));
    }

    private async void OpenProject(object? sender, RoutedEventArgs args) =>
        await UseProjectAsync(() => ChooseFolderAsync("Открыть папку проекта"), SceneEditorViewModel.LoadAsync);

    private async Task UseProjectAsync(Func<Task<string?>> chooseFolder,
        Func<string, CancellationToken, Task<SceneEditorViewModel>> load)
    {
        if (projectOperation || Editor.IsBusy)
        {
            return;
        }

        projectOperation = true;
        ProjectButtons.IsEnabled = false;
        Editor.IsEnabled = false;
        try
        {
            if (await chooseFolder() is not { } root)
            {
                return;
            }

            var discard = Editor.HasUnsavedChanges();
            if (discard && !await ConfirmDiscardAsync())
            {
                return;
            }

            var document = await load(root, CancellationToken.None);
            if (discard)
            {
                await Editor.DiscardPendingImportsAsync();
            }

            Editor.Open(document);
            currentDocument = document;
            ChangesButton.IsEnabled = OperatingSystem.IsWindows();
            BuildGameButton.IsEnabled = true;
            Editor.IsVisible = true;
            ProjectTitle.Text = document.Project.Manifest.Title;
            Title = $"{document.Project.Manifest.Title} — редактор новелл";
            ProjectStatus.Text = document.Root;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException or System.Text.Json.JsonException)
        {
            ProjectStatus.Text = $"Не удалось открыть проект. {exception.Message}";
        }
        finally
        {
            projectOperation = false;
            ProjectButtons.IsEnabled = true;
            Editor.IsEnabled = true;
        }
    }

    private async void OpenChanges(object? sender, RoutedEventArgs args)
    {
        if (!OperatingSystem.IsWindows() || currentDocument is not { } document || projectOperation || Editor.IsBusy)
            return;

        await new ChangesWindow(document, Editor.SaveCurrentAsync, Editor.HasUnsavedChanges).ShowDialog(this);
    }

    private async void OpenBuildGame(object? sender, RoutedEventArgs args)
    {
        if (currentDocument is not { } document || projectOperation || Editor.IsBusy)
            return;

        if (Editor.HasUnsavedChanges())
        {
            ProjectStatus.Text = "Сохраните проект перед сборкой игры.";
            return;
        }

        await new Packaging.BuildGameWindow(document.Project, document.Root).ShowDialog(this);
    }

    private async Task<string?> ChooseFolderAsync(string title)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title });
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }

    private async void ConfirmClosing(object? sender, WindowClosingEventArgs args)
    {
        if (closingConfirmed)
        {
            return;
        }

        if (projectOperation || Editor.IsBusy || closingPrompt)
        {
            args.Cancel = true;
            return;
        }

        if (!Editor.HasUnsavedChanges())
        {
            return;
        }

        args.Cancel = true;
        closingPrompt = true;
        try
        {
            if (await ConfirmDiscardAsync())
            {
                ProjectButtons.IsEnabled = false;
                Editor.IsEnabled = false;
                await Editor.DiscardPendingImportsAsync();
                closingConfirmed = true;
                Close();
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException
            or NotSupportedException or System.Text.Json.JsonException)
        {
            ProjectStatus.Text = $"Не удалось удалить несохранённые ресурсы. {exception.Message}";
        }
        finally
        {
            closingPrompt = false;
            ProjectButtons.IsEnabled = true;
            Editor.IsEnabled = true;
        }
    }

    private Task<bool> ConfirmDiscardAsync()
    {
        var keep = new Button { Content = "Вернуться", IsCancel = true, IsDefault = true };
        var discard = new Button { Content = "Продолжить без сохранения" };
        var dialog = new Window
        {
            Title = "Несохранённые изменения",
            SizeToContent = SizeToContent.WidthAndHeight,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(16), Spacing = 16,
                Children =
                {
                    new TextBlock { Text = "В текущем проекте есть несохранённые изменения." },
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8,
                        Children = { keep, discard }
                    }
                }
            }
        };
        keep.Click += (_, _) => dialog.Close(false);
        discard.Click += (_, _) => dialog.Close(true);
        return dialog.ShowDialog<bool>(this);
    }
}
