# Разработка

Как настроить окружение, запустить программу из исходников и какие конвенции
приняты в коде. Сборка и релиз — в [BUILDING.md](BUILDING.md), тесты —
в [TESTING.md](TESTING.md).

## Требования

- **Python 3.10+** (разработка и сборка проверены на 3.12).
- **Windows** — программа рассчитана на Windows 10/11; некоторые модули
  (`winreg`, `ctypes` WinAPI) не работают на других ОС (тесты это учитывают).
- Зависимости: `pystray`, `Pillow`, `psutil`, `pywebview` (см.
  `requirements.txt`); для сборки — дополнительно `pyinstaller`
  (`requirements-build.txt`).

## Настройка окружения

```powershell
python -m venv .venv
.venv\Scripts\pip install -e .
# для сборки:
.venv\Scripts\pip install -r requirements-build.txt
```

`pip install -e .` ставит пакет в editable-режиме, чтобы работал
`python -m bypass_tray` без возни с `PYTHONPATH`.

## Запуск из исходников

```powershell
# прямой запуск
.venv\Scripts\python.exe -m bypass_tray

# через bat (поднимает права администратора для службы обхода)
run.bat

# изолированный экземпляр (систему не трогает)
.venv\Scripts\python.exe -m bypass_tray --config-dir C:\temp\bypass-test
```

Полезные флаги при разработке:

| Флаг | Назначение |
|---|---|
| `--ui-tk` | запасной интерфейс Tkinter вместо WebView2 |
| `--config-dir PATH` | изолированные настройки и свой singleton |
| `--diagnose` | отчёт о состоянии и выход |
| `--status` / `--health` | JSON статус/проверок и выход (для скриптов) |
| `--verbose` | сообщения о старте в консоль |

## Структура кода

Корень пакета — `src/bypass_tray/` (54 модуля, см. [MODULES.md](MODULES.md)).
Ключевые слои:

- **Вход/жизненный цикл:** `__main__.py`, `runtime.py`, `app_paths.py`,
  `startup_log.py`.
- **Ядро и мост UI:** `app.py` (TrayApp), `api.py` (команды WebView2),
  `bridge.py`, `web_window.py`, `jobs.py`.
- **Механизмы обхода:** `xray.py`, `tun.py`, `zapret_core.py`, `strategy.py`,
  `blocked.py`, `droute.py`, `networks.py`.
- **Здоровье/мониторинг:** `health.py`, `guard.py`, `status.py`, `routes.py`,
  `history.py`, `activity.py`, `diagnostics.py`, `diagnose.py`.
- **Действия/Windows:** `actions.py`, `scheduled_task.py`, `autostart.py`,
  `panic.py`.
- **Установка/обновления:** `components.py`, `components_auto.py`, `updates.py`,
  `self_update.py`, `app_update.py`, `uninstall.py`.
- **Данные:** `config.py`, `secrets.py`, `transfer.py`, `traffic.py`,
  `xraystats.py`, `profiles.py`, `presets.py`, `profile_templates.py`,
  `custom_profiles.py`, `vpn_import.py`, `vpn_subscription.py`.
- **UI (Tk-запасной и виджеты):** `ui.py`, `settings_ui.py`, `widgets.py`,
  `wizard.py`, `theme.py`, `icons.py`.

Web-фронтенд лежит в `src/bypass_tray/web/` (`index.html`, `css/`, `js/`,
`js/views/`) и работает поверх WebView2 через мост `bridge.py`.

## Конвенции кода

- **Defensive-стиль.** Почти каждая системная операция обёрнута в `try/except`:
  надзиратель и фоновые циклы не должны ронять приложение. Ошибка одного шага
  превращается в предупреждение в журнал. Старайтесь не глотать ошибки совсем
  без записи (см. план C1) — логируйте хотя бы на debug-уровне в ключевых точках.
- **Docstrings «почему».** В коде много пояснений *почему* так сделано, а не
  *что* делает код. Поддерживайте этот стиль при изменениях.
- **Атомарная запись.** Все файлы пишутся через `config.atomic_write`
  (временный файл + `os.replace`, до трёх попыток). Не пишите файлы напрямую.
- **OEM-кодировки.** Вывод `netsh`/`sc`/`tasklist` декодируется как OEM консоли
  (cp866/cp1251) — см. `actions._decode`. Не предполагайте UTF-8 в выводе
  системных утилит.
- **Тонкие обёртки над системой.** Команды (netsh/powershell/реестр) вынесены в
  тонкие функции, которые тесты подменяют, не трогая живую систему
  (пример: `tun.py`). Соблюдайте это — отсюда высокая тестируемость.
- **Минимальный диф.** Не форматируйте код вокруг правки; одна задача — один
  минимальный диф.
- **Без `shell=True`/`eval`/`exec`.** Запуски только через `subprocess` со
  списками аргументов.

## Работа с субагентами (внутренний конвейер)

Проект использует конвейер субагентов: `architect` (план/риски) → `coder`
(реализация) → `tester` (тесты/линт/сборка) → `code-reviewer` (ревью диффа);
баги — `bugfixer`, документация и CHANGELOG — `docs`. Слэш-команды: `/plan`,
`/implement`, `/test`, `/review`, `/docs`, `/bugfix`. Один субагент за раз;
результат проверяется по существу.

## Отладка

- `startup.log` (`%APPDATA%\bypass-tray\`) — ход запуска, ловит даже падения
  импорта (hooks ставятся до импортов).
- `Обходы.exe --diagnose` / `python -m bypass_tray --diagnose` — отчёт о
  состоянии.
- `xray.log` — вывод ядра Xray.
- Изолированный профиль `--config-dir` позволяет отлаживать рядом с рабочей
  установкой, не трогая систему.

## Чего не делать

- Не коммитить и не пушить без явной просьбы.
- Не удалять и не перезаписывать чужие файлы.
- Не подавлять ошибки (`catch {}`, `|| $true`) ради «зелёных» тестов.
- Не читать/не печатать секреты (`.env`, ключи, токены).