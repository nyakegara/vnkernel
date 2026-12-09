using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using NovelEngine.Domain;

namespace NovelEngine.Editor.Scenes;

public sealed partial class SceneEditorView : UserControl
{
    private SceneEditorViewModel? model;
    private CommandFields? fields;
    private int commandIndex = -1;
    private bool refreshing;

    public SceneEditorView()
    {
        InitializeComponent();
        // Avalonia clears an item's content before recycling its list row.
        SceneList.ItemTemplate = new FuncDataTemplate<SceneDocument>((scene, _) => scene is null ? null : new TextBlock
        {
            Text = scene.Id == model?.Project.Manifest.EntrySceneId ? $"{scene.Name} (начальная)" : scene.Name,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        CommandList.ItemTemplate = new FuncDataTemplate<StoryCommand>((command, _) => new TextBlock
        {
            Text = CommandFields.Caption(command),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        });
        CommandKinds.ItemsSource = Enum.GetValues<CommandKind>();
        CommandKinds.ItemTemplate = new FuncDataTemplate<CommandKind>((kind, _) => new TextBlock { Text = CommandFields.Label(kind) });
        CommandKinds.SelectedItem = CommandKind.Say;
    }

    public bool IsBusy { get; private set; }

    public void Open(SceneEditorViewModel model)
    {
        this.model = model;
        Preview.ShowPlayback(null);
        StopPreviewButton.IsEnabled = false;
        WorkTabs.SelectedIndex = 0;
        EditorStatus.Text = null;
        RefreshCatalogs();
        RefreshCommands(-1);
    }

    public bool HasUnsavedChanges()
    {
        if (model is null)
        {
            return false;
        }

        return !TryApplyFields() || model.IsDirty;
    }

    internal Task DiscardPendingImportsAsync() => model?.DiscardPendingImportsAsync() ?? Task.CompletedTask;

    private void RefreshCatalogs()
    {
        if (model is null)
        {
            return;
        }

        var project = model.Project;
        refreshing = true;
        SceneList.ItemsSource = project.Scenes.Values.OrderBy(scene => scene.Name).ToArray();
        SceneList.SelectedItem = model.SelectedScene;
        refreshing = false;
        VariableList.ItemsSource = project.Variables.Values.OrderBy(variable => variable.Name).Select(Describe).ToArray();
        AssetList.ItemsSource = project.Assets.Values.Select(asset => Path.GetFileName(asset.RelativePath)).ToArray();
        CurrentSceneText.Text = model.SelectedScene?.Name;
        EntrySceneButton.IsEnabled = model.SelectedScene is { } scene && project.Manifest.EntrySceneId != scene.Id;
        AddCommandButton.IsEnabled = model.SelectedScene is not null;
        StartPreviewButton.IsEnabled = model.SelectedScene is not null;
    }

    private void RefreshCommands(int index)
    {
        var commands = model?.SelectedScene?.Commands ?? [];
        commandIndex = index;
        refreshing = true;
        CommandList.ItemsSource = commands;
        CommandList.SelectedIndex = commandIndex;
        refreshing = false;

        fields = model is not null && commandIndex >= 0
            ? new CommandFields(model.Project, model.Scene.Id, commands[commandIndex])
            : null;
        EditFields.Content = fields?.Control;
        ApplyCommandButton.IsEnabled = fields is not null;
        RemoveCommandButton.IsEnabled = fields is not null;
        MoveUpButton.IsEnabled = commandIndex > 0;
        MoveDownButton.IsEnabled = commandIndex >= 0 && commandIndex < commands.Count - 1;
    }

    private void ChangeScene(object? sender, SelectionChangedEventArgs args)
    {
        if (refreshing || model is null || SceneList.SelectedItem is not SceneDocument scene || model.SelectedScene?.Id == scene.Id)
        {
            return;
        }

        if (!TryApplyFields())
        {
            refreshing = true;
            SceneList.SelectedItem = model.SelectedScene;
            refreshing = false;
            return;
        }

        model.Open(model.Project, scene.Id);
        RefreshCatalogs();
        RefreshCommands(-1);
    }

    private void ChangeCommand(object? sender, SelectionChangedEventArgs args)
    {
        if (refreshing || model is null)
        {
            return;
        }

        if (!TryApplyFields())
        {
            refreshing = true;
            CommandList.SelectedIndex = commandIndex;
            refreshing = false;
            return;
        }

        RefreshCommands(CommandList.SelectedIndex);
    }

    private bool TryApplyFields()
    {
        try
        {
            if (fields is not null)
            {
                model!.ApplyEdit(fields.Read());
            }

            return true;
        }
        catch (ArgumentException exception)
        {
            EditorStatus.Text = exception.Message;
            return false;
        }
    }

    private void ApplyCommand(object? sender, RoutedEventArgs args)
    {
        if (TryApplyFields())
        {
            RefreshCommands(commandIndex);
            EditorStatus.Text = "Параметры применены.";
        }
    }

    private void AddScene(object? sender, RoutedEventArgs args)
    {
        if (model is not { } document || !TryApplyFields())
        {
            return;
        }

        try
        {
            var scene = document.AddScene(SceneName.Text ?? "");
            document.Open(document.Project, scene.Id);
            if (!document.Project.Scenes.ContainsKey(document.Project.Manifest.EntrySceneId))
            {
                document.SetEntryScene();
            }

            SceneName.Clear();
            RefreshCatalogs();
            RefreshCommands(-1);
            EditorStatus.Text = $"Добавлена сцена «{scene.Name}».";
        }
        catch (ArgumentException exception)
        {
            EditorStatus.Text = exception.Message;
        }
    }

    private void SetEntryScene(object? sender, RoutedEventArgs args)
    {
        if (model is not { SelectedScene: not null } document || !TryApplyFields())
        {
            return;
        }

        document.SetEntryScene();
        RefreshCatalogs();
        EditorStatus.Text = $"Начальная сцена — «{document.Scene.Name}».";
    }

    private void ChangeVariableKind(object? sender, SelectionChangedEventArgs args)
    {
        if (NumberDefault is not null && FlagDefault is not null)
        {
            NumberDefault.IsVisible = VariableKinds.SelectedIndex == 0;
            FlagDefault.IsVisible = !NumberDefault.IsVisible;
        }
    }

    private void AddVariable(object? sender, RoutedEventArgs args)
    {
        if (model is not { } document || !TryApplyFields())
        {
            return;
        }

        try
        {
            VariableValue value = VariableKinds.SelectedIndex == 0
                ? new VariableValue.Number(AuthoringFields.ReadNumber(NumberDefault))
                : new VariableValue.Flag(FlagDefault.IsChecked == true);
            var variable = document.AddVariable(VariableName.Text ?? "", value);
            VariableName.Clear();
            RefreshCatalogs();
            RefreshCommands(commandIndex);
            EditorStatus.Text = $"Добавлена переменная «{variable.Name}».";
        }
        catch (ArgumentException exception)
        {
            EditorStatus.Text = exception.Message;
        }
    }

    private void AddCommand(object? sender, RoutedEventArgs args)
    {
        if (model is not { SelectedScene: not null } document || CommandKinds.SelectedItem is not CommandKind kind || !TryApplyFields())
        {
            return;
        }

        document.AddCommand(CommandFields.Create(kind, document.Scene, document.Project));
        RefreshCommands(document.Scene.Commands.Count - 1);
        EditorStatus.Text = null;
    }

    private void RemoveCommand(object? sender, RoutedEventArgs args)
    {
        if (model is { } document && commandIndex >= 0)
        {
            document.RemoveCommand(document.Scene.Commands[commandIndex].Id);
            RefreshCommands(Math.Min(commandIndex, document.Scene.Commands.Count - 1));
            EditorStatus.Text = null;
        }
    }

    private void MoveUp(object? sender, RoutedEventArgs args) => MoveCommand(-1);
    private void MoveDown(object? sender, RoutedEventArgs args) => MoveCommand(1);

    private void MoveCommand(int offset)
    {
        if (model is not { } document || commandIndex < 0 || !TryApplyFields())
        {
            return;
        }

        var next = commandIndex + offset;
        if (next >= 0 && next < document.Scene.Commands.Count)
        {
            document.MoveCommand(document.Scene.Commands[commandIndex].Id, next);
            RefreshCommands(next);
            EditorStatus.Text = null;
        }
    }

    private async void SaveProject(object? sender, RoutedEventArgs args) =>
        await RunFileOperationAsync(async () => { await SaveCurrentAsync(); });

    internal async Task<bool> SaveCurrentAsync()
    {
        if (model is not { } document || !TryApplyFields())
        {
            return false;
        }

        await document.SaveAsync();
        RefreshCommands(commandIndex);
        EditorStatus.Text = "Проект сохранён.";
        return true;
    }

    private async void ImportBackground(object? sender, RoutedEventArgs args)
    {
        if (model is not { } document || TopLevel.GetTopLevel(this) is not { } window || !TryApplyFields())
        {
            return;
        }

        await RunFileOperationAsync(async () =>
        {
            var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Импортировать фон",
                FileTypeFilter = [new FilePickerFileType("Изображения PNG и JPEG") { Patterns = ["*.png", "*.jpg", "*.jpeg"] }]
            });
            if (files.FirstOrDefault()?.TryGetLocalPath() is { } source)
            {
                var asset = await document.ImportBackgroundAsync(source);
                RefreshCatalogs();
                RefreshCommands(commandIndex);
                EditorStatus.Text = $"Фон «{Path.GetFileName(source)}» добавлен как {Path.GetFileName(asset.RelativePath)}.";
            }
        });
    }

    private void StartPreview(object? sender, RoutedEventArgs args)
    {
        if (model is { SelectedScene: not null } document && TryApplyFields())
        {
            RefreshCommands(commandIndex);
            Preview.ShowPlayback(document.StartPreview());
            StopPreviewButton.IsEnabled = true;
            WorkTabs.SelectedIndex = 1;
            EditorStatus.Text = $"Предпросмотр сцены «{document.Scene.Name}».";
        }
    }

    private void StopPreview(object? sender, RoutedEventArgs args)
    {
        Preview.ShowPlayback(null);
        StopPreviewButton.IsEnabled = false;
        WorkTabs.SelectedIndex = 0;
        EditorStatus.Text = null;
    }

    private async Task RunFileOperationAsync(Func<Task> operation)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        EditorPanel.IsEnabled = false;
        try
        {
            await operation();
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException
            or NotSupportedException or System.Text.Json.JsonException)
        {
            EditorStatus.Text = $"Операция с проектом не выполнена. {exception.Message}";
        }
        finally
        {
            IsBusy = false;
            EditorPanel.IsEnabled = true;
        }
    }

    private static string Describe(VariableDefinition variable) => variable.DefaultValue switch
    {
        VariableValue.Number number => $"{variable.Name} = {number.Value}",
        VariableValue.Flag flag => $"{variable.Name} = {(flag.Value ? "истина" : "ложь")}",
        _ => variable.Name
    };
}
