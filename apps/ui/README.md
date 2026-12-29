# apps/ui — Slint-оболочка

Окно Bypass Tray (Slint 1.19.1): оболочка по дизайн-системе Атласа и вертикальный
срез «трей → окно → статус → выбор профиля». Подключение к трею — именованный
канал `\\.\pipe\bypass-tray-ui-<session>` (клиент `PipeClient` из `ipc-bridge`).

## Запуск

Трей должен быть запущен (он создаёт канал и мьютекс сеанса):

```pwsh
# каталог репозитория
Start-Process .\target\release\tray.exe
.\target\release\ui.exe
```

`tray --smoke` не нужен: достаточно запущенного `tray.exe`.

## Аргументы

| Аргумент | Значения | По умолчанию |
|---|---|---|
| `--pipe <name>` | имя канала (хвост — id сеанса) | канал текущей сессии |
| `--theme` | `dark`, `light`, `system` | `system` (`AppsUseLightTheme`, перечитывание раз в 5 с) |
| `--renderer` | `software`, `hardware` | `software` (аппаратный — femtovg; при ошибке падает на software) |
| `--smoke <ms>` | открыть окно, выйти через ms | — |
| `--version` | напечатать версию | — |

## Поведение

- Один экземпляр: мьютекс `Local\BypassTrayUI-<session>`; второй `ui.exe` печатает
  «UI уже запущен» и выходит с кодом 0 (фокус окна делает трей).
- Реконнект к трею: backoff 500 мс → 5 с; при разрыве — баннер «Нет связи с треем»
  и затенение контента, последний снимок помечается неактуальным.
- Кнопки шлют `intent` (`StartSession`/`StopSession`/`Refresh`/`ApplyProfile`);
  ответ `ack` показывается тостом («Профиль применён», «Команда уже выполняется»,
  «STALE_REVISION — перечитано» и т.п.).
- Закрытие окна (крестик) — выход процесса UI; трей и сеанс остаются.
- Журнал: `%LOCALAPPDATA%\BypassTray\logs\ui.log` (append, ротация при >1 МиБ).
  Секреты и содержимое снимков в журнал не пишутся.

## Сборка и тесты

```pwsh
cargo test -p ui --locked
cargo build --release --locked   # target\release\ui.exe
```

Автотест запуска: `target\release\ui.exe --smoke 1500` → строка
`UI SMOKE OK renderer=… theme=…`, код 0.