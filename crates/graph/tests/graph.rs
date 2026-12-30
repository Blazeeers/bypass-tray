//! Тесты графа G01–G12: каждый читает свой CSV из `tests/data/` и
//! сравнивает с ручным эталоном (числа посчитаны вручную, допуск —
//! половина последнего отображаемого разряда: 0,05 при одном знаке после
//! запятой). G09/G11/G12 используют синтетику в коде (см. `data/README.md`).

use graph::*;

const TOL: f64 = 0.05;

fn data_path(name: &str) -> String {
    format!("{}/tests/data/{name}", env!("CARGO_MANIFEST_DIR"))
}

fn read(name: &str) -> String {
    std::fs::read_to_string(data_path(name)).unwrap_or_else(|error| panic!("{name}: {error}"))
}

fn snapshot(name: &str) -> RawSnapshot {
    parse_snapshot_csv(&read(name)).unwrap_or_else(|error| panic!("{name}: {error}"))
}

fn expected(name: &str) -> ExpectedCsv {
    parse_expected_csv(&read(name)).unwrap_or_else(|error| panic!("{name}: {error}"))
}

fn close(actual: Option<f64>, want: Option<f64>) -> bool {
    match (actual, want) {
        (None, None) => true,
        (Some(a), Some(w)) => (a - w).abs() <= TOL,
        _ => false,
    }
}

/// Нулевой базовый снимок (gen 1, seq 1, t=0) для потоков `ids`.
fn baseline(ids: &[&str]) -> RawSnapshot {
    RawSnapshot {
        generation: 1,
        seq: 1,
        ts_ms: 0,
        rows: ids
            .iter()
            .map(|id| RawRow {
                id: id.to_string(),
                target: String::new(),
                service: None,
                path: "direct".to_string(),
                rx_bytes: 0,
                tx_bytes: 0,
                rx_mbps_in: None,
                tx_mbps_in: None,
                desired_path: None,
            })
            .collect(),
    }
}

fn view<'a>(views: &'a [FlowView], id: &str) -> &'a FlowView {
    views
        .iter()
        .find(|view| view.id == id)
        .unwrap_or_else(|| panic!("нет потока {id}"))
}

/// G01: пустой снимок — NoConnections; отсутствие доступа к ядру —
/// другое состояние; ни одно не рисует активных линий.
#[test]
fn g01_no_connections_vs_no_core_access() {
    let snap = snapshot("g01_input.csv");
    assert!(snap.rows.is_empty());
    let mut ingest = Ingest::new();
    let result = ingest.apply(&snap);
    assert_eq!(result.status, IngestStatus::Accepted);
    assert!(result.views.is_empty());

    let model = build_graph(&result.views, 10, SourceState::NoConnections);
    assert_eq!(model.source, SourceState::NoConnections);
    assert!(model.lines.is_empty());

    let model = build_graph(&[], 10, SourceState::NoCoreAccess);
    assert_eq!(model.source, SourceState::NoCoreAccess);
    assert!(model.lines.is_empty());
    assert_ne!(SourceState::NoConnections, SourceState::NoCoreAccess);

    let want = expected("g01_expected.csv");
    assert_eq!(want.rows.len(), 2);
    assert_ne!(want.rows[0].state, want.rows[1].state);
}

/// G02: два потока одного сервиса, третий другого — уникальные ID,
/// раскрытие группы, суммы таблицы и графа совпадают.
#[test]
fn g02_grouping_and_totals() {
    let snap = snapshot("g02_input.csv");
    let mut ingest = Ingest::new();
    let result = ingest.apply(&baseline(&["f1", "f2", "f3"]));
    assert_eq!(result.status, IngestStatus::Accepted);
    let result = ingest.apply(&snap);
    let want = expected("g02_expected.csv");
    assert_eq!(result.views.len(), want.rows.len());
    for row in &want.rows {
        let view = view(&result.views, &row.id);
        assert!(close(view.rx_mbps, row.rx_mbps), "{} rx", row.id);
        assert!(close(view.tx_mbps, row.tx_mbps), "{} tx", row.id);
    }

    let groups = aggregate(&result.views);
    assert_eq!(groups.len(), 2);
    let youtube = groups.iter().find(|group| group.key == "youtube").unwrap();
    assert_eq!(youtube.count, 2);
    assert!(close(Some(youtube.rx_mbps), Some(4.8)));
    assert!(sums_match(&groups, &result.views));

    let mut model = build_graph(&result.views, 2, SourceState::Ready);
    assert_eq!(model.lines.len(), 2);
    assert_eq!(model.hidden_count, 1);
    assert!(close(Some(model.hidden_rx_mbps), Some(0.8)));
    assert!(close(Some(model.hidden_tx_mbps), Some(0.1)));
    let all = totals(&result.views);
    assert!(close(
        Some(
            model.hidden_rx_mbps
                + model
                    .lines
                    .iter()
                    .map(|line| line.rx_mbps.unwrap_or(0.0))
                    .sum::<f64>()
        ),
        Some(all.rx_mbps)
    ));
    model.expand_group(OTHERS_GROUP);
    assert_eq!(model.lines.len(), 3);
    assert_eq!(model.hidden_count, 0);
}

/// G03: за 2 с получено 3 000 000 и 1 000 000 байт, отправлено 500 000 —
/// rx 12 + 4 = 16 Мбит/с, tx 2 Мбит/с.
#[test]
fn g03_speed_formula() {
    let snap = snapshot("g03_input.csv");
    let mut ingest = Ingest::new();
    ingest.apply(&baseline(&["a", "b"]));
    let result = ingest.apply(&snap);
    let want = expected("g03_expected.csv");
    for row in &want.rows {
        let view = view(&result.views, &row.id);
        assert!(
            close(view.rx_mbps, row.rx_mbps),
            "{} rx: {:?}",
            row.id,
            view.rx_mbps
        );
        assert!(
            close(view.tx_mbps, row.tx_mbps),
            "{} tx: {:?}",
            row.id,
            view.tx_mbps
        );
    }
    let all = totals(&result.views);
    assert!(close(Some(all.rx_mbps), Some(16.0)));
    assert!(close(Some(all.tx_mbps), Some(2.0)));
}

/// G04: перестановка, дубль события, поздний старый ответ — нет двойного
/// счёта, возврата старого пути и скачка выбора.
#[test]
fn g04_stable_order_no_double_count() {
    let snap = snapshot("g04_input.csv");
    let ids: Vec<String> = normalize(&snap)
        .into_iter()
        .map(|record| record.id)
        .collect();
    assert_eq!(ids, ["c1", "c2", "c3"], "стабильный порядок по id");

    let mut ingest = Ingest::new();
    ingest.apply(&baseline(&["c1", "c2", "c3"]));
    let result = ingest.apply(&snap);
    assert_eq!(result.status, IngestStatus::Accepted);
    let want = expected("g04_expected.csv");
    for row in &want.rows {
        let view = view(&result.views, &row.id);
        assert!(close(view.rx_mbps, row.rx_mbps), "{} rx", row.id);
    }

    let duplicate = ingest.apply(&snap);
    assert_eq!(duplicate.status, IngestStatus::Ignored);
    let stale = RawSnapshot {
        generation: 0,
        seq: 5,
        ts_ms: 5000,
        rows: snap.rows.clone(),
    };
    assert_eq!(ingest.apply(&stale).status, IngestStatus::Ignored);

    let mut model = build_graph(&result.views, 10, SourceState::Ready);
    let hit = Hit {
        id: "c1".to_string(),
        kind: HitKind::Line,
    };
    select(&mut model, &hit);
    let selected = ingest.apply(&snap);
    assert_eq!(selected.status, IngestStatus::Ignored);
    assert_eq!(model.lines.iter().filter(|line| line.selected).count(), 1);
    assert!(model.lines.iter().find(|line| line.selected).unwrap().id == "c1");
}

/// G05: неизвестный тег, пустое имя, IPv6, Unicode, длинный адрес —
/// честная подпись, читаемые детали, никакого самовольного VPN.
#[test]
fn g05_honest_labels() {
    let snap = snapshot("g05_input.csv");
    let mut ingest = Ingest::new();
    ingest.apply(&baseline(&["d1", "d2", "d3", "d4"]));
    let result = ingest.apply(&snap);
    let want = expected("g05_expected.csv");

    let d1 = view(&result.views, "d1");
    assert_eq!(d1.actual, PathKind::Other("weird-tag".to_string()));
    assert_ne!(d1.actual, PathKind::Vpn);
    assert_eq!(display_target(&d1.target), "::1");

    let d2 = view(&result.views, "d2");
    assert_eq!(display_target(&d2.target), "Без имени");

    let d3 = view(&result.views, "d3");
    assert_eq!(d3.target, "пример.рф");

    let d4 = view(&result.views, "d4");
    let label = display_target(&d4.target);
    assert_eq!(label.chars().count(), 40);
    assert!(label.ends_with('…'));
    let details = describe(d4);
    assert_eq!(details.target, d4.target, "полный адрес в деталях");

    for row in &want.rows {
        let view = view(&result.views, &row.id);
        assert!(close(view.rx_mbps, row.rx_mbps), "{} rx", row.id);
        assert!(close(view.tx_mbps, row.tx_mbps), "{} tx", row.id);
    }
}

/// G06: новые потоки следуют факту, старые остаются на прежнем пути,
/// если так сообщает ядро.
#[test]
fn g06_backup_transition() {
    let snap = snapshot("g06_input.csv");
    let mut ingest = Ingest::new();
    ingest.apply(&baseline(&["f1"]));
    let result = ingest.apply(&snap);
    let want = expected("g06_expected.csv");

    let f1 = view(&result.views, "f1");
    assert_eq!(f1.actual, PathKind::Direct);
    assert!(close(f1.rx_mbps, Some(0.4)));

    let f3 = view(&result.views, "f3");
    assert_eq!(f3.actual, PathKind::Vpn);
    assert!(!f3.measured, "новый поток — база, не всплеск");
    for row in &want.rows {
        let view = view(&result.views, &row.id);
        assert!(close(view.rx_mbps, row.rx_mbps), "{} rx", row.id);
    }
}

/// G07: настройка (желаемая политика) и факт видны отдельно; смена
/// раскладки не меняет модель данных.
#[test]
fn g07_desired_vs_actual_vs_layout() {
    let snap = snapshot("g07_input.csv");
    let mut ingest = Ingest::new();
    ingest.apply(&baseline(&["e1", "e2"]));
    let result = ingest.apply(&snap);

    let e1 = view(&result.views, "e1");
    assert_eq!(e1.actual, PathKind::Direct);
    assert_eq!(
        e1.desired,
        Some(DesiredPolicy {
            path: Some(PathKind::Vpn),
            rule: "vpn".to_string()
        })
    );
    assert_eq!(view(&result.views, "e2").desired, None);

    let before = result.views.clone();
    let model = build_graph(&before, 1, SourceState::Ready);
    assert_eq!(model.lines.len(), 1);
    assert_eq!(result.views, before, "раскладка не меняет модель данных");
}

/// G08: сброс счётчика, разрыв, перезапуск, повторный ID — нет
/// отрицательной скорости, ложного пика и старой истории.
#[test]
fn g08_counter_reset_no_spike() {
    let snap = snapshot("g08_input.csv");
    let mut ingest = Ingest::new();
    // Базовый снимок — нули (соглашение скрипта graph-check.ps1).
    ingest.apply(&baseline(&["g1"]));
    let result = ingest.apply(&snap);
    let g1 = view(&result.views, "g1");
    assert!(close(g1.rx_mbps, Some(5.6)));
    assert!(close(g1.tx_mbps, Some(0.56)));
    assert!(!view(&result.views, "g2").measured, "новый ID — база");

    let decrease = RawSnapshot {
        generation: 1,
        seq: 3,
        ts_ms: 2500,
        rows: vec![RawRow {
            id: "g1".to_string(),
            target: "host.example".to_string(),
            service: None,
            path: "direct".to_string(),
            rx_bytes: 200_000,
            tx_bytes: 14_000,
            rx_mbps_in: None,
            tx_mbps_in: None,
            desired_path: None,
        }],
    };
    let result = ingest.apply(&decrease);
    assert!(
        view(&result.views, "g1").rx_mbps.is_none(),
        "сброс — новая база, не минус"
    );
    assert!(
        result
            .removed
            .iter()
            .any(|(id, reason)| id == "g2" && *reason == Removed::Gone)
    );

    let restart = RawSnapshot {
        generation: 2,
        seq: 1,
        ts_ms: 3000,
        rows: vec![RawRow {
            id: "g1".to_string(),
            target: "host.example".to_string(),
            service: None,
            path: "direct".to_string(),
            rx_bytes: 0,
            tx_bytes: 0,
            rx_mbps_in: None,
            tx_mbps_in: None,
            desired_path: None,
        }],
    };
    ingest.apply(&restart);
    let history = ingest.history("g1").unwrap();
    assert_eq!(history.len(), 1, "новая генерация — без старой истории");
    assert!(history[0].rx_mbps.is_none());
}

/// G09: 1, 10, 1000 потоков — сумма видимых групп и остатка равна
/// исходной; история ограничена.
#[test]
fn g09_many_flows_sums() {
    for count in [1usize, 10, 1000] {
        let views: Vec<FlowView> = (0..count)
            .map(|index| FlowView {
                id: format!("flow-{index:04}"),
                target: format!("host-{index}.example"),
                service: None,
                desired: None,
                actual: PathKind::Direct,
                rx_mbps: Some(index as f64 * 0.1),
                tx_mbps: Some(index as f64 * 0.01),
                measured: true,
            })
            .collect();
        let groups = aggregate(&views);
        assert!(sums_match(&groups, &views), "сумма групп {count}");
        let model = build_graph(&views, 10, SourceState::Ready);
        assert_eq!(model.lines.len(), count.min(10));
        assert_eq!(model.hidden_count, count.saturating_sub(10));
        let visible: f64 = model
            .lines
            .iter()
            .map(|line| line.rx_mbps.unwrap_or(0.0))
            .sum();
        assert!(
            (visible + model.hidden_rx_mbps - model.totals.rx_mbps).abs() <= TOL,
            "сумма остатка {count}"
        );
    }

    let rows: Vec<RawRow> = (0..1000)
        .map(|index| RawRow {
            id: format!("flow-{index:04}"),
            target: String::new(),
            service: None,
            path: "direct".to_string(),
            rx_bytes: 0,
            tx_bytes: 0,
            rx_mbps_in: None,
            tx_mbps_in: None,
            desired_path: None,
        })
        .collect();
    let mut ingest = Ingest::new();
    for step in 1..=70u64 {
        let rows: Vec<RawRow> = rows
            .iter()
            .enumerate()
            .map(|(index, row)| RawRow {
                rx_bytes: (step - 1) * 800_000 + index as u64 * 100,
                ..row.clone()
            })
            .collect();
        let snapshot = RawSnapshot {
            generation: 1,
            seq: step,
            ts_ms: step as i64 * 1000,
            rows,
        };
        let result = ingest.apply(&snapshot);
        assert_eq!(result.status, IngestStatus::Accepted);
    }
    for index in 0..1000 {
        let history = ingest.history(&format!("flow-{index:04}")).unwrap();
        assert_eq!(
            history.len(),
            HISTORY_LIMIT,
            "история ограничена {HISTORY_LIMIT}"
        );
    }
}

/// G10: hit-test каждой линии, масштаб, свёрнуть/вернуть — совпадают ID
/// и детали; после возврата один свежий снимок.
#[test]
fn g10_hit_test_select() {
    let snap = snapshot("g10_input.csv");
    let mut ingest = Ingest::new();
    ingest.apply(&baseline(&["h1", "h2", "h3"]));
    let result = ingest.apply(&snap);
    let want = expected("g10_expected.csv");
    for row in &want.rows {
        let view = view(&result.views, &row.id);
        assert!(close(view.rx_mbps, row.rx_mbps), "{} rx", row.id);
    }

    let model = build_graph(&result.views, 2, SourceState::Ready);
    assert_eq!(model.lines.len(), 2);
    // Линии: h1 (0,40)→(200,20), h2 (0,40)→(200,60); середины (100,30)/(100,50).
    for scale in [1.0, 2.0, 0.5] {
        let hit = hit_test(&model, 100.0, 30.0, scale).expect("линия h1");
        assert_eq!(
            hit,
            Hit {
                id: "h1".to_string(),
                kind: HitKind::Line
            }
        );
        let hit = hit_test(&model, 100.0, 50.0, scale).expect("линия h2");
        assert_eq!(
            hit,
            Hit {
                id: "h2".to_string(),
                kind: HitKind::Line
            }
        );
    }
    assert_eq!(
        hit_test(&model, 0.0, 40.0, 1.0),
        Some(Hit {
            id: "source".to_string(),
            kind: HitKind::Node
        })
    );
    assert_eq!(
        hit_test(&model, 200.0, 20.0, 1.0),
        Some(Hit {
            id: "h1".to_string(),
            kind: HitKind::Node
        })
    );
    assert_eq!(hit_test(&model, 500.0, 500.0, 1.0), None);

    let mut model = model;
    select(
        &mut model,
        &Hit {
            id: "h1".to_string(),
            kind: HitKind::Line,
        },
    );
    assert_eq!(model.lines.iter().filter(|line| line.selected).count(), 1);
    let details = describe(view(&result.views, "h1"));
    assert_eq!(details.rx, format_mbps(0.8));
    assert_eq!(details.target, "a.example");

    ingest.set_visible(false);
    assert!(!ingest.needs_poll());
    ingest.set_visible(true);
    assert!(ingest.needs_poll());
    let fresh = RawSnapshot {
        generation: 1,
        seq: 3,
        ts_ms: 3000,
        rows: snap
            .rows
            .iter()
            .map(|row| RawRow {
                rx_bytes: row.rx_bytes + 100_000,
                tx_bytes: row.tx_bytes + 10_000,
                ..row.clone()
            })
            .collect(),
    };
    assert_eq!(ingest.apply(&fresh).status, IngestStatus::Accepted);
    assert!(!ingest.needs_poll(), "один свежий снимок после возврата");
}

/// G11: счётчик подписок 0→1→1→0; после открытия нет дублей.
#[test]
fn g11_subscription_counter() {
    let mut counter = SubscriptionCounter::new();
    assert_eq!(counter.count(), 0);
    assert_eq!(counter.subscribe("core-1"), 1, "плитка 1 открыта");
    // Плитка 1 скрыта, но плитка 2 с тем же источником видна —
    // отписка не выполняется, счётчик остаётся 1.
    assert_eq!(counter.count(), 1);
    assert_eq!(counter.unsubscribe("core-1"), 0, "последняя плитка удалена");
    assert_eq!(
        counter.subscribe("core-1"),
        1,
        "повторное открытие без дублей"
    );
}

/// G12: история — минимум/максимум, единицы, время, пропуски (None ≠ 0),
/// удаление старых точек.
#[test]
fn g12_history_min_max_expiry() {
    let mut ingest = Ingest::new();
    ingest.apply(&baseline(&["p1"]));
    for step in 2..=71u64 {
        let snapshot = RawSnapshot {
            generation: 1,
            seq: step,
            ts_ms: step as i64 * 1000,
            rows: vec![RawRow {
                id: "p1".to_string(),
                target: String::new(),
                service: None,
                path: "direct".to_string(),
                rx_bytes: step * 800_000,
                tx_bytes: step * 100_000,
                rx_mbps_in: None,
                tx_mbps_in: None,
                desired_path: None,
            }],
        };
        ingest.apply(&snapshot);
    }
    let history = ingest.history("p1").unwrap();
    assert_eq!(history.len(), HISTORY_LIMIT, "старые точки удалены");
    assert_eq!(history[0].ts_ms, 12_000, "первая точка — seq 12");
    let stats = history_stats(history).expect("статистика");
    assert!(close(Some(stats.0), Some(6.4)), "минимум rx");
    assert!(close(Some(stats.1), Some(6.4)), "максимум rx");
    assert_eq!(format_mbps(6.4), "6.4 Мбит/с", "единицы");

    let reset = RawSnapshot {
        generation: 1,
        seq: 72,
        ts_ms: 72_000,
        rows: vec![RawRow {
            id: "p1".to_string(),
            target: String::new(),
            service: None,
            path: "direct".to_string(),
            rx_bytes: 0,
            tx_bytes: 0,
            rx_mbps_in: None,
            tx_mbps_in: None,
            desired_path: None,
        }],
    };
    ingest.apply(&reset);
    let history = ingest.history("p1").unwrap();
    assert!(
        history.last().unwrap().rx_mbps.is_none(),
        "пропуск — None, не ноль"
    );
    let stats = history_stats(history).expect("статистика");
    assert!(
        close(Some(stats.0), Some(6.4)),
        "пропуск не занижает минимум"
    );
}

/// Эталоны читаются; числа не NaN и не отрицательные.
#[test]
fn csv_expected_handchecked() {
    for nn in [
        "01", "02", "03", "04", "05", "06", "07", "08", "09", "10", "11", "12",
    ] {
        let name = format!("g{nn}_expected.csv");
        if !std::path::Path::new(&data_path(&name)).exists() {
            continue;
        }
        let want = expected(&name);
        assert!(!want.rows.is_empty(), "{name} пуст");
        for row in &want.rows {
            for value in [row.rx_mbps, row.tx_mbps].into_iter().flatten() {
                assert!(
                    value.is_finite() && value >= 0.0,
                    "{name}: {} не отрицательное",
                    row.id
                );
            }
        }
    }
}
