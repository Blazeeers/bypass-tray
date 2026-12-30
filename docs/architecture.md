# Архитектура Rust-клиента BypassTray

Workspace (`Cargo.toml`): `crates/*` + `apps/tray` + `apps/ui`. Версия
workspace 0.1.0, edition 2024.

## Crate'ы

| Crate | Назначение |
|---|---|
| `crates/protocol` | Протокол IPC ядра: кадры JSON-RPC 2.0 (LF-terminated, лимит 1 МиБ, глубина JSON 32), `Request`/`Response`/`Notification`/`ErrorBody`. Чистая библиотека, без сети |
| `crates/core-client` | Сетевой клиент ядра: `endpoint.json` (каталог/порт/токен), TCP-соединение, `core.hello`, запросы/события. Фича `live` |
| `crates/state` | Ядро логики: автомат `AppState` (коалесценция опроса, backoff переподключения, курсор событий, поколения), `Intent`/`CommandOutcome`, `StateSnapshot`, `FakeCoreApi` (тесты), `LiveCoreApi`, белый список gateway |
| `crates/ipc-bridge` | Канал UI↔трей: именованный канал (named pipe), сервер (трей) и клиент (UI), кадры `intent`/`query`, сессия, лимиты |
| `crates/graph` | Нормализация потоков для графа: `Ingest` (счётчики, поколения), агрегация, геометрия, CSV-вход/выход |
| `apps/tray` | Трей: Win32-окно и иконка, меню (статусная строка, «Профили», «Проверить всё», F2, «Настройки», «Выйти…»), `--smoke`/`--version`/`--data-dir`, журнал |
| `apps/ui` | Окно: Slint-интерфейс (48 экранов Атласа), навигация 5 разделов, канал к трею, `--capture`/`--smoke`/`--version`, фикстуры, тема dark/light |

Зависимости: `apps/*` → `state` → `core-client` → `protocol`; `apps/ui` →
`ipc-bridge`, `graph`; UI-модель (`apps/ui/src/model.rs`) — чистые функции над
JSON, тестируются без Win32.

## Каналы

### UI ↔ трей (named pipe)

- Именованный канал `\\.\pipe\bypass-tray-ui-<sessionId>` (сервер — `PipeServer` в
  тре, клиент — `PipeClient` в UI). Никаких TCP-портов.
- Кадр — одна UTF-8 строка + `\n`, максимум 1 МиБ на строку (превышение →
  разрыв соединения).
- Кадры намерений: `Intent` (зеркало `state::Intent`, serde tag = имя варианта)
  → `Outcome` (зеркало `state::CommandOutcome`).
- Канал чтения: кадры `query` → `QueryOutcome` (зеркало `state::ReadOutcome`).
- Неизвестные поля в известных объектах игнорируются (forward-compat).
- Модуль: `crates/ipc-bridge` (`protocol`, `session`, `bridge`).

### Трей ↔ ядро (JSON-RPC 2.0 по TCP)

- Endpoint ядра — файл `endpoint.json` в data-dir по умолчанию
  `%LOCALAPPDATA%\BypassTray\data` (или `--data-dir`); каталог/порт/токен.
- Кадры — компактный JSON + `\n` (`crates/protocol`), лимит 1 МиБ, глубина 32.
- Подключение: `core.hello` (api_version, capabilities, instance_id), затем
  `state.get` (снимок) и подписка на события. Переподключение — exponential
  backoff ±20% с детерминированным seed (`state::machine`).
- Модуль: `crates/core-client` + `state::live`.

### Белый список gateway

- `crates/state/src/gateway.rs` — allow-list методов, которые клиент имеет
  право вызывать у ядра; команды UI проходят через `AppState::apply_intent`,
  чтение — через `AppState::read`. Методы вне списка не отправляются.
- Фикстура ответов 15 разрешённых read-методов — `apps/ui/src/fixtures.rs::data()`
  (используется экраном «Контракт» и захватами).

## Модель данных

- `state::StateSnapshot` — снимок для UI: `seq`, `link` (LinkState), `session`
  (SessionState), `stale`, `last_success_at`, `config_rev`, `generation`,
  `instance_id`, `session_generation`, `profile`, `mode`, `routing_mode`,
  `last_error`. `None`-поля сериализуются явно (`null`).
- `state::Intent` / `CommandOutcome` — намерения и результаты команд; guard
  Busy на повтор того же вида; `operation_id` — UUID v4 в одном месте.
- `graph` — потоки: id/target/service/path (`PathKind`: direct/dpi/vpn/tgws/
  Other), накопленные байты → Мбит/с; защита от смены поколения и отбрасывание
  поздних ответов.
- UI-модель (`apps/ui/src/model.rs`) — чистые функции «JSON + состояние →
  модель экрана»; Slint-привязки в `apps/ui/ui/*.slint`.

## Фикстуры

- `apps/ui/src/fixtures.rs` — детерминированные обезличенные данные для
  предпросмотра компонентов и `--capture`: домены example.com, адреса TEST-NET
  (203.0.113.0/24, 192.0.2.0/24, 198.51.100.0/24), имена «Узел N»; реальных
  хостов, токенов и путей нет. `SCREEN_IDS` «01»…«48».
- `crates/graph/tests/data/` — CSV-наборы для независимой проверки расчёта
  Мбит/с (`scripts/graph-check.ps1`): пары G01–G08, G10; G09/G11/G12 —
  синтетика в коде тестов.
- `state::fake` — `FakeCoreApi` без сокетов: тесты и смоук-режимы.