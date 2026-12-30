//! Локальное хранение раскладки «Главной» (ТЗ R27): файл
//! `%LOCALAPPDATA%\BypassTray\home-layout.json`, схема `{schema, preset, tiles}`.
//! Запись атомарная (временный файл `.tmp` → rename); повреждённый или
//! незнакомый файл — откат на пресет «Простой» с флагом восстановления.
//! Раскладка не шлёт сетевых команд: только чтение/запись файла.

use std::path::{Path, PathBuf};

use serde_json::{Value, json};

/// Версия схемы файла раскладки.
pub const SCHEMA: u64 = 1;

/// Каталог `%LOCALAPPDATA%\BypassTray` (как у журнала и экспорта).
fn app_dir() -> PathBuf {
    std::env::var_os("LOCALAPPDATA")
        .map(PathBuf::from)
        .unwrap_or_else(std::env::temp_dir)
        .join("BypassTray")
}

/// Путь файла раскладки по умолчанию.
pub fn default_path() -> PathBuf {
    app_dir().join("home-layout.json")
}

/// Путь временного файла записи: `<имя>.tmp` рядом с целевым файлом.
fn tmp_path(path: &Path) -> PathBuf {
    let mut tmp = path.as_os_str().to_os_string();
    tmp.push(".tmp");
    PathBuf::from(tmp)
}

/// Раскладка: версия схемы, id пресета и список kind плиток.
#[derive(Debug, Clone, PartialEq)]
pub struct HomeLayout {
    pub schema: u64,
    pub preset: String,
    pub tiles: Vec<String>,
}

impl HomeLayout {
    pub fn to_value(&self) -> Value {
        json!({
            "schema": self.schema,
            "preset": self.preset,
            "tiles": self.tiles,
        })
    }
}

/// Разбор файла: схема 1, известный пресет, `tiles` — массив строк;
/// неизвестные kind отбрасываются, лишние поля игнорируются.
/// `None` — файл незнаком (схема/пресет/форма не те).
pub fn parse(value: &Value, known_presets: &[&str], known_kinds: &[&str]) -> Option<HomeLayout> {
    let object = value.as_object()?;
    if object.get("schema")?.as_u64()? != SCHEMA {
        return None;
    }
    let preset = object.get("preset")?.as_str()?;
    if !known_presets.contains(&preset) {
        return None;
    }
    let tiles = object.get("tiles")?.as_array()?;
    let tiles = tiles
        .iter()
        .filter_map(Value::as_str)
        .filter(|kind| known_kinds.contains(kind))
        .map(str::to_string)
        .collect();
    Some(HomeLayout {
        schema: SCHEMA,
        preset: preset.to_string(),
        tiles,
    })
}

/// Чтение раскладки: файл отсутствует — `(fallback, false)`; повреждён или
/// незнаком — `(fallback, true)`; разобран — `(layout, false)`.
pub fn load(
    path: &Path,
    known_presets: &[&str],
    known_kinds: &[&str],
    fallback: &HomeLayout,
) -> (HomeLayout, bool) {
    let Ok(text) = std::fs::read_to_string(path) else {
        return (fallback.clone(), false);
    };
    match serde_json::from_str::<Value>(&text) {
        Ok(value) => match parse(&value, known_presets, known_kinds) {
            Some(layout) => (layout, false),
            None => (fallback.clone(), true),
        },
        Err(_) => (fallback.clone(), true),
    }
}

/// Атомарная запись: временный файл `.tmp` → rename поверх целевого;
/// при ошибке rename временный файл удаляется.
pub fn save_atomic(path: &Path, layout: &HomeLayout) -> std::io::Result<()> {
    if let Some(dir) = path.parent() {
        std::fs::create_dir_all(dir)?;
    }
    let tmp = tmp_path(path);
    std::fs::write(&tmp, layout.to_value().to_string())?;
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

    const PRESETS: [&str; 2] = ["simple", "minimum"];
    const KINDS: [&str; 3] = ["status", "scheme", "speed"];

    fn dir() -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "bypasstray-home-layout-{}-{:?}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap_or_default()
                .as_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    fn fallback() -> HomeLayout {
        HomeLayout {
            schema: SCHEMA,
            preset: "simple".to_string(),
            tiles: vec![
                "status".to_string(),
                "scheme".to_string(),
                "speed".to_string(),
            ],
        }
    }

    /// Roundtrip: save → load даёт ту же раскладку, флаг восстановления нет.
    #[test]
    fn roundtrip() {
        let dir = dir();
        let path = dir.join("home-layout.json");
        let layout = HomeLayout {
            schema: SCHEMA,
            preset: "minimum".to_string(),
            tiles: vec!["status".to_string(), "scheme".to_string()],
        };
        save_atomic(&path, &layout).unwrap();
        let (got, restored) = load(&path, &PRESETS, &KINDS, &fallback());
        assert_eq!(got, layout);
        assert!(!restored);
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// Повреждённый файл — откат на «Простой» с флагом восстановления.
    #[test]
    fn corrupt_file_falls_back() {
        let dir = dir();
        let path = dir.join("home-layout.json");
        std::fs::write(&path, "{ не json").unwrap();
        let (got, restored) = load(&path, &PRESETS, &KINDS, &fallback());
        assert_eq!(got, fallback());
        assert!(restored);
        // Незнакомая схема и незнакомый пресет — так же.
        std::fs::write(&path, r#"{"schema": 2, "preset": "simple", "tiles": []}"#).unwrap();
        let (_, restored) = load(&path, &PRESETS, &KINDS, &fallback());
        assert!(restored);
        std::fs::write(&path, r#"{"schema": 1, "preset": "unknown", "tiles": []}"#).unwrap();
        let (_, restored) = load(&path, &PRESETS, &KINDS, &fallback());
        assert!(restored);
        // Файла нет вовсе — откат без флага восстановления.
        let (got, restored) = load(&dir.join("absent.json"), &PRESETS, &KINDS, &fallback());
        assert_eq!(got, fallback());
        assert!(!restored);
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// Неизвестные kind отбрасываются, лишние поля игнорируются.
    #[test]
    fn unknown_kinds_dropped_and_extra_fields_ignored() {
        let dir = dir();
        let path = dir.join("home-layout.json");
        std::fs::write(
            &path,
            r#"{"schema": 1, "preset": "simple", "tiles": ["status", "bogus", "scheme"], "extra": 1}"#,
        )
        .unwrap();
        let (got, restored) = load(&path, &PRESETS, &KINDS, &fallback());
        assert!(!restored);
        assert_eq!(got.tiles, ["status", "scheme"]);
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// Атомарность: после записи остатка `.tmp` рядом нет.
    #[test]
    fn atomic_save_leaves_no_tmp() {
        let dir = dir();
        let path = dir.join("home-layout.json");
        save_atomic(&path, &fallback()).unwrap();
        let leftovers: Vec<PathBuf> = std::fs::read_dir(&dir)
            .unwrap()
            .filter_map(|entry| entry.ok().map(|entry| entry.path()))
            .filter(|entry| entry.extension().is_some_and(|ext| ext == "tmp"))
            .collect();
        assert!(leftovers.is_empty(), "{leftovers:?}");
        assert!(path.exists());
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// Смена пресета переживает сохранение: load отдаёт записанный пресет.
    #[test]
    fn preset_change_survives_save() {
        let dir = dir();
        let path = dir.join("home-layout.json");
        let layout = HomeLayout {
            schema: SCHEMA,
            preset: "minimum".to_string(),
            tiles: vec!["status".to_string()],
        };
        save_atomic(&path, &layout).unwrap();
        let (got, restored) = load(&path, &PRESETS, &KINDS, &fallback());
        assert_eq!(got.preset, "minimum");
        assert_eq!(got.tiles, ["status"]);
        assert!(!restored);
        let _ = std::fs::remove_dir_all(&dir);
    }
}
