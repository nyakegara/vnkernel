using Avalonia;
using NovelEngine.Editor.Collaboration;

namespace NovelEngine.Editor;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.FirstOrDefault() == "--repository")
        {
            GitCredentialHelper.Run(args);
            return;
        }

        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .StartWithClassicDesktopLifetime(args);
    }
}
