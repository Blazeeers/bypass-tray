# state — единый автомат состояния и слой команд

Ядро логики клиента: автомат состояния, опрос/подписка на ядро, безопасные команды.
Без UI-зависимостей и без Win32. Зависимости: `core-client` (фича `live`, по умолчанию),
`protocol`, `tokio`, `serde`, `serde_json`, `uuid` (operation_id v4).

## Модули

- `api` — трейт `CoreApi` (request/события/generation/connection_state), `CoreCallError`,
  `Event`, `ApiProvider` — фабрика подключений для переподключения.
- `model` — `LinkState`, `SessionState`, `StateSnapshot` (снимок для UI; политика
  сериализации: `None`-поля явные — `null`), `CoreViewError`, `ProfileInfo`.
- `machine` — `AppState`: коалесценция опроса (один полёт на эпоху), подписчики
  (0 подписчиков — таймер остановлен), видимость окна, переподключение с
  exponential backoff ±20% (детерминированный seed), курсор событий (пропуск →
  `state.get`), отбрасывание ответов старого поколения.
- `commands` — `Intent`, `CommandOutcome`, guard (Busy на повтор того же вида),
  `new_operation_id()` — единое место генерации UUID v4.
- `fake` — `FakeCoreApi`/`FakeProvider`/`FakeShared`: тесты и симуляция, без сокетов.
- `live` — `LiveCoreApi`/`LiveProvider` поверх core-client (TCP + `core.hello`).

## Что от чего зависит

`AppState` → `ApiProvider` (Fake/Live) → `CoreApi`; UI получает снимок через
`snapshot()`, команды — через `apply_intent()`. Интервалы и backoff — в `Config`
(не зашиты в UI). Поля снимка — из контракта `state.get`: `revision`/`config_rev`,
`instance_id`, `event_seq`, `data.connection.status` / `data.session.state`,
`data.session.generation`, `data.active_profile`, `data.mode`.