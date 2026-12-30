//! Локальное хранение сценариев (ТЗ R28): файл
//! `%LOCALAPPDATA%\BypassTray\scenarios.json`, схема
//! `{schema, scenarios: [{id, enabled, trigger, action, profile, return_prev, priority}]}`.
//! Запись атомарная (временный файл `.tmp` → rename); повреждённый или
//! незнакомый файл — откат на дефолтные три сценария с флагом восстановления;
//! сценарий с неизвестным триггером/действием/профилем отбрасывается.
//! Сценарии не шлют сетевых команд: только чтение/запись файла.

use std::path::{Path, PathBuf};

use serde_json::{Value, json};

/// Версия схемы файла сценариев.
pub const SCHEMA: u64 = 1;

/// Каталог `%LOCALAPPDATA%\BypassTray` (как у журнала и экспорта).
fn app_dir() -> PathBuf {
    std::env::var_os("LOCALAPPDATA")
        .map(PathBuf::from)
        .unwrap_or_else(std::env::temp_dir)
        .join("BypassTray")
}

/// Путь файла сценариев по умолчанию.
pub fn default_path() -> PathBuf {
    app_dir().join("scenarios.json")
}

/// Путь временного файла записи: `<имя>.tmp` рядом с целевым файлом.
fn tmp_path(path: &Path) -> PathBuf {
    let mut tmp = path.as_os_str().to_os_string();
    tmp.push(".tmp");
    PathBuf::from(tmp)
}

/// Сохранённый сценарий: поля файла (заголовок и подпись в файл не входят —
/// заголовок берётся из каталога фикстуры, подпись пересчитывается).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct StoredScenario {
    pub id: String,
    pub enabled: bool,
    pub trigger: String,
    pub action: String,
    pub profile: String,
    pub return_prev: bool,
    pub priority: u64,
}

/// Файл сценариев: версия схемы и список сценариев.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ScenarioStore {
    pub schema: u64,
    pub scenarios: Vec<StoredScenario>,
}

impl ScenarioStore {
    pub fn to_value(&self) -> Value {
        json!({
            "schema": self.schema,
            "scenarios": self.scenarios.iter().map(|scenario| json!({
                "id": scenario.id,
                "enabled": scenario.enabled,
                "trigger": scenario.trigger,
                "action": scenario.action,
                "profile": scenario.profile,
                "return_prev": scenario.return_prev,
                "priority": scenario.priority,
            })).collect::<Vec<Value>>(),
        })
    }
}

/// Разбор файла: схема 1, `scenarios` — массив объектов; сценарий с
/// неизвестным триггером/действием/профилем отбрасывается, лишние поля
/// игнорируются. `None` — файл незнаком (схема/форма не те).
pub fn parse(
    value: &Value,
    known_triggers: &[&str],
    known_actions: &[&str],
    known_profiles: &[&str],
) -> Option<ScenarioStore> {
    let object = value.as_object()?;
    if object.get("schema")?.as_u64()? != SCHEMA {
        return None;
    }
    let scenarios = object.get("scenarios")?.as_array()?;
    let scenarios = scenarios
        .iter()
        .filter_map(|scenario| {
            let id = scenario.get("id")?.as_str()?;
            let trigger = scenario.get("trigger")?.as_str()?;
            let action = scenario.get("action")?.as_str()?;
            let profile = scenario.get("profile")?.as_str()?;
            if !known_triggers.contains(&trigger)
                || !known_actions.contains(&action)
                || !known_profiles.contains(&profile)
            {
                return None;
            }
            Some(StoredScenario {
                id: id.to_string(),
                enabled: scenario.get("enabled")?.as_bool()?,
                trigger: trigger.to_string(),
                action: action.to_string(),
                profile: profile.to_string(),
                return_prev: scenario.get("return_prev")?.as_bool()?,
                priority: scenario.get("priority")?.as_u64()?,
            })
        })
        .collect();
    Some(ScenarioStore {
        schema: SCHEMA,
        scenarios,
    })
}

/// Чтение сценариев: файл отсутствует — `(fallback, false)`; повреждён или
/// незнаком — `(fallback, true)`; разобран — `(store, false)`.
pub fn load(
    path: &Path,
    known_triggers: &[&str],
    known_actions: &[&str],
    known_profiles: &[&str],
    fallback: &ScenarioStore,
) -> (ScenarioStore, bool) {
    let Ok(text) = std::fs::read_to_string(path) else {
        return (fallback.clone(), false);
    };
    match serde_json::from_str::<Value>(&text) {
        Ok(value) => match parse(&value, known_triggers, known_actions, known_profiles) {
            Some(store) => (store, false),
            None => (fallback.clone(), true),
        },
        Err(_) => (fallback.clone(), true),
    }
}

/// Атомарная запись: временный файл `.tmp` → rename поверх целевого;
/// при ошибке rename временный файл удаляется.
pub fn save_atomic(path: &Path, store: &ScenarioStore) -> std::io::Result<()> {
    if let Some(dir) = path.parent() {
        std::fs::create_dir_all(dir)?;
    }
    let tmp = tmp_path(path);
    std::fs::write(&tmp, store.to_value().to_string())?;
    match std::fs::rename(&tmp, path) {
        Ok(()) => Ok(()),
        Err(error) => {
            let _ = std::fs::remove_file(&tmp);
            Err(error)
        }
    }
}

/// Новый сценарий (правило A5): по умолчанию выключен — предложение профиля
/// включается пользователем явно. Создание сценариев — экран 44 («Скоро»),
/// поэтому в текущей сборке функция используется только тестами.
#[allow(dead_code)]
pub fn new_scenario(id: &str, priority: u64) -> StoredScenario {
    StoredScenario {
        id: id.to_string(),
        enabled: false,
        trigger: "Избранная игра".to_string(),
        action: "Предложить профиль".to_string(),
        profile: "Повседневный".to_string(),
        return_prev: false,
        priority,
    }
}

/// Новый сценарий из формы экрана 44 (ТЗ R44): по умолчанию выключен
/// (A5: новые всегда выключены), триггер/действие — строки каталога формы.
pub fn new_from_form(
    id: &str,
    priority: u64,
    trigger: &str,
    action: &str,
    profile: &str,
    return_prev: bool,
) -> StoredScenario {
    StoredScenario {
        id: id.to_string(),
        enabled: false,
        trigger: trigger.to_string(),
        action: action.to_string(),
        profile: profile.to_string(),
        return_prev,
        priority,
    }
}

/// Подпись строки для формы экрана 44: «{событие} → {действие} {профиль}»;
/// у событий с программой подлежащее — имя программы, у остальных — как в
/// [`caption`] («При подключении», «По расписанию», «По горячей клавише»).
pub fn build_caption(event: &str, value: &str, action: &str, profile: &str) -> String {
    let subject = match event {
        "Запуск программы" | "Закрытие программы" => {
            value.to_string()
        }
        "Подключение к сети" => "При подключении".to_string(),
        "Расписание" => "По расписанию".to_string(),
        "Горячая клавиша" => "По горячей клавише".to_string(),
        other => other.to_string(),
    };
    let verb = match action {
        "Применить профиль" => "применить",
        _ => "предложить",
    };
    format!("{subject} → {verb} {profile}")
}

/// Подпись строки списка: «{триггер} → {действие} {профиль}»; триггеры
/// сокращаются («Запущена OBS Studio» → «OBS запущен»), действие — глаголом.
pub fn caption(trigger: &str, action: &str, profile: &str) -> String {
    let trigger_caption = match trigger {
        "Запущена OBS Studio" => "OBS запущен",
        "Избранная игра" => "Избранная игра",
        "Подключение к сети" => "При подключении",
        "Расписание" => "По расписанию",
        "Горячая клавиша" => "По горячей клавише",
        other => other,
    };
    let verb = match action {
        "Применить профиль" => "применить",
        _ => "предложить",
    };
    format!("{trigger_caption} → {verb} {profile}")
}

#[cfg(test)]
mod tests {
    use super::*;

    const TRIGGERS: [&str; 5] = [
        "Запущена OBS Studio",
        "Избранная игра",
        "Подключение к сети",
        "Расписание",
        "Горячая клавиша",
    ];
    const ACTIONS: [&str; 2] = ["Предложить профиль", "Применить профиль"];
    const PROFILES: [&str; 4] = ["Стриминг", "Игровой", "Рабочий", "Повседневный"];

    fn dir() -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "bypasstray-scenarios-{}-{:?}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap_or_default()
                .as_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    fn fixture_store() -> ScenarioStore {
        ScenarioStore {
            schema: SCHEMA,
            scenarios: vec![
                StoredScenario {
                    id: "obs-start".to_string(),
                    enabled: true,
                    trigger: "Запущена OBS Studio".to_string(),
                    action: "Предложить профиль".to_string(),
                    profile: "Стриминг".to_string(),
                    return_prev: true,
                    priority: 1,
                },
                StoredScenario {
                    id: "game-start".to_string(),
                    enabled: true,
                    trigger: "Избранная игра".to_string(),
                    action: "Предложить профиль".to_string(),
                    profile: "Игровой".to_string(),
                    return_prev: false,
                    priority: 2,
                },
                StoredScenario {
                    id: "work-network".to_string(),
                    enabled: false,
                    trigger: "Подключение к сети".to_string(),
                    action: "Предложить профиль".to_string(),
                    profile: "Рабочий".to_string(),
                    return_prev: false,
                    priority: 3,
                },
            ],
        }
    }

    /// Roundtrip: save → load даёт тот же файл, флаг восстановления нет.
    #[test]
    fn roundtrip() {
        let dir = dir();
        let path = dir.join("scenarios.json");
        let store = fixture_store();
        save_atomic(&path, &store).unwrap();
        let (got, restored) = load(&path, &TRIGGERS, &ACTIONS, &PROFILES, &fixture_store());
        assert_eq!(got, store);
        assert!(!restored);
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// Повреждённый файл — откат на дефолт с флагом восстановления;
    /// файла нет вовсе — откат без флага.
    #[test]
    fn corrupt_file_falls_back() {
        let dir = dir();
        let path = dir.join("scenarios.json");
        std::fs::write(&path, "{ не json").unwrap();
        let (got, restored) = load(&path, &TRIGGERS, &ACTIONS, &PROFILES, &fixture_store());
        assert_eq!(got, fixture_store());
        assert!(restored);
        // Незнакомая схема — так же.
        std::fs::write(&path, r#"{"schema": 2, "scenarios": []}"#).unwrap();
        let (_, restored) = load(&path, &TRIGGERS, &ACTIONS, &PROFILES, &fixture_store());
        assert!(restored);
        // Файла нет — откат без флага восстановления.
        let (got, restored) = load(
            &dir.join("absent.json"),
            &TRIGGERS,
            &ACTIONS,
            &PROFILES,
            &fixture_store(),
        );
        assert_eq!(got, fixture_store());
        assert!(!restored);
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// Сценарий с неизвестным триггером отбрасывается, остальные на месте;
    /// лишние поля игнорируются.
    #[test]
    fn unknown_trigger_dropped() {
        let dir = dir();
        let path = dir.join("scenarios.json");
        std::fs::write(
            &path,
            r#"{"schema": 1, "scenarios": [
                {"id": "obs-start", "enabled": true, "trigger": "Запущена OBS Studio",
                 "action": "Предложить профиль", "profile": "Стриминг",
                 "return_prev": true, "priority": 1, "extra": 1},
                {"id": "bogus", "enabled": true, "trigger": "Богус",
                 "action": "Предложить профиль", "profile": "Стриминг",
                 "return_prev": false, "priority": 2}
            ]}"#,
        )
        .unwrap();
        let (got, restored) = load(&path, &TRIGGERS, &ACTIONS, &PROFILES, &fixture_store());
        assert!(!restored);
        assert_eq!(got.scenarios.len(), 1);
        assert_eq!(got.scenarios[0].id, "obs-start");
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// Подпись пересчитывается из полей: триггер → глагол действия → профиль.
    #[test]
    fn caption_recalculated() {
        assert_eq!(
            caption("Запущена OBS Studio", "Предложить профиль", "Стриминг"),
            "OBS запущен → предложить Стриминг"
        );
        assert_eq!(
            caption("Избранная игра", "Применить профиль", "Игровой"),
            "Избранная игра → применить Игровой"
        );
        assert_eq!(
            caption("Подключение к сети", "Предложить профиль", "Рабочий"),
            "При подключении → предложить Рабочий"
        );
        assert_eq!(
            caption("Расписание", "Предложить профиль", "Повседневный"),
            "По расписанию → предложить Повседневный"
        );
    }

    /// Новый сценарий (A5): выключен по умолчанию.
    #[test]
    fn new_scenario_disabled() {
        let scenario = new_scenario("custom", 4);
        assert!(!scenario.enabled);
        assert_eq!(scenario.priority, 4);
    }

    /// Сценарий из формы 44 (A5): выключен, поля как в форме.
    #[test]
    fn new_from_form_disabled() {
        let scenario = new_from_form(
            "id-1",
            4,
            "Запуск программы",
            "Предложить переключение",
            "Стриминг",
            true,
        );
        assert!(!scenario.enabled);
        assert_eq!(scenario.priority, 4);
        assert_eq!(scenario.trigger, "Запуск программы");
        assert_eq!(scenario.action, "Предложить переключение");
        assert_eq!(scenario.profile, "Стриминг");
        assert!(scenario.return_prev);
    }

    /// Подпись 44: событие с программой — имя программы, глагол действия.
    #[test]
    fn build_caption_program_event() {
        assert_eq!(
            build_caption(
                "Запуск программы",
                "OBS Studio",
                "Предложить переключение",
                "Стриминг"
            ),
            "OBS Studio → предложить Стриминг"
        );
        assert_eq!(
            build_caption(
                "Закрытие программы",
                "Steam",
                "Применить профиль",
                "Игровой"
            ),
            "Steam → применить Игровой"
        );
    }

    /// Подпись 44: сеть/расписание/клавиша — подлежащее как в `caption`.
    #[test]
    fn build_caption_other_events() {
        assert_eq!(
            build_caption(
                "Подключение к сети",
                "Рабочая сеть",
                "Предложить переключение",
                "Рабочий"
            ),
            "При подключении → предложить Рабочий"
        );
        assert_eq!(
            build_caption(
                "Расписание",
                "09:00",
                "Предложить переключение",
                "Повседневный"
            ),
            "По расписанию → предложить Повседневный"
        );
        assert_eq!(
            build_caption(
                "Горячая клавиша",
                "Ctrl+Alt+G",
                "Предложить переключение",
                "Игровой"
            ),
            "По горячей клавише → предложить Игровой"
        );
    }

    /// Roundtrip 44: сценарий из формы переживает запись/чтение файла
    /// (каталог формы добавлен к известным триггерам/действиям).
    #[test]
    fn new_from_form_roundtrip() {
        let dir = dir();
        let path = dir.join("scenarios.json");
        let scenario = new_from_form(
            "uuid-1",
            4,
            "Запуск программы",
            "Предложить переключение",
            "Стриминг",
            true,
        );
        let store = ScenarioStore {
            schema: SCHEMA,
            scenarios: vec![scenario.clone()],
        };
        save_atomic(&path, &store).unwrap();
        let mut triggers: Vec<String> = TRIGGERS.iter().map(|t| t.to_string()).collect();
        triggers.push("Запуск программы".to_string());
        let mut actions: Vec<String> = ACTIONS.iter().map(|a| a.to_string()).collect();
        actions.push("Предложить переключение".to_string());
        let triggers: Vec<&str> = triggers.iter().map(String::as_str).collect();
        let actions: Vec<&str> = actions.iter().map(String::as_str).collect();
        let (got, restored) = load(&path, &triggers, &actions, &PROFILES, &store);
        assert!(!restored);
        assert_eq!(got.scenarios, vec![scenario]);
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// id нового сценария уникален (uuid v4).
    #[test]
    fn new_from_form_unique_id() {
        let first = new_from_form(
            &uuid::Uuid::new_v4().to_string(),
            1,
            "Расписание",
            "Предложить переключение",
            "Стриминг",
            false,
        );
        let second = new_from_form(
            &uuid::Uuid::new_v4().to_string(),
            2,
            "Расписание",
            "Предложить переключение",
            "Стриминг",
            false,
        );
        assert_ne!(first.id, second.id);
        assert_eq!(first.id.len(), 36);
    }
}
