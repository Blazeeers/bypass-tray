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

`cargo test --workspace --locked` — 454 теста (прогон P8, `artifacts\check\p8`):

| Crate | Тесты |
|---|---|
| protocol | 12 (кадры, глубина JSON, лимиты) |
| core-client | 16 (endpoint, кадры, ошибки) |
| state | 34 (автомат, команды, снимок; `tests/app_state.rs`) |
| ipc-bridge | 30 (12 lib + 13 pipe + 5 query) |
| graph | 13 (`tests/graph.rs`: CSV-пары G01–G08, G10 + синтетика G09/G11/G12) |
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

## Ограничения

- Живое ядро (bypass-manager) на машине разработчика не запущено: режимы
  `tray-connected`/`window-graph` в bench — NOT RUN; интеграционные проверки
  с демоном не выполняются.
- UI-канал и захваты проверяются без ядра (состояние «нет подключения» —
  честное, симуляции в пользовательской сборке нет).
- Интерактивная приёмка мышью и cua-driver — отдельный этап, в автотесты не
  входят.
- TUN без прав администратора недоступен («operation not permitted») —
  ограничение машины, зафиксировано в `docs/lab-status.txt`.