; Установщик «Обходы» для Inno Setup 6.
; Версия в имени файла и в свойствах должен совпадать с pyproject.toml
; и версией Обходы.exe в собираемой папке.
; Сборка: "%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe" packaging\obhody.iss

#define AppName "Обходы"
#define AppVersion "2.0.6.2"
#define AppPublisher "Blazeeers"
#define AppURL "https://github.com/Blazeeers/bypass-tray"
#define AppExe "Обходы.exe"
; Source и OutputDir считаются от каталога этого файла (packaging\).
#define SourceDir AddBackslash(SourcePath) + "..\dist-20261212\Обходы"

; Проверки на этапе компиляции: установщик не соберётся с чужим набором
; или чужой версией exe, даже если папку сборки перепутали.
#if Copy(GetVersionNumbersString(SourceDir + "\Обходы.exe"), 1, Len(AppVersion)) != AppVersion
  #error Версия Обходы.exe не совпадает с AppVersion
#endif
#if !FileExists(SourceDir + "\Обходы.exe")
  #error В папке сборки нет Обходы.exe
#endif
#if !FileExists(SourceDir + "\web\index.html")
  #error В папке сборки нет web\index.html
#endif
#if !FileExists(SourceDir + "\bin\tun2socks.exe")
  #error В папке сборки нет bin\tun2socks.exe
#endif
#if !FileExists(SourceDir + "\bin\wintun.dll")
  #error В папке сборки нет bin\wintun.dll
#endif

[Setup]
AppId={{8F3C6A52-5B4E-4D0B-9A7E-2C1D4E5F6A70}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppURL}
AppSupportURL={#AppURL}/issues
AppUpdatesURL={#AppURL}/releases
; Программа пишет bin/ и data/ рядом с exe (компоненты, конфиги zapret),
; поэтому ставим в профиль пользователя, а не в Program Files.
DefaultDirName={localappdata}\Programs\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=..\dist-20261212
OutputBaseFilename=obhody-{#AppVersion}-setup
SetupIconFile=bypass-tray.ico
UninstallDisplayIcon={app}\{#AppExe}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Тот же мьютекс, что держит трей: деинсталлятор попросит закрыть программу.
AppMutex=Local\Blazeeers.BypassTray.v2
VersionInfoVersion={#AppVersion}.0
VersionInfoCompany={#AppPublisher}
VersionInfoProductName={#AppName}
VersionInfoProductVersion={#AppVersion}
VersionInfoDescription=Установщик {#AppName} {#AppVersion}

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{group}\Удалить {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent
