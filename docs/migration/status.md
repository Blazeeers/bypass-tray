# Статус миграции на Rust

Версии окружения: rustc 1.101.0 (4fe83d837 2026-12-22, stable-x86_64-pc-windows-msvc),
Windows NT 10.0.26300, ядро bypass-manager 69307ae (69307ae6e9b3ba7e652e93d6c9ac158254a5f82a).

| ID | Входной SHA | Исполнитель | Статус | Файлы | Проверки | Доказательство | Следующий шаг |
|---|---|---|---|---|---|---|---|
| R1 | 26da9ea85abf570e5bb5f5aaf877c7c9e7f759e5 | Qwen Code CLI | DONE | Cargo.toml, rust-toolchain.toml, .gitignore (правка), Cargo.lock, crates/protocol/{Cargo.toml,src/{lib,rpc,frame}.rs}, crates/core-client/{Cargo.toml,src/{lib,endpoint,error,client}.rs}, apps/{tray,ui}/.gitkeep | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked | fmt: 0; clippy: 0 (warning cargo про неиспользуемый workspace-dep windows-sys); test: 28 passed (16 core-client + 12 protocol), 0 failed; build release: 0 | P2: apps/tray — каркас tray-приложения (состояние, переподключение, call_with_retry поверх core-client); apps/ui — slint-каркас |
| R2 | 644211d73aff01a539aa2931ec245db5d12515c2 | Qwen Code CLI | DONE | Cargo.toml (uuid в workspace.dependencies), Cargo.lock, crates/state/{Cargo.toml,README.md,src/{lib,api,model,machine,commands,fake,live}.rs,tests/app_state.rs}, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked | fmt: 0; clippy: 0; test: 42 passed (14 state + 16 core-client + 12 protocol), 0 failed; build release: 0 | P3: apps/tray — каркас, подключённый к AppState (LiveCoreApi + endpoint.json) |
| R3 | b57e109 | Qwen Code CLI | DONE | Cargo.toml (apps/tray в members, rt-multi-thread и windows-sys в workspace.dependencies), Cargo.lock, crates/ipc-bridge/{Cargo.toml,src/{lib,protocol,session,bridge}.rs,tests/pipe.rs}, apps/tray/{Cargo.toml,src/{main,args,menu,exit,log,win32,app}.rs}, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked | fmt: 0; clippy: 0; test: 87 passed (28 tray + 17 ipc-bridge + 14 state + 16 core-client + 12 protocol), 0 failed; build release: 0; cargo tree -p tray: нет slint/winit/wgpu; tray.exe --smoke: «SMOKE OK pid=31256 pipe=\\.\pipe\bypass-tray-ui-1», код 0 | P4: apps/ui — Slint UI (клиент pipe, снимки, намерения); экран выбора выхода; свой .ico для трея |
| R4 | 1ed1bb4 | Qwen Code CLI | DONE | Cargo.toml (apps/ui в members), Cargo.lock, apps/ui/{Cargo.toml,build.rs,README.md,ui/{palette.slint,app.slint},src/{main,args,model,pipe,theme,log,single_instance}.rs}, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked | fmt: 0; clippy: 0; test: 108 passed (21 ui + 28 tray + 17 ipc-bridge + 14 state + 16 core-client + 12 protocol), 0 failed; build release: 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; cargo tree -p ui: один backend (winit), рендереры software+femtovg | P4/P5: 48 экранов Атласа по parity.csv; полный UI01 (схема, сервисы, «Почему?») |
| R5 | f9ec15c | Qwen Code CLI | DONE | crates/state/src/{gateway.rs(lib.rs,commands.rs,machine.rs)}, crates/state/tests/app_state.rs, crates/ipc-bridge/src/protocol.rs, crates/ipc-bridge/tests/pipe.rs, apps/tray/src/{app.rs,exit.rs}, apps/ui/src/model.rs (одна ветка ack_toast), docs/migration/status.md | cargo fmt --all; cargo clippy --workspace --all-targets -- -D warnings; cargo test --workspace; cargo build --release; tray.exe --smoke; ui.exe --smoke 1500 | fmt: 0; clippy: 0; test: 127 passed (27 state + 23 ipc-bridge + 28 tray + 21 ui + 12 protocol + 16 core-client), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=31680 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0 | P6: экраны Атласа на шлюзе Call (данные 48 экранов); живой проход с ядром |
| R6 | 5536121 | Qwen Code CLI | DONE | Cargo.lock, apps/ui/{Cargo.toml,build.rs,README.md,ui/{palette,main,app,components,gallery}.slint,src/{args,main,model,capture,fixtures}.rs}, docs/migration/status.md | cargo fmt --all; cargo clippy --workspace --all-targets -- -D warnings; cargo test --workspace; cargo build --release; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture | fmt: 0; clippy: 0; test: 136 passed (30 ui + 28 tray + 27 state + 23 ipc-bridge + 12 protocol + 16 core-client), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=… pipe=…», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `ui.exe --capture shell --theme dark`: «CAPTURE OK …png 1360x900 theme=dark», код 0; `--capture components` (dark/light): код 0; `ui.exe --capture 01`: «capture: screen 01 not implemented», код 2 | P6: остальные 48 экранов Атласа (capture по id); живой проход с ядром |
| R7 | 87054ac | Qwen Code CLI | DONE | apps/tray/src/app.rs, apps/ui/src/{data,main,model,pipe}.rs, crates/ipc-bridge/src/{bridge,lib,protocol}.rs, crates/ipc-bridge/tests/{pipe,query}.rs, crates/state/src/{commands,lib,machine}.rs, crates/state/tests/app_state.rs, docs/migration/status.md | cargo test --workspace; cargo build --release; tray.exe --smoke; ui.exe --smoke 1500 | test: 158 passed, 0 failed (коммит 30b070b); канал чтения query/query_result, AppState::read по белому списку gateway, кэш UiData, refresh на изменение снимка | P8: навигация оболочки и экраны 40/14/18 |
| R8 | 30b070b | Qwen Code CLI | DONE | apps/ui/src/nav.rs (новый), apps/ui/src/{main,model,pipe,capture,fixtures}.rs, apps/ui/ui/{app,components}.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets -- -D warnings; cargo test --workspace; cargo build --release; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 40/14/18 (dark + 14 light) | fmt: 0; clippy: 0; test: 166 passed, 0 failed (из них 43 ui); build release: 0; `tray.exe --smoke`: «SMOKE OK pid=… pipe=…», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 40/14/18` и shell/components: «CAPTURE OK … 1360x900», код 0; `--capture 05`: «capture: screen 05 not implemented», код 2 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра |
| R9 | d7d3050 | Qwen Code CLI | DONE | apps/ui/src/{model,fixtures,nav,capture,main,pipe}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets -- -D warnings; cargo test --workspace; cargo build --release; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 01 (dark+light), 40/14/18/shell | fmt: 0; clippy: 0; test: 169 passed (46 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=39660 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 01` и 40/14/18/shell: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра |
| R10 | bb6f9a9 | Qwen Code CLI | DONE | apps/ui/src/{model,fixtures,pipe,capture,main}.rs, apps/ui/ui/{app,components}.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets -- -D warnings; cargo test --workspace; cargo build --release; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 02 (dark+light), 01/40/14/18 | fmt: 0; clippy: 0; test: 173 passed (50 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=39972 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 02` и 01/40/14/18: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра |
| R11 | ff79a72 | Qwen Code CLI | DONE | apps/ui/src/{model,fixtures,pipe,capture,main}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 03 (dark+light), 01/02/40/14/18 | fmt: 0; clippy: 0; test: 176 passed (53 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=28572 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 03` и 01/02/40/14/18: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра |
| R12 | ff79a72 | Qwen Code CLI | DONE | apps/ui/src/{model,fixtures,pipe,capture,main}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 04 (dark+light), 01/02/03/40/14/18 | fmt: 0; clippy: 0; test: 182 passed (59 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=6620 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 04` и 01/02/03/40/14/18: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра |
| R13 | ff79a72 | Qwen Code CLI | DONE | apps/ui/src/{model,fixtures,pipe,capture,main}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 05 (dark+light), 01/02/03/04/40/14/18 | fmt: 0; clippy: 0; test: 185 passed (62 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=26392 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 05` и 01/02/03/04/40/14/18: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра |
| R14 | d1e30c5 | Qwen Code CLI | DONE | apps/ui/src/{model,fixtures,pipe,capture,main}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 06 (dark+light), 01/02/03/04/05/40/14/18 | fmt: 0; clippy: 0; test: 188 passed (65 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=39280 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 06` (dark+light) и 01/02/03/04/05/40/14/18: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра |
| R15 | 7bf80a2 | Qwen Code CLI | DONE | apps/ui/src/{model,fixtures,pipe,capture,main}.rs, apps/ui/ui/{app,components}.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 07 (dark+light), 01/02/03/04/05/06/40/14/18 | fmt: 0; clippy: 0; test: 191 passed (68 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=18088 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 07` (dark+light) и 01/02/03/04/05/06/40/14/18: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра |
| R16 | 7d761a1 | Qwen Code CLI | DONE | apps/ui/src/{model,fixtures,pipe,capture,main}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 08 (dark+light), 01/02/03/04/05/06/07/40/14/18 | fmt: 0; clippy: 0; test: 195 passed (72 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=26760 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 08` (dark+light) и 01/02/03/04/05/06/07/40/14/18: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра |
| R17 | a731c01 | Qwen Code CLI | DONE | apps/ui/src/{model,fixtures,pipe,capture,main}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 09 (dark+light), 01/02/03/04/05/06/40/14/18 | fmt: 0; clippy: 0; test: 199 passed (76 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=34024 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 09` (dark+light) и 01/02/03/04/05/06/40/14/18: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра |
| R18 | 5ebd699 | Qwen Code CLI | DONE | apps/ui/src/{model,fixtures,pipe,capture,main}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 10 (dark+light), 01/02/03/04/05/06/09/40/14/18 | fmt: 0; clippy: 0; test: 202 passed (79 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=34220 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 10` (dark+light) и регрессия 01/02/03/04/05/06/09/40/14/18: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра |
| R19 | d4b5d64 | Qwen Code CLI | DONE | apps/ui/src/{model,fixtures,pipe,capture,main}.rs, apps/ui/ui/app.slint, apps/ui/{Cargo.toml,README.md}, Cargo.lock, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 11 (dark+light), 01/02/03/04/05/06/09/10/40/14/18 | fmt: 0; clippy: 0; test: 206 passed (83 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=14264 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 11` (dark+light) и регрессия 01/02/03/04/05/06/09/10/40/14/18: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра |
| R20 | f3d30d5 | Qwen Code CLI | DONE | apps/ui/src/{model,fixtures,pipe,capture,main}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 12 (dark+light), 01/02/03/04/05/06/09/10/11/40/14/18 | fmt: 0; clippy: 0; test: 210 passed (87 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=39676 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 12` (dark+light) и регрессия 01/02/03/04/05/06/09/10/11/40/14/18: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра |
| R21 | 6af8b81 | Qwen Code CLI | DONE | apps/ui/src/{model,main,capture}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 13 (dark+light), 01/02/03/04/05/06/09/10/11/12/40/14/18 | fmt: 0; clippy: 0; test: 214 passed (91 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=5096 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 13` (dark+light) и регрессия 01/02/03/04/05/06/09/10/11/12/40/14/18: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра |
| R22 | b90e395 | Qwen Code CLI | DONE | apps/ui/src/{model,fixtures,pipe,main,capture}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 15 (dark+light), 01/02/03/04/05/06/07/40/14/18 | fmt: 0; clippy: 0; test: 217 passed (94 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=39384 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 15` (dark+light) и регрессия 01/02/03/04/05/06/07/40/14/18: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра |
| R23 | c9d7172 | Qwen Code CLI | DONE | apps/ui/src/{model,pipe,main,capture}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 16 (dark+light), 01/02/03/04/05/06/07/40/14/18 | fmt: 0; clippy: 0; test: 219 passed (96 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=16508 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 16` (dark+light) и регрессия 01/02/03/04/05/06/07/40/14/18: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра |
| R24 | 8812157 | Qwen Code CLI | DONE | apps/ui/src/{model,pipe,main,capture}.rs, apps/ui/ui/app.slint, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 17 (dark+light), 01/02/03/04/05/06/07/40/14/15/16/18 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint); test: 222 passed (99 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=20396 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 17` (dark+light) и регрессия 01/02/03/04/05/06/07/40/14/15/16/18: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра |
| R25 | 139db5c | Qwen Code CLI | DONE | apps/ui/src/{model,pipe,main,capture}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 19/20/21/22 (dark) + 22 (light), регрессия 01/02/03/04/05/14/18/40 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint); test: 231 passed (108 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=40164 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 19`–`22` (dark), `22` (light) и регрессия: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра; контракты ядра на сохранение/применение профиля |
| R26 | e4aaaa7 | Qwen Code CLI | DONE | apps/ui/src/{model,pipe,main,capture}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 23 (dark+light), регрессия 03/19/20/21/22 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint); test: 240 passed (117 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=18056 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 23` (dark+light) и регрессия: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра; контракты ядра на сохранение правил |
| R27 | 061f79b | Qwen Code CLI | DONE | apps/ui/src/{home_layout,model,pipe,main,capture,fixtures}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 24 (dark+light), регрессия 01/14/40/10 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint); test: 252 passed (129 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=24000 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 24` (dark+light) и регрессия: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра |
| R28 | 34a24d2 | Qwen Code CLI | DONE | apps/ui/src/{scenarios,model,pipe,main,capture,fixtures}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 28 (dark+light), регрессия 01/03/04/05/10/24 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint); test: 260 passed (137 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=3284 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 28` (dark+light) и регрессия: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра; контракты ядра на сценарии (scenarios.*) |
| R29 | bb4e84e | Qwen Code CLI | DONE | apps/ui/src/{first_run,model,pipe,main,capture,fixtures}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 33 (dark+light), регрессия 01/02/14/40 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint); test: 266 passed (143 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=19792 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 33` (dark+light) и регрессия: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра; ширина модалки 33 — по эталону (~550 DIP, в ТЗ ~410) |
| R30 | 1ac0c7a | Qwen Code CLI | DONE | apps/ui/src/{model,pipe,main,capture}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 34 (dark+light), регрессия 02/33/40 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint:4800); test: 273 passed (150 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=40128 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 34` (dark+light) и регрессия: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра; ширина модалки 34 — по эталону (~550 DIP, в ТЗ ~410) |
| R31 | 23df6d6 | Qwen Code CLI | DONE | apps/ui/src/{model,pipe,main,capture,fixtures}.rs, apps/ui/ui/app.slint, apps/ui/{Cargo.toml,README.md}, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 35 (dark+light), регрессия 02/34/40 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint:4800); test: 279 passed (156 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=18176 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 35` (dark+light) и регрессия: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра; ширина модалки 35 — по эталону (~550 DIP, в ТЗ ~410–430) |
| R32 | 5d57c89 | Qwen Code CLI | DONE | apps/ui/src/{model,pipe,main,capture,fixtures}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 36 (dark+light), регрессия 01/35/40 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint:4800); test: 289 passed (166 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=13916 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 36` (dark+light) и регрессия: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра; перенаправление событий ядра в UI (поле снимка `action_required`); ширина модалки 36 — по эталону (~550 DIP, в ТЗ ~430) |
| R33 | 7f1d989 | Qwen Code CLI | DONE | apps/ui/src/{model,pipe,main,capture,fixtures}.rs, apps/ui/ui/{app,components}.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 37 (dark+light), регрессия 03/19/33/34 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint:4807); test: 294 passed (171 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=21352 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 37` (dark+light) и регрессия: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра; ширина шторки 37 — по ТЗ R33 (~350 DIP; на эталоне 37.png ~465) |
| R34 | c47a47d | Qwen Code CLI | DONE | apps/ui/src/{model,pipe,main,capture,fixtures}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 38 (dark+light), регрессия 20/23/33 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint:4808); test: 302 passed (179 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=25520 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 38` (dark+light) и регрессия 20/23/33: «CAPTURE OK … 1360x900», код 0; capture 26 — экран не реализован (код 2) | P6/P9: остальные экраны Атласа; живые данные экранов из ядра; ширина модалки 38 — по эталону (~550 DIP, в ТЗ ~410–430); возврат фокуса на «+ Добавить» не реализован (ограничение Slint) |
| R35 | e4d35ef | Qwen Code CLI | DONE | apps/ui/src/{traffic.rs (новый),model,pipe,main,capture,fixtures}.rs, apps/ui/ui/app.slint, apps/ui/{Cargo.toml,README.md}, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 25 (dark+light), регрессия 01/02/24/28 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint:4816); test: 316 passed (193 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=32480 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 25` (dark+light) и регрессия 01/02/24/28: «CAPTURE OK … 1360x900», код 0; capture 26 — экран не реализован (код 2) | P6/P9: остальные экраны Атласа; живые данные экранов из ядра; тултип наведения (400 мс) и анимация линии 140 мс не реализованы (у `Path` команды — строковое свойство, анимации нет) |
| R36 | 439dd58 | Qwen Code CLI | DONE | apps/ui/src/{traffic,model,pipe,main,capture,fixtures}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 26 (dark+light), регрессия 01/25 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint:4824); test: 326 passed (203 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=3484 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 26` (dark+light) и регрессия 01/25: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра; Esc-сброс выбора — после фокуса строки кликом (FocusScope), табуляция по строкам не реализована |
| R37 | 9086fe4 | Qwen Code CLI | DONE | apps/ui/src/{model,pipe,main,capture,fixtures}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md, docs/core-gaps.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 27 (dark+light), регрессия 01/25/26/10 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint:4836); test: 332 passed (209 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=37804 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 27` (dark+light) и регрессия 01/25/26/10: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра; шаги разбора — фикстура до появления `explain`/`steps` в ответе ядра (docs/core-gaps) |
| R38 | b4e9677 | Qwen Code CLI | DONE | apps/ui/src/{model,pipe,main,capture,fixtures}.rs, apps/ui/ui/{app,components}.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 29 (dark+light), регрессия 01/03/04/05/37 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint:4836); test: 342 passed (219 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=12500 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 29` (dark+light) и регрессия 01/03/04/05/37: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра; возврат фокуса на «Почему?» — после закрытия шторки (на ссылке нет FocusScope); тело правила — граница FIXTURE экрана |
| R39 | 38b7e78 | Qwen Code CLI | DONE | apps/ui/src/{model,pipe,main,capture,fixtures}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 30 (dark+light), регрессия 03/19/33/37 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint:4836); test: 349 passed (226 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=30024 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 30` (dark+light) и регрессия 03/19/33/37: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра; диалог 30 — рамка accent-блока по палитре (эталон приглушает тон); ширина модалки по эталону (~545 DIP, в ТЗ ~420) |
| R40 | e40eea5 | Qwen Code CLI | DONE | apps/ui/src/{model,pipe,main,capture,fixtures}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 31 (dark+light), регрессия 01/02/03/30/40 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint:4845); test: 356 passed (233 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=832 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 31` (dark+light) и регрессия 01/02/03/30/40: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра; формат `profile.pending` (объект/строка) — соглашение UI до появления метода ядра; ширина модалки по эталону (~545 DIP, в ТЗ ~420) |
| R41 | 536f640 | Qwen Code CLI | DONE | apps/ui/src/{model,pipe,main,capture,fixtures}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md, docs/core-gaps.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 41 (dark+light), регрессия 01/25/27/40 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint:4877); test: 363 passed (240 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=34648 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 41` (dark+light) и регрессия 01/25/27/40: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра; R42 (вид 42 при резерве); payload ручного выбора путей в контракте не описан (docs/core-gaps) |
| R42 | 3f5ef2a | Qwen Code CLI | DONE | apps/ui/src/{model,fixtures,main,capture,pipe}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 42 (dark+light), регрессия 01/41/29/27 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint:4918); test: 370 passed (247 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=5356 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 42` (dark+light) и регрессия 01/41/29/27: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра; R42 live: в снимке нет поля о резерве — FIXTURE; на эталоне линия VPN→YouTube того же цвета, что остальные (accent — точки стыков) |
| R43 | 93f7632 | Qwen Code CLI | DONE | apps/ui/src/{model,pipe,main,capture}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/{status,core-gaps}.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 43 (dark+light), регрессия 01/29/30/38 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint:4918); test: 377 passed (254 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=39480 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 43` (dark+light) и регрессия 01/29/30/38: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра; создание копии профиля в контракте не описано — `profiles.apply` с новым id (docs/core-gaps); ширина модалки по эталону (~545 DIP, в ТЗ ~420) |
| R44 | 9a33d92 | Qwen Code CLI | DONE | apps/ui/src/{model,pipe,main,capture,scenarios}.rs, apps/ui/ui/app.slint, apps/ui/Cargo.toml, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 44 (dark+light), регрессия 28/38/43/33 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint:4918); test: 388 passed (265 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=13604 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 44` (dark+light) и регрессия 28/38/43/33: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра; ширина модалки по эталону (~545 DIP, в ТЗ ~420); каталог формы 44 добавлен к известным триггерам/действиям в `screen_28_init` (фикстура не менялась) |
| R45 | 6ddce6a | Qwen Code CLI | DONE | apps/ui/src/{model,pipe,main,capture,fixtures}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/{status,core-gaps}.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 45 (dark+light), регрессия 16/14/17 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint:4918); test: 401 passed (278 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=36432 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 45` (dark+light) и регрессия 16/14/17: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра; ширина модалки по эталону (~545 DIP, в ТЗ ~420); формат ответа `transfer.analyze` не задокументирован — при неизвестном ответе фикстура 45 (docs/core-gaps); `import_id` для restore — из ответа analyze (соглашение UI); без замены сервера внизу модалки пояснение (в эталоне его нет) |
| R46 | 819b7e9 | Qwen Code CLI | DONE | apps/ui/src/{model,pipe,main,capture,fixtures}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 46 (dark+light), регрессия 17/16/14 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint:5132); test: 411 passed (288 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=32408 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 46` (dark+light) и регрессия 17/16/14: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра; ширина модалки по эталону (~545 DIP, в ТЗ ~420); контракт стадий `updater.*` неполон — разбор ответа и тексты стадий фикстура 46; primary-кнопка панели 17 («Обновить позже» по эталону) открывает модалку 46 вместо тоста «Скоро» |
| R47 | 6e3fa22 | Qwen Code CLI | DONE | apps/ui/src/{model,pipe,main,capture,fixtures}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/{status,core-gaps}.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 47 (dark+light), регрессия 05/38/43 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint:5133); test: 422 passed (299 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=39080 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 47` (dark+light) и регрессия 05/38/43: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра; ширина модалки по эталону (~545 DIP, в ТЗ ~420); добавление правила сайта — `settings.patch` routing_profiles (форма R38, docs/core-gaps); конфликт — домен с другим способом (прецедент R34, эталон 47.png); предпросмотр вложенный (диалог 43 привязан к копии профиля); возврат фокуса на «+ Добавить сайт» не реализован (ограничение Slint, как в R34) |
| R48 | 592aeb5 | Qwen Code CLI | DONE | apps/ui/src/{model,pipe,main,capture,fixtures}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 48 (dark+light), регрессия 14/24/33/34 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint:5134); test: 430 passed (307 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=33176 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 48` (dark+light) и регрессия 14/24/33/34: «CAPTURE OK … 1360x900», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра; настройки уведомлений — после поддержки ядром (ключи notifications.* в settings) |
| R49 | 4509b89 | Qwen Code CLI | DONE | apps/ui/src/{model,pipe,main,capture,fixtures}.rs, apps/ui/ui/app.slint, apps/ui/README.md, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 32 (dark+light), регрессия 06 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint:5134); test: 438 passed (315 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=17972 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 32` (dark+light) и регрессия 06: «CAPTURE OK … 1360x900», код 0; неизвестный id — код 2 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра; ширина модалки по ТЗ (~410 DIP; эталонный снимок 32.png в репозитории отсутствует — ширина по ТЗ); маскированный ввод — нативный `InputType.password` (Slint 1.19: у LineEdit нет свойства цвета текста); список «Источник» раскрыт под полем (без вложенной модалки, по ТЗ); анимация ошибки 120 мс не реализована (ошибка показывается до правки поля — ограничение Slint); метод добавления узла в контракте ядра отсутствует (`connection.nodes` — чтение, docs/core-gaps) — «Проверить» валидно закрывает модалку и тост (FIXTURE) |
| R50 | 3af4dae | Qwen Code CLI | DONE | apps/tray/src/{menu,win32}.rs, apps/tray/README.md (новый), docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked; tray.exe --smoke; ui.exe --smoke 1500 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint:5134); test: 441 passed (34 tray, 315 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=20072 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0 | P6/P9: остальные экраны Атласа; живые данные экранов из ядра; отклонения R50 (нативное меню Win32): шапка «Bypass Tray» с логотипом/точкой, шеврон, скругления и тёмная тема эталона недостижимы — меню системного вида; статус серым первым пунктом без второй строки «Повседневный · автоматически»; Enter только как подсказка (окно по клику); «Настройки» открывает окно UI без перехода на раздел (канала сообщение разделу нет); снимок 39.png не делается через ui.exe --capture — сверка по README apps/tray |
| P7 | e355e59 | Qwen Code CLI | DONE | Cargo.toml ([profile.release]: lto=fat, codegen-units=1, panic=abort, strip=symbols), scripts/perf-protocol.ps1 (новый), docs/performance.md (новый), docs/migration/status.md, artifacts/perf/20261230-230129/, artifacts/capture/perf-check-{01,48}-dark.png | cargo build --workspace --release --locked; cargo test --workspace --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 01/48; powershell -NoProfile -ExecutionPolicy Bypass -File scripts\perf-protocol.ps1 | build release: 0; test: 454 passed, 0 failed (первый прогон: 1 флаки first_run::corrupt_or_foreign_file_is_not_completed под параллелью, изолированно и повтором ok); `tray.exe --smoke`: «SMOKE OK», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; capture 01/48: «CAPTURE OK … 1360x900», код 0; PERF: размер клиента 20,03 МиБ (ui 19,16 + tray 0,87) ≤30; tray-idle WS Private 1,398 МиБ / CPU 0,001%; window-static WS Private 8,345 МиБ / CPU 0,055%; суммарный CPU 0,056% <0,5%; запуск p95 трей 35 мс ≤300, окно 334 мс ≤500; серия 100 открытий/закрытий: потоки/handles/GDI без прироста; итог PERF PARTIAL | Нет живого ядра: tray-connected, window-graph, потеря связи/восстановление — NOT RUN (замерить при живом ядре); дельта к C# — один режим (окно без ядра), см. docs/performance.md |
| POLISH | 665f986 | Qwen Code CLI | DONE | apps/ui/ui/{app,components}.slint, apps/ui/src/{main,capture,fixtures,model}.rs, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 33/24/01/18/26/45/08/05/38/44 (dark), 05/38/44 (light) | fmt: 0; clippy: 0 (warning slint «padding» устранён); test: 441 passed (34 tray, 315 ui), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=18856 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; capture всех перечисленных экранов: «CAPTURE OK … 1360x900», код 0 | Исправлено: 33 — значение «Повседневный» в строке «Профиль» (capture ставил welcome-profile-name из модели); 08 — ветка match без «08» перехватывалась `_` (заглушка в живом режиме), добавлены ветки 08/10/11/12/13/15/17 (тот же корень); 05 — padding «Ничего не найдено» перенесён на VerticalLayout (warning устранён); 24 — внутренний зазор 8 DIP выбранной плитки, рамка не пересекает превью; 01 — иконка сервиса «WWW» заменена на букву «W» в плашке (выравнивание), блок имени/статуса stretch=1, колонка кнопок stretch=0; 18 — «Совместимо» → «Совместим»; 26 — примечание «Выберите строку, чтобы увидеть подробности соединения.»; 45 — пояснение «Нужно выбрать замену сервера.» убрано (кнопка «Восстановить» по-прежнему нет без замены); 38/44 — LineEdit (цвет текста из нативных метрик ОС) заменён на FieldEdit на TextInput с цветами палитры. Оставлено: дубль «WWW» (шапка группы + имя карточки) — по ТЗ ок; ветка «Несовместимо» на 18 без изменения (ТЗ указала только утвердительную); у FieldEdit нет иконок «×»/«глаз» и нативного контекстного меню LineEdit |
| P0 | 34be813 | Qwen Code CLI | DONE | docs/migration/{parity.csv,p0-audit.md,status.md} (только чтение C#; код не менялся) | scripts\build.ps1 (Release): код 0, 0 ошибок, 0 предупреждений, 19,23 с; dotnet 10.0.405; cargo test --workspace --locked — см. отчёт P0 | parity.csv: 230 строк + 5 комментариев, все NOT RUN; registry.json 79 методов = ContractCatalog 79; экраны C# 18 / Атлас 48; команды VM 165; tiles 13; виды 4; T01–T19; маркеры 34/17/8; расхождения: coverage.md «7 без обработчика» устарел (факт 4), SHA ядра в contract-report/markers устарел (466daef → 69307ae), трей C# 5 пунктов против UI39 | P1/P4: apps/ui — экраны Атласа по parity.csv; сверка трея с UI39 |
| P5a | f089644 | Qwen Code CLI | DONE | crates/graph/{Cargo.toml,README.md,src/{lib,model,csv,ingest,aggregate,geometry}.rs,tests/graph.rs,tests/data/{README.md,g01–g10 вход/эталон}}, scripts/graph-check.ps1, Cargo.lock, docs/migration/status.md, docs/core-gaps.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --workspace --release --locked; scripts\graph-check.ps1; tray.exe --smoke; ui.exe --smoke 1500; ui.exe --capture 25/26 | fmt: 0; clippy: 0 (предсуществующий warning slint «padding» app.slint:5134 не тронут — apps/ui не менялся); test: 454 passed (13 graph, 315 ui, 34 tray, 27 state, 16 core-client, 13 ipc-bridge, 12 protocol), 0 failed; build release: 0; `tray.exe --smoke`: «SMOKE OK pid=33380 pipe=\\.\pipe\bypass-tray-ui-1», код 0; `ui.exe --smoke 1500`: «UI SMOKE OK renderer=software theme=dark», код 0; `--capture 25/26`: «CAPTURE OK … 1360x900», код 0; `scripts\graph-check.ps1`: 9 наборов OK, «ИТОГ: OK», код 0 | P5b: встраивание графа в apps/ui; зависимости crate — пустые (serde не понадобился: ввод только CSV) |
| P6-prep | beeeb35 | Qwen Code CLI | DONE | crates/test-core/{Cargo.toml,src/{lib,fixtures,main}.rs,tests/protocol.rs}, Cargo.lock, docs/{testing.md,migration/status.md} | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --release -p test-core --locked; запуск test-core.exe со smoke-командой quit | fmt: 0; clippy: 0; test: 473 passed (19 test-core: 6 lib + 3 аргументы + 10 протокол, остальные 454 без изменений), 0 failed; build release: 0; smoke: endpoint.json записан (формат читает core-client), `quit` — код 0, endpoint.json удалён; scripts\package.ps1 не менялся (test-core в архив клиента не входит) | P6: живая приёмка E01–E12 против test-core (прогон GUI — отдельный шаг); на машине loopback-отказ на закрытом порту ~2 с (сеть машины, не демон) |
| P6-fix | 2ad053a | Qwen Code CLI | DONE | apps/ui/{Cargo.toml,README.md}, apps/ui/src/{log,model,pipe,main,capture}.rs, apps/ui/ui/app.slint, apps/tray/{README.md,src/{app,win32}.rs}, crates/state/src/live.rs, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --release -p ui -p tray --locked | fmt: 0; clippy: 0; test: 484 passed (483 P6-fix + 1 новый: D12-ревью scaled_dip_to_px_scales_by_dpi), 0 failed; build release: 0; правки не закоммичены (по требованию пользователя) | Исправлено по live-отчёту p6-report: D1 имя профиля из снапшота (active_profile_name); D2 метки времени журнала (алгоритм Хиннанта: era×146097, месяц от марта mp−9, поправка года для янв/фев); D3 токен в параметрах core.hello; D4 дебаунс «Стоп» (состояние сессии + окно времени, tray F2/IDM_STOP); D5 ширина клика SubTabs по preferred-width; D6c имя/иконка из шаблона мастера (default_name/icon_label); D8 перечитывание endpoint.json при смене адреса/токена; D9 баннер «Нет связи с ядром»; D9b сброс тоста при переподключении; D10 имя сервиса в «Почему» из отображаемого списка; D12 минимальный размер окна 1100×700 (WM_GETMINMAXINFO через subclass wndproc — Slint не даёт width+min-width вместе). Замечания ревью учтены: D12 — ptMinTrackSize масштабируется DPI окна (GetDpiForWindow, 0 → 96; чистая scaled_dip_to_px с округлением и минимумом 1, юнит-тесты 96/120/144); README ui — uptime от локального момента наблюдения running (Shared.session_running_since), не фикстура; README tray — дебаунс F2/IDM_STOP (2 с, Starting/Stopping) и перечитывание endpoint.json при смене адреса/токена (ensure_state); комментарий SNAPSHOT_POLL исправлен на 250 мс; ссылка min_window_size::enforce поправлена (main.rs, app.slint). Доследование: D6b (сервисы мастера одинаковы для всех шаблонов — фиксtures), D11 (события — фиксtures, у ядра нет метода events), заглушки «Скоро» — по docs/coverage.md | Повторный прогон живой приёмки E01–E12 против test-core; коммит после ревью |
| P6-fix2 | 2553813 (рабочее дерево, не закоммичено) | Qwen Code CLI | DONE | apps/tray/src/{app,menu}.rs, apps/ui/src/{model,pipe}.rs, crates/state/src/{live,machine,model}.rs, crates/state/tests/app_state.rs, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --release -p ui -p tray | fmt: 0; clippy: 0; test: 489 passed (484 P6-fix + 5 новых: session_state_from_core_degraded, command_busy_after_request_timeout_fails_with_core_message, active_profile_name_real_core_shape, initial_queries_include_profiles_list, core_hello_fills_full_contract), 0 failed; build release: 0; правки не закоммичены (по ТЗ) | Фиксы живой проверки на реальном ядре bypass-manager (tz-real-fixes2.md): R-D1 hello_params — токен в параметрах core.hello (был в дереве); R-D4 SessionState::Degraded ("degraded"/"recovery" → Degraded, неизвестные → Error), UI: degraded — не-running с доступной кнопкой «Подключить» (session_chip, screen_02 state_text, screen_40); R-D5 profiles.list в стартовом наборе запросов (initial_queries) + активный профиль по id снимка, иначе по top-level active_profile; R-D2 command_timeout (60 с) для Command-методов, чтения — 5 с; BUSY/unavailable от ядра → CommandOutcome::Failed{message ядра} (не OutcomeUnknown) | Коммит после ревью |
| P6-fix3 | 2553813 (рабочее дерево, не закоммичено) | Qwen Code CLI | DONE | crates/ipc-bridge/src/bridge.rs, docs/migration/status.md | cargo fmt --all -- --check; cargo clippy --workspace --all-targets --locked -- -D warnings; cargo test --workspace --locked; cargo build --release -p ui -p tray | fmt: 0; clippy: 0; test: 492 passed (489 P6-fix2 + 3 новых: glued_frames_read_back_to_back, frame_split_across_reads_assembles, eof_is_closed_as_before), 0 failed; build release: 0; правки не закоммичены (по ТЗ) | Фикс фрейминга ipc-bridge (R-D5, tz-real-bridge-framing.md): read_line хранит остаток чанка в buf между вызовами — кадры, записанные одной записью (4 стартовых запроса UI), больше не теряются; буфер в run_client (сервер) и PipeClient::read_buf (клиент); проверки MAX_LINE_BYTES и EOF → Closed сохранены как прежде; тот же паттерн в других местах не найден (protocol FrameDecoder, test-core, state/live, core-client — буфер уже хранится) | Коммит после ревью |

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

Примечания к R3:

- `windows-sys` 0.61.2 (не 0.59.0 из примечаний R1 — в lock/registry только
  0.61.2). `ProcessIdToSessionId` и `WTSGetActiveConsoleSessionId` в 0.61.2
  живут в `Win32_System_RemoteDesktop` (не Threading/SystemServices, как в ТЗ) —
  перечень фич подогнан под фактическое расположение модулей.
- `LiveProvider::new(data_dir)` в state нет — трей сам читает endpoint.json
  (`core_client::read_endpoint`) и передаёт `(endpoint, ClientConfig)` в
  `LiveProvider::new`; файла нет → Disconnected, повтор каждые 5 с.
- Рассылка снимков: задача читает `AppState::snapshot()` каждые 250 мс и шлёт в
  watch-канал pipe-сервера (у AppState нет watch-канала; state не менялся).
- `MessageBoxW` — максимум три кнопки: четыре варианта выхода разбиты на два
  диалога («Закрыть окно» / «Выйти, оставив подключение» + уточнение про
  остановку / «Отмена»). У трея нет видимого окна: `CloseWindow` ≡ выход без
  остановки (фиксируется в логе).
- Подменю «Профиль» показывает единственный активный профиль из снимка:
  в контракте `state.get` списка профилей нет (`ProfileInfo.name` — `None`,
  источник имён `profiles.list` — будущий этап).
- `PipeClient::connect` повторяет при `ERROR_PIPE_BUSY` и `ERROR_FILE_NOT_FOUND`
  (инстанцию канала создаёт асинхронная задача `serve`).
- В `[workspace.dependencies]` tokio добавлена фича `rt-multi-thread`
  (runtime трея многопоточный: pipe-сервер + состояние + опрос).
- Токен не логируется: журнал получает только готовые сообщения; `EndpointInfo`
  маскирует токен в Debug (тест `endpoint_token_never_logged`).

Примечания к R5:

- `CommandOutcome::Failed(CoreCallError)` заменён на `Failed { kind, message }`
  (ТЗ §3 требует `Failed { kind: "timeout" }` / `{ kind: "disconnected" }` для
  чтений); exhaustive-матчи поправлены в state/tray/ui. `Denied { reason }`
  добавлен в `CommandOutcome` и wire-`Outcome`; `PROTOCOL_VERSION` не повышен.
- Валидация params (`Value::Null` | `Value::Object`) — отдельная функция
  `gateway::validate_params`: сигнатуры `validate_read`/`validate_command` из ТЗ
  params не содержат; вызывается из `AppState::call` вместе с ними.
- Guard `Call` — пара (method, operation_id) в отдельном множестве
  `in_flight_calls` (у `CommandKind`-guard'а ключ — вид команды, для динамического
  метода он не подходит). Сверка ревизии — до вызова ядра, по `config_rev`
  последнего снимка (тест 17: ядро не вызывалось).
- Белый список — единственный барьер (`gateway.rs`); `modules.credentials.get`
  и `events.subscribe` в него не входят. Расширение — только по registry.json.
- `apps/ui/src/model.rs`: одна ветка `Outcome::Denied` в `ack_toast` —
  exhaustive-матч, без правки не собирается; поведение UI не менялось.

Примечания к R6:

- Библиотека компонентов Атласа (`ui/components.slint`, 18 компонентов), палитра-
  токены (`ui/palette.slint`, A1), фикстуры (`src/fixtures.rs`: 15 read-методов,
  `SCREEN_IDS` «01»…«48», FIXTURE не REAL), витрина `ui/gallery.slint`.
- ТЗ называет захват «Slint take_screenshot», но `take_snapshot()` в Slint 1.19 не
  реализован для software/femtovg (возвращает Err) — кадр берётся Win32 `BitBlt`
  из DC окна (программный рендерер рисует через GDI), PNG кодирует крейт `png`.
- `--capture` работает до pipe/мьютекса: запущенный трей не нужен, данные —
  фикстуры; нереализованные экраны (id «01»…«48») → код 2, окно не создаётся.

Примечания к R8:

- Навигация (`src/nav.rs`): разделы и вкладки ТЗ, память последней вкладки
  раздела, режим разработчика скрывает вкладки 11–13; `--capture` понимает
  `40`, `14`, `18` (данные — `fixtures::snapshot_stopped()`), прочие id → код 2.
- Отклонения от ТЗ: «Сохранено»/«Сброшено» и «Скоро» — тосты, настройки живут
  в памяти процесса (сохранение в ядро не подключено); кнопки «Изменить»/
  «Настроить» экрана 40 и «Открыть»/«Подготовить» экрана 18 показывают «Скоро»;
  высота кнопки «Подключить» 36 DIP (эталон), у прочих кнопок поле 40; в строке
  «Главная страница» экрана 14 нет подписи «Схема» (как в эталоне 14.png);
  захват `shell` теперь показывает экран 40 (раньше — срез «Главная»).
- Раскладка Slint: у строк экрана `vertical-stretch: 0` + спейсер `1` — иначе
  Slint делит остаток высоты поровну между stretch-0 детьми и панели тянутся.

Примечания к R9:

- Экран 01 «Схема подключения»: выбор режима/профиля и вкладки вида — локальный
  (команды ядру не подключены): тосты «Режим изменится после применения» /
  «Скоро»; «Отключить обходы» — модалка подтверждения, «Отключить» → тост
  «Скоро». Профиль/режим — из снимка (`profile.name`, `routing_mode`), профили
  — из кэша `profiles.list` (без него — фикстура), инфополоса — из `description`
  активного профиля (пустая — полоса скрыта); пути/сервисы — только фикстура
  (`fixtures::screen_01`), в контракте таких методов нет.
- Отклонения от эталона 01.png: иконки путей/сервисов — буквы (↗, D, V, T), а не
  линейные иконки (щит/замок/самолёт в монохромных системных шрифтах нет —
  эмодзи 🛡//✈ не рендерятся или цветные); у капс-заголовков нет разрядки
  (у Text в Slint нет letter-spacing); связи — статические прямые Rectangles
  (A3: изменение только по подтверждённому решению); логотип в шапке не
  выровнен по вертикали — существующая особенность оболочки (видна и в capture
  40/14/18), не правилась.

Примечания к R10:

- Экран 02 «Сеанс»: «Остановить»/«Перезапустить» шлют `StopSession`/
  `RestartSession` с guard'ом ожидания («Остановка…»/«Перезапуск…», снимается
  при изменении сеанса — двойной клик не шлёт две команды); во время ожидания
  обе кнопки заблокированы (приглушены, `blocked` у ActionButton). Uptime: в
  снимке `state.get` нет `session.started_at`/`uptime_sec` — при running берётся
  фикстура (`fixtures::screen_02`, 5040 с) с локальным тиком раз в 30 с от
  момента получения снимка; при stopped — «—». Захват — `settings.get` или
  фикстура; режим — `routing_mode` снимка; VPN-узел/задержка и список
  «Последние изменения» — фикстура (методов событий в контракте нет,
  `operations.get` UI не запрашивает).
- Отклонения от ТЗ/эталона 02.png: ширины панелей 2/3 и 1/3 контента (эталон
  заполняет всю ширину), а не 625/330 из ТЗ; логотип в шапке не выровнен по
  вертикали — существующая особенность оболочки (R9).

Примечания к R12:

- Экран 04 «Автоматика»: радио «Кто выбирает путь» (начальный выбор —
  `routing_mode` снимка: automatic→0, profile→1, manual→2; неизвестное — 0),
  переключатели «Если связь прервётся» — из `settings.get` (ключи ядра
  `automation.overrides.select_path` / `ask_before_switch`; нет ключа —
  значения по умолчанию фикстуры `screen_04()`: on/off), чипы «Проверки» и
  «Неизвестные сайты» — циклическая смена, FIXTURE-локальные (в контракте
  и в коде ядра трёх- и четырёхзначных ключей частоты/неизвестных нет:
  `automation.budget` — четыре значения объёма, `unknown_destinations` — два
  значения; при сохранении только чипов — тост «Сохранено (локально)» без
  команды ядру).
- «Сохранить» шлёт `settings.patch` через `Intent::Call` (белый список
  `state::gateway`): тело — только изменённые ключи (`automation.preset`,
  изменённые overrides), `expected_config_rev` — из снимка; params содержат
  `operation_id`, `patch` и ревизию по registry.json. Applied — тост
  «Сохранено» и перечитывание `settings.get`/`state.get` (запросы чтения в
  очереди намерений); StaleRevision — баннер «Настройки изменены в другом
  месте» и перечитывание (баннер снимается следующим Applied); Busy —
  «Сохранить» заблокирована до ack; Failed/Denied — тост с текстом.
  «Отменить» возвращает форму к последнему сохранённому состоянию и
  неактивна без изменений.
- Отклонения от ТЗ/эталона 04.png: ширины колонок 2/3 и 1/3 контента (эталон
  ≈820/440 при 1360 DIP, ТЗ — 630/330), как на экранах 02/40 (R10); знак
  чипа — ▼ (U+25BC): ▾ (U+25BE) в программном рендерере не отрисовывается;
  «Отменить» при отсутствии изменений неактивна (ТЗ допускает и возврат
  значений сохранённого).

Примечания к R13:

- Экран 05 «Сервисы»: список правил профиля с поиском (подстрока в названии
  и подписи без учёта регистра, `to_lowercase` — кириллица корректна), выбор
  строки (правая панель — карточка сервиса с адресом из фикстуры, текстом
  «Если VPN недоступен»/«Остановить подключение»/«Строго» и переключателем
  «Показывать на схеме»), мини-меню выбора действия (модалка с кнопками
  применимых действий; смена — тост «Изменение применится после сохранения»,
  правило помечается изменённым локально). Данные — фикстура
  (`fixtures::screen_05`): в контракте нет методов списка сервисов и правил
  (`routing.state` отдаёт только `rules_applied`), REAL-источника нет.
  По умолчанию выбран «Рабочий портал» (эталон 05.png). «+ Программа» и
  «+ Добавить сайт» — тост «Скоро» (экраны 47 и редактор правила —
  будущие этапы); «Открыть правило →» и «Изменить» — тост «Скоро».
- Отклонения от ТЗ/эталона 05.png: ширины колонок 2/3 и 1/3 контента (эталон
  ≈830/430 при 1360 DIP, ТЗ — 630/330), как на экранах 02/04/40 (R10/R12);
  знак чипа — ▼ (U+25BC), как на экране 04 (R12); поле поиска — `LineEdit`
  из `std-widgets` (у `TextInput` в Slint 1.19 нет `placeholder-text`);
  мини-меню действия — модалка (в эталоне — выпадающее меню у чипа).

Примечания к R14:

- Экран 06 «Серверы VPN»: данные — фикстура (`fixtures::screen_06`), REAL-источника
  нет: в контракте нет метода списка узлов под эталон (`quality.nodes` отдаёт
  обезличенные «Узел N» с другими пингами — вид эталона при этом ломается, имена
  оттуда не брали). Узлы и статусы — по эталону 06.png: основной пинг (точка +
  акцент), резерв (outlined-чип «62 мс»), «Проверить»/«Повторить» — outlined-
  кнопки; «Проверить узлы», «+ Добавить», «Обновить» — тост «Скоро».
- «Автоматически» — локальный переключатель в памяти процесса (`Shared::screen06_auto`);
  подпись строки меняется на «Вручную» при выключении. Счётчик «1 / 3» подаётся
  в Slint готовой строкой: интерполяции `\(…)` в Slint 1.19 нет.
- Правый слот основного пинга обёрнут в `Rectangle` (как у `StatusChip`): вложенный
  `HorizontalLayout` напрямую в строке software-рендерер не центрирует — точка
  и текст разъезжались по вертикали.
- Отклонения от ТЗ/эталона 06.png: ширины колонок 2/3 и 1/3 контента (эталон
  ≈825/435 при 1360 DIP, ТЗ — 630/330), как на экранах 02/04/05/40 (R10/R12/R13);
  высота кнопок строк и шапки 36 DIP (как на экране 05).

Примечания к R15:

- Экран 07 «Модули»: данные — фикстура (`fixtures::screen_07`, FIXTURE): в
  контракте нет метода списка компонентов под эталон (`modules.list` отдаёт
  другие id); в живом режиме статусы сопоставляются по id из кэша
  `modules.list` (запрос добавлен в refresh), остальное — фикстура.
- Дефолтный выбор — zapret2 (эталон 07.png); если его нет или он не работает —
  первый работающий, если работающих нет — первый. Выбор строки — локальный
  (`Shared::screen07_selected`), подсветка — вложенный фон (ТЗ).
- «Установка →» — переход на вкладку «Установка» (экран 08 — следующий этап,
  до него вкладка показывает заглушку); «Проверить», «Схема», «Подробнее» и
  «Открыть журнал» — тост «Скоро» (журнал событий — экран 10 позже).
- `ActionButton` получил опциональный `btn-width` (по умолчанию 0 — ширина по
  подписи): «Открыть журнал» растянута во всю ширину правой колонки; поведение
  остальных кнопок не изменилось.
- Отклонения от ТЗ/эталона 07.png: ширины колонок 2/3 и 1/3 контента (эталон
  ≈830/430 при 1360 DIP, ТЗ — 630/330), как на экранах 02/04/05/06/40
  (R10/R12/R13/R14); высота кнопок строк и шапки 36 DIP (как на экранах 05/06).

Примечания к R16:

- Экран 08 «Установка»: данные — фикстура (`fixtures::screen_08`, FIXTURE):
  в контракте нет метода списка пакетов установки (`modules.list` отдаёт
  другие id и без статусов установки); в живом режиме состояния сопоставляются
  по id из кэша `modules.list` (поля `installed`/`current`; запрос уже в
  refresh), остальное — фикстура.
- Переключатели Wintun/«Дополнительные модули» — локальный выбор
  (`Shared::screen08_selected`), пересчитывает правую панель («N пакет(ов)» с
  русской плюрализацией, при нуле — «Всё актуально» и кнопка неактивна).
  «Обновить список» — `QueuedIntent::Query("modules.list")`; тост «Список
  обновлён» или ошибка ставятся по `QueryResult`/тайм-ауту запроса
  (`Shared::screen08_refresh_pending`).
- «Проверить и установить» — тост «Скоро» (FIXTURE): операция install через
  `updater.modules.apply` появится позже (ТЗ P4: при отсутствии метода —
  показать ограничение; прогресс/отмена — экраны операций, A6 jobs — позже).
- Отклонения от ТЗ/эталона 08.png: ширины колонок 2/3 и 1/3 контента (эталон
  ≈830/430 при 1360 DIP, ТЗ — 630/330), как на экранах 02/04/05/06/07/40
  (R10/R12/R13/R14/R15); кнопка «Проверить и установить» во всю ширину панели
  (ТЗ), в эталоне — по подписи.

Примечания к R17:

- Экран 09 «Проверки»: данные — фикстура (`fixtures::screen_09`, FIXTURE):
  в контракте нет метода под эталон (`checks.run` есть в белом списке чтений
  `state::gateway`, но форма ответа и поле `targets` в контракте репозитория
  не описаны — registry.json живёт в репозитории ядра). По ТЗ проверка
  локальная: таймер Slint (строка — 1,5 с, «Проверить всё» — 1,8 с), исход —
  тост «Проверка завершена»; во время проверки подпись строки «Проверяется…»
  (этап текстом, без спиннера), кнопка заблокирована; после — статус
  «Доступно» акцентом и подпись без отметки «нет свежих данных».
- «Показать» раскрывает два скрытых результата (подпись «Ещё два результата»
  считается плюрализацией); сводка («N из M», «N сервис(ов)») пересчитывается
  после проверок; «Проверить всё» блокирует кнопку с подписью «Проверка всех…».
- Отклонения от ТЗ/эталона 09.png: высота карточек 72 DIP по ТЗ (в эталоне
  ≈105); ширины колонок 2/3 и 1/3 контента (ТЗ — 630/330), как на экранах
  02/04/05/06/07/08/40; высота кнопок строк и правой панели 36 DIP; живой
  вызов `checks.run` не подключён (форма ответа неизвестна) — проверка
  локальная, зафиксировано здесь и в отчёте.
- Slint 1.19: у элемента `Timer` нет свойства `single-shot` — таймер
  останавливается вызовом `stop()` внутри `triggered`.
- Существующее, не правилась в R17: в живом режиме вкладка «Установка»
  (экран 08) попадает в ветку заглушки (`show08` всегда false — экран «08»
  отсутствует в match снимка); обнаружено при подключении экрана 09, вне ТЗ.

Примечания к R18:

- Экран 10 «События»: данные — фикстура (`fixtures::screen_10`, FIXTURE):
  19 строк хронологии (первые пять — как в эталоне 10.png) и поток из 10
  событий; в контракте нет метода списка событий. В живом режиме событие
  потока приходит раз в 4 с; `--capture` детерминирован (поток не тикает).
- «Пауза» замораживает список: новые события копятся в
  `Shared::screen10_pending`; возобновление переносит их в буфер (лимит 500,
  старые вытесняются — `SCREEN10_BUFFER_LIMIT`) с тостом «Показано N событий»
  (русская плюрализация); счётчик «в буфере N» у подписи «Фильтр».
- Фильтры локальные: чипы «Все источники»/«Все уровни» — модалки выбора
  (в эталоне — выпадашки у чипа, как мини-меню экрана 05); поиск — подстрока
  по событию и результату без учёта регистра; пустой результат — EmptyState
  «Ничего не найдено» с кнопкой «Сбросить фильтры» (чистит и LineEdit).
- Экспорт: модалка с CSV-предпросмотром видимых строк и кнопками
  «Отмена»/«Скачать»; «Скачать» пишет файл по умолчанию
  `%LOCALAPPDATA%\BypassTray\exports\events.csv` (встроенного файлового
  диалога в Slint 1.19 нет). Секреты вырезаются: строка с `token=`,
  `password`, `secret`, `api_key`, `Authorization` заменяется на «[скрыто]»
  (тест `screen_10_export_sanitizes_secrets`).
- Отклонения от ТЗ: (1) позиция прокрутки при смене фильтра сбрасывается в
  верх — Slint 1.19 не даёт надёжно читать/писать offset ScrollView из Rust
  (Flickable не клампит `content-y` извне); ТЗ допускает. (2) Поэлементная
  анимация новой строки (120 мс, сдвиг 4 DIP) не реализуема в `for`-списке
  Slint; пакетное обновление — одно изменение списка (требование движения
  выполнено). (3) Колонка времени — Segoe UI (дизайн-система A1), не
  моноширинная: «по возможности», в эталоне 10.png шрифт обычный. (4) Панель
  таблицы занимает остаток высоты (19 строк требуют прокрутки), в эталоне под
  пятью строками пустой фон. (5) Уровень строки — цветная точка (ошибка/
  предупреждение), не колонка (ТЗ допускает).

Примечания к R19:

- Экран 11 «Маркеры»: дерево строится из JSON-объекта — кэш `routing.state`
  (REAL, обёрнут в корень «routing.state»); без кэша — фикстура
  `fixtures::screen_11` (FIXTURE; `--capture` всегда FIXTURE). Порядок ключей
  — как в источнике: в `apps/ui/Cargo.toml` у serde_json включена фича
  `preserve_order` (по умолчанию serde_json сортирует ключи как BTreeMap;
  фича унифицируется на workspace — итерация по объектам в других крейтах не
  зависит от порядка: сверено).
- Правый элемент строки: корень раскрыт — акцентом «Открыто»; свёрнутый
  раскрываемый узел — outlined-кнопка «Открыть» (раскрывает и выбирает);
  раскрытый вложенный узел — вторичным тип «Объект»/«Массив N»; примитив —
  значение (строки акцентом, bool/числа вторичным). Знаки ▼/▶ (U+25BC/U+25B6):
  ▾/▸ в программном рендерере не отрисовываются (как R12).
- «Копировать»/«Скопировать путь»: путь выбранного значения в буфер обмена
  Win32 (CF_UNICODETEXT, `Win32_System_DataExchange`/`Ole`/`Memory`); буфер
  недоступен — тост «Скопировано». Ничего не выбрано — молча (ТЗ случай не
  описывает). Поле «Значение» для объекта/массива — «Объект»/«Массив N»
  (ТЗ не задаёт значение для не-примитивов).
- Отклонения от ТЗ/эталона 11.png: ширины панелей 2/3 и 1/3 контента (эталон
  ≈830/435 при 1360 DIP, ТЗ — ≈630/330), как на экранах 09/10; левая панель
  занимает остаток высоты (дерево прокручивается), в эталоне под пятью
  строками пустой фон; подписи узлов — по ключу из встроенной карты
  (`description_11`), неизвестный ключ — без подписи.

Примечания к R20:

- Экран 12 «Испытания»: данные — фикстура `fixtures::screen_12` (FIXTURE):
  в контракте испытаний нет. Каталог стенда `D:/BypassLab/test-data` задаётся
  отдельно и не реальный личный; «Проверить каталог» — тост «Каталог
  недоступен в этой сборке», «Отчёт» — «Отчёт будет позже».
- Состояния строк: T01/T02 «Пройдено» акцентом, T03 «Заблокировано»
  предупреждением (#FFCD83 в тёмной), T04 «Ожидает запуска» с кнопкой
  «Выбрать»; T05–T19 — «Не выбрано»/«Ожидает запуска» (после выбора) и
  «Выбрать»/«✓ Выбран»; сводная строка T05–T19 — «Развернуть»/«Свернуть»
  (15 строк с короткими подписи ТЗ). «Запустить выбранные» активна только
  при выборе (без выбора — `blocked`); клик помечает выбранные Pending
  (тост «Тестовый прогон будет подключён позже», FIXTURE — прогон к ядру
  не подключён).
- Отклонения от ТЗ/эталона 12.png: ширины панелей 2/3 и 1/3 контента (эталон
  ≈826/430 при 1360 DIP, ТЗ — ≈630/330), как на экранах 09/10/11; левая
  панель занимает остаток высоты (список прокручивается), в эталоне под
  сводной строкой пустой фон; поле каталога — моноширинный Consolas 13 по ТЗ
  (в эталоне шрифт обычный); при нулевом выборе primary-кнопка приглушена
  (`blocked`), в эталоне показана активная.

Примечания к R21:

- Экран 13 «Контракт»: таблица строится классификатором шлюза
  `state::gateway::classify` (Read → «Чтение», Command → «Изменение»; вне
  белого списка — «Недоступен», действие «—»). Показаны пять методов эталона
  13.png (`SCREEN13_METHODS`), а не все 78 разрешённых: панель эталона их не
  вмещает (ТЗ допускает первые пять как в эталоне).
- Протокол: `api_version` из кэша `core.hello` (REAL); нет данных или 1 —
  «IPC v1», иначе «IPC vN» и баннер ошибки «Ядро несовместимо с клиентом».
  «Сверить заново» шлёт `Query("core.hello")` с тостом «Сверено»; экран
  пересобирается опросом из кэша чтений.
- Отклонения от эталона 13.png: «Доступен» без окраски (как в эталоне);
  карточки 90 DIP, строки таблицы 44 DIP, разделители 1 DIP (ТЗ); в эталоне
  высота строки ≈53 DIP.

Примечания к R22:

- Экран 15 «Сеть»: выбор способа захвата (0 «Текущая конфигурация», 1
  «Системный прокси», 2 «Туннель TUN») — локальный (`Shared::screen15_form`);
  начальный выбор — `settings.get` (`capture_mode`: existing_proxy→0,
  system_proxy→1, значения с туннелем `tun`/`tun_split`/`tun_full`→2), без
  ключа — 1 («Системный прокси», как в эталоне 15.png). Выбранная строка —
  вложенный фон и акцентом «● Выбран»; «Установка →» — переход на вкладку
  «Установка» (экран 08); «Обзор...» и «Проверить» — тост «Скоро».
- Каталог данных ядра — фикстура `fixtures::screen_15()` (FIXTURE: у
  `settings.get` в контракте нет ключа каталога; ответ — `config_rev`,
  `autostart`, `language`); поле-рамка 36 DIP с outlined-кнопкой «Обзор...».
- «Применить» шлёт `settings.patch` через `Intent::Call` (вид намерения
  `SettingsPatch15`), тело — только изменённый ключ `capture_mode`
  (registry.json живёт в репозитории ядра; ключ и значения — по
  docs/markers.md и легаси-коду `capture_mode`), `expected_config_rev` — из
  снимка; Applied — тост «Сохранено» и перечитывание `settings.get`/
  `state.get`; StaleRevision — баннер «Настройки изменены в другом месте» и
  перечитывание; если изменён только каталог — тост «Сохранено (локально)»
  без команды ядру. «Отменить» возвращает форму к сохранённому состоянию;
  обе кнопки неактивны без изменений («Применить» — ещё и во время ожидания).
- Отклонения от ТЗ/эталона 15.png: ширины колонок 2/3 и 1/3 контента (эталон
  ≈820/440 при 1360 DIP, ТЗ — ≈630/330), как на экранах 02/04/05/06/07/08/09/
  10/11/12/40; «Применить» приглушена без изменений (ТЗ), в эталоне показана
  активной; подписи строк 12 (ТЗ) — правая колонка использует `Row` с новым
  свойством `subtitle-size` (по умолчанию 14, другие экраны не тронуты).

Примечания к R23:

- Экран 16 «Перенос»: переключатели «Что включить в копию» — локальная форма
  (`Shared::screen16_form`); строка «Секреты и ключи» неинтерактивна — справа
  серая подпись 13 «Исключены» (секреты всегда исключены, в форме не участвуют).
  «Создать копию» и «Выбрать файл...» — тост «Скоро» (FIXTURE): в контракте есть
  `transfer.export` (белый список `state::gateway`, команды), но его параметры
  (`operation_id`, `expected_config_rev`, `path`, `include_secrets`) не содержат
  разделов, а `path` обязателен при отложенном файловом диалоге (экран 45) —
  параметры контракта для потока ТЗ неясны. Модель: `screen_16_payload`
  (разделы + `include_secrets` false; тесты переключателей и payload — секреты
  не входят); payload ядру не шлётся (`#[allow(dead_code)]`, вызов ядру —
  будущий этап).
- Отклонения от ТЗ/эталона 16.png: ширины колонок 2/3 и 1/3 контента (эталон
  ≈830/430 при 1360 DIP, ТЗ — ≈630/330), как на экранах 02/04/05/06/07/08/09/
  10/11/12/15/40; плашка-примечание в светлой теме — light-inset (ТЗ даёт
  #131E24 = dark-inset; конвенция дизайн-системы, как у «Область действия»
  экрана 15).
- Существующее, не правилась в R23: в живом режиме вкладки 08 и 10–13, 15
  попадают в ветку заглушки (их нет в match снимка main.rs — тот же дефект, что
  у 08 в R17); экран 16 получил собственную ветку match и работает в capture
  и в живом режиме.

Примечания к R25:

- Мастер «Создать профиль» (экраны 19–22) — FIXTURE: черновик в памяти
  процесса (`pipe::Shared::wizard_draft`), сетевых вызовов нет. Сохранение
  профиля ждёт контракта ядра: в registry нет `profiles.save`, есть только
  `profiles.list`/`apply` — «Сохранить»/«Сохранить и применить» показывают
  тост «Сохранено (локально)» и возвращают на экран 03; применение без
  вызова ядра.
- Кнопки «Скопировать профиль», «Свой вариант», «+ Добавить», «+ Выбрать»,
  «Расширенные настройки →», «Изменить», «Предпросмотр схемы» — тост «Скоро»
  (экран 23 и выбор исключений — отдельные этапы).
- Отклонения от ТЗ: степпер — пройденные шаги акцентом (как в эталонах
  19–22.png, ТЗ-текст говорит «обычный текст»); иконки шаблонов — контурные
  Path 24 (штрих 1.75) вместо «простых Path» в духе эталона; ширины колонок
  шагов 20–22 — 0.655/0.345 контента (эталон ≈830/430 при 1360 DIP, ТЗ —
  ≈630/330), как на экранах 02/04/05/…/15; поле имени — LineEdit std-widgets
  с внутренним фоном fluent (паттерн поиска экрана 05).

Примечания к R26:

- Экран 23 «Расширенные правила» — FIXTURE: правила в памяти процесса
  (`pipe::Shared::adv_data`, при первом открытии — `model::screen_23_fixture()`),
  сетевых вызовов нет; связь с ядром — будущий этап. Вход только из шага 20
  мастера («Расширенные настройки →»); «К простому виду» возвращает в мастер на
  шаг 20 с сохранением черновика, «Готово» — тост «Сохранено (локально)» и
  возврат на 03. С экрана 03 вне мастера экран не открывается.
- Меню чипа действия — модалка как на экране 05 (`Modal`); смена действия
  заменяет список путей по умолчанию (`rule_default_paths`), порог/пауза/возврат
  сохраняются. Проверка (`validate_rules`) показывает баннер `StateBanner`
  (tone error) с первой ошибкой и кнопкой «Показать правило» (выбор правила по
  метке); в эталонном состоянии баннер скрыт.
- Отклонения от ТЗ/эталона 23.png: ширины колонок 0.655/0.345 контента
  (эталон ≈830/430 при 1360 DIP, ТЗ — ≈630/330), как на экранах 02/04/05/…/22;
  номер правила — 14 Semibold основным цветом (эталон), ТЗ говорит secondary;
  строка пути 56 DIP (эталон ≈75 с разделителем); кнопка «↑ ↓» 24×24 (ТЗ) —
  эталон показывает ≈40, левая половина кликает вверх, правая вниз (эталонная
  одна кнопка с двумя стрелками не различает направление); у `RuleIssue` нет
  поля tone — баннер всегда error (2).

Примечания к R27:

- Экран 24 «Настроить главную» — конструктор раскладки главной (ТЗ R27,
  раздел «Главная» → вкладка «Настроить главную», id «24» уже был в `nav.rs`):
  пресеты («Минимум» 2 / «Простой» 3 / «Мои профили» 3 / «Диагностика» 4),
  добавление из библиотеки в конец (без дублей, строка «Добавлено»),
  перемещение «Выше»/«Ниже», удаление «Убрать» (последняя плитка — баннер
  «Раскладка станет пустой»), предпросмотр-модалка, тосты «Скоро» для
  «Параметры»/«Найти»/«Открыть». Раскладка не шлёт сетевых команд: обработчики
  меняют только `Shared::home24` и тост; тест `screen_24_is_zero_network`
  проверяет пустые очередь и полёт после всех операций.
- Файл раскладки `%LOCALAPPDATA%\BypassTray\home-layout.json` (`home_layout`):
  схема `{schema: 1, preset, tiles}`; запись атомарная (`.tmp` → rename);
  повреждённый/незнакомый файл — пресет «Простой» и баннер «Раскладка
  восстановлена по умолчанию»; неизвестные kind отбрасываются, лишние поля
  игнорируются. Тост «Сохранено» гаснет через 3 с (опрос Slint-потока).
- Отклонения от ТЗ/эталона 24.png: ширины колонок 0.655/0.345 контента
  (эталон ≈830/430 при 1360 DIP, ТЗ — ≈620/330), как на экранах 02/04/…/23;
  обводка выбранной плитки — сплошная accent 2 DIP (Slint 1.19 не имеет
  пунктирной рамки, ТЗ говорит «пунктирная»); у выбранной плитки показаны
  «Выше»/«Ниже»/«Убрать» (в эталоне их нет, ТЗ требует действия в блоке
  «Параметры»); составы пресетов кроме «Простого» — фикстура (ТЗ задаёт
  только количество плиток).

Примечания к R28:

- Экран 28 «Сценарии» (ТЗ R28, раздел «Маршруты» → вкладка «Сценарии»,
  id «28» уже был в `nav.rs`): поведение локальное (FIXTURE) — в контракте
  ядра (registry.json, 79 методов) методов scenarios.* нет. Соответствие
  ядру (core-gaps): каталог профилей поля «Профиль» — `profiles.list`,
  применение профиля действием «Применить профиль» — `profiles.apply`,
  поток событий — `events.subscribe`; ни один не вызывается экраном:
  триггеры — события Windows (заметка в панели), хранение — локальный
  файл, намерений в очередь не кладётся (тест `screen_28_is_zero_network`).
- Файл сценариев `%LOCALAPPDATA%\BypassTray\scenarios.json` (`scenarios`):
  схема `{schema: 1, scenarios: [{id, enabled, trigger, action, profile,
  return_prev, priority}]}`; запись атомарная (`.tmp` → rename);
  повреждённый/незнакомый файл — дефолтные три сценария и баннер
  «Сценарии восстановлены по умолчанию»; сценарий с неизвестным
  триггером/действием/профилем отбрасывается, лишние поля игнорируются.
  При первом запуске без файла создаются три сценария фикстуры (первый и
  второй включены, третий выключен — демонстрация эталона 28.png); новые
  сценарии по правилу A5 всегда выключены (`scenarios::new_scenario`,
  создание — экран 44, сейчас тост «Скоро»). Тумблер списка сразу меняет
  `enabled`, изменения фиксируются кнопкой «Сохранить»; подпись строки
  пересчитывается из полей при сохранении; тост «Сохранено» гаснет через 3 с.
- Отклонения от ТЗ/эталона 28.png: ширины колонок 0.655/0.345 контента
  (эталон ≈830/430 при 1360 DIP, ТЗ — ≈630/330), как на экранах 02/04/…/24;
  панели одной высоты (эталон: левая панель — по контенту); кнопка
  «Сохранить» всегда активна (флаг изменений ведётся в модели, но не
  блокирует кнопку); заметка про события Windows — внутри левой панели
  (в эталоне её нет).

Примечания к R38:

- Шторка 29 открывается ссылкой «Почему?» на карточке YouTube экрана 01;
  остальные сервисы — как прежде, тост «Скоро». Фон не кликабелен: затемнение
  ловит клик и закрывает шторку (= «Отмена», выбор отбрасывается); Esc — там же.
- «Применить» шлёт `settings.patch` (`QueuedIntent::WhyRule`, wire через
  `call_wire`) только при изменении способа относительно сохранённого и когда
  способ разрешён профилем (A4: «Только VPN» — без прямого пути и прямой пробы,
  «Без VPN» — без VPN); иначе — закрытие без отправки либо тост «Способ не
  разрешён профилем». Тело — правило сервиса в `routing_profiles`
  (name/domains/method); полный lossless-словарь профилей экран не собирает —
  граница FIXTURE экрана. `operation_id` и `expected_config_rev` — как у
  остальных команд (ревизия снимка).
- Ack: `Applied` — закрытие и тост «Правило сохранено»; `StaleRevision` —
  баннер «Профиль изменён в другом окне», перечитывание `settings.get`/
  `state.get` без слепого повтора, кнопка «Прочитать заново»; `Busy` — кнопки
  заблокированы; `Failed`/`Denied` — баннер с ошибкой.
- «Только до конца сеанса» не предлагается без подтверждённой поддержки ядром
  (фикстура `temp_rules: false`, инвариант A3); список мест сохранения —
  `model::why_save_modes`.
- «Повторить» — Query `reachability.status` (белый список чтения); время
  «Последняя проверка» ставится по моменту ответа, тост «Проверено»; без
  связи — время с часа системы, как у экрана 27.
- Отклонения от эталона 29.png: ширина шторки 350 DIP (ТЗ; UI.csv для панели
  29 указывает 470 DIP, как у шторки 05); затемнение 55% (у SideDrawer R33 по
  умолчанию 45% — добавлены свойства `overlay-opacity` и `show-close`,
  регрессия 37 цела); возврат фокуса на «Почему?» не реализован (на ссылке
  нет FocusScope); высота акцент-блока — по preferred-height текста (Rectangle
  в layout растягивается по stretch).

Примечания к R48:

- Экран 48 «Уведомления» (ТЗ R48, раздел «Настройки» → вкладка «Общие»,
  модалка поверх экрана 14): открывается строкой «Уведомления → Настроить»
  (ранее тост «Скоро»); четыре тумблера (вкл, вкл, выкл, вкл — эталон
  48.png), «Сохранить» неактивна, пока изменений нет; «Отмена»/Esc/клик по
  фону — отмена без сохранения; повторное открытие показывает сохранённые
  значения.
- Пробел контракта (core-gaps): в registry.json (79 методов) ключей
  notifications.* в settings.get/settings.patch нет — настройки уведомлений
  хранятся локально: `%LOCALAPPDATA%\BypassTray\ui-settings.json` (схема
  `{notifications: {on_disconnect, need_decision, success_checks,
  during_stream}}`, запись атомарная `.tmp` → rename); тост «Сохранено
  (локально)»; повреждённый/чужой файл — дефолты. Сетевых команд нет
  (тест `notifications_is_zero_network`).
- Отклонения от ТЗ/эталона 48.png: ширина модалки по эталону (~545 DIP, в ТЗ
  ~420, как в R29–R47); возврат фокуса на строку «Уведомления» после
  сохранения не реализован (на строке нет FocusScope, как в R34/R47).