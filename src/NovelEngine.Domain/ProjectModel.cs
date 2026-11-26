using System.Text.Json.Serialization;

namespace NovelEngine.Domain;

public sealed record ProjectDocument(Guid Id, string Title, Guid EntrySceneId, int FormatVersion, string StoryVersion);

public sealed record SceneDocument(Guid Id, string Name, IReadOnlyList<StoryCommand> Commands);

public sealed record ProjectSnapshot(
    ProjectDocument Manifest,
    IReadOnlyDictionary<Guid, SceneDocument> Scenes,
    IReadOnlyDictionary<Guid, VariableDefinition> Variables,
    IReadOnlyDictionary<Guid, AssetDefinition> Assets);

[JsonConverter(typeof(VariableValueConverter))]
public abstract record VariableValue
{
    private VariableValue()
    {
    }

    public sealed record Number(long Value) : VariableValue;

    public sealed record Flag(bool Value) : VariableValue;
}

public sealed record VariableDefinition(Guid Id, string Name, VariableValue DefaultValue);

public sealed record AssetDefinition(Guid Id, string RelativePath, string Kind);
