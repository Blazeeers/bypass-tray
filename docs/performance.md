# Производительность Rust-клиента BypassTray (P7)

Замер: 2026-12-30, ветка `rust-migration`, release без отладчика.
Протокол и сырые данные: `scripts/perf-protocol.ps1`,
`artifacts/perf/20261230-230129/` (env.json, perf-*.csv, perf-*.json,
report.md). Цели — из START.md «P7. Производительность»; пороги не подгонялись,
строки без честного замера помечены NOT RUN с причиной.

## Окружение

- CPU: AMD Ryzen 7 3700X 8-Core Processor, 8 ядер / 16 логических.
- RAM: 63,9 ГиБ.
- ОС: Windows 11 Домашняя, build 26300.
- Питание: схема «Сбалансированная» (381b4222-f694-41f0-9685-ff5bb260df2e).
- DPI: монитор 96 (100%); LogPixels в HKCU\Control Panel\Desktop\WindowMetrics
  отсутствует (норма для Win11).
- Renderer/theme UI: software / dark (из строки `ui.exe --smoke`).
- Версии: ui 0.1.0, tray 0.1.0.
- Запись экрана не велась; чужие процессы не трогались.

## Команды запуска

```powershell
# полный протокол (по умолчанию: full только tray-idle/window-static,
# остальные режимы quick 10/30/1):
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\perf-protocol.ps1

# все режимы быстро:
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\perf-protocol.ps1 -Quick
```

Параметры: `-ResultsDir artifacts\perf\<timestamp>`, `-WarmupSec 60`,
`-DurationSec 300`, `-Repeats 3`, `-IntervalSec 1`, `-Quick` (10/30/1).
CPU% = 100 × Δ(TotalProcessorTime) / (Δt × 16 логических CPU). Память:
Working Set Private (GetProcessMemoryInfo, cb = размер EX2 — при cb EX ядро
оставляет поле нулевым), Private Bytes и Working Set отдельно, в МиБ.
Ускорено quick-режимом (10/30/1): tray-connected, window-graph, minimized,
closed. Полные параметры (60/300/3): tray-idle, window-static.

## Факт против целей

| Цель (START.md) | Факт | Итог |
|---|---|---|
| трей ≤10 МиБ WS Private | tray-idle: 1,398 МиБ mean (p95 1,578; max 1,578) | OK |
| трей CPU средний <0,1% | tray-idle: 0,001% (max 0,097%) | OK |
| UI ≤60 МиБ | window-static: WS Private 8,345 МиБ mean, Private Bytes 10,191 МиБ | OK |
| суммарный CPU клиента, статичное окно <0,5% | 0,056% (трей 0,001% + окно 0,055%) | OK |
| суммарный CPU клиента с графом ≤2% | — | NOT RUN: нет живого ядра |
| p95 тёплого запуска трея ≤300 мс | 35 мс (cold 35 мс, 20/20 повторов) | OK |
| p95 запуска окна ≤500 мс | 334 мс (cold 328 мс, 20/20 повторов) | OK |
| файлы клиента без ядра ≤30 МиБ | 20,03 МиБ (ui.exe 19,16 + tray.exe 0,87) | OK |

Режимы (средние; полные детали — в report.md):

| Режим | Повторов | WS Private МиБ | Private Bytes МиБ | CPU % сред | Потоки | Handles |
|---|---|---|---|---|---|---|
| tray-idle (полный) | 3 | 1,398 | 2,375 | 0,001 | 17,6 | 169 |
| window-static (полный) | 3 | 8,345 | 10,191 | 0,055 | 21,1 | 245 |
| minimized (quick) | 1 | 9,054 | 10,396 | 0,058 | 25,3 | 249 |
| closed (quick) | 1 | 1,553 | 2,437 | 0 | 18,9 | 169 |
| tray-connected | 0 | — | — | — | — | — |
| window-graph | 0 | — | — | — | — | — |

tray-connected и window-graph — NOT RUN: нет живого ядра (endpoint.json есть,
процесс bypass-manager не запущен). Потеря связи и восстановление — NOT RUN по
той же причине; останавливать чужой процесс ядра запрещено ТЗ.

Серия 100 открытий/закрытий окна: WS Private 9 → 9,125 МиБ, Private Bytes
10,355 → 10,477 МиБ, потоки 26 → 26, handles 249 → 249, GDI 14 → 14 —
устойчивого роста нет (прирост в пределах шума одного прогона). PID каждый раз
новый: окно закрывается вместе с процессом.

## Размер клиента (§0 ТЗ P7)

До правки профиля: 32,36 МиБ (ui.exe 30,5 + tray.exe 1,9) — цель ≤30 МиБ не
выполнялась. Добавлен только `[profile.release]` в корневом Cargo.toml
(lto = "fat", codegen-units = 1, panic = "abort", strip = "symbols"), логика не
менялась. После пересборки: **20,03 МиБ** (ui.exe 19,16 + tray.exe 0,87) — цель
выполнена. Проверено: `cargo test --workspace --locked` — 454 passed;
`tray.exe --smoke`, `ui.exe --smoke 1500`, capture 01/48 — код 0; запуск не
стало хуже (p95: трей 35 мс, окно 334 мс).

## Дельта к C#

C#-клиент (WPF, `src\App\bin\Release\net10.0-windows\win-x64\BypassTray.exe`,
self-contained net10.0-windows) запущен в одном режиме — окно без ядра (аналог
window-static), прогрев 10 с, съём 30 с, один прогон (протокол короче):

| Метрика | C# (окно, без ядра) | Rust window-static | Дельта |
|---|---|---|---|
| Working Set | 166,9 МиБ | 28,4 МиБ (WS Private 8,3) | C# тяжелее в ~6 раз по WS |
| Private Bytes | 115,5 МиБ | 10,2 МиБ | C# тяжелее в ~11 раз |
| CPU % | 0 (простой) | 0,055 | сопоставимо |
| Потоки | ~31 | ~21 | C# больше |
| Handles | ~789 | ~245 | C# больше |

Оговорки: C#-замер — другой длительности (30 с против 300 с) и без живого ядра;
WPF-окно без подключения держит полный UI-стек. Для строгого сравнения одного
протокола на C# нужны те же режимы и живое ядро — не сделано (нет ядра).

## Что осталось непроверенным

- tray-connected, window-graph, суммарный CPU с графом ≤2% — нет живого ядра.
- Потеря связи и восстановление — нет живого ядра.
- Строгое сравнение C#/Rust одним протоколом (сейчас дельта — один режим,
  разная длительность).
- Фон со включённым/выключенным инструментом управления (START.md п.4) — не
  замерялся: на машине нет данных о фоновом инструменте; запись экрана не
  велась.
- C#-замер: один прогон, окно без ядра.