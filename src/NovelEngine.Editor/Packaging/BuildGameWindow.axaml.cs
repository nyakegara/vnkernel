using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using NovelEngine.Domain;
using NovelEngine.Packaging;

namespace NovelEngine.Editor.Packaging;

public sealed partial class BuildGameWindow : Window
{
    private readonly ProjectSnapshot project;
    private readonly string projectRoot;
    private CancellationTokenSource? buildCancellation;

    public BuildGameWindow(ProjectSnapshot savedProject, string projectRoot)
    {
        InitializeComponent();
        project = savedProject;
        this.projectRoot = projectRoot;
        GameName.Text = project.Manifest.Title;
        VersionField.Text = project.Manifest.StoryVersion;
        Closing += CancelOnClose;
    }

    private async void ChooseOutput(object? sender, RoutedEventArgs args)
    {
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Выберите папку для установщика"
            });
            if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path)
            {
                OutputPath.Text = path;
            }
        }
        catch (Exception exception) when (IsOperationError(exception))
        {
            BuildStatus.Text = $"Не удалось выбрать папку. {exception.Message}";
        }
    }

    private async void ChooseCompiler(object? sender, RoutedEventArgs args) =>
        await ChooseFileAsync(CompilerPath, "Выберите доверенный ISCC.exe", "Компилятор Inno Setup", "ISCC.exe");

    private async void ChooseIcon(object? sender, RoutedEventArgs args) =>
        await ChooseFileAsync(IconPath, "Выберите значок установщика", "Значки Windows", "*.ico");

    private async Task ChooseFileAsync(TextBox field, string title, string fileType, string pattern)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = title,
                FileTypeFilter = [new FilePickerFileType(fileType) { Patterns = [pattern] }]
            });
            if (files.FirstOrDefault()?.TryGetLocalPath() is { } path)
            {
                field.Text = path;
            }
        }
        catch (Exception exception) when (IsOperationError(exception))
        {
            BuildStatus.Text = $"Не удалось выбрать файл. {exception.Message}";
        }
    }

    private async void Build(object? sender, RoutedEventArgs args)
    {
        if (buildCancellation is not null)
        {
            return;
        }

        var compiler = CompilerPath.Text?.Trim() ?? "";
        var output = OutputPath.Text?.Trim() ?? "";
        if (!Path.IsPathFullyQualified(compiler) ||
            !Path.GetFileName(compiler).Equals("ISCC.exe", StringComparison.OrdinalIgnoreCase))
        {
            BuildStatus.Text = "Укажите полный путь к доверенному ISCC.exe из установки Inno Setup.";
            CompilerPath.Focus();
            return;
        }
        if (!Path.IsPathFullyQualified(output))
        {
            BuildStatus.Text = "Выберите папку для установщика или введите полный путь.";
            OutputPath.Focus();
            return;
        }

        var options = new BuildOptions(projectRoot, output, VersionField.Text?.Trim() ?? "", GameName.Text ?? "",
            Author.Text ?? "", string.IsNullOrWhiteSpace(IconPath.Text) ? null : IconPath.Text.Trim(), compiler);
        using var cancellation = new CancellationTokenSource();
        buildCancellation = cancellation;
        SetBuilding(true);
        BuildStatus.Text = "Собирается установщик Windows…";
        try
        {
            var result = await Task.Run(() => new GameBuilder().BuildAsync(project, options, cancellation.Token),
                cancellation.Token);
            BuildStatus.Text = $"Установщик готов\n{result.SetupPath}\n\nSHA-256\n{result.Sha256}";
            if (result.Report.RetainedStagingDirectory is { } staging)
            {
                BuildStatus.Text += $"\n\nНе удалось удалить временную папку сборки\n{staging}";
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            BuildStatus.Text = "Сборка отменена.";
        }
        catch (Exception exception) when (IsOperationError(exception))
        {
            BuildStatus.Text = $"Не удалось собрать установщик. {exception.Message}";
        }
        finally
        {
            buildCancellation = null;
            SetBuilding(false);
        }
    }

    private void CloseOrCancel(object? sender, RoutedEventArgs args)
    {
        if (buildCancellation is null)
        {
            Close();
        }
        else
        {
            CancelBuild();
        }
    }

    private void CancelOnClose(object? sender, WindowClosingEventArgs args)
    {
        if (buildCancellation is not null)
        {
            args.Cancel = true;
            CancelBuild();
        }
    }

    private void CancelBuild()
    {
        CloseButton.IsEnabled = false;
        BuildStatus.Text = "Сборка отменяется…";
        buildCancellation?.Cancel();
    }

    private void SetBuilding(bool building)
    {
        Fields.IsEnabled = !building;
        BuildButton.IsEnabled = !building;
        BuildProgress.IsVisible = building;
        CloseButton.IsEnabled = true;
        CloseButton.Content = building ? "Отменить сборку" : "Закрыть";
    }

    private static bool IsOperationError(Exception exception) =>
        exception is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException
            or ArgumentException or NotSupportedException or Win32Exception;
}
