using System.Text.Json;

namespace NovelEngine.Domain;

public abstract record StoryCommand(Guid Id, Condition? Condition = null);

public sealed record SayCommand(Guid Id, Guid TextId, string Text, Condition? Condition = null)
    : StoryCommand(Id, Condition);

public sealed record SetNumberCommand(Guid Id, Guid VariableId, long Value, Condition? Condition = null)
    : StoryCommand(Id, Condition);

public sealed record AddNumberCommand(Guid Id, Guid VariableId, long Amount, Condition? Condition = null)
    : StoryCommand(Id, Condition)
{
    public VariableValue.Number Apply(VariableValue.Number current) => new(checked(current.Value + Amount));
}

public sealed record SetFlagCommand(Guid Id, Guid VariableId, bool Value, Condition? Condition = null)
    : StoryCommand(Id, Condition);

public sealed record ChoiceCommand(Guid Id, IReadOnlyList<ChoiceOption> Options, Condition? Condition = null)
    : StoryCommand(Id, Condition);

public sealed record ChoiceOption(Guid Id, Guid TextId, string Text, Guid TargetSceneId, Condition? Condition = null);

public sealed record JumpCommand(Guid Id, Guid TargetSceneId, Condition? Condition = null)
    : StoryCommand(Id, Condition);

public sealed record SetBackgroundCommand(Guid Id, Guid AssetId, Condition? Condition = null)
    : StoryCommand(Id, Condition);

public sealed record EndCommand(Guid Id, Condition? Condition = null) : StoryCommand(Id, Condition);

public sealed record OpaqueCommand(Guid Id, string Discriminator, JsonElement RawJson) : StoryCommand(Id);
