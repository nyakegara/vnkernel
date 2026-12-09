using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media;
using NovelEngine.Domain;
using NovelEngine.Editor.Scenes;
using NovelEngine.Presentation;

namespace NovelEngine.Ui.Tests;

[Collection("Avalonia UI")]
public sealed class StoryPlaybackControlsTests
{
    [Fact]
    public Task SceneClickSpaceAndEnterEachAdvanceOneDialogue() => OnUi(fixture =>
    {
        Assert.Equal("Первая реплика", fixture.Dialogue);
        fixture.Press(PhysicalKey.Space);
        Assert.Equal("Вторая реплика", fixture.Dialogue);
        fixture.Click(fixture.StagePoint);
        Assert.Equal("Третья реплика", fixture.Dialogue);
        fixture.Press(PhysicalKey.Enter);
        Assert.Equal("Четвёртая реплика", fixture.Dialogue);
        Assert.DoesNotContain("Продолжить", fixture.Story.GetLogicalDescendants().OfType<Button>().Select(button => button.Content));
        return Task.CompletedTask;
    }, "Первая реплика", "Вторая реплика", "Третья реплика", "Четвёртая реплика");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ChoiceActivationDoesNotAdvanceTheFollowingDialogue(bool useKeyboard) => OnUi(fixture =>
    {
        fixture.Click(fixture.StagePoint);
        fixture.Press(PhysicalKey.Enter);
        Assert.Null(fixture.Dialogue);
        var option = Assert.IsType<Button>(Assert.Single(fixture.Find<StackPanel>("OptionsPanel").Children));
        if (useKeyboard)
        {
            Assert.True(option.Focus(NavigationMethod.Tab));
            fixture.Press(PhysicalKey.Enter);
        }
        else
        {
            fixture.Click(fixture.Center(option));
        }

        Assert.Equal("После выбора", fixture.Dialogue);
        fixture.Press(PhysicalKey.Space);
        Assert.Equal("Следом", fixture.Dialogue);
        return Task.CompletedTask;
    }, "Перед выбором");

    [Theory]
    [InlineData(null)]
    [InlineData(PhysicalKey.Space)]
    [InlineData(PhysicalKey.Enter)]
    public Task RestoringHiddenDialogueConsumesTheInput(PhysicalKey? key) => OnUi(fixture =>
    {
        var storyPanel = fixture.Find<Border>("StoryPanel");
        fixture.Wheel(-1, fixture.Center(storyPanel));
        Assert.False(storyPanel.IsVisible);

        if (key is { } restore)
        {
            fixture.Press(restore);
        }
        else
        {
            fixture.Click(fixture.StagePoint);
        }

        Assert.True(storyPanel.IsVisible);
        Assert.Equal("Первая реплика", fixture.Dialogue);
        fixture.Click(fixture.StagePoint);
        Assert.Equal("Вторая реплика", fixture.Dialogue);
        return Task.CompletedTask;
    }, "Первая реплика", "Вторая реплика");

    [Fact]
    public Task HistoryShowsEncounteredDialogueAndDoesNotRewind() => OnUi(fixture =>
    {
        fixture.Click(fixture.StagePoint);
        fixture.Wheel(1, fixture.StagePoint);
        var history = fixture.Find<Border>("HistoryPanel");
        Assert.True(history.IsVisible);
        Assert.Equal($"Первая реплика{Environment.NewLine}{Environment.NewLine}Вторая реплика", fixture.Find<TextBlock>("HistoryText").Text);
        Assert.Equal("Вторая реплика", fixture.Dialogue);
        Assert.False(fixture.Find<Border>("StoryPanel").IsVisible);

        fixture.Wheel(-1, fixture.Center(history));
        Assert.False(history.IsVisible);
        Assert.False(fixture.Find<Border>("StoryPanel").IsVisible);
        fixture.Click(fixture.StagePoint);
        Assert.Equal("Вторая реплика", fixture.Dialogue);

        fixture.Playback.Restart();
        fixture.Wheel(1, fixture.StagePoint);
        Assert.Equal("Первая реплика", fixture.Find<TextBlock>("HistoryText").Text);
        return Task.CompletedTask;
    }, "Первая реплика", "Вторая реплика", "Будущая реплика");

    [Fact]
    public Task LoadRestartsHistoryFromTheRestoredDialogue() => OnUi(async fixture =>
    {
        fixture.Click(fixture.StagePoint);
        await fixture.Playback.SaveAsync();
        fixture.Click(fixture.StagePoint);
        await fixture.Playback.LoadAsync();
        fixture.Wheel(1, fixture.StagePoint);
        Assert.Equal("Место сохранения", fixture.Find<TextBlock>("HistoryText").Text);
        Assert.Equal("Место сохранения", fixture.Dialogue);
    }, "Начало", "Место сохранения", "После сохранения");

    [Fact]
    public Task PanelColorAndOpacityAreRestoredFromLocalPreferences() => OnUi(fixture =>
    {
        var path = Path.Combine(fixture.Playback.Root, "test-appearance.json");
        var story = new StoryView(path);
        fixture.ShowStory(story);
        var stage = story.FindControl<Border>("StageFrame")!;
        var surface = story.FindControl<Border>("DialogueSurface")!;
        var dialogue = story.FindControl<TextBlock>("DialogueText")!;
        var surfaceOrigin = surface.TranslatePoint(default, stage)!.Value;
        Assert.Equal(0, surfaceOrigin.X);
        Assert.Equal(stage.Bounds.Width, surface.Bounds.Width, 2);
        Assert.Equal(stage.Bounds.Height, surfaceOrigin.Y + surface.Bounds.Height, 2);
        Assert.InRange(surface.Bounds.Height / stage.Bounds.Height, 0.21, 0.28);
        var light = SurfaceColor(story);
        var darkText = Assert.IsAssignableFrom<ISolidColorBrush>(dialogue.Foreground).Color;
        Assert.Equal(153, light.A);
        Assert.StartsWith("Georgia", dialogue.FontFamily.Name);

        var appearance = story.FindControl<Button>("AppearanceButton")!;
        fixture.Click(fixture.Center(appearance));
        var flyout = Assert.IsType<Flyout>(appearance.Flyout);
        Assert.True(flyout.IsOpen);
        story.FindControl<RadioButton>("BluePanelColor")!.IsChecked = true;
        story.FindControl<Slider>("PanelOpacity")!.Value = 80;
        flyout.Hide();

        var blue = SurfaceColor(story);
        Assert.Equal(204, blue.A);
        Assert.True(blue.B > blue.R);
        var lightText = Assert.IsAssignableFrom<ISolidColorBrush>(dialogue.Foreground).Color;
        Assert.True(lightText.R > darkText.R);
        Assert.Equal("Начало", fixture.Dialogue);

        var reopened = new StoryView(path);
        fixture.ShowStory(reopened);
        Assert.Equal(blue, SurfaceColor(reopened));
        return Task.CompletedTask;
    }, "Начало", "Дальше");

    [Fact]
    public Task InvalidLocalPanelPreferencesUseDefaults() => OnUi(fixture =>
    {
        var path = Path.Combine(fixture.Playback.Root, "test-appearance.json");
        File.WriteAllText(path, """{"Palette":"Blue","Opacity":180}""");
        fixture.ShowStory(new StoryView(path));
        var color = SurfaceColor(Assert.IsType<StoryView>(fixture.Window.Content));
        Assert.Equal(153, color.A);
        Assert.True(color.B > color.R);
        return Task.CompletedTask;
    }, "Начало");

    private static Color SurfaceColor(StoryView story)
    {
        var surface = story.FindControl<Border>("DialogueSurface")!;
        var gradient = Assert.IsAssignableFrom<ILinearGradientBrush>(surface.Background);
        Assert.Equal(0, gradient.GradientStops.First().Color.A);
        return gradient.GradientStops.Last().Color;
    }

    private static async Task OnUi(Func<Fixture, Task> run, params string[] dialogue)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"novel-playback-ui-{Guid.NewGuid():N}");
        try
        {
            await using var session = HeadlessUnitTestSession.StartNew(typeof(SceneAuthoringTests.TestApplication));
            await session.Dispatch(async () =>
            {
                var model = await SceneEditorViewModel.CreateAsync(Path.Combine(directory, "Проект"), "Рассвет");
                var entryId = model.Project.Manifest.EntrySceneId;
                var target = model.AddScene("Выбранная сцена");
                model.Open(model.Project, target.Id);
                model.AddCommand(Say("После выбора"));
                model.AddCommand(Say("Следом"));
                model.Open(model.Project, entryId);
                foreach (var line in dialogue)
                {
                    model.AddCommand(Say(line));
                }

                var option = new ChoiceOption(Guid.NewGuid(), Guid.NewGuid(), "Следовать дальше", target.Id);
                model.AddCommand(new ChoiceCommand(Guid.NewGuid(), [option]));
                var playback = new StoryPlayback(model.Project, model.Root, Path.Combine(directory, "Профиль"));
                var view = new StoryPlaybackView();
                view.ShowPlayback(playback);
                var window = new Window { Width = 1024, Height = 680, Content = view };
                window.Show();
                try
                {
                    await run(new Fixture(window, view, playback));
                }
                finally
                {
                    window.Close();
                }

                return true;
            }, CancellationToken.None);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private static SayCommand Say(string text) => new(Guid.NewGuid(), Guid.NewGuid(), text);

    private sealed class Fixture(Window window, StoryPlaybackView view, StoryPlayback playback)
    {
        public Window Window => window;
        public StoryView Story => view.FindControl<StoryView>("Story")!;
        public StoryPlayback Playback { get; } = playback;
        public string? Dialogue => Playback.Snapshot.Dialogue?.Text;
        public Point StagePoint => Center(Find<Border>("StageFrame"));

        public T Find<T>(string name) where T : Control => Story.FindControl<T>(name)!;

        public Point Center(Control control) =>
            control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;

        public void Click(Point point)
        {
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
        }

        public void Press(PhysicalKey key)
        {
            window.KeyPressQwerty(key, RawInputModifiers.None);
            window.KeyReleaseQwerty(key, RawInputModifiers.None);
        }

        public void Wheel(double vertical, Point point) =>
            window.MouseWheel(point, new Vector(0, vertical), RawInputModifiers.None);

        public void ShowStory(StoryView story)
        {
            story.AdvanceRequested += (_, _) => Playback.Advance();
            story.ShowSnapshot(Playback.Snapshot, Playback.Root, Playback.Project.Assets);
            window.Content = story;
            window.UpdateLayout();
        }
    }
}
