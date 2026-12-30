# Bypass Tray — клиент к ядру bypass-manager (Windows x64, Rust)

Клиент ядра **bypass-manager**: окно (Slint) и фоновый трей. Управление сеансом,
профилями маршрутизации, модулями, проверками; живой граф потоков. Тёмная и
светлая темы. Ядро ставится и запускается отдельно — клиент к нему подключается.

C#-версия (WPF, `src\App`) заморожена и не развивается; актуальная реализация —
Rust-workspace в этом репозитории (ветка `rust-migration`).

## Требования

- Windows 10/11 x64.
- Ядро bypass-manager (отдельный процесс `bypass-manager.exe`); endpoint ядра
  клиент читает из `%LOCALAPPDATA%\BypassTray\data\endpoint.json`.
- Для сборки из исходников — Rust (toolchain из `rust-toolchain.toml`); для
  запуска готовых файлов из архива ничего ставить не нужно.

## Запуск

Из каталога архива (`BypassTray-<версия>-win64.zip`):

- `ui.exe` — окно клиента;
- `tray.exe` — фоновый трей: иконка в области уведомлений, канал для UI,
  горячая клавиша F2 (подключение/остановка сеанса), меню «Профили»,
  «Проверить всё», «Настройки», «Выйти…».

Без ядра окно откроется в состоянии «нет подключения» — это честно показывается,
симуляции нет.

## Обновление и откат

1. Закройте приложение (меню трея — «Выйти…»).
2. Сделайте резервную копию заменяемого файла (`ui.exe` или `tray.exe`) в любое
   место вне папки клиента.
3. Замените файл новой версией из архива.
4. Откат — верните резервную копию на место заменяемого файла.

Настройки и журналы лежат отдельно от файлов клиента и при замене не трогаются.

## Журналы и удаление

- Журналы: `%LOCALAPPDATA%\BypassTray\logs` (`ui.log`, `tray.log`).
- Удаление: закройте приложение и удалите файлы клиента. Каталоги
  `%LOCALAPPDATA%\BypassTray` (журналы, данные ядра) и `%APPDATA%\BypassTray`
  (настройки) удаляются на ваше усмотрение — при удалении файлов клиента они не
  чистятся.

## Сборка и проверка

```pwsh
cargo build --workspace --release --locked        # target\release\{ui,tray}.exe
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\check.ps1    # fmt+clippy+test+build+tree
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\e2e.ps1      # смоук и захваты
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\bench.ps1 -Quick
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\package.ps1  # zip + SHA256 + manifest
```

Подробнее — `docs/testing.md`; архитектура — `docs/architecture.md`.