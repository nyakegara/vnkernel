namespace NovelEngine.Domain;

public sealed record Diagnostic(string Code, string Message, Guid? SceneId = null, Guid? CommandId = null);
