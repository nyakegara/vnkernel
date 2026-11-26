using NovelEngine.Domain;

namespace NovelEngine.Storage;

public static class ProjectValidator
{
    public static IReadOnlyList<Diagnostic> Validate(ProjectSnapshot project) => ProjectValidation.Validate(project);
}
