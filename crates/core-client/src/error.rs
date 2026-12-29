//! Ошибки вызова ядра.

use std::fmt;

use serde_json::Value;

/// Ошибка запроса к ядру.
#[derive(Debug, Clone, PartialEq)]
pub enum RpcError {
    /// Нет ответа за отведённое время.
    Timeout,
    /// Вызов отменён токеном отмены.
    Cancelled,
    /// Ядро закрыло соединение (все ожидающие запросы завершаются этой ошибкой).
    ConnectionClosed(String),
    /// Превышен локальный лимит одновременных запросов на соединение.
    TooManyPending { limit: usize },
    /// Ошибка транспорта (подключение, отправка).
    Transport(String),
    /// Нарушение протокола кадров (лимит 1 МиБ, глубина, битый JSON).
    Protocol(String),
    /// Ошибка ядра из ответа: code + message + data (стабильная причина в data.kind).
    Core {
        code: i64,
        message: String,
        data: Option<Value>,
    },
}

impl RpcError {
    /// Числовой код ошибки ядра (для [`RpcError::Core`]).
    pub fn code(&self) -> Option<i64> {
        match self {
            Self::Core { code, .. } => Some(*code),
            _ => None,
        }
    }

    /// Стабильная причина из `data.kind` (для [`RpcError::Core`]).
    pub fn kind(&self) -> Option<&str> {
        match self {
            Self::Core {
                data: Some(data), ..
            } => data.get("kind").and_then(|kind| kind.as_str()),
            _ => None,
        }
    }
}

impl fmt::Display for RpcError {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::Timeout => write!(formatter, "тайм-аут ожидания ответа ядра"),
            Self::Cancelled => write!(formatter, "вызов отменён"),
            Self::ConnectionClosed(reason) => {
                write!(formatter, "соединение с ядром закрыто: {reason}")
            }
            Self::TooManyPending { limit } => write!(
                formatter,
                "превышен лимит {limit} одновременных запросов на соединение"
            ),
            Self::Transport(reason) => write!(formatter, "ошибка транспорта: {reason}"),
            Self::Protocol(reason) => write!(formatter, "нарушение протокола: {reason}"),
            Self::Core { code, message, .. } => {
                write!(formatter, "ядро вернуло ошибку {code}: {message}")
            }
        }
    }
}

impl std::error::Error for RpcError {}
