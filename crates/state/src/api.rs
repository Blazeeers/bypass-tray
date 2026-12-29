//! Граница ядра: трейт [`CoreApi`], ошибка вызова, событие, фабрика подключений.
//!
//! [`CoreApi`] реализуют [`LiveCoreApi`] (реальная сеть, фича `live`) и
//! `FakeCoreApi` (тесты и симуляция). [`ApiProvider`] создаёт новый экземпляр
//! ядра при переподключении — слой состояния хранит текущий и заменяет его.

use std::future::Future;
use std::time::Duration;

use serde_json::Value;
use tokio::sync::{mpsc, watch};

use crate::model::LinkState;

/// Ошибка вызова ядра (минимальный набор ТЗ R2).
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum CoreCallError {
    /// Нет ответа за отведённое время.
    Timeout,
    /// Соединение закрыто/обрывается во время вызова.
    Disconnected,
    /// Ошибка ядра из ответа: числовой код + сообщение.
    Rpc { code: i64, message: String },
    /// Нарушение протокола (кадры, лимиты, битый JSON).
    Protocol(String),
}

impl CoreCallError {
    /// Стабильный вид ошибки для [`crate::model::CoreViewError::kind`].
    pub fn kind(&self) -> &'static str {
        match self {
            Self::Timeout => "TIMEOUT",
            Self::Disconnected => "DISCONNECTED",
            Self::Rpc { code, .. } => protocol::ErrorCode::from_code(*code).name(),
            Self::Protocol(_) => "PROTOCOL",
        }
    }
}

impl std::fmt::Display for CoreCallError {
    fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::Timeout => write!(formatter, "тайм-аут ожидания ответа ядра"),
            Self::Disconnected => write!(formatter, "соединение с ядром закрыто"),
            Self::Rpc { code, message } => {
                write!(formatter, "ядро вернуло ошибку {code}: {message}")
            }
            Self::Protocol(reason) => write!(formatter, "нарушение протокола: {reason}"),
        }
    }
}

impl std::error::Error for CoreCallError {}

/// Событие ядра (contracts/ipc/v1/event.schema.json): кадр
/// `{"jsonrpc":"2.0","method":"event","params":{instance_id, seq, topic, ...}}`.
#[derive(Debug, Clone, PartialEq)]
pub struct Event {
    pub instance_id: String,
    pub seq: u64,
    pub topic: String,
    pub data: Option<Value>,
}

impl Event {
    /// Мягкий разбор кадра: чужие формы дают `None`.
    pub fn from_frame(frame: &Value) -> Option<Self> {
        let params = frame.get("params")?;
        Some(Self {
            instance_id: params.get("instance_id")?.as_str()?.to_string(),
            seq: params.get("seq")?.as_u64()?,
            topic: params.get("topic")?.as_str()?.to_string(),
            data: params.get("data").cloned(),
        })
    }
}

/// Граница ядра для тестов (FakeCoreApi) и трей-приложения (LiveCoreApi).
pub trait CoreApi: Send + Sync + 'static {
    /// Запрос к ядру с тайм-аутом.
    fn request(
        &self,
        method: &str,
        params: Value,
        timeout: Duration,
    ) -> impl Future<Output = Result<Value, CoreCallError>> + Send;

    /// Подписка на события ядра.
    fn subscribe_events(&self) -> mpsc::Receiver<Event>;

    /// Поколение соединения (растёт при каждом разрыве).
    fn generation(&self) -> u64;

    /// Наблюдение за доступностью ядра.
    fn connection_state(&self) -> watch::Receiver<LinkState>;
}

/// Фабрика подключений к ядру: [`CoreApi::connect`] создаёт новый экземпляр
/// при переподключении (одна операция подключения за раз — заботой слоя состояния).
pub trait ApiProvider: Send + Sync + 'static {
    type Api: CoreApi;

    fn connect(&self) -> impl Future<Output = Result<Self::Api, CoreCallError>> + Send;
}
