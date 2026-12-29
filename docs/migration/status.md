# Статус миграции на Rust

Версии окружения: rustc 1.101.0 (4fe83d837 2026-12-22, stable-x86_64-pc-windows-msvc),
Windows NT 10.0.26300, ядро bypass-manager 69307ae (69307ae6e9b3ba7e652e93d6c9ac158254a5f82a).

| ID | Входной SHA | Исполнитель | Статус | Файлы | Проверки | Доказательство | Следующий шаг |
|---|---|---|---|---|---|---|---|
| R1 | 26da9ea85abf570e5bb5f5aaf877c7c9e7f759e5 | Qwen Code CLI | DONE | Cargo.toml, rust-toolchain.toml, .gitignore (правка), Cargo.lock, crates/protocol/{Cargo.toml,src/{lib,rpc,frame}.rs}, crates/core-client/{Cargo.toml,src/{lib,endpoint,error,client}.rs}, apps/{tray,ui}/.gitkeep | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked | fmt: 0; clippy: 0 (warning cargo про неиспользуемый workspace-dep windows-sys); test: 28 passed (16 core-client + 12 protocol), 0 failed; build release: 0 | P2: apps/tray — каркас tray-приложения (состояние, переподключение, call_with_retry поверх core-client); apps/ui — slint-каркас |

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