; BypassTray — установщик (этап 14).
; Сборка: scripts\installer.ps1 (находит ISCC.exe, передаёт /DAppVersion=).
; Установка в пользовательский профиль (PrivilegesRequired=lowest, без UAC);
; TUN-захвату права администратора нужны при работе ядра — это не задача установщика.

#define AppName "Bypass Tray"
#define AppPublisher "Bypass Tray"
#if !defined AppVersion
  #define AppVersion "0.1.0"
#endif

[Setup]
; Стабильный AppId: обновление поверх и деинсталляция находятся по нему.
AppId={{38D1BF96-2F85-457C-95DD-90748CAADC3A}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={autopf}\BypassTray
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\artifacts
OutputBaseFilename=BypassTray-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
SetupIconFile=app.ico
DisableProgramGroupPage=yes
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\BypassTray.exe
CloseApplications=yes
RestartApplications=no

; AppPublisherURL намеренно не задан (нет подтверждённого адреса).
; Russian первым (порядок в [Languages] = порядок выбора); английский — встроенный язык
; компилятора, отдельного English.isl в Languages нет, поэтому список один.
[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
; Весь опубликованный комплект (self-contained win-x64); отладочные символы не включаем.
Source: ..\artifacts\win-x64\*; DestDir: {app}; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: *.pdb

[Icons]
Name: "{autostartmenu}\Programs\{#AppName}\{#AppName}"; Filename: "{app}\BypassTray.exe"; WorkingDir: "{app}"
Name: "{autostartmenu}\Programs\{#AppName}\Удалить {#AppName}"; Filename: "{uninstallexe}"; WorkingDir: "{app}"
Name: "{userdesktop}\{#AppName}"; Filename: "{app}\BypassTray.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\BypassTray.exe"; WorkingDir: "{app}"; Description: "Запустить {#AppName}"; Flags: nowait postinstall skipifsilent

; Файлы, созданные установщиком, Inno удаляет сам. Дополнительно — каталог установки,
; если он опустел. Пользовательские данные НЕ трогаем (см. README, раздел «Установка»):
;   - %APPDATA%\BypassTray\client-settings.json — настройки клиента;
;   - %LOCALAPPDATA%\BypassTray\components — установленные компоненты;
;   - data-dir ядра (по умолчанию %LOCALAPPDATA%\BypassTray\data).
; Поэтому раздела [Registry] с очисткой здесь нет — удалять эти каталоги при деинсталляции нельзя.
[UninstallDelete]
Type: dirifempty; Name: "{app}"