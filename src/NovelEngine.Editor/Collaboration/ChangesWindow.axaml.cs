using System.Runtime.Versioning;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.Media;
using NovelEngine.Collaboration.Credentials;
using NovelEngine.Collaboration.Git;
using NovelEngine.Collaboration.GitHub;
using NovelEngine.Collaboration.Reviews;
using NovelEngine.Editor.Scenes;
using NovelEngine.Presentation;

namespace NovelEngine.Editor.Collaboration;

public sealed partial class ChangesWindow : Window
{
    private readonly ChangesViewModel model;
    private readonly Func<Task<bool>> saveProject;
    private readonly Func<bool> hasUnsavedChanges;
    private CancellationTokenSource? operation;
    private bool reviewNeedsRefresh;

    [SupportedOSPlatform("windows")]
    internal ChangesWindow(SceneEditorViewModel document, Func<Task<bool>> saveProject, Func<bool> hasUnsavedChanges)
    {
        InitializeComponent();
        model = new ChangesViewModel(document, new WindowsCredentialStore());
        this.saveProject = saveProject;
        this.hasUnsavedChanges = hasUnsavedChanges;
        Requests.ItemTemplate = new FuncDataTemplate<PullRequestInfo>((request, _) =>
            Row($"#{request.Number}  {request.Title}", request.Author?.Login ?? "Автор не указан"));
        Diff.ItemTemplate = new FuncDataTemplate<EntityChange>((change, _) =>
            Row($"{EntityLabel(change.Entity)} · {ChangeLabel(change.Kind)}", change.Id.ToString("D"),
                change.Before is null ? null : $"Было\n{change.Before}", change.After is null ? null : $"Стало\n{change.After}"));
        Comments.ItemTemplate = new FuncDataTemplate<PullRequestComment>((comment, _) =>
            Row($"{comment.Author?.Login ?? "Автор не указан"} · {comment.CreatedAt.LocalDateTime:g}", comment.Body));
        Opened += async (_, _) =>
        {
            RefreshAccount();
            await RunAsync(ReadStatusAsync);
        };
        Closing += (_, args) =>
        {
            if (operation is null)
                return;
            args.Cancel = true;
            operation.Cancel();
        };
        Closed += (_, _) => model.Dispose();
    }

    private void RefreshAccount()
    {
        SignInButton.IsEnabled = PushButton.IsEnabled = CreateRequestButton.IsEnabled =
            RefreshRequestsButton.IsEnabled = OpenRequestButton.IsEnabled = model.IsGitHubConfigured;
        try
        {
            AccountStatus.Text = !model.IsGitHubConfigured ? "Подключение GitHub не настроено. Локальная работа доступна."
                : model.GetSignedInUser() is { } user ? $"GitHub · {user.Login}" : "Войдите в GitHub для отправки и проверки запросов.";
        }
        catch (GitHubException exception)
        {
            AccountStatus.Text = exception.Message;
        }
    }

    private async void RefreshStatus(object? sender, RoutedEventArgs args) => await RunAsync(ReadStatusAsync);

    private async Task ReadStatusAsync(CancellationToken ct)
    {
        try
        {
            var status = await model.GetStatusAsync(ct);
            GitStatus.Text = status.ToolState == GitToolState.GitUnavailable ? "Git недоступен."
                : $"Ветка · {status.Branch ?? "отдельный коммит"}\n"
                    + (status.IsDirty ? "В рабочей копии есть изменения." : "Рабочая копия без изменений.")
                    + (status.ToolState == GitToolState.LfsUnavailable ? "\nGit LFS недоступен." : "");
        }
        catch (GitWorkspaceException exception)
        {
            GitStatus.Text = exception.Message;
        }
    }

    private async void SaveProject(object? sender, RoutedEventArgs args) => await RunAsync(async ct =>
    {
        if (!await saveProject())
            throw new InvalidOperationException("Проверьте поля команды в редакторе и повторите сохранение.");
        await ReadStatusAsync(ct);
        Status.Text = "Проект сохранён локально.";
    });

    private async void BeginChange(object? sender, RoutedEventArgs args) => await RunAsync(async ct =>
    {
        var title = ReadRequired(ChangeTitle, "Введите название изменения.");
        await model.BeginChangeAsync(title, ct);
        RequestTitle.Text = title;
        await ReadStatusAsync(ct);
        Status.Text = "Ветка изменений создана.";
    });

    private async void Commit(object? sender, RoutedEventArgs args) => await RunAsync(async ct =>
    {
        if (hasUnsavedChanges())
            throw new InvalidOperationException("Сначала сохраните проект.");
        var commit = await model.CommitAsync(ReadRequired(CommitMessage, "Введите описание коммита."), ct);
        CommitMessage.Clear();
        await ReadStatusAsync(ct);
        Status.Text = $"Коммит {commit.Sha[..12]} создан локально.";
    });

    private async void Push(object? sender, RoutedEventArgs args) => await RunAsync(async ct =>
    {
        await model.PushAsync(ct);
        Status.Text = "Ветка отправлена на GitHub.";
    });

    private async void CreateRequest(object? sender, RoutedEventArgs args) => await RunAsync(async ct =>
    {
        var request = await model.CreateAsync(ReadRequired(RequestTitle, "Введите заголовок запроса."), RequestBody.Text ?? "", ct);
        RequestTitle.Clear();
        RequestBody.Clear();
        Status.Text = $"Запрос #{request.Number} создан в ветку «{request.BaseBranch}».";
    });

    private async void RefreshRequests(object? sender, RoutedEventArgs args) => await RunAsync(async ct =>
    {
        var requests = await model.ListAsync(ct);
        Requests.ItemsSource = requests;
        Status.Text = requests.Count == 0 ? "Открытых запросов нет." : null;
    });

    private async void OpenRequest(object? sender, RoutedEventArgs args) => await RunAsync(async ct =>
    {
        if (Requests.SelectedItem is not PullRequestInfo request)
            throw new InvalidOperationException("Выберите запрос в списке.");
        if (!string.IsNullOrWhiteSpace(CommentBody.Text) && model.Revision?.Request.Number != request.Number)
            throw new InvalidOperationException("Отправьте или очистите черновик комментария перед открытием другого запроса.");

        await model.OpenAsync(request.Number, ct);
        reviewNeedsRefresh = false;
        var revision = model.Revision!;
        ReviewTitle.Text = $"#{revision.Request.Number}  {revision.Request.Title}";
        ReviewCommit.Text = $"Основа {revision.BaseSha.Sha[..12]} · версия {revision.HeadSha.Sha[..12]}";
        Diff.ItemsSource = revision.Changes;
        Comments.ItemsSource = null;
        ReviewHeader.IsVisible = ReviewSections.IsVisible = ReviewActions.IsVisible = true;
        UpdateMerge();
        await LoadCommentsAsync(ct);
        Status.Text = revision.Changes.Count == 0 ? "Изменений сцен, команд и текстов нет." : null;
    });

    private async void RefreshComments(object? sender, RoutedEventArgs args) => await RunAsync(LoadCommentsAsync);

    private async Task LoadCommentsAsync(CancellationToken ct) => Comments.ItemsSource = await model.ListCommentsAsync(ct);

    private async void AddComment(object? sender, RoutedEventArgs args) => await RunAsync(async ct =>
    {
        await model.AddCommentAsync(ReadRequired(CommentBody, "Введите комментарий."), ct);
        CommentBody.Clear();
        await LoadCommentsAsync(ct);
        Status.Text = "Комментарий отправлен.";
    });

    private async void Preview(object? sender, RoutedEventArgs args)
    {
        var playback = new StoryPlaybackView { Margin = new Thickness(14) };
        playback.ShowPlayback(model.Preview(), enableSaveSlots: false);
        await new Window
        {
            Title = $"Предпросмотр запроса #{model.Revision!.Request.Number}",
            Width = 860, Height = 620, MinWidth = 540, MinHeight = 440,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = playback
        }.ShowDialog(this);
        playback.ShowPlayback(null);
    }

    private async void Accept(object? sender, RoutedEventArgs args) => await RunAsync(async ct =>
    {
        try
        {
            var accepted = await model.AcceptAsync(ct);
            if (!accepted.Merged)
                throw new GitHubException(GitHubError.MergeUnavailable);
            reviewNeedsRefresh = true;
            AcceptButton.IsEnabled = false;
            ReviewMergeStatus.Text = "Запрос объединён.";
            Status.Text = "Запрос принят и объединён на GitHub.";
        }
        catch (GitHubException exception) when (exception.Error is GitHubError.HeadChanged or GitHubError.BaseChanged
            or GitHubError.MergeUnavailable)
        {
            reviewNeedsRefresh = true;
            UpdateMerge();
            throw;
        }
    });

    private void UpdateMerge()
    {
        var revision = model.Revision!;
        var reason = reviewNeedsRefresh ? "Обновите просмотр запроса перед объединением."
            : revision.Request.State != "open" ? "Запрос закрыт."
            : revision.MergeBlockReason ?? (revision.Request.Mergeable == false
                ? "GitHub обнаружил конфликт. Объединение в редакторе недоступно."
                : null);
        AcceptButton.IsEnabled = reason is null && revision.Request.Mergeable == true;
        ReviewMergeStatus.Text = reason ?? (revision.Request.Mergeable is null
            ? "GitHub ещё проверяет возможность объединения. Откройте запрос снова после проверки."
            : "Запрос готов к объединению.");
    }

    private async void SignIn(object? sender, RoutedEventArgs args) => await RunAsync(async ct =>
    {
        var authorization = await model.BeginSignInAsync(ct);
        var open = new Button { Content = "Открыть GitHub" };
        var dialog = new Window
        {
            Title = "Вход в GitHub", Width = 430, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(15), Spacing = 10,
                Children =
                {
                    new TextBlock { Text = "Введите код на странице GitHub и подтвердите вход.", TextWrapping = TextWrapping.Wrap },
                    new TextBox { Text = authorization.UserCode, IsReadOnly = true },
                    open
                }
            }
        };
        using var confirmation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var login = model.CompleteSignInAsync(authorization, confirmation.Token);
        open.Click += async (_, _) => await dialog.Launcher.LaunchUriAsync(authorization.VerificationUri);
        dialog.Closed += (_, _) => confirmation.Cancel();
        var displayed = dialog.ShowDialog(this);
        try
        {
            var user = await login;
            Status.Text = $"Вход выполнен · {user.Login}.";
        }
        finally
        {
            if (!displayed.IsCompleted)
                dialog.Close();
        }
    });

    private void CancelOperation(object? sender, RoutedEventArgs args) => operation?.Cancel();

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (operation is not null)
            return;
        using var cancellation = new CancellationTokenSource();
        operation = cancellation;
        Sections.IsEnabled = SignInButton.IsEnabled = false;
        CancelOperationButton.IsVisible = true;
        Status.Text = "Выполняется операция…";
        try
        {
            await action(cancellation.Token);
            if (Status.Text == "Выполняется операция…")
                Status.Text = null;
        }
        catch (OperationCanceledException)
        {
            Status.Text = "Операция отменена.";
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or IOException
            or UnauthorizedAccessException or InvalidDataException or NotSupportedException or JsonException)
        {
            Status.Text = exception.Message;
        }
        finally
        {
            operation = null;
            Sections.IsEnabled = true;
            CancelOperationButton.IsVisible = false;
            RefreshAccount();
        }
    }

    private static string ReadRequired(TextBox field, string message) =>
        field.Text is { } text && !string.IsNullOrWhiteSpace(text) ? text.Trim() : throw new InvalidOperationException(message);

    private static StackPanel Row(string title, params string?[] details)
    {
        var row = new StackPanel { Spacing = 4, Margin = new Thickness(3, 5) };
        row.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        foreach (var detail in details.OfType<string>())
            row.Children.Add(new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap });
        return row;
    }

    private static string EntityLabel(ReviewEntity entity) => entity switch
    {
        ReviewEntity.Scene => "Сцена",
        ReviewEntity.Command => "Команда",
        _ => "Текст"
    };

    private static string ChangeLabel(EntityChangeKind kind) => kind switch
    {
        EntityChangeKind.Added => "добавлено",
        EntityChangeKind.Removed => "удалено",
        _ => "изменено"
    };
}
