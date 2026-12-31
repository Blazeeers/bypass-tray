//! Приложение трея: [`AppState`] (единственное соединение с ядром),
//! pipe-сервер (снимки + намерения UI), команды через CommandGuard, запуск UI.
//!
//! Трей владеет соединением AppState; UI получает только снимки через pipe.
//! Токен не логируется: в журнал идут готовые сообщения без содержимого
//! endpoint.json и параметров `core.hello`.

use std::path::PathBuf;
use std::sync::{Arc, Mutex};
use std::time::Duration;

use core_client::{ClientConfig, read_endpoint};
use ipc_bridge::bridge::{IntentHandler, QueryHandler};
use ipc_bridge::protocol::{
    Intent as WireIntent, Outcome as WireOutcome, QueryOutcome as WireQueryOutcome,
    RespondAction as WireRespondAction,
};
use serde_json::Value;
use state::live::LiveProvider;
use state::{
    AppState, CommandOutcome, Config, CoreCallError, Intent, ReadOutcome, RespondActionKind,
    StateSnapshot, new_operation_id,
};
use tokio::sync::watch;
use windows_sys::Win32::Foundation::HWND;

use crate::log::TrayLog;

/// Интервал повторной попытки подключения к ядру (endpoint.json может появиться позже).
const CONNECT_RETRY: Duration = Duration::from_secs(5);
/// Интервал чтения снимка AppState для рассылки по каналу.
const SNAPSHOT_POLL: Duration = Duration::from_millis(250);
/// Анти-дребезг стопа (P6-fix D4): второй `connection.stop` не отправляется,
/// пока сеанс в переходе или предыдущий стоп отправлен менее назад.
const STOP_DEBOUNCE: Duration = Duration::from_secs(2);

/// Общие данные трея (доступ из окна и задач runtime).
pub struct AppShared {
    /// Слой состояния создаётся при первом успешном чтении endpoint.json.
    pub state: Mutex<Option<Arc<AppState<LiveProvider>>>>,
    /// Эндпоинт, по которому создан [`AppShared::state`]: ядро перезапускается
    /// со случайным портом и новым токеном (endpoint.json переписывается),
    /// трей перечитывает файл и при смене эндпоинта поднимает новый слой
    /// состояния (P6-fix D8).
    pub endpoint: Mutex<Option<core_client::EndpointInfo>>,
    /// Подписка на видимость: держит poll-цикл AppState живым (Drop — остановка).
    pub subscription: Mutex<Option<state::Subscription<LiveProvider>>>,
    /// Последний снимок (окно читает для подсказки/меню/выхода).
    pub latest: Mutex<StateSnapshot>,
    /// Момент последнего отправленного стопа (анти-дребезг F2/меню, P6-fix D4).
    pub last_stop_at: Mutex<Option<std::time::Instant>>,
    /// Последняя модель меню (id пунктов «Профиль»).
    pub menu_model: Mutex<Vec<crate::menu::MenuEntry>>,
    pub log: Arc<TrayLog>,
    pub pipe_name: String,
    pub ui_path: PathBuf,
    pub data_dir: PathBuf,
}

impl AppShared {
    pub fn new(data_dir: PathBuf, log: Arc<TrayLog>, pipe_name: String, ui_path: PathBuf) -> Self {
        Self {
            state: Mutex::new(None),
            endpoint: Mutex::new(None),
            subscription: Mutex::new(None),
            latest: Mutex::new(StateSnapshot::initial()),
            last_stop_at: Mutex::new(None),
            menu_model: Mutex::new(Vec::new()),
            log,
            pipe_name,
            ui_path,
            data_dir,
        }
    }

    /// Убедиться в состоянии: endpoint.json прочитан, AppState создан и запущен.
    /// Файла нет — ядро не запущено (снимок остаётся Disconnected), без падения.
    ///
    /// endpoint.json перечитывается на каждом вызове: ядро при каждом старте
    /// берёт случайный порт и новый токен (P6-fix D8) — при смене host/port/
    /// token старый слой состояния сбрасывается и создаётся новый (без
    /// перезапуска трея).
    pub async fn ensure_state(&self) -> Option<Arc<AppState<LiveProvider>>> {
        let endpoint = match read_endpoint(&self.data_dir) {
            Ok(endpoint) => endpoint,
            Err(error) => {
                self.log.warn(&format!("ядро не запущено: {error}"));
                return None;
            }
        };
        {
            let guard = self.state.lock().unwrap();
            let current = self.endpoint.lock().unwrap();
            if let Some(state) = guard
                .clone()
                .filter(|_| current.as_ref() == Some(&endpoint))
            {
                return Some(state);
            }
        }
        let state = Arc::new(AppState::new(
            LiveProvider::new(endpoint.clone(), ClientConfig::default()),
            Config::default(),
        ));
        // Подписка держит poll-цикл живым (видимость у трея всегда).
        let subscription = state.subscribe();
        let raced = {
            let mut guard = self.state.lock().unwrap();
            let mut current = self.endpoint.lock().unwrap();
            if current.as_ref() == Some(&endpoint) {
                // Другой вызов уже создал состояние для этого эндпоинта.
                guard.clone()
            } else {
                *guard = Some(Arc::clone(&state));
                *current = Some(endpoint);
                None
            }
        };
        if let Some(existing) = raced {
            return Some(existing);
        }
        // Старая подписка замещается — poll-цикл старого состояния останавливается.
        *self.subscription.lock().unwrap() = Some(subscription);
        if let Err(error) = state.start().await {
            self.log
                .warn(&format!("подключение к ядру не удалось: {error}"));
        }
        Some(state)
    }

    /// Анти-дребезг стопа (P6-fix D4): второй стоп не отправляется, пока
    /// сеанс в переходе (Starting/Stopping) или предыдущий стоп отправлен
    /// менее [`STOP_DEBOUNCE`] назад (снимок опрашивается раз в 250 мс и
    /// может отставать).
    pub fn stop_debounced(&self) -> bool {
        let session = self.latest.lock().unwrap().session.clone();
        if matches!(
            session,
            state::SessionState::Starting | state::SessionState::Stopping
        ) {
            return true;
        }
        self.last_stop_at
            .lock()
            .unwrap()
            .is_some_and(|at| at.elapsed() < STOP_DEBOUNCE)
    }

    /// Отметить отправку стопа (окно анти-дребезга — от [`AppShared::stop_debounced`]).
    pub fn note_stop_sent(&self) {
        *self.last_stop_at.lock().unwrap() = Some(std::time::Instant::now());
    }

    /// Цикл подключения: endpoint.json может появиться позже (ядро стартует после трея).
    pub async fn connect_loop(&self) {
        loop {
            let _ = self.ensure_state().await;
            tokio::time::sleep(CONNECT_RETRY).await;
        }
    }

    /// «Подключиться к ядру»: Refresh через CommandGuard; если состояния нет —
    /// `ensure_state` пробует подключение заново.
    pub async fn connect_core(&self) {
        let _ = self.command(Intent::Refresh).await;
    }

    /// Актуализация снимка (сон/возврат, меню).
    pub async fn refresh(&self) {
        let state = self.state.lock().unwrap().clone();
        if let Some(state) = state {
            let _ = state.refresh().await;
        }
    }

    /// Команда: тот же путь, что и intent из UI — CommandGuard (state).
    pub async fn command(&self, intent: Intent) -> CommandOutcome {
        let Some(state) = self.ensure_state().await else {
            return CommandOutcome::Failed {
                kind: "disconnected".to_string(),
                message: CoreCallError::Disconnected.to_string(),
            };
        };
        let outcome = state.apply_intent(intent).await;
        self.log
            .info(&format!("команда: {}", outcome_summary(&outcome)));
        outcome
    }

    /// Канал чтения (ТЗ R7): метод → значение. В журнал идут только метод и
    /// итог/время — значения чтений могут содержать данные пользователя.
    pub async fn read(&self, method: &str, params: Value) -> ReadOutcome {
        let Some(state) = self.ensure_state().await else {
            return ReadOutcome::Failed {
                kind: "disconnected".to_string(),
                message: CoreCallError::Disconnected.to_string(),
            };
        };
        let started = std::time::Instant::now();
        let outcome = state.read(method, params).await;
        self.log.info(&format!(
            "чтение {}: {} ({} мс)",
            method,
            read_outcome_summary(&outcome),
            started.elapsed().as_millis()
        ));
        outcome
    }

    /// Остановить сеанс (выход «Остановить и выйти»).
    pub async fn stop_session(&self) -> CommandOutcome {
        self.command(Intent::StopSession {
            operation_id: new_operation_id(),
        })
        .await
    }

    /// «Открыть»: запуск `ui.exe` рядом с tray.exe с аргументом `--pipe <имя>`.
    /// Если UI уже запущен — он сам сфокусирует окно (второй экземпляр не создаётся).
    pub fn open_ui(&self) {
        match std::process::Command::new(&self.ui_path)
            .arg("--pipe")
            .arg(&self.pipe_name)
            .spawn()
        {
            Ok(_) => self.log.info("UI запущен"),
            Err(error) => self.log.error(&format!("не удалось запустить UI: {error}")),
        }
    }
}

/// Обработчик намерений pipe-сервера: wire-намерение → CommandGuard → итог.
pub fn intent_handler(app: Arc<AppShared>) -> IntentHandler {
    Arc::new(move |intent: WireIntent| {
        let app = Arc::clone(&app);
        Box::pin(async move {
            let outcome = app.command(to_state_intent(intent)).await;
            to_wire_outcome(outcome)
        })
    })
}

/// Обработчик запросов чтения pipe-сервера (ТЗ R7): метод → [`AppShared::read`]
/// → итог. `id` запроса обработчик не получает: кадр `query_result` сервер
/// собирает из кадра клиента.
pub fn query_handler(app: Arc<AppShared>) -> QueryHandler {
    Arc::new(move |method: String, params: Value| {
        let app = Arc::clone(&app);
        Box::pin(async move {
            let outcome = app.read(&method, params).await;
            to_wire_query_outcome(outcome)
        })
    })
}

/// Цикл снимков: чтение AppState → watch-канал pipe-сервера → окно (подсказка).
/// `hwnd` — как usize: HWND — сырой указатель (!Send), через await не передаётся.
pub async fn snapshot_loop(app: Arc<AppShared>, hwnd: usize, snapshots: watch::Sender<Value>) {
    let mut last_seq = u64::MAX;
    loop {
        tokio::time::sleep(SNAPSHOT_POLL).await;
        let Some(state) = app.state.lock().unwrap().clone() else {
            continue;
        };
        let snapshot = state.snapshot().await;
        if snapshot.seq == last_seq {
            continue;
        }
        last_seq = snapshot.seq;
        *app.latest.lock().unwrap() = snapshot.clone();
        let value = serde_json::to_value(&snapshot).unwrap_or(Value::Null);
        let _ = snapshots.send(value);
        crate::win32::post_snapshot_changed(hwnd as HWND);
    }
}

/// Строка `SMOKE OK` (автотест запуска).
pub fn smoke_line(pid: u32, pipe: &str) -> String {
    format!("SMOKE OK pid={pid} pipe={pipe}")
}

/// Краткое описание итога команды для журнала (без секретов).
pub fn outcome_summary(outcome: &CommandOutcome) -> String {
    match outcome {
        CommandOutcome::Applied(_) => "принято".to_string(),
        CommandOutcome::Busy => "отклонено: команда того же вида уже в переходе".to_string(),
        CommandOutcome::StaleRevision { config_rev } => {
            format!("устаревшая ревизия: текущая {config_rev:?}")
        }
        CommandOutcome::OutcomeUnknown { reconciled } => {
            format!(
                "исход неизвестен, сеанс: {}",
                session_state_name(reconciled)
            )
        }
        CommandOutcome::Failed { kind, message } => {
            format!("ошибка {kind}: {message}")
        }
        CommandOutcome::Denied { reason } => {
            format!("отклонено шлюзом: {reason}")
        }
    }
}

/// Краткое описание итога чтения для журнала: без значения (могут быть данные
/// пользователя) — только метод, итог и время (время добавляет [`AppShared::read`]).
pub fn read_outcome_summary(outcome: &ReadOutcome) -> String {
    match outcome {
        ReadOutcome::Ok(_) => "ок".to_string(),
        ReadOutcome::Denied { reason } => {
            format!("отклонено шлюзом: {reason}")
        }
        ReadOutcome::Failed { kind, message } => {
            format!("ошибка {kind}: {message}")
        }
    }
}

fn to_state_intent(intent: WireIntent) -> Intent {
    match intent {
        WireIntent::StartSession { operation_id } => Intent::StartSession { operation_id },
        WireIntent::StopSession { operation_id } => Intent::StopSession { operation_id },
        WireIntent::RestartSession { operation_id } => Intent::RestartSession { operation_id },
        WireIntent::Refresh => Intent::Refresh,
        WireIntent::ApplyProfile {
            operation_id,
            profile_id,
            expected_config_rev,
        } => Intent::ApplyProfile {
            operation_id,
            profile_id,
            expected_config_rev,
        },
        WireIntent::RespondAction {
            operation_id,
            action,
            token,
            patch,
            expected_config_rev,
        } => Intent::RespondAction {
            operation_id,
            action: match action {
                WireRespondAction::AllowOnce => RespondActionKind::AllowOnce,
                WireRespondAction::ChangeProfile => RespondActionKind::ChangeProfile,
                WireRespondAction::Ignore => RespondActionKind::Ignore,
            },
            token,
            patch,
            expected_config_rev,
        },
        WireIntent::Call {
            operation_id,
            method,
            params,
            expected_config_rev,
        } => Intent::Call {
            operation_id,
            method,
            params,
            expected_config_rev,
        },
    }
}

fn to_wire_outcome(outcome: CommandOutcome) -> WireOutcome {
    match outcome {
        CommandOutcome::Applied(value) => WireOutcome::Applied { value },
        CommandOutcome::Busy => WireOutcome::Busy,
        CommandOutcome::StaleRevision { config_rev } => WireOutcome::StaleRevision { config_rev },
        CommandOutcome::OutcomeUnknown { reconciled } => WireOutcome::OutcomeUnknown {
            reconciled: session_state_name(&reconciled),
        },
        CommandOutcome::Failed { kind, message } => WireOutcome::Failed { kind, message },
        CommandOutcome::Denied { reason } => WireOutcome::Denied { reason },
    }
}

fn to_wire_query_outcome(outcome: ReadOutcome) -> WireQueryOutcome {
    match outcome {
        ReadOutcome::Ok(value) => WireQueryOutcome::Ok { value },
        ReadOutcome::Denied { reason } => WireQueryOutcome::Denied { reason },
        ReadOutcome::Failed { kind, message } => WireQueryOutcome::Failed { kind, message },
    }
}

fn session_state_name(state: &state::SessionState) -> String {
    match state {
        state::SessionState::Unknown => "unknown",
        state::SessionState::Stopped => "stopped",
        state::SessionState::Starting => "starting",
        state::SessionState::Running => "running",
        state::SessionState::Stopping => "stopping",
        state::SessionState::Degraded => "degraded",
        state::SessionState::Error { .. } => "error",
    }
    .to_string()
}

/// Каталог данных по умолчанию: env `BYPASS_TRAY_DATA_DIR`, иначе
/// `%LOCALAPPDATA%\BypassTray\data`.
pub fn default_data_dir() -> PathBuf {
    if let Ok(dir) = std::env::var("BYPASS_TRAY_DATA_DIR")
        && !dir.is_empty()
    {
        return PathBuf::from(dir);
    }
    local_appdata().join("BypassTray").join("data")
}

/// Каталог журнала: `%LOCALAPPDATA%\BypassTray\logs` (не зависит от --data-dir).
pub fn log_dir() -> PathBuf {
    local_appdata().join("BypassTray").join("logs")
}

fn local_appdata() -> PathBuf {
    std::env::var_os("LOCALAPPDATA")
        .map(PathBuf::from)
        .unwrap_or_else(std::env::temp_dir)
}

/// Путь `ui.exe` рядом с tray.exe.
pub fn ui_path() -> std::io::Result<PathBuf> {
    let exe = std::env::current_exe()?;
    Ok(exe
        .parent()
        .map(|parent| parent.join("ui.exe"))
        .unwrap_or_else(|| PathBuf::from("ui.exe")))
}

#[cfg(test)]
mod tests {
    use super::*;
    use state::SessionState;
    use std::path::Path;

    #[test]
    fn smoke_line_format() {
        assert_eq!(
            smoke_line(4321, r"\\.\pipe\bypass-tray-ui-1"),
            r#"SMOKE OK pid=4321 pipe=\\.\pipe\bypass-tray-ui-1"#
        );
    }

    /// `--smoke` собирает состояние (FakeCoreApi) и печатает строку — без дисплея.
    #[tokio::test]
    async fn smoke_assembles_state_and_prints_line() {
        let shared = state::fake::FakeShared::new();
        let app_state = AppState::new(
            state::fake::FakeProvider::new(shared.clone()),
            Config::default(),
        );
        app_state.start().await.unwrap();
        let snapshot = app_state.snapshot().await;
        assert_eq!(snapshot.link, state::LinkState::Connected);
        assert_eq!(snapshot.session, SessionState::Stopped);
        let line = smoke_line(std::process::id(), &ipc_bridge::session::pipe_name(1));
        assert!(line.starts_with("SMOKE OK pid="));
        assert!(line.contains(&format!("pipe={}", ipc_bridge::session::pipe_name(1))));
    }

    #[test]
    fn outcome_summary_has_no_token() {
        let endpoint = core_client::EndpointInfo {
            transport: "tcp".into(),
            host: "127.0.0.1".into(),
            port: 1,
            token: "super-secret".into(),
        };
        // Ошибки endpoint/соединения не содержат токен; сводка команды — тоже.
        let summary = outcome_summary(&CommandOutcome::Failed {
            kind: "DISCONNECTED".to_string(),
            message: CoreCallError::Disconnected.to_string(),
        });
        assert!(summary.contains("DISCONNECTED"));
        assert!(!summary.contains("super-secret"));
        assert!(!format!("{endpoint:?}").contains("super-secret"));
    }

    #[test]
    fn default_data_dir_prefers_env() {
        // Env может быть задан в окружении теста — проверяем детерминированную часть.
        let dir = default_data_dir();
        if std::env::var("BYPASS_TRAY_DATA_DIR").is_ok() {
            assert!(!dir.as_os_str().is_empty());
        } else {
            assert!(dir.ends_with(Path::new("BypassTray").join("data")));
        }
    }

    /// Кадр query → FrameKind::Query; итог чтения → wire QueryOutcome (frames → wire).
    #[test]
    fn query_frame_parses_and_outcome_maps_to_wire() {
        let frame = serde_json::json!({
            "v": 1,
            "type": "query",
            "id": "q-1",
            "method": "profiles.list",
        });
        match ipc_bridge::protocol::parse_client_frame(&frame).unwrap() {
            ipc_bridge::protocol::FrameKind::Query { id, method, params } => {
                assert_eq!(id, "q-1");
                assert_eq!(method, "profiles.list");
                assert_eq!(params, Value::Null, "params по умолчанию Null");
            }
            other => panic!("ожидался query, получен {other:?}"),
        }
        assert_eq!(
            to_wire_query_outcome(ReadOutcome::Ok(serde_json::json!({"x": 1}))),
            WireQueryOutcome::Ok {
                value: serde_json::json!({"x": 1})
            }
        );
        assert_eq!(
            to_wire_query_outcome(ReadOutcome::Denied {
                reason: "invalid_params".into()
            }),
            WireQueryOutcome::Denied {
                reason: "invalid_params".into()
            }
        );
        assert_eq!(
            to_wire_query_outcome(ReadOutcome::Failed {
                kind: "timeout".into(),
                message: "тайм-аут ожидания ответа ядра".into()
            }),
            WireQueryOutcome::Failed {
                kind: "timeout".into(),
                message: "тайм-аут ожидания ответа ядра".into()
            }
        );
    }

    /// Сводка чтения не содержит значения (могут быть данные пользователя).
    #[test]
    fn read_summary_has_no_value() {
        let summary = read_outcome_summary(&ReadOutcome::Ok(
            serde_json::json!({"password": "secret-value"}),
        ));
        assert_eq!(summary, "ок");
        assert!(!summary.contains("secret-value"));
        let summary = read_outcome_summary(&ReadOutcome::Failed {
            kind: "rpc".into(),
            message: "ядро вернуло ошибку".into(),
        });
        assert!(summary.contains("rpc"));
    }

    fn temp_data_dir(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "bypasstray-tray-{}-{}-{name}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .subsec_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    fn write_endpoint(dir: &Path, port: u16, token: &str) {
        std::fs::write(
            dir.join("endpoint.json"),
            format!(r#"{{"transport":"tcp","host":"127.0.0.1","port":{port},"token":"{token}"}}"#),
        )
        .unwrap();
    }

    /// P6-fix D8: endpoint.json перечитывается — смена host/port/token
    /// (ядро перезапущено на новом порту) поднимает новый слой состояния
    /// без перезапуска трея; тот же эндпоинт — тот же слой.
    #[tokio::test]
    async fn ensure_state_reloads_changed_endpoint() {
        let dir = temp_data_dir("endpoint-reload");
        let log = Arc::new(TrayLog::open(&dir).unwrap());
        let app = AppShared::new(dir.clone(), log, "pipe".into(), "ui.exe".into());
        write_endpoint(&dir, 1, "token-a");
        let first = app.ensure_state().await.expect("состояние создано");
        // Тот же endpoint.json — тот же слой состояния.
        let again = app.ensure_state().await.expect("состояние создано");
        assert!(Arc::ptr_eq(&first, &again), "тот же эндпоинт — тот же слой");
        // Ядро перезапущено: новый порт и токен — новый слой состояния.
        write_endpoint(&dir, 2, "token-b");
        let changed = app.ensure_state().await.expect("состояние создано");
        assert!(
            !Arc::ptr_eq(&first, &changed),
            "смена эндпоинта — новый слой состояния"
        );
        assert_eq!(
            *app.endpoint.lock().unwrap(),
            Some(core_client::EndpointInfo {
                transport: "tcp".into(),
                host: "127.0.0.1".into(),
                port: 2,
                token: "token-b".into(),
            })
        );
        std::fs::remove_dir_all(&dir).unwrap();
    }

    /// P6-fix D4: анти-дребезг — второй стоп не отправляется, пока сеанс
    /// в переходе или предыдущий стоп отправлен недавно.
    #[test]
    fn stop_debounce_blocks_duplicate_stop() {
        let dir = temp_data_dir("stop-debounce");
        let log = Arc::new(TrayLog::open(&dir).unwrap());
        let app = AppShared::new(dir.clone(), log, "pipe".into(), "ui.exe".into());
        // Сеанс работает, стоп не отправлялся — стоп разрешён.
        app.latest.lock().unwrap().session = SessionState::Running;
        assert!(!app.stop_debounced());
        // Сразу после стопа дубль отклоняется.
        app.note_stop_sent();
        assert!(app.stop_debounced());
        // Переход блокирует независимо от времени с прошлого стопа.
        app.latest.lock().unwrap().session = SessionState::Stopping;
        assert!(app.stop_debounced());
        app.latest.lock().unwrap().session = SessionState::Starting;
        assert!(app.stop_debounced());
        std::fs::remove_dir_all(&dir).unwrap();
    }

    /// Чтение без ядра (endpoint.json нет) → Failed disconnected.
    #[tokio::test]
    async fn read_without_core_fails_disconnected() {
        let dir = std::env::temp_dir().join(format!(
            "bypasstray-tray-read-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .subsec_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        let log = Arc::new(TrayLog::open(&dir).unwrap());
        let app = AppShared::new(dir.clone(), log, "pipe".into(), "ui.exe".into());
        let outcome = app.read("profiles.list", serde_json::json!({})).await;
        assert!(
            matches!(outcome, ReadOutcome::Failed { ref kind, .. } if kind == "disconnected"),
            "{outcome:?}"
        );
        std::fs::remove_dir_all(&dir).unwrap();
    }
}
