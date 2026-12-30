# crates/graph — граф как отдельный проверяемый модуль (P5)

Чистая библиотека: ответ ядра (`connections.list`, нормализованные записи
потоков) превращается в единую модель для графа, таблицы и деталей. Без
Slint, файлов, сети, IPC и таймеров; `#![forbid(unsafe_code)]`; зависимости
отсутствуют. apps/ui на этапе P5a не подключён (это следующий этап).

## Модули

- `model` — записи (`FlowRecord`, `FlowView`, `PathKind`, `SourceState`,
  `DesiredPolicy`), ключ группировки, `display_target`, `describe`,
  `format_mbps` (округление — только здесь).
- `csv` — `RawSnapshot`/`RawRow`, парсеры `parse_snapshot_csv` /
  `parse_expected_csv`, `normalize` (стабильный порядок по id, дубли
  отбрасываются).
- `ingest` — накопитель `Ingest` (скорости, история `HISTORY_LIMIT = 60`
  точек на поток, удаление пропавших потоков `Removed::Gone`,
  `set_visible`/`needs_poll`), `history_stats`, `SubscriptionCounter`.
- `aggregate` — группировка по сервису/назначению, `sums_match`.
- `geometry` — `build_graph` (лимит `capacity`, группа «Другие» с суммой,
  `expand_group`), `hit_test`/`select`/`Details`, координаты в DIP.

## Формула и допуск

`Мбит/с = Δбайт × 8 / Δсекунд / 1 000 000`, где
`Δсекунд = (ts_ms - prev_ts_ms) / 1000`; rx — приём, tx — отправка.
Первый отсчёт, смена поколения, уменьшение счётчика, Δt ≤ 0 — новая база
без всплеска; готовые скорости (`rx_mbps_in`/`tx_mbps_in`) не
дифференцируются повторно. Отсутствие данных — `None`/`measured = false`,
не ноль. Допуск сверки с эталоном — половина последнего отображаемого
разряда (0,05 при одном знаке после запятой).

## Поздние и дублирующие ответы

`Ingest::apply` игнорирует снимок целиком (`IngestStatus::Ignored`), если
`generation < last.generation` или та же генерация и `seq <= last.seq`.

## Данные и проверка

CSV-наборы и ручные эталоны — `tests/data/` (формат — там же в README;
эталоны посчитаны вручную, не генерируются кодом).

```pwsh
cargo test -p graph                                  # 13 тестов G01–G12
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\graph-check.ps1
```

Скрипт `scripts/graph-check.ps1` независим: читает CSV, сам считает
байты/секунды по формуле и сверяет с эталоном; код 0 только если все
наборы OK.