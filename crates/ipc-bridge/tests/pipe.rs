//! Тесты канала: реальные именованные pipe, уникальное имя на тест
//! (разные session id → разные `pipe_name`). Тайм-ауты ≤5 с.

use std::sync::Arc;
use std::time::Duration;

use ipc_bridge::bridge::{IntentHandler, PipeClient, PipeServer, QueryHandler};
use ipc_bridge::protocol::{Intent, Outcome, QueryOutcome, ServerMessage};
use serde_json::{Value, json};
use tokio::sync::watch;

const TIMEOUT: Duration = Duration::from_secs(5);

fn handler() -> IntentHandler {
    Arc::new(|intent: Intent| {
        Box::pin(async move {
            match intent {
                Intent::Refresh => Outcome::Applied { value: json!({}) },
                _ => Outcome::Busy,
            }
        })
    })
}

/// Обработчик чтения по умолчанию: `profiles.list` — значение, прочее — отказ.
fn query_handler() -> QueryHandler {
    Arc::new(|method: String, _params: Value| {
        Box::pin(async move {
            if method == "profiles.list" {
                QueryOutcome::Ok {
                    value: json!({"profiles": []}),
                }
            } else {
                QueryOutcome::Denied {
                    reason: "method_not_allowed".to_string(),
                }
            }
        })
    })
}

/// Сервер + watch-канал снимков; возвращает отправитель снимков и JoinHandle.
async fn setup(
    session_id: u32,
    snapshot: Value,
) -> (watch::Sender<Value>, tokio::task::JoinHandle<()>) {
    setup_with_handlers(session_id, snapshot, handler(), query_handler()).await
}

/// Сервер с заданными обработчиками намерений и чтения.
async fn setup_with_handlers(
    session_id: u32,
    snapshot: Value,
    handler: IntentHandler,
    queries: QueryHandler,
) -> (watch::Sender<Value>, tokio::task::JoinHandle<()>) {
    let (tx, rx) = watch::channel(snapshot);
    let server = PipeServer::bind(session_id).await.unwrap();
    let handle = tokio::spawn(async move {
        let _ = server.serve(rx, handler, queries).await;
    });
    (tx, handle)
}

async fn recv(client: &mut PipeClient) -> ServerMessage {
    tokio::time::timeout(TIMEOUT, client.recv())
        .await
        .expect("тайм-аут приёма")
        .expect("ошибка приёма")
}

/// 1) hello → welcome с seq и снимком.
#[tokio::test]
async fn hello_returns_welcome_with_snapshot() {
    let (_tx, _h) = setup(900001, json!({"seq": 7, "session": "stopped"})).await;
    let mut client = PipeClient::connect(900001, TIMEOUT).await.unwrap();
    client.send_hello("BypassTrayUI", "0.1.0").await.unwrap();
    match recv(&mut client).await {
        ServerMessage::Welcome { seq, snapshot } => {
            assert_eq!(seq, 7);
            assert_eq!(snapshot["session"], "stopped");
        }
        other => panic!("ожидался welcome, получен {other:?}"),
    }
}

/// 2) Изменение снимка → push snapshot клиенту.
#[tokio::test]
async fn snapshot_pushed_on_change() {
    let (tx, _h) = setup(900002, json!({"seq": 1})).await;
    let mut client = PipeClient::connect(900002, TIMEOUT).await.unwrap();
    client.send_hello("BypassTrayUI", "0.1.0").await.unwrap();
    assert!(matches!(
        recv(&mut client).await,
        ServerMessage::Welcome { .. }
    ));
    tx.send(json!({"seq": 2, "session": "running"})).unwrap();
    match recv(&mut client).await {
        ServerMessage::Snapshot { seq, snapshot } => {
            assert_eq!(seq, 2);
            assert_eq!(snapshot["session"], "running");
        }
        other => panic!("ожидался snapshot, получен {other:?}"),
    }
}

/// 3) intent → ack через обработчик (id сохраняется, итог — Applied).
#[tokio::test]
async fn intent_acked_via_handler() {
    let (_tx, _h) = setup(900003, json!({"seq": 0})).await;
    let mut client = PipeClient::connect(900003, TIMEOUT).await.unwrap();
    client.send_intent("op-1", &Intent::Refresh).await.unwrap();
    match recv(&mut client).await {
        ServerMessage::Ack { id, result } => {
            assert_eq!(id, "op-1");
            assert_eq!(result, Outcome::Applied { value: json!({}) });
        }
        other => panic!("ожидался ack, получен {other:?}"),
    }
}

/// 4) Неизвестный type → error UNSUPPORTED, соединение живо.
#[tokio::test]
async fn unknown_type_errors_and_keeps_connection() {
    let (_tx, _h) = setup(900004, json!({"seq": 0})).await;
    let mut client = PipeClient::connect(900004, TIMEOUT).await.unwrap();
    client
        .send_bytes(b"{\"v\":1,\"type\":\"bogus\"}\n")
        .await
        .unwrap();
    match recv(&mut client).await {
        ServerMessage::Error { code, .. } => assert_eq!(code, "UNSUPPORTED"),
        other => panic!("ожидался error, получен {other:?}"),
    }
    client.send_hello("BypassTrayUI", "0.1.0").await.unwrap();
    assert!(matches!(
        recv(&mut client).await,
        ServerMessage::Welcome { .. }
    ));
}

/// 5) Несовпадающая v → error UNSUPPORTED + закрытие соединения.
#[tokio::test]
async fn bad_version_errors_and_closes() {
    let (_tx, _h) = setup(900005, json!({"seq": 0})).await;
    let mut client = PipeClient::connect(900005, TIMEOUT).await.unwrap();
    client
        .send_bytes(b"{\"v\":2,\"type\":\"hello\"}\n")
        .await
        .unwrap();
    match recv(&mut client).await {
        ServerMessage::Error { code, .. } => assert_eq!(code, "UNSUPPORTED"),
        other => panic!("ожидался error, получен {other:?}"),
    }
    let closed = tokio::time::timeout(TIMEOUT, client.recv()).await;
    assert!(matches!(
        closed,
        Ok(Err(ipc_bridge::bridge::PipeError::Closed))
    ));
}

/// 6) Строка >1 МиБ → разрыв клиента; сервер жив и принимает нового.
#[tokio::test]
async fn oversized_line_disconnects_server_stays_alive() {
    let (_tx, _h) = setup(900006, json!({"seq": 0})).await;
    let mut first = PipeClient::connect(900006, TIMEOUT).await.unwrap();
    let huge = vec![b'a'; ipc_bridge::protocol::MAX_LINE_BYTES + 1];
    let _ = first.send_bytes(&huge).await; // сервер разорвёт запись — не важно.
    let mut second = PipeClient::connect(900006, TIMEOUT).await.unwrap();
    second.send_hello("BypassTrayUI", "0.1.0").await.unwrap();
    assert!(matches!(
        recv(&mut second).await,
        ServerMessage::Welcome { .. }
    ));
}

/// 7) Два клиента одновременно: оба получают welcome и снимки.
#[tokio::test]
async fn two_clients_concurrently() {
    let (tx, _h) = setup(900007, json!({"seq": 1})).await;
    let mut first = PipeClient::connect(900007, TIMEOUT).await.unwrap();
    let mut second = PipeClient::connect(900007, TIMEOUT).await.unwrap();
    first.send_hello("BypassTrayUI", "0.1.0").await.unwrap();
    second.send_hello("BypassTrayUI", "0.1.0").await.unwrap();
    assert!(matches!(
        recv(&mut first).await,
        ServerMessage::Welcome { .. }
    ));
    assert!(matches!(
        recv(&mut second).await,
        ServerMessage::Welcome { .. }
    ));
    tx.send(json!({"seq": 2})).unwrap();
    for client in [&mut first, &mut second] {
        match recv(client).await {
            ServerMessage::Snapshot { seq, .. } => assert_eq!(seq, 2),
            other => panic!("ожидался snapshot, получен {other:?}"),
        }
    }
}

/// 8) Разрыв клиента → сервер жив, принимает нового.
#[tokio::test]
async fn client_disconnect_keeps_server_accepting() {
    let (_tx, _h) = setup(900008, json!({"seq": 0})).await;
    let first = PipeClient::connect(900008, TIMEOUT).await.unwrap();
    let mut first = first;
    first.send_hello("BypassTrayUI", "0.1.0").await.unwrap();
    assert!(matches!(
        recv(&mut first).await,
        ServerMessage::Welcome { .. }
    ));
    drop(first);
    let mut second = PipeClient::connect(900008, TIMEOUT).await.unwrap();
    second.send_hello("BypassTrayUI", "0.1.0").await.unwrap();
    assert!(matches!(
        recv(&mut second).await,
        ServerMessage::Welcome { .. }
    ));
}

/// 9) Битый JSON → error PROTOCOL, соединение живо (forward-compat).
#[tokio::test]
async fn malformed_json_errors_and_keeps_connection() {
    let (_tx, _h) = setup(900009, json!({"seq": 0})).await;
    let mut client = PipeClient::connect(900009, TIMEOUT).await.unwrap();
    client.send_bytes(b"{broken\n").await.unwrap();
    match recv(&mut client).await {
        ServerMessage::Error { code, .. } => assert_eq!(code, "PROTOCOL"),
        other => panic!("ожидался error, получен {other:?}"),
    }
    client.send_hello("BypassTrayUI", "0.1.0").await.unwrap();
    assert!(matches!(
        recv(&mut client).await,
        ServerMessage::Welcome { .. }
    ));
}

/// 10) intent с Call (ТЗ R5) разбирается, обработчик получает метод; ack несёт value.
#[tokio::test]
async fn call_intent_acked_with_value() {
    let echo_handler: IntentHandler = Arc::new(|intent: Intent| {
        Box::pin(async move {
            match intent {
                Intent::Call { method, params, .. } => Outcome::Applied {
                    value: json!({"method": method, "params": params}),
                },
                _ => Outcome::Busy,
            }
        })
    });
    let (_tx, _h) =
        setup_with_handlers(900010, json!({"seq": 0}), echo_handler, query_handler()).await;
    let mut client = PipeClient::connect(900010, TIMEOUT).await.unwrap();
    client
        .send_intent(
            "op-c1",
            &Intent::Call {
                operation_id: "op-c1".to_string(),
                method: "profiles.list".to_string(),
                params: json!({"x": 1}),
                expected_config_rev: None,
            },
        )
        .await
        .unwrap();
    match recv(&mut client).await {
        ServerMessage::Ack { id, result } => {
            assert_eq!(id, "op-c1");
            assert_eq!(
                result,
                Outcome::Applied {
                    value: json!({"method": "profiles.list", "params": {"x": 1}})
                }
            );
        }
        other => panic!("ожидался ack, получен {other:?}"),
    }
}

/// 11) Outcome::Denied сериализуется в ack с стабильным кодом причины.
#[tokio::test]
async fn denied_outcome_serialized_in_ack() {
    let deny_handler: IntentHandler = Arc::new(|_intent: Intent| {
        Box::pin(async move {
            Outcome::Denied {
                reason: "method_not_allowed".to_string(),
            }
        })
    });
    let (_tx, _h) =
        setup_with_handlers(900011, json!({"seq": 0}), deny_handler, query_handler()).await;
    let mut client = PipeClient::connect(900011, TIMEOUT).await.unwrap();
    client
        .send_intent(
            "op-c2",
            &Intent::Call {
                operation_id: "op-c2".to_string(),
                method: "bogus.method".to_string(),
                params: Value::Null,
                expected_config_rev: None,
            },
        )
        .await
        .unwrap();
    match recv(&mut client).await {
        ServerMessage::Ack { id, result } => {
            assert_eq!(id, "op-c2");
            assert_eq!(
                result,
                Outcome::Denied {
                    reason: "method_not_allowed".to_string()
                }
            );
        }
        other => panic!("ожидался ack, получен {other:?}"),
    }
}

/// 12) query (ТЗ R7) → query_result через обработчик чтения: id сохраняется,
/// итог — Ok со значением метода.
#[tokio::test]
async fn query_acked_via_handler() {
    let (_tx, _h) = setup(900012, json!({"seq": 0})).await;
    let mut client = PipeClient::connect(900012, TIMEOUT).await.unwrap();
    client.send_hello("BypassTrayUI", "0.1.0").await.unwrap();
    assert!(matches!(
        recv(&mut client).await,
        ServerMessage::Welcome { .. }
    ));
    client
        .send_query("q-1", "profiles.list", &json!({"x": 1}))
        .await
        .unwrap();
    match recv(&mut client).await {
        ServerMessage::QueryResult { id, result } => {
            assert_eq!(id, "q-1");
            assert_eq!(
                result,
                QueryOutcome::Ok {
                    value: json!({"profiles": []})
                }
            );
        }
        other => panic!("ожидался query_result, получен {other:?}"),
    }
}

/// 13) query неизвестного метода → Denied("method_not_allowed"); соединение живо.
#[tokio::test]
async fn query_unknown_method_denied_and_connection_alive() {
    let (_tx, _h) = setup(900013, json!({"seq": 0})).await;
    let mut client = PipeClient::connect(900013, TIMEOUT).await.unwrap();
    client.send_hello("BypassTrayUI", "0.1.0").await.unwrap();
    assert!(matches!(
        recv(&mut client).await,
        ServerMessage::Welcome { .. }
    ));
    client
        .send_query("q-2", "events.subscribe", &Value::Null)
        .await
        .unwrap();
    match recv(&mut client).await {
        ServerMessage::QueryResult { id, result } => {
            assert_eq!(id, "q-2");
            assert_eq!(
                result,
                QueryOutcome::Denied {
                    reason: "method_not_allowed".to_string()
                }
            );
        }
        other => panic!("ожидался query_result, получен {other:?}"),
    }
    // Соединение живо: следующий query отвечает.
    client
        .send_query("q-3", "profiles.list", &Value::Null)
        .await
        .unwrap();
    match recv(&mut client).await {
        ServerMessage::QueryResult { id, .. } => assert_eq!(id, "q-3"),
        other => panic!("ожидался query_result, получен {other:?}"),
    }
}
