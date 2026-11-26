using NovelEngine.Domain;
using NovelEngine.Runtime;

namespace NovelEngine.Storage;

public enum CompatibilityStatus
{
    Compatible,
    DifferentProject,
    UnsupportedFormat,
    MigrationRequired,
    InvalidProject,
    InvalidSave
}

public sealed record CompatibilityResult(CompatibilityStatus Status, string? Message = null);

public static class SaveCompatibility
{
    internal const string InvalidWaitMessage = "В сохранении нет допустимой точки ожидания.";

    public static CompatibilityResult Check(ProjectSnapshot project, SaveEnvelope save)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(save);

        if (project.Manifest.Id != save.ProjectId)
        {
            return new CompatibilityResult(CompatibilityStatus.DifferentProject, "Сохранение принадлежит другой игре.");
        }

        if (save.SaveFormatVersion != SaveStore.CurrentSaveFormatVersion)
        {
            return new CompatibilityResult(CompatibilityStatus.UnsupportedFormat,
                SaveStore.UnsupportedFormatMessage(save.SaveFormatVersion));
        }

        if (!IsWaitingState(save.State))
        {
            return new CompatibilityResult(CompatibilityStatus.InvalidSave, InvalidWaitMessage);
        }

        // Story releases can differ as long as the saved references and variable types remain valid.
        var session = new StorySession(project);
        try
        {
            session.Restore(save.State);
            return new CompatibilityResult(CompatibilityStatus.Compatible);
        }
        catch (ArgumentException exception)
        {
            return new CompatibilityResult(CompatibilityStatus.MigrationRequired, exception.Message);
        }
        catch (InvalidOperationException exception)
        {
            return new CompatibilityResult(CompatibilityStatus.InvalidProject, exception.Message);
        }
    }

    internal static bool IsWaitingState(RuntimeSnapshot? state) =>
        state is { Status: RuntimeStatus.Waiting, CommandId: not null, Diagnostics.Count: 0 };
}
