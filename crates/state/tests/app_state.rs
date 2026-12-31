//! Тесты слоя состояния: все через `FakeCoreApi`, без сокетов и портов.
//!
//! Номера соответствуют списку тестов ТЗ R2 (§5).

use std::future::Future;
use std::sync::Arc;
use std::time::Duration;

use serde_json::json;
use state::fake::{CallOutcome, FakeProvider, FakeShared};
use state::{
    AppState, Backoff, CommandOutcome, Config, CoreCallError, CoreViewError, Event, Intent,
    LinkState, ProfileInfo, ReadOutcome, SessionState, StateSnapshot, new_operation_id,
};

fn cfg(poll_ms: u64, backoff_base_ms: u64, backoff_max_ms: u64) -> Config {
    Config {
        poll_interval: Duration::from_millis(poll_ms),
        backoff_base_ms,
        backoff_max_ms,
        request_timeout: Duration::from_secs(5),
        command_timeout: Duration::from_secs(60),
        rng_seed: 7,
    }
}

async fn wait_until<F, Fut>(mut cond: F)
where
    F: FnMut() -> Fut,
    Fut: Future<Output = bool>,
{
    for _ in 0..400 {
        if cond().await {
            return;
        }
        tokio::time::sleep(Duration::from_millis(5)).await;
    }
    panic!("условие не выполнено за отведённое время");
}

fn event(seq: u64) -> Event {
    Event {
        instance_id: "fake-1".to_string(),
        seq,
        topic: "state.changed".to_string(),
        data: None,
    }
}

/// 1) Нормальный цикл refresh: start → state.get, снимок заполнен; refresh → повтор.
#[tokio::test]
async fn refresh_normal_cycle() {
    let shared = FakeShared::new();
    let app = AppState::new(FakeProvider::new(shared.clone()), cfg(20, 10, 40));
    app.start().await.unwrap();

    let snapshot = app.snapshot().await;
    assert_eq!(snapshot.link, LinkState::Connected);
    assert!(!snapshot.stale);
    assert_eq!(snapshot.session, SessionState::Stopped);
    assert_eq!(snapshot.config_rev, Some(5));
    assert_eq!(snapshot.profile.id.as_deref(), Some("default"));
    assert!(snapshot.profile.active);
    assert_eq!(snapshot.mode.as_deref(), Some("manual"));
    assert!(snapshot.last_success_at.is_some());
    assert_eq!(snapshot.generation, 1);
    assert_eq!(shared.call_count("state.get").await, 1);

    app.refresh().await.unwrap();
    assert_eq!(shared.call_count("state.get").await, 2);
}

/// 2) Коалесценция: 3 одновременных refresh → ровно 1 вызов state.get.
#[tokio::test]
async fn refresh_coalesces_three_into_one() {
    let shared = FakeShared::new();
    shared
        .set_delay("state.get", Duration::from_millis(80))
        .await;
    let app = AppState::new(FakeProvider::new(shared.clone()), cfg(20, 10, 40));
    app.start().await.unwrap();

    let before = shared.call_count("state.get").await;
    let (first, second, third) = tokio::join!(app.refresh(), app.refresh(), app.refresh());
    assert!(first.is_ok() && second.is_ok() && third.is_ok());
    assert_eq!(shared.call_count("state.get").await - before, 1);
}

/// 3) Подписчик drop → опрос остановлен (0 вызовов после drop).
#[tokio::test]
async fn subscriber_drop_stops_polling() {
    let shared = FakeShared::new();
    let app = AppState::new(FakeProvider::new(shared.clone()), cfg(20, 10, 40));
    app.start().await.unwrap();

    let sub = app.subscribe();
    wait_until(|| async { shared.call_count("state.get").await >= 2 }).await;
    drop(sub);

    let before = shared.call_count("state.get").await;
    tokio::time::sleep(Duration::from_millis(120)).await;
    assert_eq!(shared.call_count("state.get").await, before);
}

/// 4) 0→1 подписчик → опрос возобновляется.
#[tokio::test]
async fn resubscribe_resumes_polling() {
    let shared = FakeShared::new();
    let app = AppState::new(FakeProvider::new(shared.clone()), cfg(20, 10, 40));
    app.start().await.unwrap();

    let sub = app.subscribe();
    wait_until(|| async { shared.call_count("state.get").await >= 2 }).await;
    drop(sub);
    let before = shared.call_count("state.get").await;
    tokio::time::sleep(Duration::from_millis(80)).await;
    assert_eq!(shared.call_count("state.get").await, before);

    let sub = app.subscribe();
    wait_until(|| async { shared.call_count("state.get").await > before }).await;
    drop(sub);
}

/// 5) Обрыв → снимок СРАЗУ stale=true, link != Connected.
#[tokio::test]
async fn disconnect_marks_stale_immediately() {
    let shared = FakeShared::new();
    let app = AppState::new(FakeProvider::new(shared.clone()), cfg(20, 500, 1000));
    app.start().await.unwrap();

    shared.disconnect().await;
    wait_until(|| async { app.snapshot().await.stale }).await;

    let snapshot = app.snapshot().await;
    assert!(snapshot.stale);
    assert_ne!(snapshot.link, LinkState::Connected);
    assert!(matches!(snapshot.link, LinkState::Reconnecting { .. }));
}

/// 6) Backoff растёт и ограничен; детерминированный seed.
#[test]
fn backoff_grows_and_capped_deterministic() {
    let mut a = Backoff::new(250, 10_000, 42);
    let mut b = Backoff::new(250, 10_000, 42);
    let mut prev_value = 0u64;
    let mut prev_base = 0u64;
    for attempt in 1..=20 {
        let value = a.next_ms(attempt);
        assert_eq!(
            value,
            b.next_ms(attempt),
            "одинаковый seed — одинаковая последовательность"
        );
        let base = (250u64 << (attempt - 1).min(32)).min(10_000);
        assert!(
            (base * 4 / 5..=base * 6 / 5).contains(&value),
            "попытка {attempt}: {value} вне ±20% от {base}"
        );
        if prev_base > 0 && base == prev_base * 2 {
            assert!(value > prev_value, "backoff растёт, пока не достиг предела");
        }
        if base == 10_000 {
            assert!(value <= 12_000, "предел с jitter: {value}");
        }
        prev_value = value;
        prev_base = base;
    }
}

/// 7) Успешное переподключение: Connected и не-stale; state.get после переподключения.
#[tokio::test]
async fn successful_reconnect_returns_connected_fresh() {
    let shared = FakeShared::new();
    let app = AppState::new(FakeProvider::new(shared.clone()), cfg(20, 10, 40));
    app.start().await.unwrap();

    shared.fail_connects(2);
    shared.disconnect().await;
    wait_until(|| async {
        let snapshot = app.snapshot().await;
        snapshot.link == LinkState::Connected && !snapshot.stale
    })
    .await;
    // state.get после переподключения (возможно, ещё в полёте — ждём записи вызова).
    wait_until(|| async { shared.call_count("state.get").await >= 2 }).await;

    let snapshot = app.snapshot().await;
    assert_eq!(snapshot.link, LinkState::Connected);
    assert!(!snapshot.stale);
    assert!(shared.call_count("state.get").await >= 2);
}

/// 8) Поздний ответ старого поколения не перетирает новый.
#[tokio::test]
async fn late_response_old_generation_discarded() {
    let shared = FakeShared::new();
    let provider = FakeProvider::new(shared.clone());
    shared
        .set_delay("state.get", Duration::from_millis(200))
        .await;
    // Первый state.get (старое поколение) вернул бы ревизию 99 и running.
    shared
        .set_state_responses(vec![json!({
            "instance_id": "fake-1",
            "config_rev": 99,
            "revision": 99,
            "event_seq": 0,
            "data": {
                "connection": {"status": "running"},
                "session": {"state": "running", "generation": 9},
                "active_profile": "old",
                "mode": "manual"
            }
        })])
        .await;
    let app = Arc::new(AppState::new(provider, cfg(20, 10, 40)));
    let starter = {
        let app = Arc::clone(&app);
        tokio::spawn(async move { app.start().await })
    };
    wait_until(|| async { shared.call_count("state.get").await >= 1 }).await;
    shared.disconnect().await;
    // Переподключение (backoff ~10 мс) и его state.get укладываются в 600 мс.
    tokio::time::sleep(Duration::from_millis(600)).await;

    let snapshot = app.snapshot().await;
    assert_eq!(snapshot.config_rev, Some(5), "поздний ответ отброшен");
    assert_eq!(snapshot.session, SessionState::Stopped);
    assert_eq!(snapshot.link, LinkState::Connected);
    assert!(!snapshot.stale);
    // Начальный refresh старого поколения отброшен — start() вернул ошибку.
    assert!(starter.await.unwrap().is_err());
}

/// 9) Busy на вторую команду того же вида во время перехода (1 вызов connection.start).
#[tokio::test]
async fn busy_on_second_command_while_inflight() {
    let shared = FakeShared::new();
    shared
        .set_delay("connection.start", Duration::from_millis(150))
        .await;
    let app = Arc::new(AppState::new(
        FakeProvider::new(shared.clone()),
        cfg(20, 10, 40),
    ));
    app.start().await.unwrap();

    let first = {
        let app = Arc::clone(&app);
        tokio::spawn(async move {
            app.apply_intent(Intent::StartSession {
                operation_id: new_operation_id(),
            })
            .await
        })
    };
    wait_until(|| async { shared.call_count("connection.start").await >= 1 }).await;

    let second = app
        .apply_intent(Intent::StartSession {
            operation_id: new_operation_id(),
        })
        .await;
    assert_eq!(second, CommandOutcome::Busy);
    assert_eq!(shared.call_count("connection.start").await, 1);
    assert!(matches!(first.await.unwrap(), CommandOutcome::Applied(_)));
}

/// 10) STALE_REVISION не повторяется; возвращается StaleRevision с ревизией.
#[tokio::test]
async fn stale_revision_not_retried() {
    let shared = FakeShared::new();
    shared
        .set_outcome(
            "connection.start",
            CallOutcome::Err(CoreCallError::Rpc {
                code: -32003,
                message: "устаревшая ревизия".to_string(),
            }),
        )
        .await;
    let app = AppState::new(FakeProvider::new(shared.clone()), cfg(20, 10, 40));
    app.start().await.unwrap();

    let outcome = app
        .apply_intent(Intent::StartSession {
            operation_id: new_operation_id(),
        })
        .await;
    assert!(matches!(
        outcome,
        CommandOutcome::StaleRevision {
            config_rev: Some(5)
        }
    ));
    assert_eq!(
        shared.call_count("connection.start").await,
        1,
        "без повтора"
    );
    assert!(
        shared.call_count("state.get").await >= 2,
        "перечитывание состояния"
    );
}

/// 11) Таймаут команды → сверка state.get, без повтора мутации.
#[tokio::test]
async fn command_timeout_reconciles_without_retry() {
    let shared = FakeShared::new();
    shared
        .set_delay("connection.start", Duration::from_millis(300))
        .await;
    let config = Config {
        request_timeout: Duration::from_millis(50),
        command_timeout: Duration::from_millis(50),
        ..cfg(20, 10, 40)
    };
    let app = AppState::new(FakeProvider::new(shared.clone()), config);
    app.start().await.unwrap();

    let outcome = app
        .apply_intent(Intent::StartSession {
            operation_id: new_operation_id(),
        })
        .await;
    assert!(matches!(
        outcome,
        CommandOutcome::OutcomeUnknown {
            reconciled: SessionState::Stopped
        }
    ));
    assert_eq!(
        shared.call_count("connection.start").await,
        1,
        "без повторного start"
    );
    assert!(
        shared.call_count("state.get").await >= 2,
        "сверка state.get"
    );
}

/// 12) Пропуск событий (RESYNC_REQUIRED) → повторный state.get; дубль — нет.
#[tokio::test]
async fn resync_required_triggers_state_get() {
    let shared = FakeShared::new();
    let app = AppState::new(FakeProvider::new(shared.clone()), cfg(20, 10, 40));
    app.start().await.unwrap();

    let before = shared.call_count("state.get").await;
    shared.push_event(event(1)).await;
    shared.push_event(event(3)).await; // пропуск 1 → 3
    wait_until(|| async { shared.call_count("state.get").await > before }).await;

    shared.push_event(event(1)).await; // курсор сброшен снимком на 0; seq=1 — следующий
    let settled = shared.call_count("state.get").await;
    shared.push_event(event(1)).await; // дубль
    tokio::time::sleep(Duration::from_millis(60)).await;
    assert_eq!(shared.call_count("state.get").await, settled);
}

/// 13) Сериализация StateSnapshot в JSON: кириллица как есть, None — явный null.
#[test]
fn snapshot_serializes_cyrillic_and_explicit_nulls() {
    let snapshot = StateSnapshot {
        seq: 7,
        link: LinkState::Reconnecting {
            attempt: 2,
            next_retry_ms: 500,
        },
        session: SessionState::Error {
            message: "деградировал".to_string(),
        },
        stale: true,
        last_success_at: None,
        config_rev: None,
        generation: 3,
        instance_id: None,
        session_generation: None,
        profile: ProfileInfo {
            id: Some("профиль".to_string()),
            name: None,
            active: true,
        },
        mode: None,
        routing_mode: None,
        last_error: Some(CoreViewError {
            kind: "TIMEOUT".to_string(),
            message: "тайм-аут ожидания ответа ядра".to_string(),
        }),
    };
    let text = serde_json::to_string(&snapshot).unwrap();
    assert!(text.contains("деградировал"), "кириллица как есть: {text}");
    assert!(text.contains("тайм-аут ожидания ответа ядра"));
    assert!(
        text.contains("\"last_success_at\":null"),
        "None — явный null"
    );
    assert!(text.contains("\"config_rev\":null"));
    assert!(text.contains("\"instance_id\":null"));
    assert!(text.contains("\"reconnecting\":{\"attempt\":2,\"next_retry_ms\":500}"));
    assert!(text.contains("\"error\":{\"message\":\"деградировал\"}"));
    assert!(text.contains("\"stale\":true"));
}

/// 14) seq растёт только на изменяющих снимок событиях (политика зафиксирована).
#[tokio::test]
async fn seq_grows_only_on_snapshot_change() {
    let shared = FakeShared::new();
    let app = AppState::new(FakeProvider::new(shared.clone()), cfg(20, 10, 40));
    app.start().await.unwrap();

    let seq0 = app.snapshot().await.seq;
    app.refresh().await.unwrap(); // те же данные — снимок не изменился
    assert_eq!(app.snapshot().await.seq, seq0);

    // Данные изменились: ревизия 6, сеанс running.
    shared
        .set_state_default(json!({
            "instance_id": "fake-1",
            "config_rev": 6,
            "revision": 6,
            "event_seq": 0,
            "data": {
                "connection": {"status": "running"},
                "session": {"state": "running", "generation": 1},
                "active_profile": "default",
                "mode": "manual"
            }
        }))
        .await;
    app.refresh().await.unwrap();
    assert_eq!(app.snapshot().await.seq, seq0 + 1);

    // Событие с пропуском → refresh, но данные те же → seq не растёт.
    let before = shared.call_count("state.get").await;
    shared.push_event(event(5)).await;
    wait_until(|| async { shared.call_count("state.get").await > before }).await;
    tokio::time::sleep(Duration::from_millis(30)).await;
    assert_eq!(app.snapshot().await.seq, seq0 + 1);
}

/// 15) Шлюз (ТЗ R5): успешное чтение возвращает значение ядра.
#[tokio::test]
async fn call_read_returns_core_value() {
    let shared = FakeShared::new();
    shared
        .set_outcome(
            "profiles.list",
            CallOutcome::Ok(json!({"profiles": [{"id": "default"}]})),
        )
        .await;
    let app = AppState::new(FakeProvider::new(shared.clone()), cfg(20, 10, 40));
    app.start().await.unwrap();

    let outcome = app
        .call(
            "op-r".to_string(),
            "profiles.list".to_string(),
            json!({}),
            None,
        )
        .await;
    assert_eq!(
        outcome,
        CommandOutcome::Applied(json!({"profiles": [{"id": "default"}]}))
    );
    assert_eq!(shared.call_count("profiles.list").await, 1);
}

/// 16) Шлюз: чтение неизвестного метода → Denied("method_not_allowed"), ядро не вызывалось.
#[tokio::test]
async fn call_read_unknown_method_denied() {
    let shared = FakeShared::new();
    let app = AppState::new(FakeProvider::new(shared.clone()), cfg(20, 10, 40));
    app.start().await.unwrap();

    let outcome = app
        .call(
            "op-r2".to_string(),
            "bogus.method".to_string(),
            json!({}),
            None,
        )
        .await;
    assert_eq!(
        outcome,
        CommandOutcome::Denied {
            reason: "method_not_allowed".to_string()
        }
    );
    assert_eq!(shared.call_count("bogus.method").await, 0);
}

/// 17) Шлюз: команда с устаревшей ревизией → StaleRevision, ядро не вызывалось.
#[tokio::test]
async fn call_command_stale_revision_without_core_call() {
    let shared = FakeShared::new();
    let app = AppState::new(FakeProvider::new(shared.clone()), cfg(20, 10, 40));
    app.start().await.unwrap();
    assert_eq!(app.snapshot().await.config_rev, Some(5));

    let outcome = app
        .call(
            "op-s".to_string(),
            "connection.start".to_string(),
            json!({}),
            Some(4),
        )
        .await;
    assert!(matches!(
        outcome,
        CommandOutcome::StaleRevision {
            config_rev: Some(5)
        }
    ));
    assert_eq!(
        shared.call_count("connection.start").await,
        0,
        "ядро не вызывалось"
    );
}

/// 18) Шлюз: команда без operation_id и с не-объектными params → Denied.
#[tokio::test]
async fn call_command_validation_denials() {
    let shared = FakeShared::new();
    let app = AppState::new(FakeProvider::new(shared.clone()), cfg(20, 10, 40));
    app.start().await.unwrap();

    let outcome = app
        .call(
            "".to_string(),
            "connection.start".to_string(),
            json!({}),
            Some(5),
        )
        .await;
    assert_eq!(
        outcome,
        CommandOutcome::Denied {
            reason: "operation_id_required".to_string()
        }
    );

    let outcome = app
        .call(
            "op-v".to_string(),
            "connection.start".to_string(),
            json!(5),
            Some(5),
        )
        .await;
    assert_eq!(
        outcome,
        CommandOutcome::Denied {
            reason: "invalid_params".to_string()
        }
    );

    let outcome = app
        .call(
            "op-v".to_string(),
            "connection.start".to_string(),
            json!({}),
            None,
        )
        .await;
    assert_eq!(
        outcome,
        CommandOutcome::Denied {
            reason: "invalid_params".to_string()
        }
    );
    assert_eq!(shared.call_count("connection.start").await, 0);
}

/// 19) Шлюз: повтор той же команды (method + operation_id) в переходе → Busy.
#[tokio::test]
async fn call_command_busy_on_same_operation_inflight() {
    let shared = FakeShared::new();
    shared
        .set_delay("connection.start", Duration::from_millis(150))
        .await;
    let app = Arc::new(AppState::new(
        FakeProvider::new(shared.clone()),
        cfg(20, 10, 40),
    ));
    app.start().await.unwrap();

    let first = {
        let app = Arc::clone(&app);
        tokio::spawn(async move {
            app.call(
                "op-b".to_string(),
                "connection.start".to_string(),
                json!({"operation_id": "op-b"}),
                Some(5),
            )
            .await
        })
    };
    wait_until(|| async { shared.call_count("connection.start").await >= 1 }).await;

    let second = app
        .call(
            "op-b".to_string(),
            "connection.start".to_string(),
            json!({"operation_id": "op-b"}),
            Some(5),
        )
        .await;
    assert_eq!(second, CommandOutcome::Busy);
    assert_eq!(shared.call_count("connection.start").await, 1);
    assert!(matches!(first.await.unwrap(), CommandOutcome::Applied(_)));
}

/// 20) Шлюз: команда с верной ревизией → Applied; снимок обновлён (state.get повторён).
#[tokio::test]
async fn call_command_applied_with_fresh_revision_refreshes_snapshot() {
    let shared = FakeShared::new();
    let app = AppState::new(FakeProvider::new(shared.clone()), cfg(20, 10, 40));
    app.start().await.unwrap();
    let before = shared.call_count("state.get").await;

    let outcome = app
        .call(
            "op-a".to_string(),
            "connection.start".to_string(),
            json!({"operation_id": "op-a"}),
            Some(5),
        )
        .await;
    assert!(matches!(outcome, CommandOutcome::Applied(_)));
    assert_eq!(shared.call_count("connection.start").await, 1);
    assert!(
        shared.call_count("state.get").await > before,
        "снимок обновлён после команды"
    );
}

/// 21) Канал чтения (ТЗ R7): чтение отслеживаемого метода возвращает значение;
/// снимок не меняется.
#[tokio::test]
async fn read_returns_core_value_without_touching_snapshot() {
    let shared = FakeShared::new();
    shared
        .set_outcome(
            "profiles.list",
            CallOutcome::Ok(json!({"profiles": [{"id": "default"}]})),
        )
        .await;
    let app = AppState::new(FakeProvider::new(shared.clone()), cfg(20, 10, 40));
    app.start().await.unwrap();
    let before = app.snapshot().await;

    let outcome = app.read("profiles.list", json!({})).await;
    assert_eq!(
        outcome,
        ReadOutcome::Ok(json!({"profiles": [{"id": "default"}]}))
    );
    assert_eq!(shared.call_count("profiles.list").await, 1);
    // Чтение не трогает снимок (ни seq, ни поля).
    let after = app.snapshot().await;
    assert_eq!(after.seq, before.seq);
    assert_eq!(after.config_rev, before.config_rev);
    assert_eq!(after.session, before.session);
}

/// 22) Канал чтения: команда через read → Denied("method_not_allowed"),
/// ядро не вызывалось.
#[tokio::test]
async fn read_command_method_denied() {
    let shared = FakeShared::new();
    let app = AppState::new(FakeProvider::new(shared.clone()), cfg(20, 10, 40));
    app.start().await.unwrap();

    let outcome = app.read("connection.start", json!({})).await;
    assert_eq!(
        outcome,
        ReadOutcome::Denied {
            reason: "method_not_allowed".to_string()
        }
    );
    assert_eq!(shared.call_count("connection.start").await, 0);
}

/// 23) Канал чтения: `events.subscribe` и `modules.credentials.get` не читаются.
#[tokio::test]
async fn read_events_and_secrets_denied() {
    let shared = FakeShared::new();
    let app = AppState::new(FakeProvider::new(shared.clone()), cfg(20, 10, 40));
    app.start().await.unwrap();

    for method in [
        "events.subscribe",
        "modules.credentials.get",
        "bogus.method",
    ] {
        let outcome = app.read(method, json!({})).await;
        assert_eq!(
            outcome,
            ReadOutcome::Denied {
                reason: "method_not_allowed".to_string()
            },
            "{method}"
        );
        assert_eq!(shared.call_count(method).await, 0);
    }
}

/// 24) Канал чтения: невалидные параметры → Denied("invalid_params").
#[tokio::test]
async fn read_invalid_params_denied() {
    let shared = FakeShared::new();
    let app = AppState::new(FakeProvider::new(shared.clone()), cfg(20, 10, 40));
    app.start().await.unwrap();

    let outcome = app.read("settings.get", json!(5)).await;
    assert_eq!(
        outcome,
        ReadOutcome::Denied {
            reason: "invalid_params".to_string()
        }
    );
    assert_eq!(shared.call_count("settings.get").await, 0);
}

/// 25) Канал чтения: тайм-аут → Failed { kind: "timeout" }.
#[tokio::test]
async fn read_timeout_fails() {
    let shared = FakeShared::new();
    shared
        .set_delay("settings.get", Duration::from_millis(300))
        .await;
    let config = Config {
        request_timeout: Duration::from_millis(50),
        ..cfg(20, 10, 40)
    };
    let app = AppState::new(FakeProvider::new(shared.clone()), config);
    app.start().await.unwrap();

    let outcome = app.read("settings.get", json!({})).await;
    assert!(
        matches!(outcome, ReadOutcome::Failed { ref kind, .. } if kind == "timeout"),
        "{outcome:?}"
    );
}

/// 26) Канал чтения: нет соединения (api нет) → Failed { kind: "disconnected" }.
#[tokio::test]
async fn read_without_connection_fails_disconnected() {
    let shared = FakeShared::new();
    let app = AppState::new(FakeProvider::new(shared.clone()), cfg(20, 10, 40));
    // start не вызывался: api нет.

    let outcome = app.read("profiles.list", json!({})).await;
    assert!(
        matches!(outcome, ReadOutcome::Failed { ref kind, .. } if kind == "disconnected"),
        "{outcome:?}"
    );
    assert_eq!(shared.call_count("profiles.list").await, 0);
}

/// 27) Канал чтения: RPC-ошибка → Failed с видом из кода (правила R5).
#[tokio::test]
async fn read_rpc_error_fails_with_code_kind() {
    let shared = FakeShared::new();
    shared
        .set_outcome(
            "settings.get",
            CallOutcome::Err(CoreCallError::Rpc {
                code: protocol::rpc::CODE_INVALID_PARAMS,
                message: "неверные параметры".to_string(),
            }),
        )
        .await;
    let app = AppState::new(FakeProvider::new(shared.clone()), cfg(20, 10, 40));
    app.start().await.unwrap();

    let outcome = app.read("settings.get", json!({})).await;
    match outcome {
        ReadOutcome::Failed { kind, message } => {
            assert_eq!(kind, protocol::ErrorCode::InvalidParams.name());
            assert!(message.contains("неверные параметры"), "{message}");
        }
        other => panic!("ожидался Failed, получен {other:?}"),
    }
}

/// R-D4: degraded/recovery — штатное состояние ядра (после провала старта),
/// не Error; неизвестное значение по-прежнему Error. Сериализация — "degraded".
#[test]
fn session_state_from_core_degraded() {
    assert_eq!(SessionState::from_core("degraded"), SessionState::Degraded);
    assert_eq!(SessionState::from_core("recovery"), SessionState::Degraded);
    assert_eq!(
        SessionState::from_core("неведомое"),
        SessionState::Error {
            message: "неведомое".to_string()
        }
    );
    assert_eq!(
        serde_json::to_string(&SessionState::Degraded).unwrap(),
        "\"degraded\""
    );
}

/// R-D2: ответ ядра BUSY приходит позже request_timeout, но раньше
/// command_timeout — Failed с текстом ядра (не OutcomeUnknown, не повтор).
#[tokio::test]
async fn command_busy_after_request_timeout_fails_with_core_message() {
    let shared = FakeShared::new();
    shared
        .set_delay("connection.start", Duration::from_millis(150))
        .await;
    shared
        .set_outcome(
            "connection.start",
            CallOutcome::Err(CoreCallError::Rpc {
                code: protocol::rpc::CODE_BUSY,
                message: "исполнитель не подтвердил запуск".to_string(),
            }),
        )
        .await;
    let config = Config {
        request_timeout: Duration::from_millis(50),
        command_timeout: Duration::from_millis(2000),
        ..cfg(20, 10, 40)
    };
    let app = AppState::new(FakeProvider::new(shared.clone()), config);
    app.start().await.unwrap();

    let outcome = app
        .apply_intent(Intent::StartSession {
            operation_id: new_operation_id(),
        })
        .await;
    match outcome {
        CommandOutcome::Failed { kind, message } => {
            assert_eq!(kind, protocol::ErrorCode::Busy.name());
            assert_eq!(message, "исполнитель не подтвердил запуск");
        }
        other => panic!("ожидался Failed, получен {other:?}"),
    }
    assert_eq!(
        shared.call_count("connection.start").await,
        1,
        "без повторного start"
    );
}
