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
        Ok(Self { client, link_rx })
    }
}

impl CoreApi for LiveCoreApi {
    async fn request(
        &self,
        method: &str,
        params: Value,
        timeout: Duration,
    ) -> Result<Value, CoreCallError> {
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
