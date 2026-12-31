//! [`AppState`] — единый автомат состояния: опрос `state.get`, коалесценция,
//! подписчики, переподключение с backoff, курсор событий, guard команд.
//!
//! Интервалы и backoff — здесь (не в UI). Снимок отдаётся через [`AppState::snapshot`].
//! Переподключением владеет один полёт за раз: watch-сигнал → supervisor-задача.

use std::collections::{HashMap, HashSet};
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use serde_json::{Value, json};
use tokio::sync::{Mutex, mpsc, watch};

use crate::api::{ApiProvider, CoreApi, CoreCallError, Event};
use crate::commands::{CommandKind, CommandOutcome, Intent, ReadOutcome};
use crate::gateway::{self, Access, DenyReason};
use crate::model::{
    CoreViewError, LinkState, ProfileInfo, SessionState, StateSnapshot, semantic_changed,
};

/// Настройки слоя состояния (базовые константы ТЗ R2).
#[derive(Debug, Clone)]
pub struct Config {
    /// Базовый интервал опроса при видимом окне.
    pub poll_interval: Duration,
    /// Начало exponential backoff при обрыве, мс.
    pub backoff_base_ms: u64,
    /// Максимум backoff, мс.
    pub backoff_max_ms: u64,
    /// Тайм-аут запросов чтения (`state.get` и канал чтения).
    pub request_timeout: Duration,
    /// Тайм-аут команд: ядро может подтверждать запуск долго (проба узла —
    /// ~9 с; bypass-ctl по умолчанию `-timeout 60s`).
    pub command_timeout: Duration,
    /// Seed детерминированного источника jitter.
    pub rng_seed: u64,
}

impl Default for Config {
    fn default() -> Self {
        Self {
            poll_interval: Duration::from_secs(2),
            backoff_base_ms: 250,
            backoff_max_ms: 10_000,
            request_timeout: Duration::from_secs(5),
            command_timeout: Duration::from_secs(60),
            rng_seed: 0x5eed_2026,
        }
    }
}

/// Exponential backoff с jitter ±20%: детерминированный источник — SplitMix64
/// с seed из [`Config::rng_seed`].
#[derive(Debug)]
pub struct Backoff {
    base_ms: u64,
    max_ms: u64,
    rng: SplitMix64,
}

impl Backoff {
    pub fn new(base_ms: u64, max_ms: u64, seed: u64) -> Self {
        Self {
            base_ms,
            max_ms,
            rng: SplitMix64(seed),
        }
    }

    /// Задержка для попытки `attempt` (1-based): `base * 2^(attempt-1)` с
    /// пределом `max_ms` и jitter ±20%.
    pub fn next_ms(&mut self, attempt: u32) -> u64 {
        let exponent = attempt.saturating_sub(1).min(32);
        let base = self
            .base_ms
            .saturating_mul(1u64 << exponent)
            .min(self.max_ms);
        let jitter = self.rng.next_f64() * 0.4 - 0.2;
        let delay = (base as f64 * (1.0 + jitter)).round() as u64;
        delay.max(1)
    }
}

#[derive(Debug)]
struct SplitMix64(u64);

impl SplitMix64 {
    fn next_u64(&mut self) -> u64 {
        self.0 = self.0.wrapping_add(0x9E37_79B9_7F4A_7C15);
        let mut z = self.0;
        z = (z ^ (z >> 30)).wrapping_mul(0xBF58_476D_1CE4_E5B9);
        z = (z ^ (z >> 27)).wrapping_mul(0x94D0_49BB_1331_11EB);
        z ^ (z >> 31)
    }

    fn next_f64(&mut self) -> f64 {
        (self.next_u64() >> 11) as f64 / (1u64 << 53) as f64
    }
}

/// Один полёт опроса: результат рассылается всем ожидающим через watch.
struct Flight {
    tx: watch::Sender<Option<Result<Value, CoreCallError>>>,
}

impl Flight {
    fn new() -> Self {
        let (tx, _rx) = watch::channel(None);
        Self { tx }
    }
}

struct Mutable<P: ApiProvider> {
    api: Option<Arc<P::Api>>,
    /// Эпоха подключения: растёт при каждом разрыве; ответы старой эпохи отбрасываются.
    epoch: u64,
    snapshot: StateSnapshot,
    /// Полёт опроса с эпохой: полёт старой эпохи не коалесцируется с новым.
    flight: Option<(u64, Flight)>,
    in_flight: HashSet<CommandKind>,
    /// Переходы обобщённых вызовов (ТЗ R5): ключ — пара (method, operation_id).
    in_flight_calls: HashSet<(String, String)>,
    /// Сохранённые `operation_id` мутаций (для сверки).
    operations: HashMap<CommandKind, String>,
    /// Курсор событий: (instance_id, последний seq).
    event_cursor: Option<(String, u64)>,
    attempt: u32,
    backoff: Backoff,
}

struct Core<P: ApiProvider> {
    provider: Arc<P>,
    config: Config,
    state: Mutex<Mutable<P>>,
    subscribers: AtomicUsize,
    visible: AtomicBool,
    poll_running: AtomicBool,
    /// watch-задача sinalит supervisor о разрыве (epoch задачи).
    disconnect_tx: mpsc::Sender<u64>,
    disconnect_rx: Mutex<Option<mpsc::Receiver<u64>>>,
}

/// Единый автомат состояния клиента.
pub struct AppState<P: ApiProvider> {
    core: Arc<Core<P>>,
}

/// Подписка на видимость состояния: poll-цикл работает, пока есть подписчики.
pub struct Subscription<P: ApiProvider> {
    core: Arc<Core<P>>,
}

impl<P: ApiProvider> Drop for Subscription<P> {
    fn drop(&mut self) {
        self.core.subscribers.fetch_sub(1, Ordering::SeqCst);
    }
}

impl<P: ApiProvider> AppState<P> {
    pub fn new(provider: P, config: Config) -> Self {
        let backoff = Backoff::new(
            config.backoff_base_ms,
            config.backoff_max_ms,
            config.rng_seed,
        );
        let (disconnect_tx, disconnect_rx) = mpsc::channel(4);
        Self {
            core: Arc::new(Core {
                provider: Arc::new(provider),
                config,
                state: Mutex::new(Mutable {
                    api: None,
                    epoch: 0,
                    snapshot: StateSnapshot::initial(),
                    flight: None,
                    in_flight: HashSet::new(),
                    in_flight_calls: HashSet::new(),
                    operations: HashMap::new(),
                    event_cursor: None,
                    attempt: 0,
                    backoff,
                }),
                subscribers: AtomicUsize::new(0),
                visible: AtomicBool::new(true),
                poll_running: AtomicBool::new(false),
                disconnect_tx,
                disconnect_rx: Mutex::new(Some(disconnect_rx)),
            }),
        }
    }

    /// Начальное подключение: `state.get` и подписка на события.
    /// Переподключения после обрыва принадлежат автомату (supervisor), не трей-коду.
    pub async fn start(&self) -> Result<(), CoreCallError> {
        {
            let mut st = self.core.state.lock().await;
            if st.api.is_some() {
                return Ok(());
            }
            let before = st.snapshot.clone();
            st.snapshot.link = LinkState::Connecting;
            bump(&mut st.snapshot, &before);
        }
        let api = match self.core.provider.connect().await {
            Ok(api) => Arc::new(api),
            Err(error) => {
                let mut st = self.core.state.lock().await;
                let before = st.snapshot.clone();
                st.snapshot.link = LinkState::Disconnected;
                st.snapshot.last_error = Some(view_error(&error));
                bump(&mut st.snapshot, &before);
                return Err(error);
            }
        };
        let epoch = {
            let mut st = self.core.state.lock().await;
            st.api = Some(Arc::clone(&api));
            st.epoch += 1;
            let before = st.snapshot.clone();
            st.snapshot.link = LinkState::Connected;
            st.snapshot.stale = false;
            st.snapshot.generation = st.epoch;
            bump(&mut st.snapshot, &before);
            st.epoch
        };
        spawn_watch(&self.core, epoch).await;
        spawn_events(&self.core).await;
        spawn_supervisor(&self.core).await;
        self.refresh().await?;
        Ok(())
    }

    /// Подписка на видимость: poll-цикл запускается при переходе 0→1.
    pub fn subscribe(&self) -> Subscription<P> {
        let count = self.core.subscribers.fetch_add(1, Ordering::SeqCst) + 1;
        if count == 1 {
            self.ensure_poll_loop();
        }
        Subscription {
            core: Arc::clone(&self.core),
        }
    }

    /// Видимость окна: при скрытии таймер опроса не крутится (только по требованию).
    pub fn set_visible(&self, visible: bool) {
        let was = self.core.visible.swap(visible, Ordering::SeqCst);
        if visible && !was && self.core.subscribers.load(Ordering::SeqCst) > 0 {
            self.ensure_poll_loop();
        }
    }

    /// Текущий снимок для UI.
    pub async fn snapshot(&self) -> StateSnapshot {
        self.core.state.lock().await.snapshot.clone()
    }

    /// Опрос `state.get`: одновременные вызовы коалесцируются в один запрос.
    pub async fn refresh(&self) -> Result<(), CoreCallError> {
        refresh_coalesced(&self.core).await.map(|_| ())
    }

    /// Команда с guard'ом: Busy на повтор того же вида, без слепых повторов.
    pub async fn apply_intent(&self, intent: Intent) -> CommandOutcome {
        // Обобщённый вызов (ТЗ R5): свой guard и валидация по белому списку.
        let intent = match intent {
            Intent::Call {
                operation_id,
                method,
                params,
                expected_config_rev,
            } => {
                return self
                    .call(operation_id, method, params, expected_config_rev)
                    .await;
            }
            other => other,
        };
        let Some(kind) = intent.kind() else {
            return match self.refresh().await {
                Ok(()) => CommandOutcome::Applied(json!({})),
                Err(error) => CommandOutcome::Failed {
                    kind: error.kind().to_string(),
                    message: error.to_string(),
                },
            };
        };
        {
            let mut st = self.core.state.lock().await;
            if st.in_flight.contains(&kind) {
                return CommandOutcome::Busy;
            }
            st.in_flight.insert(kind);
            if let Some(operation_id) = intent.operation_id() {
                st.operations.insert(kind, operation_id.to_string());
            }
        }
        let outcome = self.send_command(&intent, kind).await;
        {
            let mut st = self.core.state.lock().await;
            st.in_flight.remove(&kind);
        }
        outcome
    }

    async fn send_command(&self, intent: &Intent, kind: CommandKind) -> CommandOutcome {
        let (api, epoch) = {
            let st = self.core.state.lock().await;
            (st.api.clone(), st.epoch)
        };
        let Some(api) = api else {
            return disconnected_failure();
        };
        let mut params = intent.params();
        // connection.* требует expected_config_rev (registry.json) — из последнего снимка.
        if matches!(
            kind,
            CommandKind::Start | CommandKind::Stop | CommandKind::Restart
        ) && params.get("expected_config_rev").is_none()
        {
            let revision = self.snapshot().await.config_rev;
            if let Some(revision) = revision {
                params["expected_config_rev"] = json!(revision);
            }
        }
        let Some(method) = intent.method() else {
            let error = CoreCallError::Protocol("намерение без метода".into());
            return CommandOutcome::Failed {
                kind: error.kind().to_string(),
                message: error.to_string(),
            };
        };
        let result = api
            .request(method, params, self.core.config.command_timeout)
            .await;
        // Обрыв/смена поколения в момент ожидания: не повторяем, сверяемся через state.get.
        let epoch_changed = {
            let st = self.core.state.lock().await;
            st.epoch != epoch
        };
        if epoch_changed {
            let _ = self.refresh().await;
            return CommandOutcome::OutcomeUnknown {
                reconciled: self.snapshot().await.session,
            };
        }
        match result {
            Ok(value) => CommandOutcome::Applied(value),
            Err(error) => match &error {
                CoreCallError::Rpc { code, .. } if *code == protocol::rpc::CODE_STALE_REVISION => {
                    // Не повторяем: перечитываем состояние и отдаём текущую ревизию.
                    let _ = self.refresh().await;
                    CommandOutcome::StaleRevision {
                        config_rev: self.snapshot().await.config_rev,
                    }
                }
                CoreCallError::Timeout
                | CoreCallError::Disconnected
                | CoreCallError::Rpc {
                    code: protocol::rpc::CODE_OUTCOME_UNKNOWN,
                    ..
                } => {
                    // Не отправляем заново: сверяемся через state.get.
                    let _ = self.refresh().await;
                    CommandOutcome::OutcomeUnknown {
                        reconciled: self.snapshot().await.session,
                    }
                }
                other => CommandOutcome::Failed {
                    kind: other.kind().to_string(),
                    // Текст ядра — как есть: UI показывает его в тосте
                    // («Ошибка: исполнитель не подтвердил запуск»).
                    message: match other {
                        CoreCallError::Rpc { message, .. } => message.clone(),
                        _ => other.to_string(),
                    },
                },
            },
        }
    }

    /// Обобщённый вызов метода ядра (ТЗ R5): белый список [`gateway`] —
    /// единственный барьер. Чтение — без guard'а; команда — guard по паре
    /// (method, operation_id) + сверка ревизии до вызова ядра.
    pub async fn call(
        &self,
        operation_id: String,
        method: String,
        params: Value,
        expected_config_rev: Option<u64>,
    ) -> CommandOutcome {
        let access = match gateway::classify(&method) {
            Some(access) => access,
            None => {
                return CommandOutcome::Denied {
                    reason: DenyReason::MethodNotAllowed.as_str().to_string(),
                };
            }
        };
        match access {
            Access::Read => self.call_read(&method, params).await,
            Access::Command => {
                self.call_command(operation_id, &method, params, expected_config_rev)
                    .await
            }
        }
    }

    /// Канал чтения (ТЗ R7): метод → значение. Через [`gateway::classify`]:
    /// Read → `validate_params` → `api.request`; Command/неизвестный метод →
    /// `Denied("method_not_allowed")`. Чтение не трогает снимок и guard'ы
    /// команд; ошибки ядра — [`ReadOutcome::Failed`] по правилам R5.
    pub async fn read(&self, method: &str, params: Value) -> ReadOutcome {
        match gateway::classify(method) {
            Some(Access::Read) => {}
            _ => {
                return ReadOutcome::Denied {
                    reason: DenyReason::MethodNotAllowed.as_str().to_string(),
                };
            }
        }
        if let Err(reason) = gateway::validate_params(&params) {
            return ReadOutcome::Denied {
                reason: reason.as_str().to_string(),
            };
        }
        let api = {
            let st = self.core.state.lock().await;
            st.api.clone()
        };
        let Some(api) = api else {
            return ReadOutcome::Failed {
                kind: "disconnected".to_string(),
                message: CoreCallError::Disconnected.to_string(),
            };
        };
        match api
            .request(method, params, self.core.config.request_timeout)
            .await
        {
            Ok(value) => ReadOutcome::Ok(value),
            Err(error) => ReadOutcome::Failed {
                kind: read_error_kind(&error),
                message: error.to_string(),
            },
        }
    }

    async fn call_read(&self, method: &str, params: Value) -> CommandOutcome {
        let deny = gateway::validate_read(method)
            .err()
            .or_else(|| gateway::validate_params(&params).err());
        if let Some(reason) = deny {
            return CommandOutcome::Denied {
                reason: reason.as_str().to_string(),
            };
        }
        let api = {
            let st = self.core.state.lock().await;
            st.api.clone()
        };
        let Some(api) = api else {
            return disconnected_failure();
        };
        match api
            .request(method, params, self.core.config.request_timeout)
            .await
        {
            Ok(value) => CommandOutcome::Applied(value),
            Err(error) => read_failure(&error),
        }
    }

    async fn call_command(
        &self,
        operation_id: String,
        method: &str,
        params: Value,
        expected_config_rev: Option<u64>,
    ) -> CommandOutcome {
        let deny = gateway::validate_command(method, &operation_id, expected_config_rev)
            .err()
            .or_else(|| gateway::validate_params(&params).err());
        if let Some(reason) = deny {
            return CommandOutcome::Denied {
                reason: reason.as_str().to_string(),
            };
        }
        // Ревизия из последнего снимка: не совпадает (и известна) — ядро не
        // вызываем, перечитываем состояние и отдаём текущую ревизию.
        {
            let st = self.core.state.lock().await;
            if let (Some(expected), Some(current)) = (expected_config_rev, st.snapshot.config_rev)
                && expected != current
            {
                drop(st);
                let _ = self.refresh().await;
                return CommandOutcome::StaleRevision {
                    config_rev: self.snapshot().await.config_rev,
                };
            }
        }
        let key = (method.to_string(), operation_id);
        {
            let mut st = self.core.state.lock().await;
            if st.in_flight_calls.contains(&key) {
                return CommandOutcome::Busy;
            }
            st.in_flight_calls.insert(key.clone());
        }
        let outcome = self.send_call(method, params).await;
        {
            let mut st = self.core.state.lock().await;
            st.in_flight_calls.remove(&key);
        }
        outcome
    }

    async fn send_call(&self, method: &str, params: Value) -> CommandOutcome {
        let (api, epoch) = {
            let st = self.core.state.lock().await;
            (st.api.clone(), st.epoch)
        };
        let Some(api) = api else {
            return disconnected_failure();
        };
        let result = api
            .request(method, params, self.core.config.command_timeout)
            .await;
        // Обрыв/смена поколения в момент ожидания: не повторяем, сверяемся.
        let epoch_changed = {
            let st = self.core.state.lock().await;
            st.epoch != epoch
        };
        if epoch_changed {
            let _ = self.refresh().await;
            return CommandOutcome::OutcomeUnknown {
                reconciled: self.snapshot().await.session,
            };
        }
        match result {
            Ok(value) => {
                // Успех: обновляем снимок (тот же механизм, что и у опроса).
                let _ = self.refresh().await;
                CommandOutcome::Applied(value)
            }
            Err(error) => match &error {
                CoreCallError::Rpc { code, .. } if *code == protocol::rpc::CODE_STALE_REVISION => {
                    let _ = self.refresh().await;
                    CommandOutcome::StaleRevision {
                        config_rev: self.snapshot().await.config_rev,
                    }
                }
                CoreCallError::Timeout
                | CoreCallError::Disconnected
                | CoreCallError::Rpc {
                    code: protocol::rpc::CODE_OUTCOME_UNKNOWN,
                    ..
                } => {
                    let _ = self.refresh().await;
                    CommandOutcome::OutcomeUnknown {
                        reconciled: self.snapshot().await.session,
                    }
                }
                other => CommandOutcome::Failed {
                    kind: other.kind().to_string(),
                    // Текст ядра — как есть: UI показывает его в тосте
                    // («Ошибка: исполнитель не подтвердил запуск»).
                    message: match other {
                        CoreCallError::Rpc { message, .. } => message.clone(),
                        _ => other.to_string(),
                    },
                },
            },
        }
    }

    fn ensure_poll_loop(&self) {
        if self
            .core
            .poll_running
            .compare_exchange(false, true, Ordering::SeqCst, Ordering::SeqCst)
            .is_err()
        {
            return;
        }
        let core = Arc::clone(&self.core);
        tokio::spawn(async move {
            loop {
                tokio::time::sleep(core.config.poll_interval).await;
                if core.subscribers.load(Ordering::SeqCst) == 0
                    || !core.visible.load(Ordering::SeqCst)
                {
                    core.poll_running.store(false, Ordering::SeqCst);
                    return;
                }
                let _ = refresh_coalesced(&core).await;
            }
        });
    }
}

/// Разрыв текущего api: снимок сразу stale, link != Connected; сигнал supervisor'у.
async fn on_disconnect<P: ApiProvider>(core: &Arc<Core<P>>, task_epoch: u64) {
    let mut st = core.state.lock().await;
    if st.epoch != task_epoch {
        return; // api уже заменён — старый watch-цикл.
    }
    st.epoch += 1;
    st.attempt += 1;
    let attempt = st.attempt;
    let next_retry_ms = st.backoff.next_ms(attempt);
    let before = st.snapshot.clone();
    st.snapshot.link = LinkState::Reconnecting {
        attempt,
        next_retry_ms,
    };
    st.snapshot.stale = true;
    bump(&mut st.snapshot, &before);
    let _ = core.disconnect_tx.send(task_epoch).await;
}

/// Один полёт переподключения за раз: backoff → connect → state.get + события.
async fn supervisor_loop<P: ApiProvider>(
    core: Arc<Core<P>>,
    mut disconnect_rx: mpsc::Receiver<u64>,
) {
    while disconnect_rx.recv().await.is_some() {
        let delay = {
            let st = core.state.lock().await;
            match &st.snapshot.link {
                LinkState::Reconnecting { next_retry_ms, .. } => *next_retry_ms,
                _ => core.config.backoff_base_ms,
            }
        };
        tokio::time::sleep(Duration::from_millis(delay)).await;
        loop {
            match core.provider.connect().await {
                Ok(api) => {
                    let api = Arc::new(api);
                    let epoch = {
                        let mut st = core.state.lock().await;
                        st.api = Some(Arc::clone(&api));
                        st.attempt = 0;
                        let before = st.snapshot.clone();
                        st.snapshot.link = LinkState::Connected;
                        st.snapshot.stale = false;
                        st.snapshot.generation = st.epoch;
                        bump(&mut st.snapshot, &before);
                        st.epoch
                    };
                    spawn_watch(&core, epoch).await;
                    spawn_events(&core).await;
                    // После успешного переподключения: state.get и переподписка событий.
                    let _ = refresh_coalesced(&core).await;
                    break;
                }
                Err(_) => {
                    let delay = {
                        let mut st = core.state.lock().await;
                        st.attempt += 1;
                        let attempt = st.attempt;
                        let next_retry_ms = st.backoff.next_ms(attempt);
                        let before = st.snapshot.clone();
                        st.snapshot.link = LinkState::Reconnecting {
                            attempt,
                            next_retry_ms,
                        };
                        bump(&mut st.snapshot, &before);
                        next_retry_ms
                    };
                    tokio::time::sleep(Duration::from_millis(delay)).await;
                }
            }
        }
    }
}

async fn spawn_supervisor<P: ApiProvider>(core: &Arc<Core<P>>) {
    let rx = core.disconnect_rx.lock().await.take();
    let Some(rx) = rx else { return };
    let core = Arc::clone(core);
    tokio::spawn(async move { supervisor_loop(core, rx).await });
}

async fn spawn_watch<P: ApiProvider>(core: &Arc<Core<P>>, epoch: u64) {
    let rx = {
        let st = core.state.lock().await;
        match &st.api {
            Some(api) => api.connection_state(),
            None => return,
        }
    };
    let core = Arc::clone(core);
    tokio::spawn(async move {
        let mut rx = rx;
        while rx.changed().await.is_ok() {
            if *rx.borrow_and_update() == LinkState::Disconnected {
                on_disconnect(&core, epoch).await;
                return;
            }
        }
        // Канал закрыт (api заменён или удалён) — разрыв, если эпоха ещё наша.
        on_disconnect(&core, epoch).await;
    });
}

async fn spawn_events<P: ApiProvider>(core: &Arc<Core<P>>) {
    let rx = {
        let st = core.state.lock().await;
        match &st.api {
            Some(api) => api.subscribe_events(),
            None => return,
        }
    };
    let core = Arc::clone(core);
    tokio::spawn(async move { event_loop(core, rx).await });
}

async fn event_loop<P: ApiProvider>(core: Arc<Core<P>>, mut rx: mpsc::Receiver<Event>) {
    while let Some(event) = rx.recv().await {
        let resync = {
            let mut st = core.state.lock().await;
            match st.event_cursor.clone() {
                None => {
                    st.event_cursor = Some((event.instance_id.clone(), event.seq));
                    false
                }
                Some((instance, last)) => {
                    if instance != event.instance_id {
                        st.event_cursor = Some((event.instance_id.clone(), event.seq));
                        true
                    } else if event.seq <= last {
                        false // дубль — без эффекта.
                    } else if event.seq > last + 1 {
                        // Пропуск событий — RESYNC_REQUIRED — повторный state.get.
                        st.event_cursor = Some((instance, event.seq));
                        true
                    } else {
                        st.event_cursor = Some((instance, event.seq));
                        false
                    }
                }
            }
        };
        if resync {
            let _ = refresh_coalesced(&core).await;
        }
    }
}

async fn refresh_coalesced<P: ApiProvider>(core: &Arc<Core<P>>) -> Result<Value, CoreCallError> {
    let (leader, rx, epoch) = {
        let mut st = core.state.lock().await;
        let epoch = st.epoch;
        match st.flight.take() {
            Some((flight_epoch, flight)) if flight_epoch == epoch => {
                let rx = flight.tx.subscribe();
                st.flight = Some((flight_epoch, flight));
                (false, rx, epoch)
            }
            _ => {
                let flight = Flight::new();
                let rx = flight.tx.subscribe();
                st.flight = Some((epoch, flight));
                (true, rx, epoch)
            }
        }
    };
    if !leader {
        let mut rx = rx;
        let outcome = if rx.wait_for(|value| value.is_some()).await.is_ok() {
            rx.borrow_and_update().clone()
        } else {
            None
        };
        return match outcome {
            Some(Ok(value)) => Ok(value),
            Some(Err(error)) => Err(error),
            None => Err(CoreCallError::Disconnected),
        };
    }
    let result = refresh_once(core).await;
    {
        let mut st = core.state.lock().await;
        // Полёт своей эпохи: разослать результат и закрыть. Чужой (старший) — не трогать.
        if matches!(&st.flight, Some((flight_epoch, _)) if *flight_epoch == epoch) {
            if let Some((_, flight)) = &st.flight {
                let _ = flight.tx.send(Some(result.clone()));
            }
            st.flight = None;
        }
    }
    result
}

async fn refresh_once<P: ApiProvider>(core: &Arc<Core<P>>) -> Result<Value, CoreCallError> {
    let (api, epoch) = {
        let st = core.state.lock().await;
        (st.api.clone(), st.epoch)
    };
    let Some(api) = api else {
        return Err(CoreCallError::Disconnected);
    };
    let generation_at_request = api.generation();
    let result = api
        .request("state.get", json!({}), core.config.request_timeout)
        .await;
    // Гонка поколений: ответ при generation/эпохе меньше текущей отбрасывается.
    {
        let st = core.state.lock().await;
        let current = st.api.as_ref().map(|api| api.generation());
        if st.epoch != epoch || current != Some(generation_at_request) {
            return Err(CoreCallError::Disconnected);
        }
    }
    let mut st = core.state.lock().await;
    match result {
        Ok(value) => {
            apply_state(&mut st, &value);
            Ok(value)
        }
        Err(error) => {
            let before = st.snapshot.clone();
            st.snapshot.last_error = Some(view_error(&error));
            bump(&mut st.snapshot, &before);
            Err(error)
        }
    }
}

/// Разбор результата `state.get` в снимок. Поля контракта: `revision`,
/// `instance_id`, `event_seq`, `data.connection.status` / `data.session.state`,
/// `data.session.generation`, `data.active_profile`, `data.mode`.
fn apply_state<P: ApiProvider>(st: &mut Mutable<P>, value: &Value) {
    let before = st.snapshot.clone();
    let data = value.get("data");
    let config_rev = value
        .get("config_rev")
        .and_then(Value::as_u64)
        .or_else(|| {
            data.and_then(|d| d.get("config_rev"))
                .and_then(Value::as_u64)
        })
        .or_else(|| value.get("revision").and_then(Value::as_u64));
    let instance_id = value
        .get("instance_id")
        .and_then(Value::as_str)
        .map(str::to_string);
    let session_raw = data
        .and_then(|d| {
            d.get("connection")
                .and_then(|c| c.get("status"))
                .and_then(Value::as_str)
        })
        .or_else(|| {
            data.and_then(|d| {
                d.get("session")
                    .and_then(|s| s.get("state"))
                    .and_then(Value::as_str)
            })
        });
    let session = session_raw
        .map(SessionState::from_core)
        .unwrap_or(SessionState::Unknown);
    let session_generation = data
        .and_then(|d| d.get("session"))
        .and_then(|s| s.get("generation"))
        .and_then(Value::as_u64);
    let profile_id = data
        .and_then(|d| d.get("active_profile"))
        .and_then(Value::as_str)
        .or_else(|| data.and_then(|d| d.get("profile")).and_then(Value::as_str));
    let profile = ProfileInfo {
        id: profile_id.map(str::to_string),
        name: None,
        active: profile_id.is_some_and(|id| !id.is_empty()),
    };
    let mode = data
        .and_then(|d| d.get("mode"))
        .and_then(Value::as_str)
        .map(str::to_string);
    let routing_mode = data
        .and_then(|d| d.get("routing_mode"))
        .and_then(Value::as_str)
        .map(str::to_string);

    st.snapshot.config_rev = config_rev;
    st.snapshot.instance_id = instance_id;
    st.snapshot.session = session;
    st.snapshot.session_generation = session_generation;
    st.snapshot.profile = profile;
    st.snapshot.mode = mode;
    st.snapshot.routing_mode = routing_mode;
    st.snapshot.last_success_at = Some(utc_now_secs());
    st.snapshot.last_error = None;
    if let (Some(instance), Some(seq)) = (
        st.snapshot.instance_id.clone(),
        value.get("event_seq").and_then(Value::as_u64),
    ) {
        st.event_cursor = Some((instance, seq));
    }
    bump(&mut st.snapshot, &before);
}

fn bump(snapshot: &mut StateSnapshot, before: &StateSnapshot) {
    if semantic_changed(snapshot, before) {
        snapshot.seq += 1;
    }
}

/// Обрыв соединения до вызова ядра: стабильный код для UI.
fn disconnected_failure() -> CommandOutcome {
    CommandOutcome::Failed {
        kind: "disconnected".to_string(),
        message: CoreCallError::Disconnected.to_string(),
    }
}

/// Стабильный вид ошибки чтения (ТЗ R5/R7): тайм-аут/обрыв — стабильные коды,
/// прочее — вид ошибки (RPC — имя кода).
fn read_error_kind(error: &CoreCallError) -> String {
    match error {
        CoreCallError::Timeout => "timeout".to_string(),
        CoreCallError::Disconnected => "disconnected".to_string(),
        other => other.kind().to_string(),
    }
}

/// Ошибка чтения: тайм-аут/обрыв — стабильные коды ТЗ R5, прочее — вид ошибки.
fn read_failure(error: &CoreCallError) -> CommandOutcome {
    CommandOutcome::Failed {
        kind: read_error_kind(error),
        message: error.to_string(),
    }
}

fn view_error(error: &CoreCallError) -> CoreViewError {
    CoreViewError {
        kind: error.kind().to_string(),
        message: error.to_string(),
    }
}

fn utc_now_secs() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs()
}
