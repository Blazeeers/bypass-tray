//! Модель JSON-RPC 2.0: запрос, ответ, уведомление, тело ошибки.
//!
//! Проводной формат — компактный JSON с полем `"jsonrpc": "2.0"`.
//! Неизвестный код ошибки сохраняется как число (`ErrorCode::Unknown`) + текст в `message`.

use serde::de::{MapAccess, Visitor};
use serde::ser::SerializeMap;
use serde::{Deserialize, Deserializer, Serialize, Serializer};
use serde_json::Value;

/// Стандартные коды JSON-RPC 2.0.
pub const CODE_PARSE_ERROR: i64 = -32700;
pub const CODE_INVALID_REQUEST: i64 = -32600;
pub const CODE_METHOD_NOT_FOUND: i64 = -32601;
pub const CODE_INVALID_PARAMS: i64 = -32602;
pub const CODE_INTERNAL_ERROR: i64 = -32603;

/// Стабильные коды ядра (docs/api.md, раздел «Коды ошибок»).
pub const CODE_API_INCOMPATIBLE: i64 = -32001;
pub const CODE_BUSY: i64 = -32002;
pub const CODE_STALE_REVISION: i64 = -32003;
pub const CODE_PERMISSION_DENIED: i64 = -32004;
pub const CODE_RESYNC_REQUIRED: i64 = -32005;
pub const CODE_OPERATION_CONFLICT: i64 = -32006;
pub const CODE_OUTCOME_UNKNOWN: i64 = -32007;
pub const CODE_UPDATE_IN_PROGRESS: i64 = -32008;
pub const CODE_DATA_INCOMPATIBLE: i64 = -32009;
pub const CODE_VERIFY_FAILED: i64 = -32010;
pub const CODE_FEATURE_UNAVAILABLE: i64 = -32011;
pub const CODE_RESPONSE_TOO_LARGE: i64 = -32012;

/// Код ошибки: известные имена из контракта, неизвестный код — как число.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum ErrorCode {
    ParseError,
    InvalidRequest,
    MethodNotFound,
    InvalidParams,
    InternalError,
    ApiIncompatible,
    Busy,
    StaleRevision,
    PermissionDenied,
    ResyncRequired,
    OperationConflict,
    OutcomeUnknown,
    UpdateInProgress,
    DataIncompatible,
    VerifyFailed,
    FeatureUnavailable,
    ResponseTooLarge,
    Unknown(i64),
}

impl ErrorCode {
    pub fn from_code(code: i64) -> Self {
        match code {
            CODE_PARSE_ERROR => Self::ParseError,
            CODE_INVALID_REQUEST => Self::InvalidRequest,
            CODE_METHOD_NOT_FOUND => Self::MethodNotFound,
            CODE_INVALID_PARAMS => Self::InvalidParams,
            CODE_INTERNAL_ERROR => Self::InternalError,
            CODE_API_INCOMPATIBLE => Self::ApiIncompatible,
            CODE_BUSY => Self::Busy,
            CODE_STALE_REVISION => Self::StaleRevision,
            CODE_PERMISSION_DENIED => Self::PermissionDenied,
            CODE_RESYNC_REQUIRED => Self::ResyncRequired,
            CODE_OPERATION_CONFLICT => Self::OperationConflict,
            CODE_OUTCOME_UNKNOWN => Self::OutcomeUnknown,
            CODE_UPDATE_IN_PROGRESS => Self::UpdateInProgress,
            CODE_DATA_INCOMPATIBLE => Self::DataIncompatible,
            CODE_VERIFY_FAILED => Self::VerifyFailed,
            CODE_FEATURE_UNAVAILABLE => Self::FeatureUnavailable,
            CODE_RESPONSE_TOO_LARGE => Self::ResponseTooLarge,
            other => Self::Unknown(other),
        }
    }

    pub fn as_code(self) -> i64 {
        match self {
            Self::ParseError => CODE_PARSE_ERROR,
            Self::InvalidRequest => CODE_INVALID_REQUEST,
            Self::MethodNotFound => CODE_METHOD_NOT_FOUND,
            Self::InvalidParams => CODE_INVALID_PARAMS,
            Self::InternalError => CODE_INTERNAL_ERROR,
            Self::ApiIncompatible => CODE_API_INCOMPATIBLE,
            Self::Busy => CODE_BUSY,
            Self::StaleRevision => CODE_STALE_REVISION,
            Self::PermissionDenied => CODE_PERMISSION_DENIED,
            Self::ResyncRequired => CODE_RESYNC_REQUIRED,
            Self::OperationConflict => CODE_OPERATION_CONFLICT,
            Self::OutcomeUnknown => CODE_OUTCOME_UNKNOWN,
            Self::UpdateInProgress => CODE_UPDATE_IN_PROGRESS,
            Self::DataIncompatible => CODE_DATA_INCOMPATIBLE,
            Self::VerifyFailed => CODE_VERIFY_FAILED,
            Self::FeatureUnavailable => CODE_FEATURE_UNAVAILABLE,
            Self::ResponseTooLarge => CODE_RESPONSE_TOO_LARGE,
            Self::Unknown(code) => code,
        }
    }

    /// Стабильное имя причины (как в `error.data.kind` контракта).
    pub fn name(self) -> &'static str {
        match self {
            Self::ParseError => "PARSE_ERROR",
            Self::InvalidRequest => "INVALID_REQUEST",
            Self::MethodNotFound => "METHOD_NOT_FOUND",
            Self::InvalidParams => "INVALID_PARAMS",
            Self::InternalError => "INTERNAL_ERROR",
            Self::ApiIncompatible => "API_INCOMPATIBLE",
            Self::Busy => "BUSY",
            Self::StaleRevision => "STALE_REVISION",
            Self::PermissionDenied => "PERMISSION_DENIED",
            Self::ResyncRequired => "RESYNC_REQUIRED",
            Self::OperationConflict => "OPERATION_CONFLICT",
            Self::OutcomeUnknown => "OUTCOME_UNKNOWN",
            Self::UpdateInProgress => "UPDATE_IN_PROGRESS",
            Self::DataIncompatible => "DATA_INCOMPATIBLE",
            Self::VerifyFailed => "VERIFY_FAILED",
            Self::FeatureUnavailable => "FEATURE_UNAVAILABLE",
            Self::ResponseTooLarge => "RESPONSE_TOO_LARGE",
            Self::Unknown(_) => "UNKNOWN",
        }
    }
}

impl From<i64> for ErrorCode {
    fn from(code: i64) -> Self {
        Self::from_code(code)
    }
}

/// Запрос: id + method + необязательные params.
#[derive(Debug, Clone, PartialEq)]
pub struct Request {
    pub id: u64,
    pub method: String,
    pub params: Option<Value>,
}

impl Request {
    pub fn new(id: u64, method: impl Into<String>, params: Option<Value>) -> Self {
        Self {
            id,
            method: method.into(),
            params,
        }
    }
}

impl Serialize for Request {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        let mut map = serializer.serialize_map(Some(if self.params.is_some() { 4 } else { 3 }))?;
        map.serialize_entry("jsonrpc", "2.0")?;
        map.serialize_entry("id", &self.id)?;
        map.serialize_entry("method", &self.method)?;
        if let Some(params) = &self.params {
            map.serialize_entry("params", params)?;
        }
        map.end()
    }
}

impl<'de> Deserialize<'de> for Request {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct RequestVisitor;

        impl<'de> Visitor<'de> for RequestVisitor {
            type Value = Request;

            fn expecting(&self, formatter: &mut std::fmt::Formatter) -> std::fmt::Result {
                formatter.write_str("JSON-RPC запрос с полями id и method")
            }

            fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
                let mut id = None;
                let mut method = None;
                let mut params = None;
                while let Some(key) = map.next_key::<String>()? {
                    match key.as_str() {
                        "jsonrpc" => {
                            let _: String = map.next_value()?;
                        }
                        "id" => id = Some(map.next_value()?),
                        "method" => method = Some(map.next_value()?),
                        "params" => params = Some(map.next_value()?),
                        _ => {
                            let _: Value = map.next_value()?;
                        }
                    }
                }
                let id: u64 = id.ok_or_else(|| serde::de::Error::missing_field("id"))?;
                let method: String =
                    method.ok_or_else(|| serde::de::Error::missing_field("method"))?;
                Ok(Request { id, method, params })
            }
        }

        deserializer.deserialize_map(RequestVisitor)
    }
}

/// Уведомление (событие): method без id.
#[derive(Debug, Clone, PartialEq)]
pub struct Notification {
    pub method: String,
    pub params: Option<Value>,
}

impl Notification {
    pub fn new(method: impl Into<String>, params: Option<Value>) -> Self {
        Self {
            method: method.into(),
            params,
        }
    }
}

impl Serialize for Notification {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        let mut map = serializer.serialize_map(Some(if self.params.is_some() { 3 } else { 2 }))?;
        map.serialize_entry("jsonrpc", "2.0")?;
        map.serialize_entry("method", &self.method)?;
        if let Some(params) = &self.params {
            map.serialize_entry("params", params)?;
        }
        map.end()
    }
}

impl<'de> Deserialize<'de> for Notification {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct NotificationVisitor;

        impl<'de> Visitor<'de> for NotificationVisitor {
            type Value = Notification;

            fn expecting(&self, formatter: &mut std::fmt::Formatter) -> std::fmt::Result {
                formatter.write_str("JSON-RPC уведомление с полем method")
            }

            fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
                let mut method = None;
                let mut params = None;
                while let Some(key) = map.next_key::<String>()? {
                    match key.as_str() {
                        "jsonrpc" => {
                            let _: String = map.next_value()?;
                        }
                        "method" => method = Some(map.next_value()?),
                        "params" => params = Some(map.next_value()?),
                        _ => {
                            let _: Value = map.next_value()?;
                        }
                    }
                }
                let method: String =
                    method.ok_or_else(|| serde::de::Error::missing_field("method"))?;
                Ok(Notification { method, params })
            }
        }

        deserializer.deserialize_map(NotificationVisitor)
    }
}

/// Тело ошибки ядра: code + message + необязательные data.
#[derive(Debug, Clone, PartialEq)]
pub struct ErrorBody {
    pub code: i64,
    pub message: String,
    pub data: Option<Value>,
}

impl ErrorBody {
    pub fn new(code: i64, message: impl Into<String>) -> Self {
        Self {
            code,
            message: message.into(),
            data: None,
        }
    }

    pub fn error_code(&self) -> ErrorCode {
        ErrorCode::from_code(self.code)
    }
}

impl Serialize for ErrorBody {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        let mut map = serializer.serialize_map(Some(if self.data.is_some() { 3 } else { 2 }))?;
        map.serialize_entry("code", &self.code)?;
        map.serialize_entry("message", &self.message)?;
        if let Some(data) = &self.data {
            map.serialize_entry("data", data)?;
        }
        map.end()
    }
}

impl<'de> Deserialize<'de> for ErrorBody {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        #[derive(Deserialize)]
        struct Wire {
            code: i64,
            message: String,
            #[serde(default)]
            data: Option<Value>,
        }

        let wire = Wire::deserialize(deserializer)?;
        Ok(ErrorBody {
            code: wire.code,
            message: wire.message,
            data: wire.data,
        })
    }
}

/// Ответ: result либо error. id может отсутствовать (null) — например, при PARSE_ERROR.
#[derive(Debug, Clone, PartialEq)]
pub struct Response {
    pub id: Option<u64>,
    pub result: Option<Value>,
    pub error: Option<ErrorBody>,
}

impl Response {
    /// Мягкий разбор кадра-Value: чужие/битые формы дают None.
    pub fn from_value(value: &Value) -> Option<Self> {
        let id = match value.get("id") {
            Some(Value::Number(number)) => number.as_u64(),
            Some(Value::String(text)) => text.parse().ok(),
            _ => None,
        };
        let result = value.get("result").cloned();
        let error = value
            .get("error")
            .filter(|error| error.is_object())
            .and_then(|error| serde_json::from_value::<ErrorBody>(error.clone()).ok());
        if result.is_none() && error.is_none() {
            return None;
        }
        Some(Self { id, result, error })
    }
}

impl Serialize for Response {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        let mut map = serializer.serialize_map(Some(4))?;
        map.serialize_entry("jsonrpc", "2.0")?;
        match self.id {
            Some(id) => map.serialize_entry("id", &id)?,
            None => map.serialize_entry("id", &Value::Null)?,
        }
        if let Some(error) = &self.error {
            map.serialize_entry("error", error)?;
        } else {
            map.serialize_entry("result", self.result.as_ref().unwrap_or(&Value::Null))?;
        }
        map.end()
    }
}

impl<'de> Deserialize<'de> for Response {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        #[derive(Deserialize)]
        struct Wire {
            #[serde(default)]
            id: Option<u64>,
            #[serde(default)]
            result: Option<Value>,
            #[serde(default)]
            error: Option<ErrorBody>,
        }

        let wire = Wire::deserialize(deserializer)?;
        if wire.result.is_none() && wire.error.is_none() {
            return Err(serde::de::Error::custom(
                "ответ не содержит ни result, ни error",
            ));
        }
        Ok(Response {
            id: wire.id,
            result: wire.result,
            error: wire.error,
        })
    }
}

/// Кадры-помощники для тестов и клиентов: compact-сериализация Value.
pub fn value_to_frame_bytes(value: &Value) -> Vec<u8> {
    let mut bytes = serde_json::to_vec(value).expect("сериализация Value не падает");
    bytes.push(b'\n');
    bytes
}
