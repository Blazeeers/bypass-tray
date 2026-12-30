//! Типизированные намерения и guard команд: без слепых повторов.
//!
//! Имена методов — contracts/ipc/v1/registry.json: `connection.start/stop/restart`,
//! `profiles.apply`, `routing.respond`. `operation_id` генерируется в одном месте
//! ([`new_operation_id`], UUID v4) и сохраняется для сверки.

use serde_json::{Value, json};

use crate::model::SessionState;

/// Вид команды: ключ guard'а (один переход того же вида за раз).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum CommandKind {
    Start,
    Stop,
    Restart,
    ApplyProfile,
    RespondAction,
}

/// Действие подтверждения `routing.respond` (enum контракта).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum RespondActionKind {
    AllowOnce,
    ChangeProfile,
    Ignore,
}

impl RespondActionKind {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::AllowOnce => "allow_once",
            Self::ChangeProfile => "change_profile",
            Self::Ignore => "ignore",
        }
    }
}

/// Типизированное намерение пользователя.
#[derive(Debug, Clone)]
pub enum Intent {
    StartSession {
        operation_id: String,
    },
    StopSession {
        operation_id: String,
    },
    RestartSession {
        operation_id: String,
    },
    Refresh,
    ApplyProfile {
        operation_id: String,
        profile_id: String,
        expected_config_rev: u64,
    },
    RespondAction {
        operation_id: String,
        action: RespondActionKind,
        token: Option<String>,
        patch: Option<Value>,
        expected_config_rev: Option<u64>,
    },
    /// Обобщённый вызов метода ядра (ТЗ R5): метод проверяется по белому
    /// списку [`crate::gateway`], guard — по паре (method, operation_id).
    Call {
        operation_id: String,
        method: String,
        params: Value,
        expected_config_rev: Option<u64>,
    },
}

impl Intent {
    /// Вид команды для guard'а; `Refresh` не мутация и guard не требует,
    /// у `Call` guard отдельный (пара method + operation_id).
    pub fn kind(&self) -> Option<CommandKind> {
        match self {
            Self::StartSession { .. } => Some(CommandKind::Start),
            Self::StopSession { .. } => Some(CommandKind::Stop),
            Self::RestartSession { .. } => Some(CommandKind::Restart),
            Self::Refresh => None,
            Self::ApplyProfile { .. } => Some(CommandKind::ApplyProfile),
            Self::RespondAction { .. } => Some(CommandKind::RespondAction),
            Self::Call { .. } => None,
        }
    }

    /// `operation_id` мутации (для сохранения в журнале сверки).
    pub fn operation_id(&self) -> Option<&str> {
        match self {
            Self::StartSession { operation_id, .. }
            | Self::StopSession { operation_id, .. }
            | Self::RestartSession { operation_id, .. }
            | Self::ApplyProfile { operation_id, .. }
            | Self::RespondAction { operation_id, .. }
            | Self::Call { operation_id, .. } => Some(operation_id),
            Self::Refresh => None,
        }
    }

    /// Имя метода ядра (registry.json); у `Call` метод динамический — `None`.
    pub fn method(&self) -> Option<&'static str> {
        match self {
            Self::StartSession { .. } => Some("connection.start"),
            Self::StopSession { .. } => Some("connection.stop"),
            Self::RestartSession { .. } => Some("connection.restart"),
            Self::Refresh => None,
            Self::ApplyProfile { .. } => Some("profiles.apply"),
            Self::RespondAction { .. } => Some("routing.respond"),
            Self::Call { .. } => None,
        }
    }

    /// Параметры запроса по registry.json. `expected_config_rev` для
    /// `connection.*` обязателен по контракту — слой состояния подставляет его
    /// из последнего снимка (в намерении ТЗ его нет).
    pub fn params(&self) -> Value {
        match self {
            Self::StartSession { operation_id }
            | Self::StopSession { operation_id }
            | Self::RestartSession { operation_id } => {
                json!({ "operation_id": operation_id })
            }
            Self::Refresh => json!({}),
            Self::ApplyProfile {
                operation_id,
                profile_id,
                expected_config_rev,
            } => json!({
                "operation_id": operation_id,
                "profile_id": profile_id,
                "expected_config_rev": expected_config_rev,
            }),
            Self::RespondAction {
                operation_id,
                action,
                token,
                patch,
                expected_config_rev,
            } => {
                let mut params = json!({
                    "operation_id": operation_id,
                    "action": action.as_str(),
                });
                if let Some(token) = token {
                    params["token"] = json!(token);
                }
                if let Some(patch) = patch {
                    params["patch"] = patch.clone();
                }
                if let Some(rev) = expected_config_rev {
                    params["expected_config_rev"] = json!(rev);
                }
                params
            }
            Self::Call { params, .. } => params.clone(),
        }
    }
}

/// Итог команды.
#[derive(Debug, Clone, PartialEq)]
pub enum CommandOutcome {
    /// Ядро приняло команду (результат метода).
    Applied(Value),
    /// Команда того же вида уже в переходе: отклонено локально, в сеть не отправлено.
    Busy,
    /// `STALE_REVISION`: не повторено; состояние перечитано (`config_rev` — текущая ревизия).
    StaleRevision { config_rev: Option<u64> },
    /// Тайм-аут/`OUTCOME_UNKNOWN`/обрыв: команда не отправлена заново;
    /// `reconciled` — состояние сеанса после сверки `state.get`.
    OutcomeUnknown { reconciled: SessionState },
    /// Иная ошибка ядра: стабильный вид + текст (без секретов).
    Failed { kind: String, message: String },
    /// Отклонено шлюзом (ТЗ R5): метод не в белом списке или параметры неверны;
    /// `reason` — стабильный код [`crate::gateway::DenyReason::as_str`].
    Denied { reason: String },
}

/// Итог запроса чтения (ТЗ R7): значение, отказ шлюза или ошибка ядра.
/// Чтение не трогает guard'ы и снимок — в отличие от [`CommandOutcome`].
#[derive(Debug, Clone, PartialEq)]
pub enum ReadOutcome {
    /// Метод вернул значение.
    Ok(Value),
    /// Отклонено шлюзом: `reason` — стабильный код [`crate::gateway::DenyReason::as_str`].
    Denied { reason: String },
    /// Ошибка ядра: стабильный вид + текст (без секретов).
    Failed { kind: String, message: String },
}

/// Единое место генерации `operation_id` мутаций (UUID v4).
pub fn new_operation_id() -> String {
    uuid::Uuid::new_v4().to_string()
}
