# Тестирование Rust-клиента BypassTray

## Скрипты проверки (P8)

Все скрипты совместимы с Windows PowerShell 5.1; запуск из корня репозитория:

```pwsh
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\check.ps1 [-SkipBuild] [-SkipClippy] [-ResultsDir <path>]
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\e2e.ps1 [-UiExe <path>] [-TrayExe <path>] [-ResultsDir <path>] [-TimeoutSec 30]
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\bench.ps1 [-Quick] [-Mode all|tray-idle|...] [-ResultsDir <path>]
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\package.ps1 [-OutDir <path>] [-Version <ver>]
```

- `check.ps1` — fmt, clippy (`-D warnings`), test, build release, `cargo tree -p tray`;
  вывод шагов в `artifacts\check\<timestamp>`, итог `CHECK OK` / `CHECK FAIL <step>`.
- `e2e.ps1` — файлы существуют; `tray --smoke` → «SMOKE OK»; `ui --smoke 1500` →
  «UI SMOKE OK»; `--capture 01`/`48` → «CAPTURE OK», PNG > 20 КБ; неизвестный id →
  код 2; `--version`. Отчёты — `artifacts\e2e\<timestamp>`.
- `bench.ps1` — посекундный съём памяти/CPU/потоков/handles по режимам, CSV и
  JSON-сводки, время запуска (20 повторов `--smoke`), `table.md` против целей
  START.md. Режимы без ядра — NOT RUN с причиной. `-Quick`: прогрев 5 с, съём
  30 с, 1 повтор.
- `package.ps1` — сборка, staging, zip, SHA256SUMS.txt, manifest.json,
  проверка целостности. Итог `PACKAGE OK <dir>`.

Независимая проверка эталонов графа (без кода графа):

```pwsh
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\graph-check.ps1
```

## Юнит-тесты

`cargo test --workspace --locked` — 473 теста (прогон P6-prep):

| Crate | Тесты |
|---|---|
| protocol | 12 (кадры, глубина JSON, лимиты) |
| core-client | 16 (endpoint, кадры, ошибки) |
| state | 34 (автомат, команды, снимок; `tests/app_state.rs`) |
| ipc-bridge | 30 (12 lib + 13 pipe + 5 query) |
| graph | 13 (`tests/graph.rs`: CSV-пары G01–G08, G10 + синтетика G09/G11/G12) |
| test-core | 19 (6 lib + 3 аргументы + 10 протокол) |
| tray | 34 (меню, выход, аргументы, строка смоука) |
| ui | 315 (модель экранов, фикстуры, палитра, аргументы, канал) |

UI-модель тестируется как чистые функции (JSON + состояние → модель), без
окна и Win32. Палитра закреплена тестом `palette_constants_match_atlas`.

## Фикстуры

- `apps/ui/src/fixtures.rs` — обезличенные данные экранов (example.com,
  TEST-NET, «Узел N»); реальных хостов и токенов нет.
- `crates/graph/tests/data/` — CSV-пары G01–G08 и G10 (вход + эталон); G09,
  G11, G12 — синтетика в коде тестов. Эталоны посчитаны вручную, допуск 0,05.
- `state::fake` — фейковое ядро без сокетов.

## Тестовый демон ядра test-core (P6-prep)

`crates/test-core` — TCP-демон, совместимый с `core-client` (JSON-RPC 2.0,
кадр на строку, `core.hello` с токеном), для живой приёмки GUI (P6, E01–E12)
без настоящего `bypass-manager` (тот поднимает VPN и трогает системную сеть —
запрещено). Демон слушает только 127.0.0.1. В архив клиента (`package.ps1`)
не входит; в зависимости `apps/*` не добавлен.

Сборка и запуск (из корня репозитория):

```pwsh
cargo build --release -p test-core --locked
$dir = Join-Path $env:TEMP 'bypasstray-live'
Start-Process target\release\test-core.exe -ArgumentList '--data-dir', $dir   # [--port 0] [--fixture ui|fake]
target\release\tray.exe --data-dir $dir    # трей читает endpoint.json демона
target\release\ui.exe                      # окно получает снимки через pipe трея
```

- `<dir>\endpoint.json` — эндпоинт (`transport/host/port/token`); при `quit`
  удаляется. Токен — только там и в параметрах `core.hello`.
- `<dir>\calls.log` — журнал вызовов (одна строка JSON: `ts/method/params`);
  токен `core.hello` маскируется (`"***"`) — для независимой проверки E03/E06.
- `<dir>\test-core-state.json` — состояние (профили, ревизия, сеанс);
  перезапуск демона данные не теряет (E06).
- `<dir>\control.txt` (опрос 200 мс, E10): `drop` — разорвать соединения
  (клиент переподключается), `down` — закрыть listener и удалить
  `endpoint.json`, `up` — снова слушать и переписать `endpoint.json`,
  `quit` — выход. Команда выполняется один раз, файл затирается.

Протокол: `core.hello` (проверка токена, иначе ошибка -32004), `state.get`
(снимок в форме, которую разбирает `state::machine::apply_state`), read- и
mutate-методы из allow-list `state::gateway` (мутации — `{ok:true,
operation_id, config_rev}` + изменение состояния + событие `event`),
неизвестный метод — ошибка -32601 без разрыва соединения. Фикстура `ui`
(по умолчанию) отдаёт формы чтений из `apps/ui/src/fixtures.rs`; `fake` —
минимальный снимок как у `state::fake`.

Тесты демона (без GUI): `cargo test -p test-core --locked` — 19 тестов
(6 lib + 3 аргументы + 10 протокол: hello верный/неверный токен, разбор
снимка краем `state`, мутации, `calls.log`, drop/down/up, неизвестный метод,
персистентность после рестарта). На машине разработчика loopback-отказ на
закрытом порту приходит ~2 с — это сеть машины, не демон.

## Ограничения

- Живое ядро (bypass-manager) на машине разработчика не запущено: режимы
  `tray-connected`/`window-graph` в bench — NOT RUN; интеграционные проверки
  с настоящим демоном не выполняются (тестовый демон `test-core` — см. выше).
- UI-канал и захваты проверяются без ядра (состояние «нет подключения» —
  честное, симуляции в пользовательской сборке нет).
- Интерактивная приёмка мышью и cua-driver — отдельный этап, в автотесты не
  входят.
- TUN без прав администратора недоступен («operation not permitted») —
  ограничение машины, зафиксировано в `docs/lab-status.txt`.