#define AppName "Agent Reminders"
#define AppSlug "agentreminders-windows"
#define AppFolder "AgentReminders"
#define AppExe "AgentReminders.exe"
#define AppIcon "src\App\Resources\AgentReminders.ico"
#define AppId "{EC37D3AC-336F-41FA-A53C-20398FD32232}"
#define Publisher "Roy Padina"
#define RepoUrl "https://github.com/roypadina/AgentReminders-Windows"
#define DataDir "{localappdata}\AgentReminders"
#define SettingsFiles "settings.json"
; Copy and check the command first. The shared uninstall moves the whole program folder.
#define FirstFolder "bin"
#include "external\PadinaDesignSystem\windows\Setup\padina.iss"


[Setup]
ChangesEnvironment=yes

[UninstallDelete]
Type: dirifempty; Name: "{app}\bin"
