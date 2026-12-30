//! Тесты канала чтения (ТЗ R7): разбор кадра `query`, кадры `query_result`,
//! строгий `id`. Без именованных каналов — только разбор/сборка значений.

use ipc_bridge::protocol::{
    FrameError, FrameKind, MAX_QUERY_ID_BYTES, QueryOutcome, ServerMessage, parse_client_frame,
};
use serde_json::{Value, json};

/// 1) Roundtrip query → FrameKind::Query и query_result → ServerMessage.
#[test]
fn query_frame_roundtrip() {
    let frame = json!({
        "v": 1,
        "type": "query",
        "id": "q-1",
        "method": "profiles.list",
        "params": {"x": 1},
    });
    assert_eq!(
        parse_client_frame(&frame),
        Ok(FrameKind::Query {
            id: "q-1".to_string(),
            method: "profiles.list".to_string(),
            params: json!({"x": 1}),
        })
    );

    let message = ServerMessage::QueryResult {
        id: "q-1".to_string(),
        result: QueryOutcome::Ok {
            value: json!({"profiles": []}),
        },
    };
    let parsed =
        ServerMessage::from_value(&serde_json::from_str::<Value>(&message.to_frame()).unwrap())
            .unwrap();
    assert_eq!(parsed, message);
    let value: Value = serde_json::from_str(&message.to_frame()).unwrap();
    assert_eq!(value["v"], ipc_bridge::protocol::PROTOCOL_VERSION);
    assert_eq!(value["type"], "query_result");
    assert_eq!(value["id"], "q-1");
    assert_eq!(value["result"]["type"], "Ok");
}

/// 2) `params` может отсутствовать — по умолчанию Null.
#[test]
fn query_params_default_to_null() {
    let frame = json!({"v": 1, "type": "query", "id": "q-2", "method": "routing.state"});
    assert_eq!(
        parse_client_frame(&frame),
        Ok(FrameKind::Query {
            id: "q-2".to_string(),
            method: "routing.state".to_string(),
            params: Value::Null,
        })
    );
}

/// 3) Пустой/отсутствующий/слишком длинный `id` → ошибка протокола.
#[test]
fn query_id_strict() {
    let empty = json!({"v": 1, "type": "query", "id": "", "method": "state.get"});
    assert_eq!(parse_client_frame(&empty), Err(FrameError::Malformed));
    let missing = json!({"v": 1, "type": "query", "method": "state.get"});
    assert_eq!(parse_client_frame(&missing), Err(FrameError::Malformed));
    let not_string = json!({"v": 1, "type": "query", "id": 5, "method": "state.get"});
    assert_eq!(parse_client_frame(&not_string), Err(FrameError::Malformed));
    let long_id = "x".repeat(MAX_QUERY_ID_BYTES + 1);
    let too_long = json!({"v": 1, "type": "query", "id": long_id, "method": "state.get"});
    assert_eq!(parse_client_frame(&too_long), Err(FrameError::Malformed));
    // Ровно лимит — допустимо.
    let exact = "x".repeat(MAX_QUERY_ID_BYTES);
    let frame = json!({"v": 1, "type": "query", "id": exact, "method": "state.get"});
    assert!(matches!(
        parse_client_frame(&frame),
        Ok(FrameKind::Query { .. })
    ));
    // Без метода кадр не разобран.
    let no_method = json!({"v": 1, "type": "query", "id": "q-3"});
    assert_eq!(parse_client_frame(&no_method), Err(FrameError::Malformed));
}

/// 4) Лишние поля в кадре query игнорируются (forward-compat).
#[test]
fn query_unknown_fields_ignored() {
    let frame = json!({
        "v": 1,
        "type": "query",
        "id": "q-4",
        "method": "settings.get",
        "params": null,
        "future_field": {"x": 1},
        "expected_config_rev": 5,
    });
    assert_eq!(
        parse_client_frame(&frame),
        Ok(FrameKind::Query {
            id: "q-4".to_string(),
            method: "settings.get".to_string(),
            params: Value::Null,
        })
    );
}

/// 5) query_result с Denied и Failed разбирается обратно.
#[test]
fn query_result_denied_and_failed_parse() {
    let denied = ServerMessage::QueryResult {
        id: "q-5".into(),
        result: QueryOutcome::Denied {
            reason: "method_not_allowed".into(),
        },
    };
    let parsed =
        ServerMessage::from_value(&serde_json::from_str::<Value>(&denied.to_frame()).unwrap())
            .unwrap();
    assert_eq!(parsed, denied);

    let failed = ServerMessage::QueryResult {
        id: "q-6".into(),
        result: QueryOutcome::Failed {
            kind: "timeout".into(),
            message: "тайм-аут ожидания ответа ядра".into(),
        },
    };
    let parsed =
        ServerMessage::from_value(&serde_json::from_str::<Value>(&failed.to_frame()).unwrap())
            .unwrap();
    assert_eq!(parsed, failed);
    let value: Value = serde_json::from_str(&failed.to_frame()).unwrap();
    assert_eq!(value["result"]["type"], "Failed");
    assert_eq!(value["result"]["kind"], "timeout");
}
