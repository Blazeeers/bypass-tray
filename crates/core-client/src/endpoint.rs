//! Чтение `<dataDir>\endpoint.json` (ключи host, port, token, transport).
//!
//! Токен не участвует в Debug/Display и не попадает в тексты ошибок.

use std::fmt;
use std::path::Path;

/// Описание эндпоинта демона из endpoint.json.
#[derive(Clone, PartialEq, Eq)]
pub struct EndpointInfo {
    pub transport: String,
    pub host: String,
    pub port: u16,
    pub token: String,
}

impl fmt::Debug for EndpointInfo {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        formatter
            .debug_struct("EndpointInfo")
            .field("transport", &self.transport)
            .field("host", &self.host)
            .field("port", &self.port)
            .field("token", &"**")
            .finish()
    }
}

impl fmt::Display for EndpointInfo {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(
            formatter,
            "{}://{}:{}",
            self.transport, self.host, self.port
        )
    }
}

/// Ошибка чтения endpoint.json (текст без секрета).
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum EndpointError {
    /// Файл отсутствует.
    NotFound(String),
    /// Ошибка ввода-вывода при чтении.
    Io(String),
    /// Файл не является корректным JSON (содержимое в ошибку не попадает).
    InvalidJson,
    /// Поле отсутствует или не проходит валидацию.
    Invalid(String),
}

impl fmt::Display for EndpointError {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::NotFound(directory) => {
                write!(formatter, "endpoint.json не найден в каталоге {directory}")
            }
            Self::Io(reason) => write!(formatter, "endpoint.json недоступен для чтения: {reason}"),
            Self::InvalidJson => write!(formatter, "endpoint.json: не удалось разобрать JSON"),
            Self::Invalid(reason) => write!(formatter, "endpoint.json: {reason}"),
        }
    }
}

impl std::error::Error for EndpointError {}

/// Только локальные адреса Windows: 127.0.0.1, ::1, localhost.
fn is_local_host(host: &str) -> bool {
    host.eq_ignore_ascii_case("127.0.0.1")
        || host.eq_ignore_ascii_case("::1")
        || host.eq_ignore_ascii_case("localhost")
}

/// Читает endpoint.json из каталога данных ядра (путь передаётся аргументом).
pub fn read_endpoint(data_dir: impl AsRef<Path>) -> Result<EndpointInfo, EndpointError> {
    let data_dir = data_dir.as_ref();
    let path = data_dir.join("endpoint.json");
    let text = match std::fs::read_to_string(&path) {
        Ok(text) => text,
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
            return Err(EndpointError::NotFound(
                data_dir.to_string_lossy().into_owned(),
            ));
        }
        Err(error) => {
            return Err(EndpointError::Io(error.to_string()));
        }
    };

    let root: serde_json::Value =
        serde_json::from_str(&text).map_err(|_| EndpointError::InvalidJson)?;
    if !root.is_object() {
        return Err(EndpointError::InvalidJson);
    }

    let transport = root
        .get("transport")
        .and_then(|value| value.as_str())
        .ok_or_else(|| EndpointError::Invalid("отсутствует поле transport".into()))?;
    if transport != "tcp" {
        return Err(EndpointError::Invalid(format!(
            "ожидается transport=\"tcp\", получен \"{transport}\""
        )));
    }

    let host = root
        .get("host")
        .and_then(|value| value.as_str())
        .ok_or_else(|| EndpointError::Invalid("отсутствует поле host".into()))?;
    if !is_local_host(host) {
        return Err(EndpointError::Invalid(
            "допустим только локальный адрес (127.0.0.1, ::1, localhost)".into(),
        ));
    }

    let port = root
        .get("port")
        .and_then(|value| value.as_u64())
        .ok_or_else(|| EndpointError::Invalid("отсутствует или некорректен порт".into()))?;
    if !(1..=u64::from(u16::MAX)).contains(&port) {
        return Err(EndpointError::Invalid("некорректный порт".into()));
    }

    let token = root
        .get("token")
        .and_then(|value| value.as_str())
        .filter(|token| !token.is_empty())
        .ok_or_else(|| EndpointError::Invalid("отсутствует токен локального сеанса".into()))?;

    Ok(EndpointInfo {
        transport: transport.to_string(),
        host: host.to_string(),
        port: port as u16,
        token: token.to_string(),
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_dir(name: &str) -> std::path::PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "bypasstray-endpoint-{}-{}-{name}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .subsec_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    #[test]
    fn valid_endpoint() {
        let dir = temp_dir("valid");
        std::fs::write(
            dir.join("endpoint.json"),
            r#"{"transport":"tcp","host":"127.0.0.1","port":4310,"token":"secret-token"}"#,
        )
        .unwrap();
        let info = read_endpoint(&dir).unwrap();
        assert_eq!(info.transport, "tcp");
        assert_eq!(info.host, "127.0.0.1");
        assert_eq!(info.port, 4310);
        assert!(!info.token.is_empty());
        std::fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn missing_token_rejected() {
        let dir = temp_dir("no-token");
        std::fs::write(
            dir.join("endpoint.json"),
            r#"{"transport":"tcp","host":"127.0.0.1","port":4310}"#,
        )
        .unwrap();
        let error = read_endpoint(&dir).unwrap_err();
        assert!(error.to_string().contains("токен"));
        std::fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn broken_json_rejected_without_content() {
        let dir = temp_dir("broken");
        std::fs::write(dir.join("endpoint.json"), "{broken secret-token").unwrap();
        let error = read_endpoint(&dir).unwrap_err();
        assert_eq!(error, EndpointError::InvalidJson);
        assert!(!error.to_string().contains("secret-token"));
        std::fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn missing_file_rejected() {
        let dir = temp_dir("missing");
        let error = read_endpoint(&dir).unwrap_err();
        assert!(matches!(error, EndpointError::NotFound(_)));
        std::fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn non_local_host_rejected() {
        let dir = temp_dir("remote");
        std::fs::write(
            dir.join("endpoint.json"),
            r#"{"transport":"tcp","host":"10.0.0.5","port":4310,"token":"t"}"#,
        )
        .unwrap();
        assert!(matches!(
            read_endpoint(&dir).unwrap_err(),
            EndpointError::Invalid(_)
        ));
        std::fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn debug_masks_token() {
        let info = EndpointInfo {
            transport: "tcp".into(),
            host: "127.0.0.1".into(),
            port: 1,
            token: "super-secret".into(),
        };
        let debug = format!("{info:?}");
        assert!(debug.contains("**"));
        assert!(!debug.contains("super-secret"));
        assert_eq!(info.to_string(), "tcp://127.0.0.1:1");
    }
}
