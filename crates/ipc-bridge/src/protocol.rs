//! Проводной протокол канала UI↔трей: кадры, намерения, итоги, сообщения.
//!
//! Кадр — одна JSON-строка UTF-8 + `\n` (фрейминг — в [`crate::bridge`]).
//! Поля `v` и `type` обязательны; неизвестные поля в известных объектах
//! игнорируются (forward-compat).

use serde::{Deserialize, Serialize};
use serde_json::{Value, json};

/// Поддерживаемая версия протокола (поле `v` кадров).
pub const PROTOCOL_VERSION: u32 = 1;

/// Максимальная длина строки-кадра в байтах; превышение → разрыв соединения.
pub const MAX_LINE_BYTES: usize = 1024 * 1024;

/// Максимум одновременно подключённых клиентов UI.
pub const MAX_CLIENTS: usize = 4;

/// Код ошибки «тип не поддерживается» (неизвестный `type`, несовпадающая `v`).
pub const ERROR_CODE_UNSUPPORTED: &str = "UNSUPPORTED";

/// Код ошибки «кадр не разобран» (битый JSON).
pub const ERROR_CODE_PROTOCOL: &str = "PROTOCOL";

/// Типизированное намерение: 1:1 с `state::Intent` (serde tag = имя варианта).
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(tag = "type")]
pub enum Intent {
    StartSession {
        operation_id: String,
    },
    StopSession {
        operation_id: String,
    },
    RestartSession {
        operation_id: String,
    },
    Refresh,
    ApplyProfile {
        operation_id: String,
        profile_id: String,
        expected_config_rev: u64,
    },
    RespondAction {
        operation_id: String,
        action: RespondAction,
        #[serde(default)]
        token: Option<String>,
        #[serde(default)]
        patch: Option<Value>,
        #[serde(default)]
        expected_config_rev: Option<u64>,
    },
    /// Обобщённый вызов метода ядра (ТЗ R5): метод проверяется по белому
    /// списку в слое состояния; протокол его только перевозит.
    Call {
        operation_id: String,
        method: String,
        #[serde(default)]
        params: Value,
        #[serde(default)]
        expected_config_rev: Option<u64>,
    },
}

/// Действие подтверждения `routing.respond` (значения контракта).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum RespondAction {
    AllowOnce,
    ChangeProfile,
    Ignore,
}

/// Максимальная длина `id` кадра `query` в байтах (строгое поле).
pub const MAX_QUERY_ID_BYTES: usize = 64;

/// Итог запроса чтения (ТЗ R7): зеркало `state::ReadOutcome`.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(tag = "type")]
pub enum QueryOutcome {
    /// Метод вернул значение.
    Ok { value: Value },
    /// Отклонено шлюзом: `reason` — стабильный код ("method_not_allowed",
    /// "invalid_params").
    Denied { reason: String },
    /// Ошибка ядра: `kind` ("timeout", "disconnected" или код RPC-ошибки)
    /// + текст (без секретов).
    Failed { kind: String, message: String },
}

/// Итог команды: зеркало `state::CommandOutcome`.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(tag = "type")]
pub enum Outcome {
    /// Ядро приняло команду (результат метода).
    Applied { value: Value },
    /// Команда того же вида уже в переходе: отклонено локально.
    Busy,
    /// STALE_REVISION: состояние перечитано, отдана текущая ревизия.
    StaleRevision {
        #[serde(default)]
        config_rev: Option<u64>,
    },
    /// Тайм-аут/OUTCOME_UNKNOWN/обрыв: сверка выполнена, `reconciled` — состояние сеанса.
    OutcomeUnknown { reconciled: String },
    /// Иная ошибка ядра: стабильный вид + текст (без секретов).
    Failed { kind: String, message: String },
    /// Отклонено шлюзом (ТЗ R5): метод не в белом списке или параметры
    /// неверны; `reason` — стабильный код ("method_not_allowed",
    /// "invalid_params", "operation_id_required").
    Denied { reason: String },
}

/// Сообщение сервера UI (welcome/snapshot/ack/query_result/error).
#[derive(Debug, Clone, PartialEq)]
pub enum ServerMessage {
    Welcome { seq: u64, snapshot: Value },
    Snapshot { seq: u64, snapshot: Value },
    Ack { id: String, result: Outcome },
    QueryResult { id: String, result: QueryOutcome },
    Error { code: String, message: String },
}

impl ServerMessage {
    /// Кадр одной строкой (без `\n`).
    pub fn to_frame(&self) -> String {
        let value = match self {
            Self::Welcome { seq, snapshot } => json!({
                "v": PROTOCOL_VERSION,
                "type": "welcome",
                "seq": seq,
                "snapshot": snapshot,
            }),
            Self::Snapshot { seq, snapshot } => json!({
                "v": PROTOCOL_VERSION,
                "type": "snapshot",
                "seq": seq,
                "snapshot": snapshot,
            }),
            Self::Ack { id, result } => json!({
                "v": PROTOCOL_VERSION,
                "type": "ack",
                "id": id,
                "result": serde_json::to_value(result).unwrap_or(Value::Null),
            }),
            Self::QueryResult { id, result } => json!({
                "v": PROTOCOL_VERSION,
                "type": "query_result",
                "id": id,
                "result": serde_json::to_value(result).unwrap_or(Value::Null),
            }),
            Self::Error { code, message } => json!({
                "v": PROTOCOL_VERSION,
                "type": "error",
                "code": code,
                "message": message,
            }),
        };
        value.to_string()
    }

    /// Мягкий разбор кадра сервера: чужие формы дают `None`.
    pub fn from_value(value: &Value) -> Option<Self> {
        match value.get("type")?.as_str()? {
            "welcome" | "snapshot" => {
                let seq = value.get("seq")?.as_u64()?;
                let snapshot = value.get("snapshot")?.clone();
                Some(if value["type"] == "welcome" {
                    Self::Welcome { seq, snapshot }
                } else {
                    Self::Snapshot { seq, snapshot }
                })
            }
            "ack" => {
                let id = value.get("id")?.as_str()?.to_string();
                let result = serde_json::from_value(value.get("result")?.clone()).ok()?;
                Some(Self::Ack { id, result })
            }
            "query_result" => {
                let id = value.get("id")?.as_str()?.to_string();
                let result = serde_json::from_value(value.get("result")?.clone()).ok()?;
                Some(Self::QueryResult { id, result })
            }
            "error" => {
                let code = value.get("code")?.as_str()?.to_string();
                let message = value.get("message")?.as_str()?.to_string();
                Some(Self::Error { code, message })
            }
            _ => None,
        }
    }
}

/// Кадр клиента: приветствие, намерение или запрос чтения (ТЗ R7).
#[derive(Debug, Clone, PartialEq)]
pub enum FrameKind {
    Hello {
        client: String,
        version: String,
    },
    Intent {
        id: String,
        intent: Intent,
    },
    Query {
        id: String,
        method: String,
        params: Value,
    },
}

/// Причина отклонения кадра клиента.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum FrameError {
    /// Битый JSON или отсутствующие обязательные поля.
    Malformed,
    /// Поле `v` не совпадает с [`PROTOCOL_VERSION`] (соединение закрывается).
    UnsupportedVersion,
    /// Неизвестный `type`.
    UnknownType,
}

impl FrameError {
    /// Код ошибки для ответа клиенту.
    pub fn code(&self) -> &'static str {
        match self {
            Self::Malformed => ERROR_CODE_PROTOCOL,
            Self::UnsupportedVersion | Self::UnknownType => ERROR_CODE_UNSUPPORTED,
        }
    }

    /// Текст ошибки (без содержимого кадра).
    pub fn message(&self) -> String {
        match self {
            Self::Malformed => "кадр не разобран: некорректный JSON или поля".to_string(),
            Self::UnsupportedVersion => {
                format!("несовпадающая версия протокола: поддерживается v{PROTOCOL_VERSION}")
            }
            Self::UnknownType => "неизвестный тип кадра".to_string(),
        }
    }
}

/// Разбор кадра клиента из JSON-значения.
pub fn parse_client_frame(value: &Value) -> Result<FrameKind, FrameError> {
    let version = value.get("v").and_then(Value::as_u64);
    if version != Some(u64::from(PROTOCOL_VERSION)) {
        return Err(FrameError::UnsupportedVersion);
    }
    let kind = value
        .get("type")
        .and_then(Value::as_str)
        .ok_or(FrameError::Malformed)?;
    match kind {
        "hello" => {
            let client = value
                .get("client")
                .and_then(Value::as_str)
                .unwrap_or_default()
                .to_string();
            let version = value
                .get("version")
                .and_then(Value::as_str)
                .unwrap_or_default()
                .to_string();
            Ok(FrameKind::Hello { client, version })
        }
        "intent" => {
            let id = value
                .get("id")
                .and_then(Value::as_str)
                .unwrap_or_default()
                .to_string();
            let intent =
                serde_json::from_value(value.get("intent").cloned().unwrap_or(Value::Null))
                    .map_err(|_| FrameError::Malformed)?;
            Ok(FrameKind::Intent { id, intent })
        }
        "query" => {
            // Строгий `id`: непустая строка ≤ MAX_QUERY_ID_BYTES байт.
            let id = value
                .get("id")
                .and_then(Value::as_str)
                .filter(|id| !id.is_empty() && id.len() <= MAX_QUERY_ID_BYTES)
                .ok_or(FrameError::Malformed)?
                .to_string();
            let method = value
                .get("method")
                .and_then(Value::as_str)
                .ok_or(FrameError::Malformed)?
                .to_string();
            // `params` по умолчанию Null (может отсутствовать); белый список —
            // забота слоя состояния, протокол перевозит как есть.
            let params = value.get("params").cloned().unwrap_or(Value::Null);
            Ok(FrameKind::Query { id, method, params })
        }
        _ => Err(FrameError::UnknownType),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn intent_roundtrip_matches_state_variant_names() {
        let intent = Intent::ApplyProfile {
            operation_id: "op-1".into(),
            profile_id: "default".into(),
            expected_config_rev: 5,
        };
        let value = serde_json::to_value(&intent).unwrap();
        assert_eq!(value["type"], "ApplyProfile");
        assert_eq!(value["operation_id"], "op-1");
        let back: Intent = serde_json::from_value(value).unwrap();
        assert_eq!(back, intent);
    }

    #[test]
    fn intent_unknown_fields_ignored() {
        let value = json!({
            "type": "StartSession",
            "operation_id": "op-2",
            "future_field": {"x": 1},
        });
        let intent: Intent = serde_json::from_value(value).unwrap();
        assert_eq!(
            intent,
            Intent::StartSession {
                operation_id: "op-2".into()
            }
        );
    }

    #[test]
    fn server_message_frames_carry_version() {
        let frame = ServerMessage::Error {
            code: ERROR_CODE_UNSUPPORTED.to_string(),
            message: "тест".into(),
        }
        .to_frame();
        let value: Value = serde_json::from_str(&frame).unwrap();
        assert_eq!(value["v"], PROTOCOL_VERSION);
        assert_eq!(value["type"], "error");
    }

    #[test]
    fn server_message_parse_roundtrip() {
        let message = ServerMessage::Ack {
            id: "op-3".into(),
            result: Outcome::Busy,
        };
        let parsed =
            ServerMessage::from_value(&serde_json::from_str::<Value>(&message.to_frame()).unwrap())
                .unwrap();
        assert_eq!(parsed, message);
    }

    #[test]
    fn intent_call_roundtrip() {
        let intent = Intent::Call {
            operation_id: "op-1".into(),
            method: "profiles.list".into(),
            params: json!({"x": 1}),
            expected_config_rev: Some(5),
        };
        let value = serde_json::to_value(&intent).unwrap();
        assert_eq!(value["type"], "Call");
        assert_eq!(value["method"], "profiles.list");
        let back: Intent = serde_json::from_value(value).unwrap();
        assert_eq!(back, intent);
    }

    #[test]
    fn intent_call_defaults_params_and_rev() {
        let value = json!({
            "type": "Call",
            "operation_id": "op-2",
            "method": "state.get",
        });
        let intent: Intent = serde_json::from_value(value).unwrap();
        assert_eq!(
            intent,
            Intent::Call {
                operation_id: "op-2".into(),
                method: "state.get".into(),
                params: Value::Null,
                expected_config_rev: None,
            }
        );
    }

    #[test]
    fn intent_call_unknown_method_string_carried_verbatim() {
        // Белый список — забота слоя состояния; протокол перевозит строку как есть.
        let intent = Intent::Call {
            operation_id: "op-3".into(),
            method: "bogus.method".into(),
            params: json!({}),
            expected_config_rev: None,
        };
        let back: Intent = serde_json::from_value(serde_json::to_value(&intent).unwrap()).unwrap();
        assert_eq!(back, intent);
    }

    #[test]
    fn outcome_denied_serializes_with_reason() {
        let outcome = Outcome::Denied {
            reason: "method_not_allowed".into(),
        };
        let value = serde_json::to_value(&outcome).unwrap();
        assert_eq!(value["type"], "Denied");
        assert_eq!(value["reason"], "method_not_allowed");
        // Кадр ack с Denied разбирается обратно.
        let message = ServerMessage::Ack {
            id: "op-4".into(),
            result: outcome,
        };
        let parsed =
            ServerMessage::from_value(&serde_json::from_str::<Value>(&message.to_frame()).unwrap())
                .unwrap();
        assert_eq!(parsed, message);
    }

    #[test]
    fn client_frame_parse() {
        let value = json!({"v": 1, "type": "hello", "client": "BypassTrayUI", "version": "0.1.0"});
        assert!(matches!(
            parse_client_frame(&value),
            Ok(FrameKind::Hello { client, .. }) if client == "BypassTrayUI"
        ));
        let value = json!({"v": 2, "type": "hello"});
        assert_eq!(
            parse_client_frame(&value),
            Err(FrameError::UnsupportedVersion)
        );
        let value = json!({"v": 1, "type": "bogus"});
        assert_eq!(parse_client_frame(&value), Err(FrameError::UnknownType));
        let value = json!({"v": 1});
        assert_eq!(parse_client_frame(&value), Err(FrameError::Malformed));
    }
}
