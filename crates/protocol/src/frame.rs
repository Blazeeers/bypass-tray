//! Кадры IPC: компактный JSON + завершающий `\n` (LF).
//!
//! Лимит сообщения — 1 МиБ (1 048_576 байт), максимальная глубина JSON — 32.
//! [`FrameDecoder`] режет поток байтов на кадры: переживает дробление, склейку,
//! пустые строки и CRLF; битый кадр даёт ошибку одного кадра, кадр сверх лимита —
//! ошибку и сброс строки до следующего LF.

use serde::Serialize;
use serde_json::Value;

use crate::rpc::{Notification, Request};

/// Максимальный размер кадра (полезной нагрузки JSON без завершающего `\n`).
pub const MAX_MESSAGE_BYTES: usize = 1_048_576;

/// Максимальная глубина вложенности JSON.
pub const MAX_JSON_DEPTH: usize = 32;

/// Ошибка разбора кадра.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum FrameError {
    /// Кадр не является корректным JSON.
    InvalidJson(String),
    /// Кадр превышает лимит 1 МиБ.
    FrameTooLarge,
    /// Глубина JSON превышает 32.
    DepthExceeded,
    /// Поток закрыт с недописанным кадром (EOF без завершающего LF).
    Incomplete,
}

impl std::fmt::Display for FrameError {
    fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::InvalidJson(reason) => write!(formatter, "битый JSON кадра: {reason}"),
            Self::FrameTooLarge => {
                write!(formatter, "кадр превышает лимит {MAX_MESSAGE_BYTES} байт")
            }
            Self::DepthExceeded => {
                write!(formatter, "глубина JSON превышает {MAX_JSON_DEPTH}")
            }
            Self::Incomplete => write!(formatter, "недописанный кадр на EOF"),
        }
    }
}

impl std::error::Error for FrameError {}

/// Глубина вложенности значения (скаляр — 0).
pub fn json_depth(value: &Value) -> usize {
    match value {
        Value::Object(map) => 1 + map.values().map(json_depth).max().unwrap_or(0),
        Value::Array(items) => 1 + items.iter().map(json_depth).max().unwrap_or(0),
        _ => 0,
    }
}

fn parse_line(line: &[u8]) -> Result<Value, FrameError> {
    let value: Value =
        serde_json::from_slice(line).map_err(|error| FrameError::InvalidJson(error.to_string()))?;
    if json_depth(&value) > MAX_JSON_DEPTH {
        return Err(FrameError::DepthExceeded);
    }
    Ok(value)
}

/// Сериализовать запрос в кадр (компактный JSON + `\n`).
///
/// Несобственно-падения версия; для проверки лимитов используйте
/// [`try_serialize_request`].
pub fn serialize_request(id: u64, method: &str, params: Option<&Value>) -> Vec<u8> {
    let request = Request::new(id, method, params.cloned());
    frame_bytes(&request)
}

/// Сериализовать уведомление (событие) в кадр (компактный JSON + `\n`).
pub fn serialize_notification(method: &str, params: Option<&Value>) -> Vec<u8> {
    let notification = Notification::new(method, params.cloned());
    frame_bytes(&notification)
}

/// Проверочная сериализация запроса: лимит 1 МиБ и глубина 32.
pub fn try_serialize_request(
    id: u64,
    method: &str,
    params: Option<&Value>,
) -> Result<Vec<u8>, FrameError> {
    let request = Request::new(id, method, params.cloned());
    try_frame(&request)
}

/// Проверочная сериализация уведомления: лимит 1 МиБ и глубина 32.
pub fn try_serialize_notification(
    method: &str,
    params: Option<&Value>,
) -> Result<Vec<u8>, FrameError> {
    let notification = Notification::new(method, params.cloned());
    try_frame(&notification)
}

fn frame_bytes<T: Serialize>(value: &T) -> Vec<u8> {
    let mut bytes = serde_json::to_vec(value).expect("сериализация кадра не падает");
    bytes.push(b'\n');
    bytes
}

fn try_frame<T: Serialize>(value: &T) -> Result<Vec<u8>, FrameError> {
    let json =
        serde_json::to_value(value).map_err(|error| FrameError::InvalidJson(error.to_string()))?;
    if json_depth(&json) > MAX_JSON_DEPTH {
        return Err(FrameError::DepthExceeded);
    }
    let mut bytes = serde_json::to_vec(&json).expect("сериализация кадра не падает");
    if bytes.len() > MAX_MESSAGE_BYTES {
        return Err(FrameError::FrameTooLarge);
    }
    bytes.push(b'\n');
    Ok(bytes)
}

/// Накопитель байтов из TCP-потока: режет кадры по LF, переживает дробление и склейку.
#[derive(Debug, Default)]
pub struct FrameDecoder {
    buffer: Vec<u8>,
}

impl FrameDecoder {
    pub fn new() -> Self {
        Self::default()
    }

    /// Скормить байты чтения; вернуть результат по каждому завершённому кадру.
    ///
    /// Пустые строки пропускаются, CRLF обрезается, битый JSON — ошибка одного
    /// кадра (разбор продолжается), кадр больше лимита — ошибка и сброс строки
    /// до следующего LF.
    pub fn feed(&mut self, bytes: &[u8]) -> Vec<Result<Value, FrameError>> {
        self.buffer.extend_from_slice(bytes);
        let mut out = Vec::new();
        let mut start = 0;
        for (index, byte) in self.buffer.iter().enumerate() {
            if *byte != b'\n' {
                continue;
            }
            let mut end = index;
            if end > start && self.buffer[end - 1] == b'\r' {
                end -= 1;
            }
            let line = &self.buffer[start..end];
            if !line.is_empty() {
                out.push(if line.len() > MAX_MESSAGE_BYTES {
                    Err(FrameError::FrameTooLarge)
                } else {
                    parse_line(line)
                });
            }
            start = index + 1;
        }
        if start > 0 {
            self.buffer.drain(..start);
        }
        // Кадр без LF раздувается сверх лимита: ошибка и сброс буфера
        // (следующий LF начнёт новую строку).
        if self.buffer.len() > MAX_MESSAGE_BYTES {
            out.push(Err(FrameError::FrameTooLarge));
            self.buffer.clear();
        }
        out
    }

    /// EOF: недописанный кадр — ошибка [`FrameError::Incomplete`].
    pub fn finish(&mut self) -> Result<(), FrameError> {
        if self.buffer.is_empty() {
            Ok(())
        } else {
            self.buffer.clear();
            Err(FrameError::Incomplete)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn roundtrip_request() {
        let params = json!({"keys": ["mode"]});
        let frame = serialize_request(7, "settings.get", Some(&params));
        assert!(frame.ends_with(b"\n"));
        let mut decoder = FrameDecoder::new();
        let results = decoder.feed(&frame);
        assert_eq!(results.len(), 1);
        let value = results.into_iter().next().unwrap().unwrap();
        assert_eq!(value["jsonrpc"], "2.0");
        assert_eq!(value["id"], 7);
        assert_eq!(value["method"], "settings.get");
        assert_eq!(value["params"], params);
        assert!(decoder.finish().is_ok());
    }

    #[test]
    fn roundtrip_notification() {
        let frame = serialize_notification("routing.action_required", None);
        let mut decoder = FrameDecoder::new();
        let results = decoder.feed(&frame);
        assert_eq!(results.len(), 1);
        let value = results.into_iter().next().unwrap().unwrap();
        assert_eq!(value["method"], "routing.action_required");
        assert!(value.get("id").is_none());
    }

    #[test]
    fn glued_frames_in_one_read() {
        let frame_a = serialize_request(1, "core.health", None);
        let frame_b = serialize_request(2, "state.get", None);
        let mut glued = frame_a;
        glued.extend_from_slice(&frame_b);
        let mut decoder = FrameDecoder::new();
        let results = decoder.feed(&glued);
        assert_eq!(results.len(), 2);
        assert_eq!(results[0].as_ref().unwrap()["id"], 1);
        assert_eq!(results[1].as_ref().unwrap()["id"], 2);
    }

    #[test]
    fn partial_frame_waits() {
        let frame = serialize_request(1, "core.health", None);
        let split = frame.len() / 2;
        let mut decoder = FrameDecoder::new();
        assert!(decoder.feed(&frame[..split]).is_empty());
        let results = decoder.feed(&frame[split..]);
        assert_eq!(results.len(), 1);
        assert_eq!(results.into_iter().next().unwrap().unwrap()["id"], 1);
    }

    #[test]
    fn broken_json_errors_one_frame_and_continues() {
        let mut bytes = b"{bad json\n".to_vec();
        bytes.extend_from_slice(&serialize_request(2, "core.health", None));
        let mut decoder = FrameDecoder::new();
        let results = decoder.feed(&bytes);
        assert_eq!(results.len(), 2);
        assert!(matches!(results[0], Err(FrameError::InvalidJson(_))));
        assert!(results[1].is_ok());
    }

    #[test]
    fn frame_over_limit_errors_and_resets() {
        let mut oversized = vec![b'x'; MAX_MESSAGE_BYTES + 1];
        oversized.push(b'\n');
        oversized.extend_from_slice(&serialize_request(3, "core.health", None));
        let mut decoder = FrameDecoder::new();
        let results = decoder.feed(&oversized);
        assert_eq!(results.len(), 2);
        assert_eq!(results[0], Err(FrameError::FrameTooLarge));
        assert_eq!(results[1].as_ref().unwrap()["id"], 3);
    }

    #[test]
    fn frame_over_limit_without_lf_resets_buffer() {
        let mut decoder = FrameDecoder::new();
        let chunk = vec![b'x'; MAX_MESSAGE_BYTES + 16];
        let results = decoder.feed(&chunk);
        assert_eq!(results, vec![Err(FrameError::FrameTooLarge)]);
        // Буфер сброшен: следующий кадр читается заново.
        let frame = serialize_request(4, "core.health", None);
        let results = decoder.feed(&frame);
        assert_eq!(results.len(), 1);
        assert!(results[0].is_ok());
    }

    #[test]
    fn crlf_and_empty_lines() {
        let mut bytes = serialize_request(5, "core.health", None);
        bytes.push(b'\r');
        bytes.extend_from_slice(b"\n\r\n");
        bytes.extend_from_slice(&serialize_request(6, "state.get", None));
        let mut decoder = FrameDecoder::new();
        let results = decoder.feed(&bytes);
        assert_eq!(results.len(), 2);
        assert_eq!(results[0].as_ref().unwrap()["id"], 5);
        assert_eq!(results[1].as_ref().unwrap()["id"], 6);
    }

    #[test]
    fn depth_limit() {
        // Глубина проверяется по кадру: params глубиной 31 дают кадр глубиной 32 (ок),
        // params глубиной 32 — кадр 33 (ошибка DepthExceeded).
        let ok_params = (0..31).fold(json!(1), |acc, _| json!([acc]));
        let frame = serialize_request(7, "m", Some(&ok_params));
        let mut decoder = FrameDecoder::new();
        let results = decoder.feed(&frame);
        assert!(results[0].is_ok());

        let too_deep_params = (0..32).fold(json!(1), |acc, _| json!([acc]));
        let frame = serialize_request(8, "m", Some(&too_deep_params));
        let mut decoder = FrameDecoder::new();
        let results = decoder.feed(&frame);
        assert_eq!(results[0], Err(FrameError::DepthExceeded));
    }

    #[test]
    fn unicode_and_cyrillic_escaping() {
        let params = json!({"name": "Привет, мир — \\ \"\u{0041}\n\t", "emoji": "🚀"});
        let frame = serialize_request(9, "профиль.выбор", Some(&params));
        let mut decoder = FrameDecoder::new();
        let results = decoder.feed(&frame);
        let value = results.into_iter().next().unwrap().unwrap();
        assert_eq!(value["method"], "профиль.выбор");
        assert_eq!(value["params"], params);
    }

    #[test]
    fn eof_incomplete_frame() {
        let frame = serialize_request(10, "core.health", None);
        let mut decoder = FrameDecoder::new();
        decoder.feed(&frame[..frame.len() - 1]);
        assert_eq!(decoder.finish(), Err(FrameError::Incomplete));
    }

    #[test]
    fn try_serialize_checks_limits() {
        let deep = (0..=MAX_JSON_DEPTH).fold(json!(1), |acc, _| json!([acc]));
        assert_eq!(
            try_serialize_request(1, "m", Some(&deep)),
            Err(FrameError::DepthExceeded)
        );
        let big = json!("x".repeat(MAX_MESSAGE_BYTES));
        assert_eq!(
            try_serialize_notification("m", Some(&big)),
            Err(FrameError::FrameTooLarge)
        );
        assert!(try_serialize_request(1, "core.health", None).is_ok());
    }
}
