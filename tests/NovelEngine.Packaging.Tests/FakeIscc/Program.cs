using System.IO.Compression;

var script = Path.GetFullPath(args.Single());
var source = Path.GetDirectoryName(script)!;
var output = Directory.CreateDirectory(Path.Combine(source, "compiled"));
var setup = Path.Combine(output.FullName, "setup.exe");

if (File.ReadAllText(script).Contains("AppName=\"Broken compiler\""))
{
    File.WriteAllText(setup, "incomplete");
    return 2;
}

using var package = ZipFile.Open(setup, ZipArchiveMode.Create);
package.CreateEntryFromFile(script, "Game.iss");
var payload = Path.Combine(source, "payload");
foreach (var file in Directory.GetFiles(payload, "*", SearchOption.AllDirectories))
{
    var entry = Path.GetRelativePath(payload, file).Replace('\\', '/');
    package.CreateEntryFromFile(file, entry);
}
return 0;
