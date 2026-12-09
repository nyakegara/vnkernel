using NovelEngine.Domain;
using NovelEngine.Runtime;
using NovelEngine.Storage;

namespace NovelEngine.Presentation;

public sealed class StoryPlayback
{
    private readonly SaveStore saves = new();
    private readonly string profileRoot;
    private readonly List<DialogueState> dialogueHistory = [];
    private StorySession session;

    public StoryPlayback(ProjectSnapshot project, string root, string? profileRoot = null)
    {
        Project = project;
        Root = root;
        this.profileRoot = profileRoot ?? SaveStore.ResolveProfileRoot(project.Manifest.Id);
        DialogueHistory = dialogueHistory.AsReadOnly();
        session = new StorySession(project);
        RecordDialogue(session.Start());
    }

    public ProjectSnapshot Project { get; }
    public string Root { get; }
    public RuntimeSnapshot Snapshot => session.Capture();
    public IReadOnlyList<DialogueState> DialogueHistory { get; }

    public event EventHandler? SnapshotChanged;

    public void Advance()
    {
        UpdateSnapshot(session.Advance());
    }

    public void Choose(Guid optionId)
    {
        UpdateSnapshot(session.Choose(optionId));
    }

    public void Restart()
    {
        var fresh = new StorySession(Project);
        var snapshot = fresh.Start();
        session = fresh;
        dialogueHistory.Clear();
        UpdateSnapshot(snapshot);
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
        var snapshot = fresh.Restore(save.State);
        session = fresh;
        dialogueHistory.Clear();
        UpdateSnapshot(snapshot);
    }

    private void UpdateSnapshot(RuntimeSnapshot snapshot)
    {
        RecordDialogue(snapshot);
        SnapshotChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RecordDialogue(RuntimeSnapshot snapshot)
    {
        if (snapshot.Dialogue is { } dialogue)
        {
            dialogueHistory.Add(dialogue);
        }
    }
}
