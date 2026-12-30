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

## Компоненты

`apps/ui/ui/components.slint` — библиотека компонентов дизайн-системы Атласа,
18 экспортируемых: StatusChip, StateBanner, ActionButton, TabRow, SectionTabs,
ActionBar, Panel, Card, DataTable, Modal, Drawer, WizardStepper, ProfileCard,
ServiceCard, PathCard, RuleEditor, EmptyState, Chart.

Палитра — `apps/ui/ui/palette.slint`: токены Атласа 3.0 (START.md A1) для тёмной
и светлой тем (точные hex закреплены тестом `palette_constants_match_atlas`),
геометрия (эталон 1360×900 DIP) и шрифты Segoe UI. Витрина —
`apps/ui/ui/gallery.slint`: все компоненты на обезличенных фикстурах; используется
режимом `--capture components`.

## Фикстуры

`apps/ui/src/fixtures.rs` — детерминированные обезличенные данные для предпросмотра
компонентов и снимков `--capture`: типичный `StateSnapshot` (`snapshot()`) и ответы
15 разрешённых read-методов (`data()`, белый список `state::gateway`), id экранов
`SCREEN_IDS` «01»…«48». Это FIXTURE, не REAL: домены example.com, адреса TEST-NET
(203.0.113.0/24, 192.0.2.0/24, 198.51.100.0/24), имена узлов «Узел N»; реальных
хостов, токенов и путей нет. Значения согласованы: профиль `povsednevny` активен
и в снимке, и в `profiles.list`; `config_rev` = 12; `instance_id` совпадает у
`core.hello` и снимка.

## Захват экрана для сверки с Атласом

Dev-режим `--capture`: рендер окна в PNG без подключения к трею (данные — фикстуры):

```pwsh
.\target\release\ui.exe --capture shell --out capture\shell-dark.png --theme dark
.\target\release\ui.exe --capture components --out capture\components-light.png --theme light
```

| Аргумент | Значения | По умолчанию |
|---|---|---|
| `--capture <цель>` | `shell`, `components` или id экрана «01»…«48» | — |
| `--out <path.png>` | путь PNG (обязателен с `--capture`) | — |
| `--theme` | `dark`, `light` | `dark` (детерминированный снимок) |
| `--width` / `--height` | клиентская область в DIP | 1360 / 900 |
| `--scale` | масштаб пикселей (`SLINT_SCALE_FACTOR` до создания бэкенда) | 1 |

При успехе печатается `CAPTURE OK <path> <w>x<h> theme=…`, код 0; неизвестный или
нереализованный экран → `capture: screen <id> not implemented`, код 2 (окно не
создаётся). Сейчас реализованы `shell` и `components`; остальные 48 экранов —
следующие этапы. Кадр снимается Win32 `BitBlt` из DC окна (`take_snapshot()` в
Slint 1.19 не реализован для software/femtovg), PNG кодирует крейт `png`.