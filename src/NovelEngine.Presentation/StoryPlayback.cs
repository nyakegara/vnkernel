using NovelEngine.Domain;
using NovelEngine.Runtime;
using NovelEngine.Storage;

namespace NovelEngine.Presentation;

public sealed class StoryPlayback
{
    private readonly SaveStore saves = new();
    private readonly string profileRoot;
    private StorySession session;

    public StoryPlayback(ProjectSnapshot project, string root, string? profileRoot = null)
    {
        Project = project;
        Root = root;
        this.profileRoot = profileRoot ?? SaveStore.ResolveProfileRoot(project.Manifest.Id);
        session = new StorySession(project);
        session.Start();
    }

    public ProjectSnapshot Project { get; }
    public string Root { get; }
    public RuntimeSnapshot Snapshot => session.Capture();

    public event EventHandler? SnapshotChanged;

    public void Advance()
    {
        session.Advance();
        SnapshotChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Choose(Guid optionId)
    {
        session.Choose(optionId);
        SnapshotChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Restart()
    {
        var fresh = new StorySession(Project);
        fresh.Start();
        session = fresh;
        SnapshotChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task SaveAsync(CancellationToken ct = default)
    {
        var manifest = Project.Manifest;
        var save = new SaveEnvelope(manifest.Id, SaveStore.CurrentSaveFormatVersion, manifest.StoryVersion, Snapshot);
        return saves.WriteAsync(profileRoot, SaveStore.ManualSlotId, save, ct);
    }

    public async Task LoadAsync(CancellationToken ct = default)
    {
        var save = await saves.ReadAsync(profileRoot, SaveStore.ManualSlotId, ct);
        var compatibility = SaveCompatibility.Check(Project, save);
        if (compatibility.Status != CompatibilityStatus.Compatible)
        {
            throw new InvalidDataException(compatibility.Message);
        }

        var fresh = new StorySession(Project);
        fresh.Restore(save.State);
        session = fresh;
        SnapshotChanged?.Invoke(this, EventArgs.Empty);
    }
}
