using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Skia;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;
using NovelEngine.Domain;
using NovelEngine.Editor.Scenes;
using NovelEngine.Presentation;
using NovelEngine.Runtime;
using NovelEngine.Storage;
using PlayerWindow = NovelEngine.Player.MainWindow;

namespace NovelEngine.Ui.Tests;

[Collection("Avalonia UI")]
public sealed class SceneAuthoringTests
{
    [Fact]
    public Task ClickingLighthouseSceneShowsItsCommands() => OnUi(async directory =>
    {
        var model = await SceneEditorViewModel.CreateAsync(directory.Root, "Огонь на мысе");
        var entryId = model.Project.Manifest.EntrySceneId;
        model.AddCommand(new SayCommand(Guid.NewGuid(), Guid.NewGuid(), "На развилке."));
        var lighthouse = model.AddScene("Маяк");
        model.Open(model.Project, lighthouse.Id);
        var command = new SayCommand(Guid.NewGuid(), Guid.NewGuid(), "Ты зажигаешь маяк.");
        model.AddCommand(command);
        model.Open(model.Project, entryId);

        var editor = new SceneEditorView();
        editor.Open(model);
        var window = new Window { Width = 1200, Height = 750, Content = editor };
        window.Show();
        try
        {
            var scenes = Find<ListBox>(editor, "SceneList");
            var row = Assert.Single(scenes.GetVisualDescendants().OfType<ListBoxItem>(),
                item => item.Content is SceneDocument scene && scene.Id == lighthouse.Id);
            var center = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window);
            Assert.NotNull(center);
            window.MouseDown(center.Value, MouseButton.Left);
            window.MouseUp(center.Value, MouseButton.Left);

            Assert.Equal(lighthouse.Id, model.SelectedScene?.Id);
            Assert.Equal("Маяк", Find<TextBlock>(editor, "CurrentSceneText").Text);
            Assert.Equal(command, Assert.Single(Find<ListBox>(editor, "CommandList").Items));
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task AuthorCanCreateChoiceWithoutCode() => OnUi(async directory =>
    {
        var model = await SceneEditorViewModel.CreateAsync(directory.Root, "Рассвет");
        var shore = model.AddScene("Берег");
        var town = model.AddScene("Город");
        model.Open(model.Project, model.Project.Manifest.EntrySceneId);

        var editor = new SceneEditorView();
        editor.Open(model);
        var kinds = Find<ComboBox>(editor, "CommandKinds");
        kinds.SelectedItem = Assert.Single(kinds.Items.OfType<CommandKind>(), kind => kind == CommandKind.Choice);
        Click(editor, "AddCommandButton");
        for (var i = 0; i < 2; i++)
        {
            Click(editor, "AddOptionButton");
        }

        Find<TextBox>(editor, "OptionText0").Text = "Уйти к морю";
        Find<TextBox>(editor, "OptionText1").Text = "Остаться в городе";
        ChooseScene(editor, "OptionTarget0", shore.Id);
        ChooseScene(editor, "OptionTarget1", town.Id);
        Click(editor, "ApplyCommandButton");
        await model.SaveAsync();

        var choice = Assert.IsType<ChoiceCommand>(Assert.Single(model.Scene.Commands));
        var reopened = await new ProjectStore().LoadAsync(directory.Root);
        var saved = Assert.IsType<ChoiceCommand>(Assert.Single(reopened.Scenes[model.Scene.Id].Commands));
        Assert.Equal(choice.Id, saved.Id);
        Assert.Equal(choice.Options.ToArray(), saved.Options.ToArray());
        Assert.Collection(saved.Options,
            option =>
            {
                Assert.Equal("Уйти к морю", option.Text);
                Assert.Equal(shore.Id, option.TargetSceneId);
            },
            option =>
            {
                Assert.Equal("Остаться в городе", option.Text);
                Assert.Equal(town.Id, option.TargetSceneId);
            });
        Assert.NotEqual(saved.Options[0].TextId, saved.Options[1].TextId);
        Assert.All(saved.Options, option => Assert.NotEqual(Guid.Empty, option.TextId));
    });

    [Fact]
    public Task LfsPointerIsNotPassedToImageDecoder() => OnUi(async directory =>
    {
        var model = await SceneEditorViewModel.CreateAsync(directory.Root, "Рассвет");
        var asset = await model.ImportBackgroundAsync(directory.WritePng());
        model.AddCommand(new SetBackgroundCommand(Guid.NewGuid(), asset.Id));
        model.AddCommand(new SayCommand(Guid.NewGuid(), Guid.NewGuid(), "Утро."));
        await model.SaveAsync();
        await File.WriteAllTextAsync(ProjectStore.ResolveAssetPath(directory.Root, asset),
            "version https://git-lfs.github.com/spec/v1\noid sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\nsize 100\n");

        var playback = new StoryPlaybackView();
        playback.ShowPlayback(new StoryPlayback(model.Project, directory.Root), enableSaveSlots: false);
        var story = Find<StoryView>(playback, "Story");
        Assert.Equal("lfs-background-unavailable", Assert.Single(story.Diagnostics).Code);
        Assert.Null(Find<Image>(story, "BackgroundImage").Source);
        Assert.Equal("Утро.", Find<TextBlock>(story, "DialogueText").Text);
        Assert.False(Find<Button>(playback, "SaveButton").IsVisible);
        Assert.False(Find<Button>(playback, "LoadButton").IsVisible);
    });

    [Fact]
    public Task EditorAndPlayerRenderSameSnapshot() => OnUi(async directory =>
    {
        var model = await SceneEditorViewModel.CreateAsync(directory.Root, "Рассвет");
        var target = model.AddScene("Берег");
        var say = new SayCommand(Guid.NewGuid(), Guid.NewGuid(), "Я вижу берег.");
        var option = new ChoiceOption(Guid.NewGuid(), Guid.NewGuid(), "Идти к морю", target.Id);
        var asset = await model.ImportBackgroundAsync(directory.WritePng());
        model.Open(model.Project, model.Project.Manifest.EntrySceneId);
        model.AddCommand(new SetBackgroundCommand(Guid.NewGuid(), asset.Id));
        model.AddCommand(say);
        model.AddCommand(new ChoiceCommand(Guid.NewGuid(), [option]));
        await model.SaveAsync();

        var editor = new SceneEditorView();
        editor.Open(model);
        Click(editor, "StartPreviewButton");
        var editorWindow = new Window { Width = 1200, Height = 750, Content = editor };
        editorWindow.Show();
        var player = new PlayerWindow();
        await player.OpenProjectAsync(directory.Root, directory.Profile);
        player.Show();

        try
        {
            var editorStory = Find<StoryView>(Find<StoryPlaybackView>(editor, "Preview"), "Story");
            var playerStory = Find<StoryView>(Find<StoryPlaybackView>(player, "Playback"), "Story");
            foreach (var (story, window) in new (StoryView, Window)[] { (editorStory, editorWindow), (playerStory, player) })
            {
                Assert.Equal("Я вижу берег.", Find<TextBlock>(story, "DialogueText").Text);
                Assert.NotNull(Find<Image>(story, "BackgroundImage").Source);
                Assert.Empty(story.Diagnostics);
                ClickStage(story, window);
                var button = Assert.IsType<Button>(Assert.Single(Find<StackPanel>(story, "OptionsPanel").Children));
                Assert.Equal("Идти к морю", Assert.IsType<TextBlock>(button.Content).Text);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal("История окончена.", Find<TextBlock>(story, "StatusText").Text);
            }
        }
        finally
        {
            player.Close();
            editorWindow.Close();
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ChoiceButtonsHaveReadableTextInEveryEnabledState(bool darkWindow) => OnUi(directory =>
    {
        var story = new StoryView();
        var window = new Window
        {
            Width = 960,
            Height = 540,
            Content = story,
            RequestedThemeVariant = darkWindow ? ThemeVariant.Dark : ThemeVariant.Light
        };
        var snapshot = new RuntimeSnapshot(Guid.NewGuid(), Guid.NewGuid(), new Dictionary<Guid, VariableValue>(),
            null, [new ChoiceOptionState(Guid.NewGuid(), Guid.NewGuid(), "Выйти к морю")],
            new StageState(null, []), RuntimeStatus.Waiting, []);
        story.ShowSnapshot(snapshot, directory.Root, new Dictionary<Guid, AssetDefinition>());
        window.Show();
        try
        {
            var button = Assert.IsType<Button>(Assert.Single(Find<StackPanel>(story, "OptionsPanel").Children));
            var presenter = Assert.Single(button.GetVisualDescendants().OfType<ContentPresenter>(),
                control => control.Name == "PART_ContentPresenter");
            var center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window);
            Assert.NotNull(center);

            AssertReadable("normal");
            Assert.True(button.Focus(NavigationMethod.Tab));
            AssertReadable("keyboard focus");
            window.MouseMove(center.Value);
            Assert.True(button.IsPointerOver);
            AssertReadable("hover");
            window.MouseDown(center.Value, MouseButton.Left);
            Assert.True(button.IsPressed);
            AssertReadable("pressed");
            window.MouseUp(center.Value, MouseButton.Left);

            void AssertReadable(string state)
            {
                var stage = Overlay(Find<Border>(story, "StageFrame").Background, Colors.Black);
                var gradient = Assert.IsAssignableFrom<ILinearGradientBrush>(Find<Border>(story, "DialogueSurface").Background);
                foreach (var stop in gradient.GradientStops)
                {
                    var panel = Overlay(new SolidColorBrush(stop.Color, gradient.Opacity), stage);
                    var background = Overlay(presenter.Background, panel);
                    var foreground = Overlay((button.Content as TextBlock)?.Foreground ?? presenter.Foreground, background);
                    var light = Math.Max(Luminance(foreground), Luminance(background));
                    var dark = Math.Min(Luminance(foreground), Luminance(background));
                    var ratio = (light + 0.05) / (dark + 0.05);
                    Assert.True(ratio >= 4.5, $"{state} at {stop.Offset:P0}: {foreground} on {background}, contrast {ratio:F2}:1");
                }
            }
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task MissingAssetShowsDiagnosticNotCrash() => OnUi(async directory =>
    {
        var model = await SceneEditorViewModel.CreateAsync(directory.Root, "Рассвет");
        var asset = await model.ImportBackgroundAsync(directory.WritePng());
        model.AddCommand(new SetBackgroundCommand(Guid.NewGuid(), asset.Id));
        model.AddCommand(new SayCommand(Guid.NewGuid(), Guid.NewGuid(), "Текст остаётся видимым."));
        File.Delete(ProjectStore.ResolveAssetPath(directory.Root, asset));

        var story = new StoryView();
        story.ShowSnapshot(model.StartPreview().Snapshot, directory.Root, model.Project.Assets);

        Assert.Equal("missing-background-file", Assert.Single(story.Diagnostics).Code);
        Assert.Contains("Фон", Find<TextBlock>(story, "DiagnosticsText").Text);
        Assert.Equal("Текст остаётся видимым.", Find<TextBlock>(story, "DialogueText").Text);
        Assert.Null(Find<Image>(story, "BackgroundImage").Source);
    });

    [Fact]
    public Task PreviewDoesNotModifyProject() => OnUi(async directory =>
    {
        var model = await SceneEditorViewModel.CreateAsync(directory.Root, "Рассвет");
        var variable = model.AddVariable("Баллы", new VariableValue.Number(2));
        model.AddCommand(new AddNumberCommand(Guid.NewGuid(), variable.Id, 3));
        model.AddCommand(new SayCommand(Guid.NewGuid(), Guid.NewGuid(), "Начало"));
        await model.SaveAsync();
        var scenePath = Path.Combine(directory.Root, "scenes", $"{model.Scene.Id:D}.json");
        var before = File.ReadAllBytes(scenePath);
        var filesBefore = Directory.EnumerateFiles(directory.Root, "*", SearchOption.AllDirectories).Order().ToArray();

        var editor = new SceneEditorView();
        editor.Open(model);
        Click(editor, "StartPreviewButton");
        var preview = Find<StoryPlaybackView>(editor, "Preview");
        Assert.Equal(new VariableValue.Number(5), preview.Playback!.Snapshot.Variables[variable.Id]);
        Click(editor, "StopPreviewButton");

        Assert.Null(preview.Playback);
        Assert.Equal(new VariableValue.Number(2), model.Project.Variables[variable.Id].DefaultValue);
        Assert.False(model.IsDirty);
        Assert.Equal(before, File.ReadAllBytes(scenePath));
        Assert.Equal(filesBefore, Directory.EnumerateFiles(directory.Root, "*", SearchOption.AllDirectories).Order().ToArray());
    });

    [Fact]
    public Task ManualSaveResumesAfterClosingAndReopeningThePlayer() => OnUi(async directory =>
    {
        var model = await SceneEditorViewModel.CreateAsync(directory.Root, "Рассвет");
        model.AddCommand(new SayCommand(Guid.NewGuid(), Guid.NewGuid(), "Начало"));
        model.AddCommand(new SayCommand(Guid.NewGuid(), Guid.NewGuid(), "Место сохранения"));
        model.AddCommand(new SayCommand(Guid.NewGuid(), Guid.NewGuid(), "После загрузки"));
        await model.SaveAsync();

        var first = new PlayerWindow();
        await first.OpenProjectAsync(directory.Root, directory.Profile);
        var firstPlayback = Find<StoryPlaybackView>(first, "Playback");
        firstPlayback.Playback!.Advance();
        await firstPlayback.Playback.SaveAsync();
        first.Close();

        var reopened = new PlayerWindow();
        await reopened.OpenProjectAsync(directory.Root, directory.Profile);
        reopened.Show();
        var playback = Find<StoryPlaybackView>(reopened, "Playback");
        try
        {
            var story = Find<StoryView>(playback, "Story");
            Assert.Equal("Начало", Find<TextBlock>(story, "DialogueText").Text);
            await playback.Playback!.LoadAsync();
            Assert.Equal("Место сохранения", Find<TextBlock>(story, "DialogueText").Text);
            ClickStage(story, reopened);
            Assert.Equal("После загрузки", Find<TextBlock>(story, "DialogueText").Text);
        }
        finally
        {
            reopened.Close();
        }
    });

    [Fact]
    public Task ImportRejectsAFileRenamedToPngWithoutAddingItToTheCatalog() => OnUi(async directory =>
    {
        var model = await SceneEditorViewModel.CreateAsync(directory.Root, "Рассвет");
        var source = Path.Combine(directory.Path, "испорченный.png");
        await File.WriteAllTextAsync(source, "Это не изображение.");

        await Assert.ThrowsAsync<InvalidDataException>(() => model.ImportBackgroundAsync(source));

        Assert.Empty(model.Project.Assets);
        Assert.False(Directory.Exists(Path.Combine(directory.Root, "assets")));
    });

    [Fact]
    public Task DiscardRemovesPendingImportsButKeepsPublishedAndUntrackedFiles() => OnUi(async directory =>
    {
        var model = await SceneEditorViewModel.CreateAsync(directory.Root, "Рассвет");
        var source = directory.WritePng();
        var saved = await model.ImportBackgroundAsync(source);
        await model.SaveAsync();
        var publishedByAnotherSession = await model.ImportBackgroundAsync(source);
        await new ProjectStore().SaveAsync(directory.Root, model.Project);
        var pending = await model.ImportBackgroundAsync(source);
        var untracked = Path.Combine(directory.Root, "assets", $"{Guid.NewGuid():D}.png");
        File.Copy(source, untracked);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => model.SaveAsync(cancel.Token));

        await model.DiscardPendingImportsAsync();

        Assert.False(File.Exists(ProjectStore.ResolveAssetPath(directory.Root, pending)));
        Assert.True(File.Exists(ProjectStore.ResolveAssetPath(directory.Root, saved)));
        Assert.True(File.Exists(ProjectStore.ResolveAssetPath(directory.Root, publishedByAnotherSession)));
        Assert.True(File.Exists(untracked));
        var reopened = await new ProjectStore().LoadAsync(directory.Root);
        Assert.Equal(new[] { saved.Id, publishedByAnotherSession.Id }.Order(), reopened.Assets.Keys.Order());
    });

    [Fact]
    public Task AuthorCanRemoveAnEmptyOptionFromAnExistingChoice() => OnUi(async directory =>
    {
        var model = await SceneEditorViewModel.CreateAsync(directory.Root, "Рассвет");
        var answer = new ChoiceOption(Guid.NewGuid(), Guid.NewGuid(), "Уйти к морю", model.Scene.Id);
        model.AddCommand(new ChoiceCommand(Guid.NewGuid(), [answer, null!]));
        await model.SaveAsync();

        var reopened = await SceneEditorViewModel.LoadAsync(directory.Root);
        var editor = new SceneEditorView();
        editor.Open(reopened);
        Find<ListBox>(editor, "CommandList").SelectedIndex = 0;
        Assert.Contains("Пустой ответ", Find<TextBlock>(editor, "InvalidOption1").Text);
        Click(editor, "RemoveOption1");
        Click(editor, "ApplyCommandButton");
        await reopened.SaveAsync();

        var saved = await new ProjectStore().LoadAsync(directory.Root);
        var choice = Assert.IsType<ChoiceCommand>(Assert.Single(saved.Scenes[model.Scene.Id].Commands));
        Assert.Equal(answer, Assert.Single(choice.Options));
    });

    [Fact]
    public Task EditingAndMovingCommandsPreserveTheirIdsAndConditions() => OnUi(async directory =>
    {
        var model = await SceneEditorViewModel.CreateAsync(directory.Root, "Рассвет");
        var flag = model.AddVariable("Готово", new VariableValue.Flag(false));
        var condition = new CompareCondition(flag.Id, ComparisonOperator.Equal, new VariableValue.Flag(true));
        var say = new SayCommand(Guid.NewGuid(), Guid.NewGuid(), "До правки", condition);
        var end = new EndCommand(Guid.NewGuid());
        model.AddCommand(say);
        model.AddCommand(end);

        var editor = new SceneEditorView();
        editor.Open(model);
        Find<ListBox>(editor, "CommandList").SelectedIndex = 0;
        Find<TextBox>(editor, "CommandText").Text = "После правки";
        Click(editor, "MoveDownButton");
        await model.SaveAsync();

        var saved = await new ProjectStore().LoadAsync(directory.Root);
        Assert.Collection(saved.Scenes[model.Scene.Id].Commands,
            command => Assert.Equal(end, command),
            command => Assert.Equal(say with { Text = "После правки" }, command));
    });

    private static void ChooseScene(Control control, string name, Guid id)
    {
        var combo = Find<ComboBox>(control, name);
        combo.SelectedItem = Assert.Single(combo.Items.OfType<SceneDocument>(), item => item.Id == id);
    }

    private static T Find<T>(Control control, string name) where T : Control
    {
        return control.FindControl<T>(name)
            ?? Assert.IsType<T>(control.GetLogicalDescendants().Single(child => child is Control { Name: var childName } && childName == name));
    }

    private static void Click(Control control, string name) =>
        Find<Button>(control, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void ClickStage(StoryView story, Window window)
    {
        var stage = Find<Border>(story, "StageFrame");
        var point = stage.TranslatePoint(new Point(stage.Bounds.Width / 2, stage.Bounds.Height / 4), window);
        Assert.NotNull(point);
        window.MouseDown(point.Value, MouseButton.Left);
        window.MouseUp(point.Value, MouseButton.Left);
    }

    private static Color Overlay(IBrush? brush, Color behind)
    {
        var solid = Assert.IsAssignableFrom<ISolidColorBrush>(brush);
        var alpha = solid.Opacity * solid.Color.A / 255;
        byte Blend(byte front, byte back) => (byte)Math.Round(alpha * front + (1 - alpha) * back);
        return Color.FromRgb(Blend(solid.Color.R, behind.R), Blend(solid.Color.G, behind.G), Blend(solid.Color.B, behind.B));
    }

    private static double Luminance(Color color)
    {
        static double Linear(byte channel)
        {
            var component = channel / 255.0;
            return component <= 0.04045 ? component / 12.92 : Math.Pow((component + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
    }

    private static async Task OnUi(Func<TestDirectory, Task> run)
    {
        using var directory = new TestDirectory();
        await using var session = HeadlessUnitTestSession.StartNew(typeof(TestApplication));
        await session.Dispatch(async () =>
        {
            await run(directory);
            return true;
        }, CancellationToken.None);
    }

    public sealed class TestApplication : Application
    {
        public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<TestApplication>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

        public override void Initialize() => Styles.Add(new FluentTheme());
    }

    private sealed class TestDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"novel-ui-{Guid.NewGuid():N}");
        public string Root => System.IO.Path.Combine(Path, "Проект");
        public string Profile => System.IO.Path.Combine(Path, "Профиль");

        public string WritePng()
        {
            var path = System.IO.Path.Combine(Path, "Берег.png");
            File.WriteAllBytes(path, Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAAANSURBVBhXY0iZ+vY/AAYtAuY09dZ/AAAAAElFTkSuQmCC"));
            return path;
        }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
