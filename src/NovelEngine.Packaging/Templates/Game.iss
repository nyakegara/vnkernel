#preproc builtin
[Setup]
AppId=NovelEngine.@@PROJECT_ID@@
AppName=@@NAME@@
AppPublisher=@@AUTHOR@@
AppVersion=@@VERSION@@
DefaultDirName={localappdata}\Programs\NovelEngine\@@PROJECT_ID@@
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DisableProgramGroupPage=yes
DisableStartupPrompt=yes
OutputDir=compiled
OutputBaseFilename=setup
@@ICON@@

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Files]
Source: "payload\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs

[InstallDelete]
Type: filesandordirs; Name: "{app}\story"
Type: files; Name: "{autoprograms}\NovelEngine\*-@@PROJECT_ID@@.lnk"

[Icons]
Name: "{autoprograms}\NovelEngine\@@SHORTCUT@@-@@PROJECT_ID@@"; Filename: "{app}\NovelEngine.Player.exe"
