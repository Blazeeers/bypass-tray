# Статус миграции на Rust

Версии окружения: rustc 1.101.0 (4fe83d837 2026-12-22, stable-x86_64-pc-windows-msvc),
Windows NT 10.0.26300, ядро bypass-manager 69307ae (69307ae6e9b3ba7e652e93d6c9ac158254a5f82a).

| ID | Входной SHA | Исполнитель | Статус | Файлы | Проверки | Доказательство | Следующий шаг |
|---|---|---|---|---|---|---|---|
| R1 | 26da9ea85abf570e5bb5f5aaf877c7c9e7f759e5 | Qwen Code CLI | DONE | Cargo.toml, rust-toolchain.toml, .gitignore (правка), Cargo.lock, crates/protocol/{Cargo.toml,src/{lib,rpc,frame}.rs}, crates/core-client/{Cargo.toml,src/{lib,endpoint,error,client}.rs}, apps/{tray,ui}/.gitkeep | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked | fmt: 0; clippy: 0 (warning cargo про неиспользуемый workspace-dep windows-sys); test: 28 passed (16 core-client + 12 protocol), 0 failed; build release: 0 | P2: apps/tray — каркас tray-приложения (состояние, переподключение, call_with_retry поверх core-client); apps/ui — slint-каркас |
| R2 | 644211d73aff01a539aa2931ec245db5d12515c2 | Qwen Code CLI | DONE | Cargo.toml (uuid в workspace.dependencies), Cargo.lock, crates/state/{Cargo.toml,README.md,src/{lib,api,model,machine,commands,fake,live}.rs,tests/app_state.rs}, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked | fmt: 0; clippy: 0; test: 42 passed (14 state + 16 core-client + 12 protocol), 0 failed; build release: 0 | P3: apps/tray — каркас, подключённый к AppState (LiveCoreApi + endpoint.json) |

Примечания к R1:

- Параметры `core.hello` следуют контракту `contracts/ipc/v1/registry.json`: обязательны
  `client` и `required` (в ТЗ они не указаны — добавлены по контракту, совпадает с C#
  `HelloClient.BuildParams`). Ответ hello разбирается по контракту: `api_version`,
  `core_version`, `capabilities[]`, `instance_id`, `mode`.
- `call_with_retry` не реализован по ТЗ: повторы — забота слоя состояния (P2).
  Слой состояния получает `generation` (растёт при каждом разрыве) и watch-состояние
  соединения, чтобы исключать повторы во время перехода.
- `windows-sys` закреплён в `[workspace.dependencies]` (0.59.0), но в R1 не используется —
  cargo печатает warning `unused_workspace_dependencies`; slint не ставился (графики нет).
- Токен не логируется: `EndpointInfo` маскирует его в Debug/Display, тексты ошибок
  endpoint.json не содержат содержимого файла.

Примечания к R2:

- `uuid` 1.30.0 добавлен в `[workspace.dependencies]`: ТЗ §4 требует генерацию
  `operation_id` (UUID v4) в одном месте; перечень зависимостей state в ТЗ его не
  упоминал — отклонение зафиксировано здесь.
- Трейт `ApiProvider` (фабрика подключений) — вне ТЗ: `AppState` создаёт новый
  экземпляр `CoreApi` при переподключении, а `CoreApi::connect` в трейте быть не может
  (TZ фиксирует ровно request/события/generation/connection_state).
- `RESYNC_REQUIRED` в односоединенной модели core-client (events — broadcast того же
  соединения) проявляется как пропуск seq событий → повторный `state.get` (тест 12);
  обрыв соединения → переподключение → `state.get` + переподписка событий.
- `expected_config_rev` для `connection.start/stop/restart` обязателен по
  registry.json, но в `Intent` ТЗ его нет — подставляется из последнего снимка.
- Политика `seq`: растёт только при смысловом изменении снимка (`last_success_at` —
  служебное поле); зафиксировано тестом 14.
- Гонка коалесценции между поколениями: полёт опроса хранится с эпохой; ответ
  старого поколения отбрасывается (тест 8), новый полёт не ждёт чужой.