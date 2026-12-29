//! TCP-клиент ядра: рукопожатие `core.hello`, запросы по id, поток событий.
//!
//! Ограничения соединения — как в контракте ядра: не более 16 одновременных
//! запросов; кадр сверх лимита или битый JSON — нарушение протокола и разрыв.
//! Токен используется только в параметрах `core.hello` и нигде не печатается.

use std::collections::HashMap;
use std::sync::Arc;
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::Duration;

use protocol::{FrameDecoder, serialize_request};
use serde_json::{Value, json};
use tokio::io::{AsyncReadExt, AsyncWriteExt, ReadHalf, WriteHalf};
use tokio::net::TcpStream;
use tokio::sync::{Mutex, broadcast, oneshot, watch};
use tokio_util::sync::CancellationToken;

use crate::endpoint::EndpointInfo;
use crate::error::RpcError;

/// Имя клиента в `core.hello` (совпадает с C# `HelloClient.ClientName`).
pub const CLIENT_NAME: &str = "BypassTray";

/// Лимит одновременных запросов на соединение (`protocol.MaxPendingRequests`).
pub const MAX_PENDING_REQUESTS: usize = 16;

/// Timeout по умолчанию: подключение и ожидание ответа — 5 секунд.
pub const DEFAULT_TIMEOUT: Duration = Duration::from_secs(5);

/// Настройки клиента.
#[derive(Debug, Clone)]
pub struct ClientConfig {
    pub connect_timeout: Duration,
    pub request_timeout: Duration,
    pub client_version: String,
    pub channel: String,
}

impl Default for ClientConfig {
    fn default() -> Self {
        Self {
            connect_timeout: DEFAULT_TIMEOUT,
            request_timeout: DEFAULT_TIMEOUT,
            client_version: env!("CARGO_PKG_VERSION").to_string(),
            channel: "commands".to_string(),
        }
    }
}

/// Результат рукопожатия `core.hello` (формат — contracts/ipc/v1).
#[derive(Debug, Clone, PartialEq)]
pub struct HelloResult {
    pub api_version: i64,
    pub core_version: String,
    pub capabilities: Vec<String>,
    pub instance_id: Option<String>,
    pub mode: String,
}

impl HelloResult {
    fn from_value(value: &Value) -> Result<Self, RpcError> {
        let api_version = value
            .get("api_version")
            .and_then(|version| version.as_i64())
            .ok_or_else(|| RpcError::Protocol("ответ core.hello без api_version".into()))?;
        let core_version = value
            .get("core_version")
            .and_then(|version| version.as_str())
            .unwrap_or_default()
            .to_string();
        let capabilities = value
            .get("capabilities")
            .and_then(|caps| caps.as_array())
            .map(|caps| {
                caps.iter()
                    .filter_map(|cap| cap.as_str().map(str::to_string))
                    .collect()
            })
            .unwrap_or_default();
        let instance_id = value
            .get("instance_id")
            .and_then(|id| id.as_str())
            .map(str::to_string);
        let mode = value
            .get("mode")
            .and_then(|mode| mode.as_str())
            .unwrap_or_default()
            .to_string();
        Ok(Self {
            api_version,
            core_version,
            capabilities,
            instance_id,
            mode,
        })
    }
}

/// Состояние соединения: Connected либо Closed с номером поколения.
#[derive(Debug, Clone, PartialEq)]
pub enum ConnectionState {
    Connected,
    Closed { reason: String, generation: u64 },
}

struct Inner {
    writer: Mutex<WriteHalf<TcpStream>>,
    pending: Mutex<HashMap<u64, oneshot::Sender<Result<Value, RpcError>>>>,
    next_id: AtomicU64,
    events: broadcast::Sender<Value>,
    state_tx: watch::Sender<ConnectionState>,
    // Приёмник watch хранится: если все receiver'ы удалены, канал закрывается
    // и send вернёт SendError — состояние разрыва потеряется.
    _state_rx: watch::Receiver<ConnectionState>,
    generation: AtomicU64,
}

impl Inner {
    async fn request(
        &self,
        method: &str,
        params: Option<Value>,
        timeout: Duration,
        cancel: Option<&CancellationToken>,
    ) -> Result<Value, RpcError> {
        if matches!(*self.state_tx.borrow(), ConnectionState::Closed { .. }) {
            return Err(RpcError::ConnectionClosed("соединение уже закрыто".into()));
        }
        let id = self.next_id.fetch_add(1, Ordering::SeqCst) + 1;
        let (sender, receiver) = oneshot::channel();
        {
            let mut pending = self.pending.lock().await;
            if pending.len() >= MAX_PENDING_REQUESTS {
                return Err(RpcError::TooManyPending {
                    limit: MAX_PENDING_REQUESTS,
                });
            }
            pending.insert(id, sender);
        }

        let frame = serialize_request(id, method, params.as_ref());
        let write_result = async {
            let mut writer = self.writer.lock().await;
            writer.write_all(&frame).await
        }
        .await;
        if let Err(error) = write_result {
            self.pending.lock().await.remove(&id);
            return Err(RpcError::Transport(format!(
                "не удалось отправить запрос: {error}"
            )));
        }

        tokio::select! {
            received = receiver => received.unwrap_or_else(|_| {
                Err(RpcError::ConnectionClosed("ядро закрыло соединение".into()))
            }),
            _ = tokio::time::sleep(timeout) => {
                self.pending.lock().await.remove(&id);
                Err(RpcError::Timeout)
            }
            _ = async {
                match cancel {
                    Some(token) => token.cancelled().await,
                    None => std::future::pending::<()>().await,
                }
            } => {
                self.pending.lock().await.remove(&id);
                Err(RpcError::Cancelled)
            }
        }
    }

    async fn handle_frame(&self, value: Value) {
        let is_response = value.get("result").is_some() || value.get("error").is_some();
        if is_response {
            let sender = match value.get("id").and_then(|id| id.as_u64()) {
                Some(id) => self.pending.lock().await.remove(&id),
                None => None,
            };
            // Чужой/устаревший id (sender == None) — отбрасывается, ожидание не ломается.
            if let Some(sender) = sender {
                let outcome = match value.get("error").filter(|error| error.is_object()) {
                    Some(error) => Err(RpcError::Core {
                        code: error
                            .get("code")
                            .and_then(|code| code.as_i64())
                            .unwrap_or(0),
                        message: error
                            .get("message")
                            .and_then(|message| message.as_str())
                            .unwrap_or_default()
                            .to_string(),
                        data: error.get("data").cloned(),
                    }),
                    None => Ok(value.get("result").cloned().unwrap_or(Value::Null)),
                };
                let _ = sender.send(outcome);
            }
            return;
        }
        if value.get("method").is_some() && value.get("id").is_none() {
            // Событие ядра — подписчикам; ожидание ответов не затрагивает.
            let _ = self.events.send(value);
        }
    }

    async fn close(&self, reason: String) {
        let pending: HashMap<u64, oneshot::Sender<Result<Value, RpcError>>> = {
            let mut guard = self.pending.lock().await;
            std::mem::take(&mut *guard)
        };
        for (_, sender) in pending {
            let _ = sender.send(Err(RpcError::ConnectionClosed(reason.clone())));
        }
        let generation = self.generation.fetch_add(1, Ordering::SeqCst) + 1;
        let _ = self
            .state_tx
            .send(ConnectionState::Closed { reason, generation });
    }
}

/// Клиент ядра: одно TCP-соединение с рукопожатием `core.hello`.
#[derive(Clone)]
pub struct CoreClient {
    inner: Arc<Inner>,
    hello: HelloResult,
}

impl std::fmt::Debug for CoreClient {
    fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        formatter
            .debug_struct("CoreClient")
            .field("hello", &self.hello)
            .finish()
    }
}

impl CoreClient {
    /// Подключение к эндпоинту с тайм-аутом и рукопожатием `core.hello`.
    pub async fn connect(endpoint: &EndpointInfo, config: &ClientConfig) -> Result<Self, RpcError> {
        let stream = tokio::time::timeout(
            config.connect_timeout,
            TcpStream::connect((endpoint.host.as_str(), endpoint.port)),
        )
        .await
        .map_err(|_| RpcError::Timeout)?
        .map_err(|error| {
            RpcError::Transport(format!("не удалось соединиться с {endpoint}: {error}"))
        })?;

        let (read_half, write_half) = tokio::io::split(stream);
        let (events, _) = broadcast::channel(256);
        let (state_tx, state_rx) = watch::channel(ConnectionState::Connected);
        let inner = Arc::new(Inner {
            writer: Mutex::new(write_half),
            pending: Mutex::new(HashMap::new()),
            next_id: AtomicU64::new(0),
            events,
            state_tx,
            _state_rx: state_rx,
            generation: AtomicU64::new(0),
        });
        tokio::spawn(read_loop(read_half, Arc::clone(&inner)));

        // Параметры core.hello — по контракту contracts/ipc/v1 (registry.json):
        // client и required обязательны, token необязателен (локальный транспорт).
        let params = json!({
            "client": CLIENT_NAME,
            "client_version": config.client_version,
            "api_versions": [1],
            "required": [],
            "channel": config.channel,
            "token": endpoint.token,
        });
        let hello = inner
            .request("core.hello", Some(params), config.request_timeout, None)
            .await?;
        let hello_result = HelloResult::from_value(&hello)?;
        Ok(Self {
            inner,
            hello: hello_result,
        })
    }

    /// Результат рукопожатия `core.hello` (connect его уже выполнил).
    pub fn hello(&self) -> HelloResult {
        self.hello.clone()
    }

    /// Запрос к ядру: id атомарный, ответы в любом порядке, события — подписчикам.
    pub async fn request(
        &self,
        method: &str,
        params: Option<Value>,
        timeout: Duration,
        cancel: Option<&CancellationToken>,
    ) -> Result<Value, RpcError> {
        self.inner.request(method, params, timeout, cancel).await
    }

    /// Подписка на события ядра (кадры с method без id).
    pub fn events(&self) -> broadcast::Receiver<Value> {
        self.inner.events.subscribe()
    }

    /// Наблюдение за состоянием соединения (разрыв — Closed с generation).
    pub fn state(&self) -> watch::Receiver<ConnectionState> {
        self.inner.state_tx.subscribe()
    }

    /// Поколение соединения: растёт при каждом разрыве (резерв для слоя состояния).
    pub fn generation(&self) -> u64 {
        self.inner.generation.load(Ordering::SeqCst)
    }

    /// Число одновременных запросов на соединении (для диагностики и тестов лимита).
    pub async fn pending_count(&self) -> usize {
        self.inner.pending.lock().await.len()
    }
}

async fn read_loop(mut read: ReadHalf<TcpStream>, inner: Arc<Inner>) {
    let mut decoder = FrameDecoder::new();
    let mut buffer = vec![0u8; 64 * 1024];
    loop {
        let count = match read.read(&mut buffer).await {
            Ok(0) => {
                let incomplete = decoder.finish().is_err();
                let reason = if incomplete {
                    "недописанный кадр на EOF".to_string()
                } else {
                    "ядро закрыло соединение".to_string()
                };
                inner.close(reason).await;
                return;
            }
            Ok(count) => count,
            Err(error) => {
                inner.close(format!("ошибка соединения: {error}")).await;
                return;
            }
        };
        for frame in decoder.feed(&buffer[..count]) {
            match frame {
                Ok(value) => inner.handle_frame(value).await,
                Err(error) => {
                    inner.close(format!("нарушение протокола: {error}")).await;
                    return;
                }
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use std::net::SocketAddr;

    use tokio::net::TcpListener;
    use tokio::task::JoinHandle;

    use super::*;

    fn endpoint_for(addr: SocketAddr) -> EndpointInfo {
        EndpointInfo {
            transport: "tcp".into(),
            host: "127.0.0.1".into(),
            port: addr.port(),
            token: "test-token".into(),
        }
    }

    fn hello_response(id: u64) -> Value {
        json!({
            "jsonrpc": "2.0",
            "id": id,
            "result": {
                "api_version": 1,
                "core_version": "test-core",
                "capabilities": ["state.read", "events"],
                "instance_id": "run-1",
                "mode": "ready"
            }
        })
    }

    fn frame_bytes(value: &Value) -> Vec<u8> {
        let mut bytes = serde_json::to_vec(value).unwrap();
        bytes.push(b'\n');
        bytes
    }

    async fn bind_loopback() -> (TcpListener, SocketAddr) {
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let addr = listener.local_addr().unwrap();
        (listener, addr)
    }

    /// Серверное соединение с очередью кадров: запросы не теряются при склейке.
    struct ServerConn {
        stream: TcpStream,
        decoder: FrameDecoder,
        buffer: Vec<u8>,
        queue: std::collections::VecDeque<Value>,
    }

    impl ServerConn {
        async fn fill(&mut self) {
            let count = self.stream.read(&mut self.buffer).await.unwrap();
            assert!(count > 0, "сервер получил EOF до запроса");
            for frame in self.decoder.feed(&self.buffer[..count]) {
                let value = frame.unwrap();
                if value.get("method").is_some() {
                    self.queue.push_back(value);
                }
            }
        }

        async fn next_request(&mut self) -> Value {
            while self.queue.is_empty() {
                self.fill().await;
            }
            self.queue.pop_front().unwrap()
        }

        async fn send(&mut self, value: &Value) {
            self.stream.write_all(&frame_bytes(value)).await.unwrap();
        }
    }

    /// Фейковый сервер: один запрос — один ответ по хендлеру.
    async fn spawn_server(
        handler: impl Fn(Value) -> Option<Value> + Send + Sync + 'static,
    ) -> (SocketAddr, JoinHandle<()>) {
        let (listener, addr) = bind_loopback().await;
        let handler = Arc::new(handler);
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
                    let Some(response) = handler(request) else {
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

    #[tokio::test]
    async fn hello_handshake_and_normal_call() {
        let (addr, server) = spawn_server(|request| match request["method"].as_str() {
            Some("core.hello") => {
                let params = &request["params"];
                assert_eq!(params["client"], CLIENT_NAME);
                assert_eq!(params["api_versions"], json!([1]));
                assert_eq!(params["required"], json!([]));
                assert_eq!(params["channel"], "commands");
                assert_eq!(params["token"], "test-token");
                assert!(params["client_version"].is_string());
                Some(hello_response(request["id"].as_u64().unwrap()))
            }
            Some("state.get") => Some(json!({
                "jsonrpc": "2.0",
                "id": request["id"],
                "result": {"revision": 5}
            })),
            _ => None,
        })
        .await;

        let client = CoreClient::connect(&endpoint_for(addr), &ClientConfig::default())
            .await
            .unwrap();
        let result = client
            .request("state.get", None, Duration::from_secs(2), None)
            .await
            .unwrap();
        assert_eq!(result, json!({"revision": 5}));
        server.abort();
    }

    #[tokio::test]
    async fn hello_result_fields() {
        let (addr, server) = spawn_server(|request| {
            if request["method"] == "core.hello" {
                Some(hello_response(request["id"].as_u64().unwrap()))
            } else {
                None
            }
        })
        .await;
        let client = CoreClient::connect(&endpoint_for(addr), &ClientConfig::default())
            .await
            .unwrap();
        let hello = client.hello();
        assert_eq!(hello.api_version, 1);
        assert_eq!(hello.core_version, "test-core");
        assert_eq!(hello.capabilities, vec!["state.read", "events"]);
        assert_eq!(hello.instance_id.as_deref(), Some("run-1"));
        assert_eq!(hello.mode, "ready");
        assert_eq!(client.generation(), 0);
        assert!(matches!(
            client.state().borrow().clone(),
            ConnectionState::Connected
        ));
        server.abort();
    }

    #[tokio::test]
    async fn out_of_order_partial_and_glued_responses() {
        let (listener, addr) = bind_loopback().await;
        let server = tokio::spawn(async move {
            let (stream, _) = listener.accept().await.unwrap();
            let mut conn = ServerConn {
                stream,
                decoder: FrameDecoder::new(),
                buffer: vec![0u8; 65536],
                queue: Default::default(),
            };

            let hello = conn.next_request().await;
            assert_eq!(hello["method"], "core.hello");
            conn.send(&hello_response(hello["id"].as_u64().unwrap()))
                .await;

            let slow = conn.next_request().await;
            let fast = conn.next_request().await;

            // fast отвечает первым (порядок произвольный); fast + половина slow —
            // одним куском (склейка), остальное — вторым (частичный кадр)
            let fast_frame = frame_bytes(&json!({
                "jsonrpc": "2.0",
                "id": fast["id"],
                "result": "fast"
            }));
            let slow_frame = frame_bytes(&json!({
                "jsonrpc": "2.0",
                "id": slow["id"],
                "result": "slow"
            }));
            let split = slow_frame.len() / 2;
            let mut glued = fast_frame;
            glued.extend_from_slice(&slow_frame[..split]);
            conn.stream.write_all(&glued).await.unwrap();
            tokio::time::sleep(Duration::from_millis(50)).await;
            conn.stream.write_all(&slow_frame[split..]).await.unwrap();
        });

        let client = CoreClient::connect(&endpoint_for(addr), &ClientConfig::default())
            .await
            .unwrap();
        let slow_task = {
            let client = client.clone();
            tokio::spawn(async move {
                client
                    .request("slow", None, Duration::from_secs(3), None)
                    .await
            })
        };
        let fast_task = {
            let client = client.clone();
            tokio::spawn(async move {
                client
                    .request("fast", None, Duration::from_secs(3), None)
                    .await
            })
        };
        assert_eq!(fast_task.await.unwrap().unwrap(), json!("fast"));
        assert_eq!(slow_task.await.unwrap().unwrap(), json!("slow"));
        server.abort();
    }

    #[tokio::test]
    async fn event_between_responses_does_not_break_wait() {
        let (listener, addr) = bind_loopback().await;
        let server = tokio::spawn(async move {
            let (stream, _) = listener.accept().await.unwrap();
            let mut conn = ServerConn {
                stream,
                decoder: FrameDecoder::new(),
                buffer: vec![0u8; 65536],
                queue: Default::default(),
            };

            let hello = conn.next_request().await;
            conn.send(&hello_response(hello["id"].as_u64().unwrap()))
                .await;

            let request = conn.next_request().await;
            // событие между запросом и ответом
            conn.send(&json!({
                "jsonrpc": "2.0",
                "method": "stats.updated",
                "params": {"rx_bytes": 100}
            }))
            .await;
            conn.send(&json!({
                "jsonrpc": "2.0",
                "id": request["id"],
                "result": "done"
            }))
            .await;
        });

        let client = CoreClient::connect(&endpoint_for(addr), &ClientConfig::default())
            .await
            .unwrap();
        let mut events = client.events();
        let result = client
            .request("checks.run", None, Duration::from_secs(2), None)
            .await
            .unwrap();
        assert_eq!(result, json!("done"));
        let event = tokio::time::timeout(Duration::from_secs(1), events.recv())
            .await
            .expect("событие пришло вовремя")
            .unwrap();
        assert_eq!(event["method"], "stats.updated");
        assert_eq!(event["params"]["rx_bytes"], 100);
        server.abort();
    }

    #[tokio::test]
    async fn foreign_id_is_ignored() {
        let (listener, addr) = bind_loopback().await;
        let server = tokio::spawn(async move {
            let (stream, _) = listener.accept().await.unwrap();
            let mut conn = ServerConn {
                stream,
                decoder: FrameDecoder::new(),
                buffer: vec![0u8; 65536],
                queue: Default::default(),
            };

            let hello = conn.next_request().await;
            conn.send(&hello_response(hello["id"].as_u64().unwrap()))
                .await;

            let request = conn.next_request().await;
            // сначала чужой id (игнорируется), затем верный
            conn.send(&json!({
                "jsonrpc": "2.0",
                "id": 999,
                "result": "чужой"
            }))
            .await;
            conn.send(&json!({
                "jsonrpc": "2.0",
                "id": request["id"],
                "result": "свой"
            }))
            .await;
        });

        let client = CoreClient::connect(&endpoint_for(addr), &ClientConfig::default())
            .await
            .unwrap();
        let result = client
            .request("state.get", None, Duration::from_secs(2), None)
            .await
            .unwrap();
        assert_eq!(result, json!("свой"));
        server.abort();
    }

    #[tokio::test]
    async fn timeout_without_response() {
        let (addr, server) = spawn_server(|request| {
            if request["method"] == "core.hello" {
                Some(hello_response(request["id"].as_u64().unwrap()))
            } else {
                None
            }
        })
        .await;
        let client = CoreClient::connect(&endpoint_for(addr), &ClientConfig::default())
            .await
            .unwrap();
        let error = client
            .request("state.get", None, Duration::from_millis(100), None)
            .await
            .unwrap_err();
        assert_eq!(error, RpcError::Timeout);
        server.abort();
    }

    #[tokio::test]
    async fn cancellation_token() {
        let (addr, server) = spawn_server(|request| {
            if request["method"] == "core.hello" {
                Some(hello_response(request["id"].as_u64().unwrap()))
            } else {
                None
            }
        })
        .await;
        let client = CoreClient::connect(&endpoint_for(addr), &ClientConfig::default())
            .await
            .unwrap();
        let cancel = CancellationToken::new();
        let cancel_clone = cancel.clone();
        tokio::spawn(async move {
            tokio::time::sleep(Duration::from_millis(50)).await;
            cancel_clone.cancel();
        });
        let error = client
            .request("state.get", None, Duration::from_secs(5), Some(&cancel))
            .await
            .unwrap_err();
        assert_eq!(error, RpcError::Cancelled);
        server.abort();
    }

    #[tokio::test]
    async fn eof_fails_pending_request_and_bumps_generation() {
        let (listener, addr) = bind_loopback().await;
        let server = tokio::spawn(async move {
            let (stream, _) = listener.accept().await.unwrap();
            let mut conn = ServerConn {
                stream,
                decoder: FrameDecoder::new(),
                buffer: vec![0u8; 65536],
                queue: Default::default(),
            };

            let hello = conn.next_request().await;
            conn.send(&hello_response(hello["id"].as_u64().unwrap()))
                .await;

            let _request = conn.next_request().await;
            // ядро закрывает соединение с ожидающим запросом
            drop(conn.stream);
        });

        let client = CoreClient::connect(&endpoint_for(addr), &ClientConfig::default())
            .await
            .unwrap();
        let error = client
            .request("state.get", None, Duration::from_secs(2), None)
            .await
            .unwrap_err();
        assert!(
            matches!(&error, RpcError::ConnectionClosed(reason) if reason.contains("ядро закрыло соединение")),
            "неожиданная ошибка: {error:?}"
        );
        // уведомление о разрыве и поколение
        let mut state_rx = client.state();
        let state = tokio::time::timeout(
            Duration::from_secs(1),
            state_rx.wait_for(|state| matches!(state, ConnectionState::Closed { .. })),
        )
        .await
        .expect("состояние Closed пришло")
        .unwrap();
        let ConnectionState::Closed { generation, .. } = *state else {
            panic!("ожидалось Closed: {state:?}");
        };
        assert_eq!(generation, 1);
        assert_eq!(client.generation(), 1);
        server.abort();
    }

    #[tokio::test]
    async fn server_rejects_hello_api_incompatible() {
        let (addr, server) = spawn_server(|request| {
            if request["method"] == "core.hello" {
                Some(json!({
                    "jsonrpc": "2.0",
                    "id": request["id"],
                    "error": {
                        "code": -32001,
                        "message": "нет общей версии API",
                        "data": {"kind": "API_INCOMPATIBLE"}
                    }
                }))
            } else {
                None
            }
        })
        .await;
        let error = CoreClient::connect(&endpoint_for(addr), &ClientConfig::default())
            .await
            .unwrap_err();
        assert_eq!(error.code(), Some(-32001));
        assert_eq!(error.kind(), Some("API_INCOMPATIBLE"));
        server.abort();
    }

    #[tokio::test]
    async fn seventeenth_request_hits_local_limit() {
        let (addr, server) = spawn_server(|request| {
            if request["method"] == "core.hello" {
                Some(hello_response(request["id"].as_u64().unwrap()))
            } else {
                None
            }
        })
        .await;
        let client = CoreClient::connect(&endpoint_for(addr), &ClientConfig::default())
            .await
            .unwrap();

        let mut tasks = Vec::new();
        for _ in 0..MAX_PENDING_REQUESTS {
            let client = client.clone();
            tasks.push(tokio::spawn(async move {
                client
                    .request("state.get", None, Duration::from_secs(3), None)
                    .await
            }));
        }
        // дождаться регистрации всех 16 запросов
        for _ in 0..200 {
            if client.pending_count().await == MAX_PENDING_REQUESTS {
                break;
            }
            tokio::time::sleep(Duration::from_millis(5)).await;
        }
        assert_eq!(client.pending_count().await, MAX_PENDING_REQUESTS);
        let error = client
            .request("state.get", None, Duration::from_millis(100), None)
            .await
            .unwrap_err();
        assert_eq!(
            error,
            RpcError::TooManyPending {
                limit: MAX_PENDING_REQUESTS
            }
        );
        for task in tasks {
            task.abort();
        }
        server.abort();
    }
}
