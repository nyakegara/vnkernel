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
    }

    public StoryPlayback? Playback { get; private set; }

    public void ShowPlayback(StoryPlayback? playback, bool enableSaveSlots = true)
    {
        if (Playback is not null)
        {
            Playback.SnapshotChanged -= Refresh;
        }

        Playback = playback;
        SaveButton.IsVisible = enableSaveSlots;
        LoadButton.IsVisible = enableSaveSlots;
        if (playback is not null)
        {
            playback.SnapshotChanged += Refresh;
        }

        Report(null);
        Refresh();
    }

    private void Refresh(object? sender = null, EventArgs? args = null)
    {
        PlaybackButtons.IsVisible = Playback is not null;
        if (Playback is { } playback)
        {
            Story.ShowSnapshot(playback.Snapshot, playback.Root, playback.Project.Assets);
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
        PlaybackButtons.IsEnabled = !busy;
        SaveButton.IsEnabled = Playback?.Snapshot.Status == RuntimeStatus.Waiting;
    }

    private void Restart(object? sender, RoutedEventArgs args)
    {
        Report(null);
        Playback?.Restart();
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
        }
    }

    private void Report(string? message)
    {
        SaveStatus.Text = message;
        SaveStatus.IsVisible = message is not null;
    }
}
