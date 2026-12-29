//! Фейковое ядро для тестов (и симуляции в трей-приложении): без сокетов и портов.
//!
//! [`FakeShared`] — общая точка управления: журнал вызовов, очередь ответов,
//! задержки, разрыв соединения, события. [`FakeProvider`] создаёт новые
//! экземпляры при переподключении (отказы подключения — в `FakeShared`).

use std::collections::{HashMap, VecDeque};
use std::sync::Arc;
use std::sync::atomic::{AtomicU64, AtomicUsize, Ordering};
use std::time::Duration;

use serde_json::{Value, json};
use tokio::sync::{Mutex, mpsc, watch};

use crate::api::{ApiProvider, CoreApi, CoreCallError, Event};
use crate::model::LinkState;

/// Исход вызова фейкового ядра.
#[derive(Debug, Clone)]
pub enum CallOutcome {
    Ok(Value),
    Err(CoreCallError),
}

/// Состояние фейкового ядра, общее для всех экземпляров и подключений.
pub struct FakeShared {
    calls: Mutex<Vec<(String, Value)>>,
    outcomes: Mutex<HashMap<String, Vec<CallOutcome>>>,
    delays: Mutex<HashMap<String, Duration>>,
    state_responses: Mutex<VecDeque<Value>>,
    state_default: Mutex<Value>,
    link_tx: Mutex<Option<watch::Sender<LinkState>>>,
    generation: AtomicU64,
    /// std-мьютекс: `subscribe_events` синхронна, критическая секция без await.
    event_tx: std::sync::Mutex<Option<mpsc::Sender<Event>>>,
    connect_failures: AtomicUsize,
    connect_delay: Mutex<Duration>,
}

impl Default for FakeShared {
    fn default() -> Self {
        Self {
            calls: Mutex::new(Vec::new()),
            outcomes: Mutex::new(HashMap::new()),
            delays: Mutex::new(HashMap::new()),
            state_responses: Mutex::new(VecDeque::new()),
            state_default: Mutex::new(default_state()),
            link_tx: Mutex::new(None),
            generation: AtomicU64::new(0),
            event_tx: std::sync::Mutex::new(None),
            connect_failures: AtomicUsize::new(0),
            connect_delay: Mutex::new(Duration::ZERO),
        }
    }
}

impl FakeShared {
    pub fn new() -> Arc<Self> {
        Arc::new(Self::default())
    }

    /// Разрыв текущего соединения: watch → Disconnected, generation + 1.
    pub async fn disconnect(&self) {
        let sender = self.link_tx.lock().await.clone();
        if let Some(sender) = sender {
            let _ = sender.send(LinkState::Disconnected);
        }
        self.generation.fetch_add(1, Ordering::SeqCst);
    }

    /// Очередь результатов для метода (по одному на вызов; пусто — исход по умолчанию).
    pub async fn set_outcome(&self, method: &str, outcome: CallOutcome) {
        self.outcomes
            .lock()
            .await
            .entry(method.to_string())
            .or_default()
            .push(outcome);
    }

    /// Задержка ответа метода (запись вызова происходит до задержки).
    pub async fn set_delay(&self, method: &str, delay: Duration) {
        self.delays.lock().await.insert(method.to_string(), delay);
    }

    /// Очередь результатов `state.get`; пусто — [`FakeShared::set_state_default`].
    pub async fn set_state_responses(&self, values: Vec<Value>) {
        *self.state_responses.lock().await = VecDeque::from(values);
    }

    pub async fn set_state_default(&self, value: Value) {
        *self.state_default.lock().await = value;
    }

    pub async fn push_event(&self, event: Event) {
        let sender = self.event_tx.lock().unwrap().clone();
        if let Some(sender) = sender {
            let _ = sender.send(event).await;
        }
    }

    /// Отклонить первые `count` подключений (для проверки backoff).
    pub fn fail_connects(&self, count: usize) {
        self.connect_failures.store(count, Ordering::SeqCst);
    }

    pub async fn set_connect_delay(&self, delay: Duration) {
        *self.connect_delay.lock().await = delay;
    }

    pub async fn call_count(&self, method: &str) -> usize {
        self.calls
            .lock()
            .await
            .iter()
            .filter(|(name, _)| name == method)
            .count()
    }

    pub async fn last_params(&self, method: &str) -> Option<Value> {
        self.calls
            .lock()
            .await
            .iter()
            .rev()
            .find(|(name, _)| name == method)
            .map(|(_, params)| params.clone())
    }

    pub async fn calls(&self) -> Vec<(String, Value)> {
        self.calls.lock().await.clone()
    }
}

/// Фейковый экземпляр ядра: один на подключение.
pub struct FakeCoreApi {
    shared: Arc<FakeShared>,
    link_tx: watch::Sender<LinkState>,
}

impl FakeCoreApi {
    pub async fn new(shared: Arc<FakeShared>) -> Self {
        let (link_tx, _) = watch::channel(LinkState::Connected);
        *shared.link_tx.lock().await = Some(link_tx.clone());
        shared.generation.store(0, Ordering::SeqCst);
        Self { shared, link_tx }
    }

    async fn respond(&self, method: &str) -> Result<Value, CoreCallError> {
        if let Some(delay) = self.shared.delays.lock().await.get(method).copied() {
            tokio::time::sleep(delay).await;
        }
        let queued = {
            let mut outcomes = self.shared.outcomes.lock().await;
            outcomes.get_mut(method).and_then(|queue| {
                if queue.is_empty() {
                    None
                } else {
                    Some(queue.remove(0))
                }
            })
        };
        if let Some(outcome) = queued {
            return match outcome {
                CallOutcome::Ok(value) => Ok(value),
                CallOutcome::Err(error) => Err(error),
            };
        }
        if method == "state.get" {
            let queued_state = self.shared.state_responses.lock().await.pop_front();
            if let Some(value) = queued_state {
                return Ok(value);
            }
            return Ok(self.shared.state_default.lock().await.clone());
        }
        Ok(json!({}))
    }
}

impl CoreApi for FakeCoreApi {
    async fn request(
        &self,
        method: &str,
        params: Value,
        timeout: Duration,
    ) -> Result<Value, CoreCallError> {
        // Вызов записывается до ожидания — «в полёте» виден журналом.
        self.shared
            .calls
            .lock()
            .await
            .push((method.to_string(), params));
        match tokio::time::timeout(timeout, self.respond(method)).await {
            Ok(result) => result,
            Err(_) => Err(CoreCallError::Timeout),
        }
    }

    fn subscribe_events(&self) -> mpsc::Receiver<Event> {
        let (tx, rx) = mpsc::channel(256);
        *self.shared.event_tx.lock().unwrap() = Some(tx);
        rx
    }

    fn generation(&self) -> u64 {
        self.shared.generation.load(Ordering::SeqCst)
    }

    fn connection_state(&self) -> watch::Receiver<LinkState> {
        self.link_tx.subscribe()
    }
}

/// Фабрика фейковых подключений: отказы и задержка настраиваются в [`FakeShared`].
pub struct FakeProvider {
    shared: Arc<FakeShared>,
}

impl FakeProvider {
    pub fn new(shared: Arc<FakeShared>) -> Self {
        Self { shared }
    }
}

impl ApiProvider for FakeProvider {
    type Api = FakeCoreApi;

    async fn connect(&self) -> Result<FakeCoreApi, CoreCallError> {
        if self.shared.connect_failures.load(Ordering::SeqCst) > 0 {
            self.shared.connect_failures.fetch_sub(1, Ordering::SeqCst);
            return Err(CoreCallError::Disconnected);
        }
        let delay = *self.shared.connect_delay.lock().await;
        if !delay.is_zero() {
            tokio::time::sleep(delay).await;
        }
        Ok(FakeCoreApi::new(Arc::clone(&self.shared)).await)
    }
}

/// Снимок по умолчанию: stopped-сеанс, ревизия 5, профиль default, режим manual.
fn default_state() -> Value {
    json!({
        "instance_id": "fake-1",
        "seq": 0,
        "config_rev": 5,
        "catalog_rev": 1,
        "level": "off",
        "connection": {"desired": "off", "actual": "stopped", "selected": null},
        "event_seq": 0,
        "revision": 5,
        "data": {
            "connection": {"status": "stopped"},
            "session": {"state": "stopped", "generation": 0},
            "active_profile": "default",
            "mode": "manual"
        }
    })
}
