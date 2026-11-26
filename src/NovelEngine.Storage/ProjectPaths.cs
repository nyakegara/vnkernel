using NovelEngine.Domain;

namespace NovelEngine.Storage;

internal sealed class ProjectPaths
{
    internal const string MetadataDirectory = ".novelengine";
    internal const string LockFile = MetadataDirectory + "/project.lock";
    internal const string IgnoreFile = MetadataDirectory + "/.gitignore";
    internal const string ManifestFile = "project.json";
    internal const string VariablesFile = "variables.json";
    internal const string AssetsFile = "assets.json";
    private const string SceneDirectory = "scenes";

    private readonly string root;

    internal ProjectPaths(string root)
    {
        this.root = Path.GetFullPath(root);
        TryGetSafeAttributes(this.root);
    }

    internal string Get(string relativePath)
    {
        var path = root;
        foreach (var component in relativePath.Split('/'))
        {
            path = Path.Combine(path, component);
            TryGetSafeAttributes(path);
        }

        return path;
    }

    internal string GetAssetPath(AssetDefinition asset)
    {
        var prefix = $"assets/{asset.Id:D}.";
        var relativePath = asset.RelativePath;
        if (relativePath is null
            || !relativePath.StartsWith(prefix, StringComparison.Ordinal)
            || relativePath.Length == prefix.Length
            || !relativePath[prefix.Length..].All(char.IsAsciiLetterOrDigit))
        {
            throw new InvalidDataException($"Путь ресурса {asset.Id:D} должен иметь вид assets/<id>.<расширение>.");
        }

        return Get(relativePath);
    }

    internal IEnumerable<string> EnumerateSceneFiles()
    {
        var directory = Get(SceneDirectory);
        if (TryGetSafeAttributes(directory) is null)
        {
            yield break;
        }

        foreach (var path in Directory.EnumerateFiles(directory).Order(StringComparer.Ordinal))
        {
            var relativePath = SceneDirectory + "/" + Path.GetFileName(path);
            if (TryGetSceneId(relativePath, out var id))
            {
                if (relativePath != SceneFile(id))
                {
                    throw new InvalidDataException($"Имя файла сцены {relativePath} должно содержать GUID в нижнем регистре.");
                }

                yield return relativePath;
            }
        }
    }

    internal static string SceneFile(Guid id) => $"{SceneDirectory}/{id:D}.json";

    internal static bool IsProjectDocument(string? relativePath) =>
        relativePath is ManifestFile or VariablesFile or AssetsFile
        || (relativePath is not null && TryGetSceneId(relativePath, out var id) && relativePath == SceneFile(id));

    internal static FileAttributes? TryGetSafeAttributes(string path)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }

        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException($"Ссылки недопустимы в файлах проекта: {path}.");
        }

        return attributes;
    }

    private static bool TryGetSceneId(string relativePath, out Guid id)
    {
        id = default;
        var prefix = SceneDirectory + "/";
        const string extension = ".json";
        return relativePath.StartsWith(prefix, StringComparison.Ordinal)
            && relativePath.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
            && Guid.TryParseExact(relativePath.AsSpan(prefix.Length, relativePath.Length - prefix.Length - extension.Length), "D", out id);
    }
}
