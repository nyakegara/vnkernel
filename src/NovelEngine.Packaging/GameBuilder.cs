using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using NovelEngine.Domain;
using NovelEngine.Storage;

namespace NovelEngine.Packaging;

public sealed record BuildOptions(
    string ProjectRoot, string OutputDirectory, string Version, string Name, string Author, string? IconPath,
    string IsccPath);

public sealed record BuildReport(int AssetCount, string? RetainedStagingDirectory);

public sealed record BuildArtifact(string SetupPath, Guid ProjectId, string Version, string Sha256, BuildReport Report);

public sealed class GameBuilder(string playerTemplatePath)
{
    private const string PlayerExecutable = "NovelEngine.Player.exe";
    private readonly string playerTemplate = Path.GetFullPath(playerTemplatePath);

    public GameBuilder() : this(Path.Combine(AppContext.BaseDirectory, "PlayerTemplate"))
    {
    }

    public async Task<BuildArtifact> BuildAsync(ProjectSnapshot project, BuildOptions options, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var diagnostics = ProjectValidator.Validate(project);
        if (diagnostics.Count != 0)
        {
            throw new InvalidDataException("Сборка заблокирована ошибками проекта.\n"
                + string.Join('\n', diagnostics.Select(diagnostic => $"[{diagnostic.Code}] {diagnostic.Message}")));
        }

        var name = SetupValue(options.Name, "Имя игры");
        var author = SetupValue(options.Author, "Имя автора");
        if (!Regex.IsMatch(options.Version, @"\A[0-9][0-9A-Za-z.+-]{0,63}\z", RegexOptions.CultureInvariant))
        {
            throw new ArgumentException("Введите версию до 64 символов, начиная с цифры. "
                + "Допустимы латинские буквы, цифры и знаки «.», «+», «-».", nameof(options));
        }

        var projectRoot = Path.GetFullPath(options.ProjectRoot);
        var output = Path.GetFullPath(options.OutputDirectory);
        if (!Path.IsPathFullyQualified(options.IsccPath))
        {
            throw new ArgumentException("Укажите полный путь к доверенному ISCC.exe.", nameof(options));
        }
        var compiler = Path.GetFullPath(options.IsccPath);
        if (IsInside(projectRoot, compiler) || IsInside(projectRoot, playerTemplate)
            || IsInside(playerTemplate, projectRoot) || IsInside(playerTemplate, output))
        {
            throw new ArgumentException("Укажите доверенный компилятор и шаблон вне проекта, а результат — вне шаблона.",
                nameof(options));
        }

        RejectLinks(compiler);
        RejectLinks(playerTemplate);
        if (!File.Exists(compiler) || !Path.GetExtension(compiler).Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new FileNotFoundException("Не найден исполняемый файл доверенного компилятора Inno Setup.", compiler);
        }
        if (!File.Exists(Path.Combine(playerTemplate, PlayerExecutable)))
        {
            throw new DirectoryNotFoundException("Шаблон Player для Windows не найден. Опубликуйте редактор "
                + "или запустите tools/Build-PlayerTemplate.ps1 и пересоберите редактор.");
        }

        RejectLinks(projectRoot);
        RejectLinks(output);
        var projectId = project.Manifest.Id.ToString("D");
        var destination = Path.Combine(output, $"NovelEngine-{projectId}-{options.Version}-Setup.exe");
        Directory.CreateDirectory(output);
        var staging = Directory.CreateDirectory(Path.Combine(output, $".novelengine-build-{Guid.NewGuid():N}")).FullName;
        string sha256;
        string? retainedStagingDirectory = null;
        try
        {
            var payload = Path.Combine(staging, "payload");
            CopyTemplate(playerTemplate, payload, ct);
            var story = Path.Combine(payload, "story");
            await new ProjectStore().SaveAsync(story, project, ct);
            // ProjectStore's transaction files belong to the staging directory, outside the installed payload.
            Directory.Move(Path.Combine(story, ".novelengine"), Path.Combine(staging, "store-metadata"));
            foreach (var asset in project.Assets.Values)
            {
                await CopyAssetAsync(projectRoot, story, asset, ct);
            }

            var icon = options.IconPath is null ? "" : await StageIconAsync(staging, options.IconPath, ct);
            var script = RenderScript(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["PROJECT_ID"] = projectId,
                ["NAME"] = name,
                ["AUTHOR"] = author,
                ["VERSION"] = options.Version,
                ["ICON"] = icon,
                ["SHORTCUT"] = ShortcutName(options.Name)
            });
            var scriptPath = Path.Combine(staging, "Game.iss");
            await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), ct);
            await CompileAsync(compiler, staging, scriptPath, ct);

            var draft = Path.Combine(staging, "compiled", "setup.exe");
            RejectLinks(draft);
            if (!File.Exists(draft) || new FileInfo(draft).Length == 0)
            {
                throw new InvalidOperationException("Компилятор Inno Setup не создал установщик.");
            }

            await using (var stream = File.OpenRead(draft))
            {
                sha256 = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
            }

            ct.ThrowIfCancellationRequested();
            try
            {
                File.Move(draft, destination);
            }
            catch (IOException) when (File.Exists(destination))
            {
                RejectLinks(destination);
                await using var existing = File.OpenRead(destination);
                var existingHash = Convert.ToHexString(await SHA256.HashDataAsync(existing, ct));
                if (!StringComparer.Ordinal.Equals(sha256, existingHash))
                {
                    throw new IOException($"Для версии {options.Version} уже есть установщик с другим содержимым. "
                        + "Выберите другую версию или папку результата.");
                }
            }
        }
        finally
        {
            try
            {
                Directory.Delete(staging, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (Directory.Exists(staging))
                {
                    retainedStagingDirectory = staging;
                }
            }
        }

        return new BuildArtifact(destination, project.Manifest.Id, options.Version, sha256,
            new BuildReport(project.Assets.Count, retainedStagingDirectory));
    }

    private static void CopyTemplate(string source, string destination, CancellationToken ct)
    {
        Directory.CreateDirectory(destination);
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0
                || entry.Name.Equals("story", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Недопустимый элемент в шаблоне Player: {entry.Name}.");
            }

            var target = Path.Combine(destination, entry.Name);
            if (entry is DirectoryInfo)
            {
                CopyTemplate(entry.FullName, target, ct);
            }
            else
            {
                File.Copy(entry.FullName, target);
            }
        }
    }

    private static async Task CopyAssetAsync(string sourceRoot, string storyRoot, AssetDefinition asset, CancellationToken ct)
    {
        var source = ProjectStore.ResolveAssetPath(sourceRoot, asset);
        if (!File.Exists(source))
        {
            throw new InvalidDataException($"Файл ресурса «{asset.RelativePath}» отсутствует. Загрузите ресурсы Git LFS.");
        }

        await using var input = File.OpenRead(source);
        var header = new byte[64];
        var bytesRead = await input.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct);
        if (header.AsSpan(0, bytesRead).StartsWith("version https://git-lfs.github.com/spec/v1"u8))
        {
            throw new InvalidDataException($"Ресурс «{asset.RelativePath}» содержит только указатель Git LFS. Загрузите файл.");
        }

        ReadOnlySpan<byte> signature = Path.GetExtension(source).ToLowerInvariant() switch
        {
            ".png" => [137, 80, 78, 71, 13, 10, 26, 10],
            ".jpg" or ".jpeg" => [255, 216, 255],
            _ => []
        };
        if (asset.Kind != "image" || signature.IsEmpty || !header.AsSpan(0, bytesRead).StartsWith(signature))
        {
            throw new InvalidDataException($"Ресурс «{asset.RelativePath}» должен быть изображением PNG или JPEG.");
        }

        var target = ProjectStore.ResolveAssetPath(storyRoot, asset);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        input.Position = 0;
        await using var output = new FileStream(target, FileMode.CreateNew);
        await input.CopyToAsync(output, ct);
    }

    private static async Task<string> StageIconAsync(string staging, string iconPath, CancellationToken ct)
    {
        var source = Path.GetFullPath(iconPath);
        RejectLinks(source);
        await using var input = File.OpenRead(source);
        var header = new byte[6];
        var bytesRead = await input.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct);
        if (bytesRead != header.Length || !header.AsSpan().StartsWith(new byte[] { 0, 0, 1, 0 })
            || (header[4] == 0 && header[5] == 0))
        {
            throw new InvalidDataException("Выберите значок установщика в формате ICO.");
        }

        input.Position = 0;
        await using var output = new FileStream(Path.Combine(staging, "game.ico"), FileMode.CreateNew);
        await input.CopyToAsync(output, ct);
        return "SetupIconFile=game.ico";
    }

    private static string SetupValue(string value, string field)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(character => char.IsControl(character)
            || char.GetUnicodeCategory(character) is System.Globalization.UnicodeCategory.LineSeparator
                or System.Globalization.UnicodeCategory.ParagraphSeparator))
        {
            throw new ArgumentException($"{field} должно быть непустой строкой без переводов строк и управляющих символов.");
        }

        // [Setup] strips the outer quotes and keeps interior quotes. A doubled brace is literal.
        return "\"" + value.Replace("{", "{{", StringComparison.Ordinal) + "\"";
    }

    private static string ShortcutName(string name)
    {
        var safe = new string(name.Select(character => "<>:\"/\\|?*".Contains(character) ? '_' : character).ToArray());
        var text = string.Concat(safe.EnumerateRunes().Take(60));
        return text.Trim().Replace("{", "{{", StringComparison.Ordinal);
    }

    private static string RenderScript(IReadOnlyDictionary<string, string> values)
    {
        using var stream = typeof(GameBuilder).Assembly.GetManifestResourceStream("NovelEngine.Packaging.Game.iss")!;
        using var reader = new StreamReader(stream);
        return Regex.Replace(reader.ReadToEnd(), "@@([A-Z_]+)@@", match => values[match.Groups[1].Value]);
    }

    private static async Task CompileAsync(string compiler, string staging, string scriptPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(compiler)
        {
            WorkingDirectory = staging,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        info.ArgumentList.Add(scriptPath);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Не удалось запустить Inno Setup.");
        var drain = Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(Stream.Null),
            process.StandardError.BaseStream.CopyToAsync(Stream.Null));
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
            await process.WaitForExitAsync();
            throw;
        }
        finally
        {
            await drain;
        }

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"Компилятор Inno Setup завершился с кодом {process.ExitCode}.");
        }
    }

    private static bool IsInside(string directory, string path)
    {
        var relative = Path.GetRelativePath(directory, path);
        return !Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }

    private static void RejectLinks(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(current);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                continue;
            }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidDataException($"Ссылки недопустимы при сборке игры: {current}.");
            }
        }
    }
}
