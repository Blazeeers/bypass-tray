//! Локальная отметка первого запуска (ТЗ R29): файл
//! `%LOCALAPPDATA%\BypassTray\ui-first-run.json`, схема `{schema, completed}`.
//! Запись атомарная (временный файл `.tmp` → rename); отсутствующий,
//! повреждённый или незнакомый файл — первый запуск ещё не завершён.
//! Сетевых команд нет: только чтение/запись файла.

use std::path::{Path, PathBuf};

use serde_json::{Value, json};

/// Версия схемы файла отметки.
pub const SCHEMA: u64 = 1;

/// Каталог `%LOCALAPPDATA%\BypassTray` (как у журнала и экспорта).
fn app_dir() -> PathBuf {
    std::env::var_os("LOCALAPPDATA")
        .map(PathBuf::from)
        .unwrap_or_else(std::env::temp_dir)
        .join("BypassTray")
}

/// Путь файла отметки по умолчанию.
pub fn default_path() -> PathBuf {
    app_dir().join("ui-first-run.json")
}

/// Путь временного файла записи: `<имя>.tmp` рядом с целевым файлом.
fn tmp_path(path: &Path) -> PathBuf {
    let mut tmp = path.as_os_str().to_os_string();
    tmp.push(".tmp");
    PathBuf::from(tmp)
}

/// Отметка первого запуска есть: файл отсутствует, повреждён, схема не та
/// или `completed` не `true` — отметки нет.
pub fn first_run_completed(path: &Path) -> bool {
    let Ok(text) = std::fs::read_to_string(path) else {
        return false;
    };
    let Ok(value) = serde_json::from_str::<Value>(&text) else {
        return false;
    };
    value.get("schema").and_then(Value::as_u64) == Some(SCHEMA)
        && value.get("completed").and_then(Value::as_bool) == Some(true)
}

/// Атомарная запись отметки: временный файл `.tmp` → rename поверх целевого;
/// при ошибке rename временный файл удаляется.
pub fn mark_completed_atomic(path: &Path) -> std::io::Result<()> {
    if let Some(dir) = path.parent() {
        std::fs::create_dir_all(dir)?;
    }
    let tmp = tmp_path(path);
    std::fs::write(
        &tmp,
        json!({"schema": SCHEMA, "completed": true}).to_string(),
    )?;
    match std::fs::rename(&tmp, path) {
        Ok(()) => Ok(()),
        Err(error) => {
            let _ = std::fs::remove_file(&tmp);
            Err(error)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn dir() -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "bypasstray-first-run-{}-{:?}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap_or_default()
                .as_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    /// Файла нет вовсе — первый запуск не завершён.
    #[test]
    fn absent_file_is_not_completed() {
        let dir = dir();
        assert!(!first_run_completed(&dir.join("absent.json")));
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// После записи отметка есть; содержимое — схема 1 и `completed: true`.
    #[test]
    fn written_mark_is_completed() {
        let dir = dir();
        let path = dir.join("ui-first-run.json");
        mark_completed_atomic(&path).unwrap();
        assert!(first_run_completed(&path));
        let text = std::fs::read_to_string(&path).unwrap();
        assert!(text.contains("\"schema\":1"));
        assert!(text.contains("\"completed\":true"));
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// Повреждённый файл, чужая схема и `completed: false` — отметки нет.
    #[test]
    fn corrupt_or_foreign_file_is_not_completed() {
        let dir = dir();
        let path = dir.join("ui-first-run.json");
        std::fs::write(&path, "{ не json").unwrap();
        assert!(!first_run_completed(&path));
        std::fs::write(&path, r#"{"schema": 2, "completed": true}"#).unwrap();
        assert!(!first_run_completed(&path));
        std::fs::write(&path, r#"{"schema": 1, "completed": false}"#).unwrap();
        assert!(!first_run_completed(&path));
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// Атомарность: после записи остатка `.tmp` рядом нет.
    #[test]
    fn atomic_save_leaves_no_tmp() {
        let dir = dir();
        let path = dir.join("ui-first-run.json");
        mark_completed_atomic(&path).unwrap();
        let leftovers: Vec<PathBuf> = std::fs::read_dir(&dir)
            .unwrap()
            .filter_map(|entry| entry.ok().map(|entry| entry.path()))
            .filter(|entry| entry.extension().is_some_and(|ext| ext == "tmp"))
            .collect();
        assert!(leftovers.is_empty(), "{leftovers:?}");
        assert!(path.exists());
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// Повторная запись не ломает отметку: файл остаётся валидным.
    #[test]
    fn rewrite_stays_completed() {
        let dir = dir();
        let path = dir.join("ui-first-run.json");
        mark_completed_atomic(&path).unwrap();
        mark_completed_atomic(&path).unwrap();
        assert!(first_run_completed(&path));
        let _ = std::fs::remove_dir_all(&dir);
    }
}
