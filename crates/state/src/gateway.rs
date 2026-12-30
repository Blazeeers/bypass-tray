//! Шлюз данных UI ↔ ядро: белый список методов и валидация вызовов (ТЗ R5).
//!
//! Белый список — ЕДИНСТВЕННЫЙ барьер между UI/трея и ядром: расширять его
//! можно только по контракту `contracts/ipc/v1/registry.json` (имена методов и
//! обязательные параметры). Секреты (`modules.credentials.get`) в список не
//! входят и в UI не отдаются.

use serde_json::Value;

/// Доступ к методу: чтение (без guard'а) или команда (guard + ревизия).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Access {
    Read,
    Command,
}

/// Причина отклонения вызова (стабильные коды для wire-протокола).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DenyReason {
    /// Метод не в белом списке.
    MethodNotAllowed,
    /// Параметры неверны (не объект/не null или нет обязательных полей команды).
    InvalidParams,
    /// У команды пустой `operation_id`.
    OperationIdRequired,
}

impl DenyReason {
    /// Стабильный код причины (значения `Outcome::Denied.reason`).
    pub fn as_str(self) -> &'static str {
        match self {
            Self::MethodNotAllowed => "method_not_allowed",
            Self::InvalidParams => "invalid_params",
            Self::OperationIdRequired => "operation_id_required",
        }
    }
}

/// Методы чтения (registry.json): без guard'а, результат — в UI.
const READ_METHODS: &[&str] = &[
    "core.hello",
    "core.health",
    "health.get",
    "health.run",
    "state.get",
    "routes.list",
    "routes.audit",
    "networks.list",
    "connections.list",
    "connection.nodes",
    "profiles.list",
    "routing.state",
    "settings.get",
    "reachability.status",
    "reachability.explain",
    "quality.nodes",
    "quality.history",
    "quality.test",
    "jobs.list",
    "jobs.get",
    "operations.get",
    "modules.list",
    "modules.get",
    "modules.plan",
    "modules.runtime.status",
    "modules.profiles.list",
    "modules.profiles.validate",
    "modules.settings.get",
    "updater.status",
    "updater.policy.get",
    "updater.hello",
    "transfer.analyze",
    "checks.run",
    "migration.tray.plan",
];

/// Методы-команды (registry.json): guard состояния + сверка ревизии.
const COMMAND_METHODS: &[&str] = &[
    "connection.start",
    "connection.stop",
    "connection.restart",
    "connection.select",
    "profiles.apply",
    "routing.respond",
    "routes.apply",
    "routes.rollback",
    "settings.patch",
    "zapret.set_strategy",
    "zapret.sweep",
    "zapret.restart",
    "tgws.restart",
    "jobs.cancel",
    "modules.enable",
    "modules.disable",
    "modules.runtime.start",
    "modules.runtime.stop",
    "modules.runtime.restart",
    "modules.profiles.select",
    "modules.settings.update",
    "service_catalog.import",
    "transfer.export",
    "transfer.import",
    "transfer.restore",
    "updater.check",
    "updater.install",
    "updater.rollback",
    "updater.policy.set",
    "updater.modules.apply",
    "updater.modules.rollback",
    "core.prepare_update",
    "core.commit_update",
    "core.abort_update",
    "guard.arm",
    "panic.disable_all",
    "panic.resume",
    "system.elevated",
    "migration.tray.apply",
    "droute.install",
    "droute.uninstall",
];

/// Классификация метода по белому списку; всё остальное (включая
/// `events.subscribe` и `modules.credentials.get`) — `None` (вызов запрещён).
pub fn classify(method: &str) -> Option<Access> {
    if READ_METHODS.contains(&method) {
        return Some(Access::Read);
    }
    if COMMAND_METHODS.contains(&method) {
        return Some(Access::Command);
    }
    None
}

/// Валидация чтения: метод должен быть в списке чтения.
pub fn validate_read(method: &str) -> Result<(), DenyReason> {
    match classify(method) {
        Some(Access::Read) => Ok(()),
        _ => Err(DenyReason::MethodNotAllowed),
    }
}

/// Валидация команды: метод в списке команд, непустой `operation_id` и
/// обязательная `expected_config_rev` (registry.json).
pub fn validate_command(
    method: &str,
    operation_id: &str,
    expected_config_rev: Option<u64>,
) -> Result<(), DenyReason> {
    match classify(method) {
        Some(Access::Command) => {}
        _ => return Err(DenyReason::MethodNotAllowed),
    }
    if operation_id.is_empty() {
        return Err(DenyReason::OperationIdRequired);
    }
    if expected_config_rev.is_none() {
        return Err(DenyReason::InvalidParams);
    }
    Ok(())
}

/// Валидация параметров: допустим только `Value::Null` или `Value::Object`.
pub fn validate_params(params: &Value) -> Result<(), DenyReason> {
    match params {
        Value::Null | Value::Object(_) => Ok(()),
        _ => Err(DenyReason::InvalidParams),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn classify_read_methods() {
        for method in READ_METHODS {
            assert_eq!(
                classify(method),
                Some(Access::Read),
                "{method} должен быть чтением"
            );
        }
    }

    #[test]
    fn classify_command_methods() {
        for method in COMMAND_METHODS {
            assert_eq!(
                classify(method),
                Some(Access::Command),
                "{method} должен быть командой"
            );
        }
    }

    #[test]
    fn classify_unknown_and_secrets_denied() {
        assert_eq!(classify("bogus.method"), None);
        assert_eq!(classify("events.subscribe"), None);
        // Секреты не отдаём в UI.
        assert_eq!(classify("modules.credentials.get"), None);
        assert_eq!(classify(""), None);
    }

    #[test]
    fn validate_read_accepts_read_and_denies_rest() {
        assert!(validate_read("profiles.list").is_ok());
        assert!(validate_read("health.run").is_ok());
        assert_eq!(
            validate_read("connection.start"),
            Err(DenyReason::MethodNotAllowed)
        );
        assert_eq!(
            validate_read("bogus.method"),
            Err(DenyReason::MethodNotAllowed)
        );
    }

    #[test]
    fn validate_command_requires_operation_id_and_revision() {
        assert!(validate_command("connection.start", "op-1", Some(5)).is_ok());
        assert_eq!(
            validate_command("connection.start", "", Some(5)),
            Err(DenyReason::OperationIdRequired)
        );
        assert_eq!(
            validate_command("connection.start", "op-1", None),
            Err(DenyReason::InvalidParams)
        );
        assert_eq!(
            validate_command("profiles.list", "op-1", Some(5)),
            Err(DenyReason::MethodNotAllowed)
        );
    }

    #[test]
    fn validate_params_allows_null_and_object_only() {
        assert!(validate_params(&Value::Null).is_ok());
        assert!(validate_params(&json!({"x": 1})).is_ok());
        assert!(validate_params(&json!({})).is_ok());
        for params in [json!(5), json!("строка"), json!([1, 2]), json!(true)] {
            assert_eq!(validate_params(&params), Err(DenyReason::InvalidParams));
        }
    }

    #[test]
    fn deny_reason_codes_stable() {
        assert_eq!(DenyReason::MethodNotAllowed.as_str(), "method_not_allowed");
        assert_eq!(DenyReason::InvalidParams.as_str(), "invalid_params");
        assert_eq!(
            DenyReason::OperationIdRequired.as_str(),
            "operation_id_required"
        );
    }
}
