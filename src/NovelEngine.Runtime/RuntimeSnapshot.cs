using System.Collections.ObjectModel;
using NovelEngine.Domain;

namespace NovelEngine.Runtime;

public enum RuntimeStatus
{
    Waiting,
    Ended,
    Faulted
}

public sealed record DialogueState(Guid TextId, string Text);

public sealed record ChoiceOptionState(Guid Id, Guid TextId, string Text);

public sealed record ActorState(Guid ActorId);

public sealed class StageState(Guid? backgroundAssetId, IReadOnlyList<ActorState> actors)
{
    public Guid? BackgroundAssetId { get; } = backgroundAssetId;
    public IReadOnlyList<ActorState> Actors { get; } = Array.AsReadOnly(actors.ToArray());
}

public sealed class RuntimeSnapshot(
    Guid sceneId,
    Guid? commandId,
    IReadOnlyDictionary<Guid, VariableValue> variables,
    DialogueState? dialogue,
    IReadOnlyList<ChoiceOptionState> options,
    StageState stage,
    RuntimeStatus status,
    IReadOnlyList<Diagnostic> diagnostics)
{
    public Guid SceneId { get; } = sceneId;
    public Guid? CommandId { get; } = commandId;
    public IReadOnlyDictionary<Guid, VariableValue> Variables { get; } =
        new ReadOnlyDictionary<Guid, VariableValue>(new Dictionary<Guid, VariableValue>(variables));
    public DialogueState? Dialogue { get; } = dialogue;
    public IReadOnlyList<ChoiceOptionState> Options { get; } = Array.AsReadOnly(options.ToArray());
    public StageState Stage { get; } = stage ?? throw new ArgumentNullException(nameof(stage));
    public RuntimeStatus Status { get; } = status;
    public IReadOnlyList<Diagnostic> Diagnostics { get; } = Array.AsReadOnly(diagnostics.ToArray());
}
