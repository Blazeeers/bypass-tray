//! Типы автомата состояния: доступность ядра, сеанс, снимок для UI.
//!
//! Снимок [`StateSnapshot`] — единственный объект, который получает UI;
//! сериализуется через serde_json (политика: `None`-поля явные — `null`).

use serde::Serialize;

/// Доступность демона (транспорт). Работа сеанса — отдельное поле снимка.
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum LinkState {
    Disconnected,
    Connecting,
    Connected,
    Reconnecting { attempt: u32, next_retry_ms: u64 },
}

/// Состояние сеанса из `state.get` (`data.connection.status`, запасной —
/// `data.session.state`; значения контракта: stopped/starting/running/stopping/
/// degraded/recovery).
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum SessionState {
    Unknown,
    Stopped,
    Starting,
    Running,
    Stopping,
    /// Штатное состояние ядра после провала старта (узел не прошёл проверку):
    /// из него разрешён `connection.start`.
    Degraded,
    Error {
        message: String,
    },
}

impl SessionState {
    /// Разбор сырого значения сеанса из снимка ядра.
    pub fn from_core(raw: &str) -> Self {
        match raw {
            "stopped" => Self::Stopped,
            "starting" => Self::Starting,
            "running" => Self::Running,
            "stopping" => Self::Stopping,
            "degraded" | "recovery" => Self::Degraded,
            other => Self::Error {
                message: other.to_string(),
            },
        }
    }
}

/// Ошибка последнего опроса: стабильный вид + текст (без токенов и путей).
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct CoreViewError {
    pub kind: String,
    pub message: String,
}

/// Профиль подключения из `state.get` (`active_profile`).
/// Имя профиля в контракте `state.get` нет — источник имён `profiles.list`
/// (будущий этап), поэтому `name` пока `None`.
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct ProfileInfo {
    pub id: Option<String>,
    pub name: Option<String>,
    pub active: bool,
}

/// Снимок для UI. `seq` — счётчик последовательности снимка: растёт только
/// когда снимок изменился по смысловым полям (см. `README.md`).
#[derive(Debug, Clone, PartialEq, Serialize)]
#[serde(rename_all = "snake_case")]
pub struct StateSnapshot {
    pub seq: u64,
    pub link: LinkState,
    pub session: SessionState,
    /// Данные устарели (обрыв связи): старые статусы сеанса не актуальны.
    pub stale: bool,
    /// Время последнего успешного `state.get`, секунды UTC (или `None`).
    pub last_success_at: Option<u64>,
    pub config_rev: Option<u64>,
    /// Поколение подключения: растёт при каждом разрыве (эпоха слоя состояния).
    pub generation: u64,
    pub instance_id: Option<String>,
    /// Поколение сеанса из `state.get` (`data.session.generation`).
    pub session_generation: Option<u64>,
    pub profile: ProfileInfo,
    pub mode: Option<String>,
    pub routing_mode: Option<String>,
    pub last_error: Option<CoreViewError>,
}

impl StateSnapshot {
    /// Начальный снимок: ядро ещё не подключено, данных нет.
    pub fn initial() -> Self {
        Self {
            seq: 0,
            link: LinkState::Disconnected,
            session: SessionState::Unknown,
            stale: false,
            last_success_at: None,
            config_rev: None,
            generation: 0,
            instance_id: None,
            session_generation: None,
            profile: ProfileInfo {
                id: None,
                name: None,
                active: false,
            },
            mode: None,
            routing_mode: None,
            last_error: None,
        }
    }
}

/// Смысловые поля снимка (без `seq` и `last_success_at` — служебные):
/// изменение любого из них увеличивает `seq`.
pub(crate) fn semantic_changed(after: &StateSnapshot, before: &StateSnapshot) -> bool {
    after.link != before.link
        || after.session != before.session
        || after.stale != before.stale
        || after.config_rev != before.config_rev
        || after.generation != before.generation
        || after.instance_id != before.instance_id
        || after.session_generation != before.session_generation
        || after.profile != before.profile
        || after.mode != before.mode
        || after.routing_mode != before.routing_mode
        || after.last_error != before.last_error
}
