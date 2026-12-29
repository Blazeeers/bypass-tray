//! Клиент канала UI↔трей: `hello` → поток снимков, намерения кнопок,
//! реконнект с backoff 500 мс → 5 с. Общее состояние с потоком Slint —
//! [`Shared`] под мьютексом (Slint-поток опрашивает его таймером).

use std::collections::{HashMap, VecDeque};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use ipc_bridge::bridge::PipeClient;
use ipc_bridge::protocol::{Intent, ServerMessage};
use ipc_bridge::session::current_session_id;
use serde_json::Value;

use crate::log::UiLog;
use crate::model;

/// Backoff реконнекта: 500, 1000, 2000, 4000, 5000 мс (далее — потолок 5 с).
pub fn backoff(attempt: u32) -> Duration {
    match attempt {
        0..=3 => Duration::from_millis(500u64 << attempt),
        _ => Duration::from_millis(5000),
    }
}

/// Сеанс из аргумента `--pipe`: хвостовые цифры имени канала; без аргумента —
/// текущая сессия.
pub fn session_id(pipe: Option<&str>) -> u32 {
    match pipe {
        None => current_session_id(),
        Some(name) => name
            .rsplit('-')
            .next()
            .and_then(|tail| tail.parse().ok())
            .unwrap_or(0),
    }
}

/// Намерение из очереди UI (id операции генерируется при отправке).
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum QueuedIntent {
    StartSession,
    StopSession,
    Refresh,
    ApplyProfile(String),
}

/// Общее состояние потока pipe и потока Slint.
#[derive(Debug, Default)]
pub struct Shared {
    /// Последний снимок (или `None` до первого `welcome`).
    pub snapshot: Option<Value>,
    /// Канал открыт (иначе баннер «Нет связи с треем» и затенение).
    pub pipe_connected: bool,
    /// Текст тоста (итог последней команды).
    pub toast: String,
    /// id намерения → вид намерения (для текста тоста).
    pub pending: HashMap<String, String>,
    /// Очередь намерений от кнопок UI.
    pub queue: VecDeque<QueuedIntent>,
    /// «Загрузка…» показывать только первые 180 мс (таймер в main).
    pub loading: bool,
}

impl Shared {
    pub fn new() -> Self {
        Self {
            loading: true,
            ..Default::default()
        }
    }

    /// Модель экрана для Slint-потока.
    pub fn ui_model(&self) -> model::UiModel {
        model::map_snapshot(self.snapshot.as_ref(), self.pipe_connected)
    }
}

/// Цикл подключения: пока жив — `hello` → снимки/ack; обрыв → backoff и
/// новый `hello` при следующем подключении.
pub async fn run(shared: Arc<Mutex<Shared>>, session: u32, log: Arc<UiLog>) {
    let mut attempt = 0u32;
    loop {
        match PipeClient::connect(session, Duration::from_secs(5)).await {
            Ok(client) => {
                attempt = 0;
                shared.lock().unwrap().pipe_connected = true;
                log.info("канал трея открыт");
                if let Err(error) = client_peek(client, &shared, &log).await {
                    log.warn(&format!("канал закрыт: {error}"));
                }
            }
            Err(error) => {
                log.warn(&format!("подключение к трею: {error}"));
            }
        }
        shared.lock().unwrap().pipe_connected = false;
        tokio::time::sleep(backoff(attempt)).await;
        attempt += 1;
    }
}

/// Сессия одного подключения: `hello`, затем чтение кадров и отправка намерений.
async fn client_peek(
    mut client: PipeClient,
    shared: &Arc<Mutex<Shared>>,
    log: &Arc<UiLog>,
) -> Result<(), ipc_bridge::bridge::PipeError> {
    client
        .send_hello("BypassTrayUI", env!("CARGO_PKG_VERSION"))
        .await?;
    let mut tick = tokio::time::interval(Duration::from_millis(50));
    loop {
        tokio::select! {
            message = client.recv() => {
                match message? {
                    ServerMessage::Welcome { snapshot, .. } | ServerMessage::Snapshot { snapshot, .. } => {
                        shared.lock().unwrap().snapshot = Some(snapshot);
                    }
                    ServerMessage::Ack { id, result } => {
                        let kind = shared.lock().unwrap().pending.remove(&id)
                            .unwrap_or_default();
                        shared.lock().unwrap().toast = model::ack_toast(&kind, &result);
                    }
                    ServerMessage::Error { code, message } => {
                        log.warn(&format!("ошибка сервера {code}: {message}"));
                    }
                }
            }
            _ = tick.tick() => {
                drain_intents(&mut client, shared).await?;
            }
        }
    }
}

/// Отправить накопленные намерения (id — счётчик процесса + вид).
async fn drain_intents(
    client: &mut PipeClient,
    shared: &Arc<Mutex<Shared>>,
) -> Result<(), ipc_bridge::bridge::PipeError> {
    loop {
        // Захват мьютекса не держим через await: сначала забираем намерение.
        let Some(intent) = shared.lock().unwrap().queue.pop_front() else {
            return Ok(());
        };
        let id = state::new_operation_id();
        let kind = match &intent {
            QueuedIntent::StartSession => "StartSession",
            QueuedIntent::StopSession => "StopSession",
            QueuedIntent::Refresh => "Refresh",
            QueuedIntent::ApplyProfile(_) => "ApplyProfile",
        };
        let expected_rev = shared
            .lock()
            .unwrap()
            .snapshot
            .as_ref()
            .and_then(|value| value["config_rev"].as_u64())
            .unwrap_or(0);
        let wire = match intent {
            QueuedIntent::StartSession => Intent::StartSession {
                operation_id: id.clone(),
            },
            QueuedIntent::StopSession => Intent::StopSession {
                operation_id: id.clone(),
            },
            QueuedIntent::Refresh => Intent::Refresh,
            QueuedIntent::ApplyProfile(profile_id) => Intent::ApplyProfile {
                operation_id: id.clone(),
                profile_id,
                expected_config_rev: expected_rev,
            },
        };
        shared
            .lock()
            .unwrap()
            .pending
            .insert(id.clone(), kind.to_string());
        client.send_intent(&id, &wire).await?;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn backoff_grows_and_caps_at_five_seconds() {
        assert_eq!(backoff(0), Duration::from_millis(500));
        assert_eq!(backoff(1), Duration::from_millis(1000));
        assert_eq!(backoff(2), Duration::from_millis(2000));
        assert_eq!(backoff(3), Duration::from_millis(4000));
        assert_eq!(backoff(4), Duration::from_millis(5000));
        assert_eq!(backoff(50), Duration::from_millis(5000));
    }

    #[test]
    fn session_id_from_pipe_name() {
        assert_eq!(
            session_id(Some(r"\\.\pipe\bypass-tray-ui-7")),
            7,
            "хвост имени канала — сеанс"
        );
        assert_eq!(session_id(None), current_session_id());
    }

    #[test]
    fn shared_model_without_snapshot_is_empty_state() {
        let shared = Shared::new();
        let ui_model = shared.ui_model();
        assert_eq!(ui_model.banner_text, "Нет связи с треем");
        assert_eq!(ui_model.session_chip, "Нет данных");
        assert!(ui_model.profiles.is_empty());
    }
}
