//! Тестовый демон ядра (P6-prep): TCP-сервер JSON-RPC, совместимый с
//! `core-client` (кадр на строку, id из запроса возвращается как есть), для
//! живой приёмки GUI (P6, E01–E12) без настоящего `bypass-manager`.
//!
//! Демон не трогает системную сеть: слушает только 127.0.0.1. Токен сеанса
//! живёт только в `endpoint.json` и параметрах `core.hello`; в `calls.log`
//! токен маскируется. Состояние (профили, ревизия, сеанс) сохраняется в
//! `<data-dir>\test-core-state.json` — перезапуск демона данные не теряет.
//!
//! Управление (E10) — файл `<data-dir>\control.txt` (опрос раз в 200 мс):
//! `drop` — разорвать соединения (listener жив), `down` — закрыть соединения
//! и listener, удалить `endpoint.json`, `up` — снова слушать и переписать
//! `endpoint.json`, `quit` — корректный выход. Команда выполняется один раз,
//! файл затирается.

use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use protocol::FrameDecoder;
use protocol::rpc::{
    CODE_INVALID_PARAMS, CODE_INVALID_REQUEST, CODE_METHOD_NOT_FOUND, CODE_PARSE_ERROR,
    CODE_PERMISSION_DENIED,
};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream};
use tokio::sync::{Mutex, broadcast, mpsc, oneshot};
use uuid::Uuid;

mod fixtures;

/// Версия ядра в ответе `core.hello`.
pub const CORE_VERSION: &str = "test-core 0.1";

/// Интервал опроса `control.txt` (E10).
const CONTROL_POLL: Duration = Duration::from_millis(200);

/// Задержка перехода сеанса (starting→running, stopping→stopped).
const TRANSITION_DELAY: Duration = Duration::from_millis(400);

/// Допустимые значения сеанса (контракт `state.get`).
const SESSION_STATES: [&str; 4] = ["stopped", "starting", "running", "stopping"];

/// Команды, меняющие конфигурацию (ревизия `config_rev` растёт).
const CONFIG_MUTATIONS: [&str; 17] = [
    "profiles.apply",
    "profiles.save",
    "profiles.delete",
    "connection.select",
    "settings.patch",
    "zapret.set_strategy",
    "modules.enable",
    "modules.disable",
    "modules.settings.update",
    "service_catalog.import",
    "transfer.import",
    "transfer.restore",
    "updater.policy.set",
    "updater.modules.apply",
    "updater.modules.rollback",
    "routes.apply",
    "routes.rollback",
];

/// Набор фикстур начальных данных.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Fixture {
    /// Формы чтений из `apps/ui/src/fixtures.rs` (профили, модули, проверки).
    Ui,
    /// Минимальный снимок как у `state::fake::default_state`.
    Fake,
}

impl Fixture {
    pub fn parse(name: &str) -> Option<Self> {
        match name {
            "ui" => Some(Self::Ui),
            "fake" => Some(Self::Fake),
            _ => None,
        }
    }
}

/// Параметры запуска демона.
#[derive(Debug, Clone)]
pub struct Config {
    pub data_dir: PathBuf,
    /// Порт для прослушивания; 0 — эфемерный.
    pub port: u16,
    pub fixture: Fixture,
    /// Не печатать строку «listening» (тесты).
    pub quiet: bool,
}

/// Канал закрытия listener-задачи: `Some(ack)` — запросить подтверждение
/// закрытия (команда down), `None` — просто закрыть.
type CloseSender = mpsc::Sender<Option<oneshot::Sender<()>>>;
type CloseReceiver = mpsc::Receiver<Option<oneshot::Sender<()>>>;

/// Профиль в состоянии демона.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Profile {
    pub id: String,
    pub name: String,
}

/// Сохраняемое состояние демона (`test-core-state.json`).
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CoreState {
    pub config_rev: u64,
    pub session: String,
    pub session_generation: u64,
    pub active_profile: String,
    pub event_seq: u64,
    pub profiles: Vec<Profile>,
}

impl CoreState {
    fn default_for(fixture: Fixture) -> Self {
        match fixture {
            Fixture::Ui => Self {
                config_rev: 12,
                session: "stopped".into(),
                session_generation: 0,
                active_profile: "povsednevny".into(),
                event_seq: 0,
                profiles: fixtures::UI_PROFILES
                    .iter()
                    .map(|(id, name)| Profile {
                        id: (*id).into(),
                        name: (*name).into(),
                    })
                    .collect(),
            },
            Fixture::Fake => Self {
                config_rev: 5,
                session: "stopped".into(),
                session_generation: 0,
                active_profile: "default".into(),
                event_seq: 0,
                profiles: vec![Profile {
                    id: "default".into(),
                    name: "Default".into(),
                }],
            },
        }
    }
}

/// Общие данные демона: состояние, рассылка событий, путь сохранения.
struct Shared {
    core: Mutex<CoreState>,
    events: broadcast::Sender<Value>,
    instance_id: String,
    state_path: PathBuf,
}

impl Shared {
    async fn persist(&self, state: &CoreState) {
        if let Ok(bytes) = serde_json::to_vec(state) {
            let _ = std::fs::write(&self.state_path, bytes);
        }
    }

    /// Событие ядра: `Event::from_frame` (`state::api`) требует instance_id,
    /// seq и topic в params; seq растёт на 1 (пропуск — RESYNC_REQUIRED).
    fn emit(&self, state: &mut CoreState) {
        state.event_seq += 1;
        let frame = json!({
            "jsonrpc": "2.0",
            "method": "event",
            "params": {
                "instance_id": self.instance_id,
                "seq": state.event_seq,
                "topic": "state.changed",
                "data": {"session": state.session, "config_rev": state.config_rev},
            },
        });
        let _ = self.events.send(frame);
    }
}

/// Демон: токен, фикстура, соединения, журнал вызовов.
pub struct Daemon {
    shared: Arc<Shared>,
    token: String,
    fixture: Fixture,
    conns: Mutex<Vec<mpsc::Sender<()>>>,
    calls_log: std::sync::Mutex<()>,
    calls_path: PathBuf,
}

impl Daemon {
    /// Обработка кадра-запроса: ответ с тем же id (или null при разборе).
    async fn handle_request(&self, frame: &Value) -> Value {
        let id = frame.get("id").cloned().unwrap_or(Value::Null);
        let Some(method) = frame.get("method").and_then(Value::as_str) else {
            return error_response(id, CODE_INVALID_REQUEST, "кадр без method");
        };
        let params = frame.get("params").cloned().unwrap_or(Value::Null);
        self.log_call(method, &params).await;
        match self.dispatch(method, &params).await {
            Ok(result) => json!({"jsonrpc": "2.0", "id": id, "result": result}),
            Err((code, message)) => {
                let kind = protocol::rpc::ErrorCode::from_code(code).name();
                json!({
                    "jsonrpc": "2.0",
                    "id": id,
                    "error": {"code": code, "message": message, "data": {"kind": kind}},
                })
            }
        }
    }

    async fn dispatch(&self, method: &str, params: &Value) -> Result<Value, (i64, String)> {
        match method {
            "core.hello" => {
                let token = params.get("token").and_then(Value::as_str).unwrap_or("");
                if token != self.token {
                    return Err((CODE_PERMISSION_DENIED, "неверный токен сеанса".into()));
                }
                Ok(json!({
                    "api_version": 1,
                    "core_version": CORE_VERSION,
                    "capabilities": ["state.read", "state.write", "events", "profiles", "routing"],
                    "instance_id": self.shared.instance_id,
                    "mode": "ready",
                }))
            }
            "state.get" => {
                let state = self.shared.core.lock().await;
                Ok(state_get(&self.shared.instance_id, &state))
            }
            _ => match state::gateway::classify(method) {
                Some(state::gateway::Access::Read) => self.read_method(method).await,
                Some(state::gateway::Access::Command) => self.command_method(method, params).await,
                None => Err((CODE_METHOD_NOT_FOUND, format!("метод {method} не найден"))),
            },
        }
    }

    /// Чтение: фикстура «ui» — формы экранов; «fake» — пустой объект.
    async fn read_method(&self, method: &str) -> Result<Value, (i64, String)> {
        if self.fixture == Fixture::Fake {
            return Ok(json!({}));
        }
        let state = self.shared.core.lock().await;
        let value = match method {
            "profiles.list" => fixtures::profiles_list(&state.active_profile),
            "settings.get" => {
                json!({"config_rev": state.config_rev, "autostart": false, "language": "ru"})
            }
            "routing.state" => json!({
                "mode": "profile",
                "active_profile": state.active_profile,
                "config_rev": state.config_rev,
                "rules_applied": 3,
            }),
            "modules.list" => fixtures::modules(),
            "health.get" | "health.run" | "core.health" => fixtures::health(),
            "connections.list" => fixtures::connections(),
            "routes.list" => fixtures::routes(),
            "networks.list" => fixtures::networks(),
            "quality.nodes" => fixtures::quality_nodes(),
            "quality.history" => fixtures::quality_history(),
            "jobs.list" | "jobs.get" => fixtures::jobs(),
            "updater.status" => fixtures::updater_status(),
            "reachability.status" => fixtures::reachability(),
            "checks.run" => json!({"status": "ok", "checked_at": utc_now_secs()}),
            _ => json!({}),
        };
        Ok(value)
    }

    /// Команда: `{ok:true, operation_id, config_rev}` + изменение состояния.
    async fn command_method(&self, method: &str, params: &Value) -> Result<Value, (i64, String)> {
        let operation_id = params.get("operation_id").cloned().unwrap_or(Value::Null);
        let mut state = self.shared.core.lock().await;
        match method {
            "connection.start" => {
                if state.session == "stopped" {
                    state.session = "starting".into();
                    self.shared.persist(&state).await;
                    self.shared.emit(&mut state);
                    schedule_transition(Arc::clone(&self.shared), "starting", "running", true);
                }
            }
            "connection.stop" => {
                if matches!(state.session.as_str(), "running" | "starting") {
                    state.session = "stopping".into();
                    self.shared.persist(&state).await;
                    self.shared.emit(&mut state);
                    schedule_transition(Arc::clone(&self.shared), "stopping", "stopped", false);
                }
            }
            "connection.restart" => {
                state.session = "stopping".into();
                self.shared.persist(&state).await;
                self.shared.emit(&mut state);
                schedule_restart(Arc::clone(&self.shared));
            }
            "connection.select" | "profiles.apply" => {
                let Some(profile_id) = params.get("profile_id").and_then(Value::as_str) else {
                    return Err((CODE_INVALID_PARAMS, "нет profile_id".into()));
                };
                if !state
                    .profiles
                    .iter()
                    .any(|profile| profile.id == profile_id)
                {
                    return Err((
                        CODE_INVALID_PARAMS,
                        format!("профиль {profile_id} не найден"),
                    ));
                }
                state.active_profile = profile_id.into();
                state.config_rev += 1;
                self.shared.persist(&state).await;
                self.shared.emit(&mut state);
            }
            "profiles.save" => {
                let Some(id) = params
                    .get("id")
                    .and_then(Value::as_str)
                    .filter(|id| !id.is_empty())
                else {
                    return Err((CODE_INVALID_PARAMS, "нет id профиля".into()));
                };
                let name = params
                    .get("name")
                    .and_then(Value::as_str)
                    .unwrap_or(id)
                    .to_string();
                match state.profiles.iter_mut().find(|profile| profile.id == id) {
                    Some(profile) => profile.name = name,
                    None => state.profiles.push(Profile {
                        id: id.into(),
                        name,
                    }),
                }
                state.config_rev += 1;
                self.shared.persist(&state).await;
                self.shared.emit(&mut state);
            }
            "profiles.delete" => {
                let Some(id) = params.get("id").and_then(Value::as_str) else {
                    return Err((CODE_INVALID_PARAMS, "нет id профиля".into()));
                };
                state.profiles.retain(|profile| profile.id != id);
                if state.active_profile == id {
                    state.active_profile = state
                        .profiles
                        .first()
                        .map(|profile| profile.id.clone())
                        .unwrap_or_default();
                }
                state.config_rev += 1;
                self.shared.persist(&state).await;
                self.shared.emit(&mut state);
            }
            other if CONFIG_MUTATIONS.contains(&other) => {
                state.config_rev += 1;
                self.shared.persist(&state).await;
                self.shared.emit(&mut state);
            }
            _ => {}
        }
        Ok(json!({
            "ok": true,
            "operation_id": operation_id,
            "config_rev": state.config_rev,
        }))
    }

    /// Журнал вызовов: одна строка JSON на запрос; токен `core.hello` — "***".
    async fn log_call(&self, method: &str, params: &Value) {
        let _guard = match self.calls_log.lock() {
            Ok(guard) => guard,
            Err(_) => return,
        };
        let mut logged = match params {
            Value::Object(map) => Value::Object(map.clone()),
            _ => json!({}),
        };
        if method == "core.hello" && logged.get("token").is_some() {
            logged["token"] = json!("***");
        }
        let line = json!({"ts": iso_now(), "method": method, "params": logged});
        let Ok(mut text) = serde_json::to_string(&line) else {
            return;
        };
        text.push('\n');
        let opened = std::fs::OpenOptions::new()
            .append(true)
            .create(true)
            .open(&self.calls_path);
        if let Ok(mut file) = opened {
            let _ = file.write_all(text.as_bytes());
        }
    }
}

/// Демон до первой команды `quit` (или ошибки ввода-вывода).
pub async fn run(config: Config) -> std::io::Result<()> {
    std::fs::create_dir_all(&config.data_dir)?;
    let state_path = config.data_dir.join("test-core-state.json");
    let calls_path = config.data_dir.join("calls.log");
    let endpoint_path = config.data_dir.join("endpoint.json");
    let control_path = config.data_dir.join("control.txt");

    let (events, _) = broadcast::channel(64);
    let shared = Arc::new(Shared {
        core: Mutex::new(load_state(&state_path, config.fixture)),
        events,
        instance_id: format!("test-core-{}", std::process::id()),
        state_path,
    });
    let token = new_token();
    let daemon = Arc::new(Daemon {
        shared: Arc::clone(&shared),
        token: token.clone(),
        fixture: config.fixture,
        conns: Mutex::new(Vec::new()),
        calls_log: std::sync::Mutex::new(()),
        calls_path,
    });

    let listener = bind(config.port).await?;
    let mut port = listener.local_addr()?.port();
    let mut listening = true;
    let (close_tx, close_rx): (CloseSender, CloseReceiver) = mpsc::channel(1);
    spawn_listener(listener, close_rx, Arc::clone(&daemon));
    write_endpoint(&endpoint_path, port, &token)?;
    if !config.quiet {
        println!(
            "test-core: listening 127.0.0.1:{port}; data: {}",
            config.data_dir.display()
        );
    }

    let mut close_tx = close_tx;
    let mut tick = tokio::time::interval(CONTROL_POLL);
    loop {
        tick.tick().await;
        let Some(command) = read_control(&control_path) else {
            continue;
        };
        match command.as_str() {
            "drop" => close_connections(&daemon).await,
            "down" => {
                close_connections(&daemon).await;
                // Ждём подтверждения: сокет закрыт, новый клиент уже получит отказ.
                let (ack_tx, ack_rx) = oneshot::channel();
                let _ = close_tx.send(Some(ack_tx)).await;
                let _ = ack_rx.await;
                let _ = std::fs::remove_file(&endpoint_path);
                listening = false;
            }
            "up" => {
                // Слушатель после `down` закрыт: занимаем порт (или новый).
                if !listening {
                    let listener = match bind(config.port).await {
                        Ok(listener) => listener,
                        Err(_) => bind(0).await?,
                    };
                    port = listener.local_addr()?.port();
                    let (next_tx, next_rx) = mpsc::channel(1);
                    spawn_listener(listener, next_rx, Arc::clone(&daemon));
                    close_tx = next_tx;
                    listening = true;
                }
                write_endpoint(&endpoint_path, port, &token)?;
            }
            "quit" => {
                let _ = std::fs::remove_file(&endpoint_path);
                let _ = std::fs::write(&control_path, b"");
                return Ok(());
            }
            _ => continue,
        }
        // Команда выполнена один раз: затираем файл.
        let _ = std::fs::write(&control_path, b"");
    }
}

async fn bind(port: u16) -> std::io::Result<TcpListener> {
    TcpListener::bind(("127.0.0.1", port)).await
}

fn spawn_listener(listener: TcpListener, mut close: CloseReceiver, daemon: Arc<Daemon>) {
    tokio::spawn(async move {
        loop {
            tokio::select! {
                accepted = listener.accept() => {
                    let Ok((stream, _addr)) = accepted else { break };
                    let (drop_tx, drop_rx) = mpsc::channel(1);
                    daemon.conns.lock().await.push(drop_tx);
                    let daemon = Arc::clone(&daemon);
                    tokio::spawn(async move {
                        handle_conn(stream, daemon, drop_rx).await;
                    });
                }
                msg = close.recv() => {
                    if let Some(Some(ack)) = msg {
                        let _ = ack.send(());
                    }
                    break;
                }
            }
        }
    });
}

async fn close_connections(daemon: &Arc<Daemon>) {
    let senders: Vec<mpsc::Sender<()>> = daemon.conns.lock().await.drain(..).collect();
    for sender in senders {
        let _ = sender.send(()).await;
    }
}

/// Одно соединение: запросы по кадрам, ответы, события рассылки, `drop`.
async fn handle_conn(stream: TcpStream, daemon: Arc<Daemon>, mut drop_rx: mpsc::Receiver<()>) {
    let (mut reader, mut writer) = tokio::io::split(stream);
    let mut decoder = FrameDecoder::new();
    let mut buffer = vec![0u8; 64 * 1024];
    let mut events = daemon.shared.events.subscribe();
    loop {
        tokio::select! {
            read = reader.read(&mut buffer) => {
                match read {
                    Ok(0) => break,
                    Ok(count) => {
                        for frame in decoder.feed(&buffer[..count]) {
                            let response = match frame {
                                Ok(value) => daemon.handle_request(&value).await,
                                Err(error) => error_response(
                                    Value::Null,
                                    CODE_PARSE_ERROR,
                                    &error.to_string(),
                                ),
                            };
                            if write_frame(&mut writer, &response).await.is_err() {
                                return;
                            }
                        }
                    }
                    Err(_) => break,
                }
            }
            event = events.recv() => {
                let Ok(frame) = event else { break };
                if write_frame(&mut writer, &frame).await.is_err() {
                    break;
                }
            }
            _ = drop_rx.recv() => break,
        }
    }
}

async fn write_frame<W>(writer: &mut W, value: &Value) -> std::io::Result<()>
where
    W: AsyncWriteExt + Unpin,
{
    let mut bytes =
        serde_json::to_vec(value).map_err(|error| std::io::Error::other(error.to_string()))?;
    bytes.push(b'\n');
    writer.write_all(&bytes).await
}

/// Снимок `state.get`: поля разбирает `state::machine::apply_state`
/// (config_rev, data.connection.status, data.session, data.active_profile).
fn state_get(instance_id: &str, state: &CoreState) -> Value {
    let desired = if matches!(state.session.as_str(), "starting" | "running") {
        "on"
    } else {
        "off"
    };
    json!({
        "instance_id": instance_id,
        "seq": state.event_seq,
        "config_rev": state.config_rev,
        "catalog_rev": 1,
        "level": "off",
        "connection": {"desired": desired, "actual": state.session, "selected": null},
        "event_seq": state.event_seq,
        "revision": state.config_rev,
        "data": {
            "connection": {"status": state.session},
            "session": {"state": state.session, "generation": state.session_generation},
            "active_profile": state.active_profile,
            "mode": "manual",
        },
    })
}

/// Отложенный переход сеанса `from → to` (после ответа на команду).
fn schedule_transition(
    shared: Arc<Shared>,
    from: &'static str,
    to: &'static str,
    bump_generation: bool,
) {
    tokio::spawn(async move {
        tokio::time::sleep(TRANSITION_DELAY).await;
        let mut state = shared.core.lock().await;
        if state.session == from {
            state.session = to.into();
            if bump_generation {
                state.session_generation += 1;
            }
            shared.persist(&state).await;
            shared.emit(&mut state);
        }
    });
}

/// Перезапуск: stopping → starting → running (две задержки в одной задаче).
fn schedule_restart(shared: Arc<Shared>) {
    tokio::spawn(async move {
        tokio::time::sleep(TRANSITION_DELAY).await;
        let mut state = shared.core.lock().await;
        if state.session == "stopping" {
            state.session = "starting".into();
            shared.persist(&state).await;
            shared.emit(&mut state);
        }
        drop(state);
        tokio::time::sleep(TRANSITION_DELAY).await;
        let mut state = shared.core.lock().await;
        if state.session == "starting" {
            state.session = "running".into();
            state.session_generation += 1;
            shared.persist(&state).await;
            shared.emit(&mut state);
        }
    });
}

fn load_state(path: &Path, fixture: Fixture) -> CoreState {
    std::fs::read_to_string(path)
        .ok()
        .and_then(|text| serde_json::from_str::<CoreState>(&text).ok())
        .filter(|state: &CoreState| SESSION_STATES.contains(&state.session.as_str()))
        .unwrap_or_else(|| CoreState::default_for(fixture))
}

/// Токен сеанса: 64 hex-символа (два UUID v4); живёт только в endpoint.json.
fn new_token() -> String {
    format!("{}{}", Uuid::new_v4().simple(), Uuid::new_v4().simple())
}

fn write_endpoint(path: &Path, port: u16, token: &str) -> std::io::Result<()> {
    let value = json!({"transport": "tcp", "host": "127.0.0.1", "port": port, "token": token});
    let bytes =
        serde_json::to_vec(&value).map_err(|error| std::io::Error::other(error.to_string()))?;
    std::fs::write(path, bytes)
}

fn read_control(path: &Path) -> Option<String> {
    std::fs::read_to_string(path)
        .ok()
        .map(|text| text.trim().to_ascii_lowercase())
        .filter(|command| !command.is_empty())
}

fn error_response(id: Value, code: i64, message: &str) -> Value {
    let kind = protocol::rpc::ErrorCode::from_code(code).name();
    json!({
        "jsonrpc": "2.0",
        "id": id,
        "error": {"code": code, "message": message, "data": {"kind": kind}},
    })
}

/// Метка времени ISO 8601 UTC (`2026-12-30T12:00:00Z`).
fn iso_now() -> String {
    let secs = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs() as i64;
    iso_from_epoch(secs)
}

fn iso_from_epoch(secs: i64) -> String {
    let days = secs.div_euclid(86_400);
    let rest = secs.rem_euclid(86_400);
    let (year, month, day) = civil_from_days(days);
    format!(
        "{year:04}-{month:02}-{day:02}T{:02}:{:02}:{:02}Z",
        rest / 3600,
        (rest % 3600) / 60,
        rest % 60
    )
}

/// Гражданская дата из дней epoch (алгоритм Hinnant): 0 → 1970-01-01.
fn civil_from_days(days: i64) -> (i64, u32, u32) {
    let shifted = days + 719_468;
    let era = if shifted >= 0 {
        shifted
    } else {
        shifted - 146_096
    } / 146_097;
    let day_of_era = (shifted - era * 146_097) as u64;
    let year_of_era =
        (day_of_era - day_of_era / 1460 + day_of_era / 36_524 - day_of_era / 146_096) / 365;
    let year = year_of_era as i64 + era * 400;
    let day_of_year = day_of_era - (365 * year_of_era + year_of_era / 4 - year_of_era / 100);
    let month_plus = (5 * day_of_year + 2) / 153;
    let day = (day_of_year - (153 * month_plus + 2) / 5 + 1) as u32;
    let month = if month_plus < 10 {
        month_plus + 3
    } else {
        month_plus - 9
    } as u32;
    let year = if month <= 2 { year + 1 } else { year };
    (year, month, day)
}

fn utc_now_secs() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn iso_epoch_zero_is_1970() {
        assert_eq!(iso_from_epoch(0), "1970-01-01T00:00:00Z");
    }

    #[test]
    fn iso_known_dates() {
        // 2026-12-30T12:34:56Z — 1798634096 секунд epoch.
        assert_eq!(iso_from_epoch(1_798_634_096), "2026-12-30T12:34:56Z");
        assert_eq!(iso_from_epoch(1_735_689_600), "2025-01-01T00:00:00Z");
    }

    #[test]
    fn iso_now_shape() {
        let now = iso_now();
        assert_eq!(now.len(), 20);
        assert!(now.ends_with('Z'));
        assert_eq!(now.chars().filter(|c| *c == '-').count(), 2);
    }

    #[test]
    fn default_states_match_fixtures() {
        let ui = CoreState::default_for(Fixture::Ui);
        assert_eq!(ui.config_rev, 12);
        assert_eq!(ui.session, "stopped");
        assert_eq!(ui.active_profile, "povsednevny");
        assert_eq!(ui.profiles.len(), 6);
        let fake = CoreState::default_for(Fixture::Fake);
        assert_eq!(fake.config_rev, 5);
        assert_eq!(fake.active_profile, "default");
    }

    #[test]
    fn state_get_fields_for_machine_apply_state() {
        let state = CoreState::default_for(Fixture::Ui);
        let value = state_get("test-core-1", &state);
        // apply_state читает config_rev, data.connection.status,
        // data.session.state/generation, data.active_profile, event_seq.
        assert_eq!(value["config_rev"], json!(12));
        assert_eq!(value["data"]["connection"]["status"], json!("stopped"));
        assert_eq!(value["data"]["session"]["state"], json!("stopped"));
        assert_eq!(value["data"]["session"]["generation"], json!(0));
        assert_eq!(value["data"]["active_profile"], json!("povsednevny"));
        assert_eq!(value["event_seq"], json!(0));
        assert_eq!(value["connection"]["desired"], json!("off"));
    }

    #[test]
    fn token_is_long_hex() {
        let token = new_token();
        assert!(token.len() >= 32);
        assert!(token.chars().all(|c| c.is_ascii_hexdigit()));
    }
}
