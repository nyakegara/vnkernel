using Avalonia.Controls;
using Avalonia.Interactivity;
using NovelEngine.Runtime;

namespace NovelEngine.Presentation;

public sealed partial class StoryPlaybackView : UserControl
{
    private bool busy;

    public StoryPlaybackView()
    {
        InitializeComponent();
        Story.AdvanceRequested += (_, _) => Playback?.Advance();
        Story.OptionChosen += (_, optionId) => Playback?.Choose(optionId);
        Story.RestartButton.Click += Restart;
        Story.SaveButton.Click += Save;
        Story.LoadButton.Click += Load;
    }

    public StoryPlayback? Playback { get; private set; }

    public void ShowPlayback(StoryPlayback? playback, bool enableSaveSlots = true)
    {
        if (Playback is not null)
        {
            Playback.SnapshotChanged -= Refresh;
        }

        Playback = playback;
        Story.SaveButton.IsVisible = enableSaveSlots;
        Story.LoadButton.IsVisible = enableSaveSlots;
        if (playback is not null)
        {
            playback.SnapshotChanged += Refresh;
        }

        Report(null);
        Refresh();
        Story.FocusStage();
    }

    private void Refresh(object? sender = null, EventArgs? args = null)
    {
        Story.PlaybackButtons.IsVisible = Playback is not null;
        if (Playback is { } playback)
        {
            Story.ShowSnapshot(playback.Snapshot, playback.Root, playback.Project.Assets, playback.DialogueHistory);
        }
        else
        {
            Story.Clear();
        }

        UpdateButtons();
    }

    private void UpdateButtons()
    {
        Story.IsEnabled = !busy;
        Story.SaveButton.IsEnabled = Playback?.Snapshot.Status == RuntimeStatus.Waiting;
    }

    private void Restart(object? sender, RoutedEventArgs args)
    {
        Report(null);
        Playback?.Restart();
        Story.FocusStage();
    }

    private async void Save(object? sender, RoutedEventArgs args) =>
        await UseSlotAsync(playback => playback.SaveAsync(), "Игра сохранена.");

    private async void Load(object? sender, RoutedEventArgs args) =>
        await UseSlotAsync(playback => playback.LoadAsync(), "Игра загружена.");

    private async Task UseSlotAsync(Func<StoryPlayback, Task> action, string confirmation)
    {
        if (busy || Playback is not { } playback)
        {
            return;
        }

        busy = true;
        Report(null);
        UpdateButtons();
        string message;
        try
        {
            await action(playback);
            message = confirmation;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            message = "Ручное сохранение не найдено.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException
            or NotSupportedException or InvalidOperationException or System.Text.Json.JsonException)
        {
            message = $"Операция с сохранением не выполнена. {exception.Message}";
        }
        finally
        {
            busy = false;
            UpdateButtons();
        }

        if (ReferenceEquals(Playback, playback))
        {
            Report(message);
            Story.FocusStage();
        }
    }

    private void Report(string? message)
    {
        Story.SaveStatus.Text = message;
        Story.SaveStatus.IsVisible = message is not null;
    }
}
