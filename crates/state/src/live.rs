//! [`LiveCoreApi`] — реальная реализация [`crate::api::CoreApi`] поверх core-client
//! (TCP + рукопожатие `core.hello`). Фича `live` (включена по умолчанию).
//!
//! Токен локального сеанса не логируется и не печатается (маскировка core-client).

use std::time::Duration;

use core_client::{ClientConfig, ConnectionState, CoreClient, EndpointInfo, RpcError};
use serde_json::Value;
use tokio::sync::{mpsc, watch};

use crate::api::{ApiProvider, CoreApi, CoreCallError, Event};
use crate::model::LinkState;

/// Живое ядро: одно TCP-соединение с рукопожатием `core.hello`.
pub struct LiveCoreApi {
    client: CoreClient,
    link_rx: watch::Receiver<LinkState>,
    /// Токен локального сеанса из endpoint.json: настоящее ядро требует его
    /// в параметрах `core.hello` даже на авторизованном соединении
    /// (P6-fix D3; как для модулей — docs/core-gaps.md, этап 6).
    token: String,
}

impl LiveCoreApi {
    /// Подключение к эндпоинту с тайм-аутом и рукопожатием.
    pub async fn connect(
        endpoint: &EndpointInfo,
        config: &ClientConfig,
    ) -> Result<Self, CoreCallError> {
        let client = CoreClient::connect(endpoint, config)
            .await
            .map_err(map_rpc)?;
        let mut transport = client.state();
        let (link_tx, link_rx) = watch::channel(LinkState::Connected);
        tokio::spawn(async move {
            while transport.changed().await.is_ok() {
                let mapped = match *transport.borrow_and_update() {
                    ConnectionState::Connected => LinkState::Connected,
                    ConnectionState::Closed { .. } => LinkState::Disconnected,
                };
                let disconnected = mapped == LinkState::Disconnected;
                let _ = link_tx.send(mapped);
                if disconnected {
                    break;
                }
            }
        });
        Ok(Self {
            client,
            link_rx,
            token: endpoint.token.clone(),
        })
    }
}

/// Параметры `core.hello` с токеном сеанса: настоящее ядро отклоняет
/// `core.hello` без токена (`-32004 неверный токен сеанса`) даже на
/// авторизованном соединении. Чужой токен не подменяется.
fn hello_params(params: Value, token: &str) -> Value {
    let mut map = match params {
        Value::Object(map) => map,
        _ => serde_json::Map::new(),
    };
    map.entry("token".to_string())
        .or_insert_with(|| serde_json::json!(token));
    Value::Object(map)
}

impl CoreApi for LiveCoreApi {
    async fn request(
        &self,
        method: &str,
        params: Value,
        timeout: Duration,
    ) -> Result<Value, CoreCallError> {
        let params = if method == "core.hello" {
            hello_params(params, &self.token)
        } else {
            params
        };
        self.client
            .request(method, Some(params), timeout, None)
            .await
            .map_err(map_rpc)
    }

    fn subscribe_events(&self) -> mpsc::Receiver<Event> {
        let (tx, rx) = mpsc::channel(256);
        let mut frames = self.client.events();
        tokio::spawn(async move {
            while let Ok(frame) = frames.recv().await {
                let Some(event) = Event::from_frame(&frame) else {
                    continue;
                };
                if tx.send(event).await.is_err() {
                    break;
                }
            }
        });
        rx
    }

    fn generation(&self) -> u64 {
        self.client.generation()
    }

    fn connection_state(&self) -> watch::Receiver<LinkState> {
        self.link_rx.clone()
    }
}

/// Фабрика живых подключений: endpoint + конфигурация клиента.
pub struct LiveProvider {
    endpoint: EndpointInfo,
    config: ClientConfig,
}

impl LiveProvider {
    pub fn new(endpoint: EndpointInfo, config: ClientConfig) -> Self {
        Self { endpoint, config }
    }
}

impl ApiProvider for LiveProvider {
    type Api = LiveCoreApi;

    async fn connect(&self) -> Result<LiveCoreApi, CoreCallError> {
        LiveCoreApi::connect(&self.endpoint, &self.config).await
    }
}

fn map_rpc(error: RpcError) -> CoreCallError {
    match error {
        RpcError::Timeout => CoreCallError::Timeout,
        RpcError::ConnectionClosed(_) | RpcError::Transport(_) | RpcError::Cancelled => {
            CoreCallError::Disconnected
        }
        RpcError::TooManyPending { limit } => {
            CoreCallError::Protocol(format!("превышен лимит одновременных запросов: {limit}"))
        }
        RpcError::Protocol(reason) => CoreCallError::Protocol(reason),
        RpcError::Core { code, message, .. } => CoreCallError::Rpc { code, message },
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use protocol::FrameDecoder;
    use serde_json::json;
    use std::net::SocketAddr;
    use tokio::io::{AsyncReadExt, AsyncWriteExt};
    use tokio::net::TcpListener;
    use tokio::task::JoinHandle;

    #[test]
    fn hello_params_injects_token() {
        // P6-fix D3: Null и пустой объект получают токен; чужой — сохраняется.
        assert_eq!(hello_params(Value::Null, "tok"), json!({"token": "tok"}));
        assert_eq!(
            hello_params(json!({"client": "ui"}), "tok"),
            json!({"client": "ui", "token": "tok"})
        );
        assert_eq!(
            hello_params(json!({"token": "other"}), "tok"),
            json!({"token": "other"})
        );
    }

    fn frame_bytes(value: &Value) -> Vec<u8> {
        let mut bytes = serde_json::to_vec(value).unwrap();
        bytes.push(b'\n');
        bytes
    }

    /// Фейковое ядро: `core.hello` без верного токена — `-32004` (как
    /// настоящее ядро, daemon_test.go TestHandleHelloToken).
    async fn spawn_token_server(token: String) -> (SocketAddr, JoinHandle<()>) {
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let addr = listener.local_addr().unwrap();
        let server = tokio::spawn(async move {
            let Ok((mut stream, _)) = listener.accept().await else {
                return;
            };
            let mut decoder = FrameDecoder::new();
            let mut buffer = vec![0u8; 65536];
            while let Ok(count) = stream.read(&mut buffer).await {
                if count == 0 {
                    break;
                }
                for frame in decoder.feed(&buffer[..count]) {
                    let Ok(request) = frame else { continue };
                    let id = request.get("id").cloned();
                    let response = if request["method"].as_str() == Some("core.hello") {
                        let params = request.get("params").cloned().unwrap_or(Value::Null);
                        let ok = params
                            .get("token")
                            .and_then(Value::as_str)
                            .is_some_and(|sent| sent == token.as_str());
                        if ok {
                            json!({
                                "jsonrpc": "2.0",
                                "id": id,
                                "result": {
                                    "api_version": 1,
                                    "core_version": "fake-core",
                                    "capabilities": ["state.read"]
                                }
                            })
                        } else {
                            json!({
                                "jsonrpc": "2.0",
                                "id": id,
                                "error": {"code": -32004, "message": "неверный токен сеанса"}
                            })
                        }
                    } else {
                        continue;
                    };
                    if stream.write_all(&frame_bytes(&response)).await.is_err() {
                        return;
                    }
                }
            }
        });
        (addr, server)
    }

    /// P6-fix D3: `core.hello` из UI (пустые params) получает токен из
    /// endpoint.json — ядро не отвечает `-32004`.
    #[tokio::test]
    async fn core_hello_read_gets_session_token() {
        let token = "session-token".to_string();
        let (addr, server) = spawn_token_server(token.clone()).await;
        let endpoint = EndpointInfo {
            transport: "tcp".into(),
            host: "127.0.0.1".into(),
            port: addr.port(),
            token,
        };
        let api = LiveCoreApi::connect(&endpoint, &ClientConfig::default())
            .await
            .unwrap();
        // Чтение core.hello с пустыми params (путь UI refresh_data).
        let value = api
            .request("core.hello", Value::Null, Duration::from_secs(2))
            .await
            .unwrap();
        assert_eq!(value["core_version"], "fake-core");
        assert_eq!(value["api_version"], 1);
        server.abort();
    }
}
