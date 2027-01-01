//! Кэш данных чтений ядра (ТЗ R7): последний ответ по методу.
//! На метод — один слот: значение (успех) или текст ошибки (отказ/сбой),
//! последний ответ побеждает предыдущий. Сеть не используется — только кэш.

use std::collections::HashMap;

use serde_json::Value;

/// Кэш последних ответов read-канала (метод → значение или ошибка).
#[derive(Debug, Default)]
pub struct UiData {
    values: HashMap<String, Value>,
    errors: HashMap<String, String>,
}

impl UiData {
    /// Значение последнего успешного ответа метода (`None` — данных нет
    /// или последний ответ — ошибка).
    pub fn get(&self, method: &str) -> Option<Value> {
        self.values.get(method).cloned()
    }

    /// Текст ошибки последнего неудачного ответа метода (`None` — ошибки нет
    /// или последний ответ — успех).
    pub fn error(&self, method: &str) -> Option<String> {
        self.errors.get(method).cloned()
    }

    /// Записать ответ: успех — значение (ошибка метода снимается),
    /// сбой — текст (значение метода снимается).
    pub fn set(&mut self, method: &str, result: Result<Value, String>) {
        match result {
            Ok(value) => {
                self.values.insert(method.to_string(), value);
                self.errors.remove(method);
            }
            Err(message) => {
                self.errors.insert(method.to_string(), message);
                self.values.remove(method);
            }
        }
    }

    /// Снять ответ метода целиком (значение и ошибку): перед новым
    /// запросом старый ответ не должен читаться как ответ на новый.
    pub fn clear(&mut self, method: &str) {
        self.values.remove(method);
        self.errors.remove(method);
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn get_error_and_overwrite() {
        let mut data = UiData::default();
        assert!(data.get("profiles.list").is_none());
        assert!(data.error("profiles.list").is_none());

        data.set("profiles.list", Ok(json!({"profiles": []})));
        assert_eq!(data.get("profiles.list"), Some(json!({"profiles": []})));
        assert!(data.error("profiles.list").is_none());

        // Последний ответ побеждает: сбой снимает значение.
        data.set("profiles.list", Err("timeout".into()));
        assert!(data.get("profiles.list").is_none());
        assert_eq!(data.error("profiles.list"), Some("timeout".to_string()));

        // Успех снимает ошибку.
        data.set("profiles.list", Ok(json!({"profiles": [{"id": "a"}]})));
        assert_eq!(
            data.get("profiles.list"),
            Some(json!({"profiles": [{"id": "a"}]}))
        );
        assert!(data.error("profiles.list").is_none());
    }

    /// `clear` снимает и значение, и ошибку метода; соседние методы не
    /// трогаются.
    #[test]
    fn clear_removes_value_and_error() {
        let mut data = UiData::default();
        data.set("connection.import.preview", Ok(json!({"entries": []})));
        data.clear("connection.import.preview");
        assert!(data.get("connection.import.preview").is_none());
        assert!(data.error("connection.import.preview").is_none());

        data.set("connection.import.preview", Err("timeout".into()));
        data.clear("connection.import.preview");
        assert!(data.get("connection.import.preview").is_none());
        assert!(data.error("connection.import.preview").is_none());

        data.set("state.get", Ok(json!({"config_rev": 1})));
        data.clear("connection.import.preview");
        assert!(data.get("state.get").is_some());
    }

    #[test]
    fn methods_independent() {
        let mut data = UiData::default();
        data.set("core.hello", Ok(json!({"core_version": "1.0"})));
        data.set("routing.state", Err("method_not_allowed".into()));
        assert_eq!(data.get("core.hello"), Some(json!({"core_version": "1.0"})));
        assert_eq!(
            data.error("routing.state"),
            Some("method_not_allowed".to_string())
        );
        assert!(data.get("settings.get").is_none());
        assert!(data.error("settings.get").is_none());
    }
}
