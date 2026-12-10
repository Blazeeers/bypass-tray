@echo off
setlocal EnableExtensions EnableDelayedExpansion
cd /d "%~dp0"
set "ROOT=%~dp0"
set "PYTHONPATH=%ROOT%src"
set "PY=%ROOT%.venv\Scripts\python.exe"
set "PW=%ROOT%.venv\Scripts\pythonw.exe"
set "LOGDIR=%APPDATA%\bypass-tray"

rem --- 1) Elevate: TUN (wintun) and zapret service need administrator ---
net session >nul 2>&1
if errorlevel 1 (
  echo Requesting administrator rights...
  if "%~1"=="" (
    powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
  ) else (
    powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath '%~f0' -ArgumentList '%*' -Verb RunAs"
  )
  exit /b 0
)

rem --- 2) Stop any existing instance (single-instance mutex would make a
rem        second copy exit silently, and a stale copy runs old code) ---
powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "Get-CimInstance Win32_Process | Where-Object { ($_.Name -eq 'python.exe' -or $_.Name -eq 'pythonw.exe') -and $_.CommandLine -like '*-m bypass_tray*' } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }"
timeout /t 2 /nobreak >nul
rem Stale pid file must go: otherwise the new copy may see a live pid
rem (itself or an old instance) and exit silently.
if exist "%LOGDIR%\tray.pid" del /q "%LOGDIR%\tray.pid"

rem --- 3) Pick interpreter from sources first ---
if not exist "%PY%" if exist "%PW%" set "PY=%PW%"
if not exist "%PY%" (
  echo Sources not found or venv missing. Create it first:
  echo   py -m venv .venv
  echo   .venv\Scripts\pip install -r requirements.txt
  pause
  exit /b 1
)
if not exist "%LOGDIR%" mkdir "%LOGDIR%"

rem --- 4) Launch elevated, hidden, with logs so failures are visible ---
rem Arguments from the shortcut (autostart passes --autostart) go to the tray.
rem Собираем ВСЕ аргументы (не только %~1); апостроф внутри аргумента
rem удваиваем, чтобы он не сломал одно-кавычную строку PowerShell.
set "TRAY_ARGS=-m','bypass_tray"
:append_tray_args
if "%~1"=="" goto append_tray_args_done
set "TRAY_ARG=%~1"
set "TRAY_ARG=!TRAY_ARG:'=''!"
set "TRAY_ARGS=!TRAY_ARGS!,'!TRAY_ARG!'"
shift
goto append_tray_args
:append_tray_args_done
powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "Start-Process -FilePath '%PY%' -ArgumentList '%TRAY_ARGS%' -WorkingDirectory '%ROOT%' -WindowStyle Hidden -RedirectStandardOutput '%LOGDIR%\tray-out.log' -RedirectStandardError '%LOGDIR%\tray-err.log' | Out-Null"

rem --- 5) Verify the process stays alive for several seconds (a silent
rem        early exit - e.g. the single-instance guard - must be visible) ---
powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "Start-Sleep -Seconds 8; $p=Get-CimInstance Win32_Process | Where-Object { ($_.Name -eq 'python.exe' -or $_.Name -eq 'pythonw.exe') -and $_.CommandLine -like '*-m bypass_tray*' }; if($p){ exit 0 } else { exit 1 }"
if errorlevel 1 (
  echo Tray did not stay running. Check the log:
  echo   %LOGDIR%\tray-err.log
  pause
  exit /b 1
)

echo bypass-tray started elevated.
exit /b 0
