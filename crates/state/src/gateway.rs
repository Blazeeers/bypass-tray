//! Шлюз данных UI ↔ ядро: классификация методов и валидация вызовов (ТЗ R5, P0-d).
//!
//! Источник истины — снапшот контракта ядра `contracts/ipc/v1/registry.json`
//! (встроен через `include_str!`; происхождение и правило обновления — рядом
//! лежащий `SOURCE.md`). Белый список — ЕДИНСТВЕННЫЙ барьер между UI/трея и
//! ядром: классификация метода и обязательные параметры выводятся из реестра,
//! расхождение шлюза с контрактом ловит тест в `mod tests`. Секреты
//! (`modules.credentials.get`, константа `SECRET_METHODS`) в UI не отдаются.

use serde_json::Value;
use std::collections::HashMap;
use std::sync::OnceLock;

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

/// Методы с секретами: в UI не отдаются, `classify` всегда `None`.
const SECRET_METHODS: &[&str] = &["modules.credentials.get"];

/// Снапшот контракта ядра, встроенный в бинарник при компиляции.
const REGISTRY_JSON: &str = include_str!("../../../contracts/ipc/v1/registry.json");

/// Минимальная запись метода реестра: тип операции, каналы, обязательность параметров.
struct MethodEntry {
    op_type: String,
    channels: Vec<String>,
    /// Имя параметра → `required`.
    params: HashMap<String, bool>,
}

/// Реестр, разобранный один раз (файл встроен, разбор детерминирован).
fn registry() -> &'static HashMap<String, MethodEntry> {
    static REGISTRY: OnceLock<HashMap<String, MethodEntry>> = OnceLock::new();
    REGISTRY.get_or_init(parse_registry)
}

fn parse_registry() -> HashMap<String, MethodEntry> {
    let root: Value = serde_json::from_str(REGISTRY_JSON)
        .expect("contracts/ipc/v1/registry.json: не удалось разобрать встроенный реестр");
    let methods = root["methods"]
        .as_object()
        .expect("contracts/ipc/v1/registry.json: нет объекта 'methods'");
    let mut out = HashMap::with_capacity(methods.len());
    for (name, entry) in methods {
        let op_type = entry["op_type"]
            .as_str()
            .unwrap_or_else(|| panic!("метод {name}: нет op_type"))
            .to_string();
        let channels = entry["channels"]
            .as_array()
            .unwrap_or_else(|| panic!("метод {name}: нет массива channels"))
            .iter()
            .map(|channel| {
                channel
                    .as_str()
                    .unwrap_or_else(|| panic!("метод {name}: канал не строка"))
                    .to_string()
            })
            .collect();
        let params = entry["params"]
            .as_object()
            .map(|params| {
                params
                    .iter()
                    .map(|(pname, param)| {
                        (pname.clone(), param["required"].as_bool().unwrap_or(false))
                    })
                    .collect()
            })
            .unwrap_or_default();
        out.insert(
            name.clone(),
            MethodEntry {
                op_type,
                channels,
                params,
            },
        );
    }
    out
}

/// Классификация метода по реестру; всё остальное — `None` (вызов запрещён):
/// неизвестные методы, секреты (`SECRET_METHODS`), методы без канала
/// `commands` (например, `events.subscribe`) и неизвестный `op_type`.
pub fn classify(method: &str) -> Option<Access> {
    if SECRET_METHODS.contains(&method) {
        return None;
    }
    let entry = registry().get(method)?;
    if !entry.channels.iter().any(|channel| channel == "commands") {
        return None;
    }
    match entry.op_type.as_str() {
        "read" => Some(Access::Read),
        "mutate" | "long" | "transaction" => Some(Access::Command),
        _ => None,
    }
}

/// Нужен ли методу непустой `operation_id`
/// (реестр: `params.operation_id.required`).
pub fn requires_operation_id(method: &str) -> bool {
    registry()
        .get(method)
        .and_then(|entry| entry.params.get("operation_id"))
        .copied()
        .unwrap_or(false)
}

/// Нужна ли методу `expected_config_rev`
/// (реестр: `params.expected_config_rev.required`).
pub fn requires_revision(method: &str) -> bool {
    registry()
        .get(method)
        .and_then(|entry| entry.params.get("expected_config_rev"))
        .copied()
        .unwrap_or(false)
}

/// Валидация чтения: метод должен быть чтением по реестру.
pub fn validate_read(method: &str) -> Result<(), DenyReason> {
    match classify(method) {
        Some(Access::Read) => Ok(()),
        _ => Err(DenyReason::MethodNotAllowed),
    }
}

/// Валидация команды: метод — команда по реестру, затем обязательные параметры
/// по реестру: `operation_id` (если `required`) и `expected_config_rev`
/// (если `required`).
pub fn validate_command(
    method: &str,
    operation_id: &str,
    expected_config_rev: Option<u64>,
) -> Result<(), DenyReason> {
    match classify(method) {
        Some(Access::Command) => {}
        _ => return Err(DenyReason::MethodNotAllowed),
    }
    if requires_operation_id(method) && operation_id.is_empty() {
        return Err(DenyReason::OperationIdRequired);
    }
    if requires_revision(method) && expected_config_rev.is_none() {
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
    use std::collections::BTreeSet;

    #[test]
    fn classify_matches_registry() {
        let methods = registry();
        assert_eq!(methods.len(), 86, "число методов в реестре");
        let mut op_types = BTreeSet::new();
        let mut reads = 0;
        let mut commands = 0;
        for (name, entry) in methods {
            op_types.insert(entry.op_type.clone());
            let expected = if SECRET_METHODS.contains(&name.as_str())
                || !entry.channels.iter().any(|channel| channel == "commands")
            {
                None
            } else {
                match entry.op_type.as_str() {
                    "read" => Some(Access::Read),
                    "mutate" | "long" | "transaction" => Some(Access::Command),
                    _ => None,
                }
            };
            assert_eq!(classify(name), expected, "метод {name}");
            match expected {
                Some(Access::Read) => reads += 1,
                Some(Access::Command) => commands += 1,
                _ => {}
            }
        }
        // Все op_type реестра покрыты классификацией.
        let expected_op_types: BTreeSet<String> = ["read", "mutate", "long", "transaction"]
            .map(String::from)
            .into_iter()
            .collect();
        assert_eq!(op_types, expected_op_types);
        assert_eq!(reads, 32);
        assert_eq!(commands, 52);
        // Явные известные случаи.
        // connection.import.preview — чтение (op_type read, канал commands);
        // connection.import.commit — команда (long) с обязательными operation_id
        // и expected_config_rev.
        assert_eq!(classify("connection.import.preview"), Some(Access::Read));
        assert_eq!(classify("connection.import.commit"), Some(Access::Command));
        assert!(requires_operation_id("connection.import.commit"));
        assert!(requires_revision("connection.import.commit"));
        // connection.node_test (§3.4): команда (mutate) с обязательным
        // operation_id; expected_config_rev в params нет.
        assert_eq!(classify("connection.node_test"), Some(Access::Command));
        assert!(requires_operation_id("connection.node_test"));
        assert!(!requires_revision("connection.node_test"));
        // subscriptions.* (ТЗ §3.3): list — чтение; refresh/patch/remove —
        // команды без operation_id и без expected_config_rev.
        assert_eq!(classify("subscriptions.list"), Some(Access::Read));
        assert_eq!(classify("subscriptions.refresh"), Some(Access::Command));
        assert_eq!(classify("subscriptions.patch"), Some(Access::Command));
        assert_eq!(classify("subscriptions.remove"), Some(Access::Command));
        assert!(!requires_operation_id("subscriptions.refresh"));
        assert!(!requires_operation_id("subscriptions.patch"));
        assert!(!requires_operation_id("subscriptions.remove"));
        assert!(!requires_revision("subscriptions.patch"));
        assert_eq!(classify("events.subscribe"), None); // только канал "events"
        assert_eq!(classify("modules.credentials.get"), None); // секреты
        assert_eq!(classify("bogus.method"), None);
        assert_eq!(classify(""), None);
    }

    #[test]
    fn validate_command_known_divergences() {
        // quality.test — мутация, а не чтение (старый READ_METHODS держал его в чтении).
        assert_eq!(classify("quality.test"), Some(Access::Command));
        assert!(validate_command("quality.test", "op", None).is_ok());
        // catalog.update и reachability.reset отсутствовали в старом COMMAND_METHODS.
        assert_eq!(classify("catalog.update"), Some(Access::Command));
        assert_eq!(classify("reachability.reset"), Some(Access::Command));
        // У catalog.update ревизия обязательна; у reachability.reset — нет.
        assert_eq!(
            validate_command("catalog.update", "op", None),
            Err(DenyReason::InvalidParams)
        );
        assert!(validate_command("reachability.reset", "op", None).is_ok());
    }

    #[test]
    fn validate_command_optional_params_per_registry() {
        // Без ревизии: zapret.restart, routes.rollback (expected_config_rev нет в params).
        assert!(validate_command("zapret.restart", "op", None).is_ok());
        assert!(validate_command("routes.rollback", "op", None).is_ok());
        // Без operation_id: system.elevated, updater.policy.set; необязательный: updater.check.
        assert!(validate_command("system.elevated", "", None).is_ok());
        assert!(validate_command("updater.policy.set", "", None).is_ok());
        assert!(validate_command("updater.check", "", None).is_ok());
        // connection.start: оба параметра обязательны.
        assert_eq!(
            validate_command("connection.start", "", Some(5)),
            Err(DenyReason::OperationIdRequired)
        );
        assert_eq!(
            validate_command("connection.start", "op", None),
            Err(DenyReason::InvalidParams)
        );
        assert!(validate_command("connection.start", "op", Some(5)).is_ok());
    }

    #[test]
    fn validate_read_accepts_read_and_denies_rest() {
        assert!(validate_read("profiles.list").is_ok());
        assert_eq!(
            validate_read("connection.start"),
            Err(DenyReason::MethodNotAllowed)
        );
        assert_eq!(
            validate_read("quality.test"),
            Err(DenyReason::MethodNotAllowed)
        );
        // health.run — op_type "long" в реестре, значит команда, не чтение.
        assert_eq!(
            validate_read("health.run"),
            Err(DenyReason::MethodNotAllowed)
        );
        assert_eq!(
            validate_read("bogus.method"),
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

    #[test]
    fn every_command_method_has_operation_id_or_is_documented() {
        // Фиксированный состав команд без обязательного operation_id (снапшот 02.01.2027):
        // core.abort_update, core.commit_update, core.prepare_update, system.elevated,
        // updater.policy.set — параметра operation_id нет вовсе;
        // updater.check — operation_id необязателен (required: false);
        // subscriptions.patch/refresh/remove (ТЗ §3.3) — operation_id нет вовсе.
        let mut without_operation_id: Vec<&str> = registry()
            .iter()
            .filter(|(name, _)| classify(name) == Some(Access::Command))
            .filter(|(name, _)| !requires_operation_id(name))
            .map(|(name, _)| name.as_str())
            .collect();
        without_operation_id.sort_unstable();
        assert!(!without_operation_id.is_empty());
        assert_eq!(
            without_operation_id,
            [
                "core.abort_update",
                "core.commit_update",
                "core.prepare_update",
                "subscriptions.patch",
                "subscriptions.refresh",
                "subscriptions.remove",
                "system.elevated",
                "updater.check",
                "updater.policy.set",
            ]
        );
    }
}
