//! Чистая модель меню трея: активность пунктов и подсказка из снимка.
//!
//! Пункты — явные намерения; «Подключиться к ядру» никогда не останавливает
//! сеанс; «Начать»/«Остановить»/«Перезапустить» в переходе (Starting/Stopping)
//! отключены. Подменю «Профиль» — профили из снимка (в R3 в снимке один
//! активный профиль); выбор → ApplyProfile.

use state::{LinkState, SessionState, StateSnapshot};

/// Идентификатор пункта меню (команда).
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum MenuItemId {
    Open,
    Connect,
    Start,
    Stop,
    Restart,
    ApplyProfile(String),
    Exit,
}

/// Пункт меню: элемент или подменю.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum MenuEntry {
    Item {
        id: MenuItemId,
        label: String,
        enabled: bool,
        checked: bool,
    },
    Submenu {
        label: String,
        entries: Vec<MenuEntry>,
    },
}

fn item(id: MenuItemId, label: &str, enabled: bool) -> MenuEntry {
    MenuEntry::Item {
        id,
        label: label.to_string(),
        enabled,
        checked: false,
    }
}

/// Модель меню по снимку: состав и активность пунктов.
pub fn menu_model(snapshot: &StateSnapshot) -> Vec<MenuEntry> {
    let connected = snapshot.link == LinkState::Connected;
    let session = &snapshot.session;
    let mut entries = vec![
        item(MenuItemId::Open, "Открыть", true),
        item(MenuItemId::Connect, "Подключиться к ядру", !connected),
        item(
            MenuItemId::Start,
            "Начать сеанс",
            connected && *session == SessionState::Stopped,
        ),
        item(
            MenuItemId::Stop,
            "Остановить сеанс",
            connected && *session == SessionState::Running,
        ),
        item(
            MenuItemId::Restart,
            "Перезапустить сеанс",
            connected && *session == SessionState::Running,
        ),
    ];
    if let Some(profile_id) = snapshot.profile.id.as_deref() {
        let label = snapshot
            .profile
            .name
            .clone()
            .or_else(|| snapshot.profile.id.clone())
            .unwrap_or_default();
        entries.push(MenuEntry::Submenu {
            label: "Профиль".to_string(),
            entries: vec![MenuEntry::Item {
                id: MenuItemId::ApplyProfile(profile_id.to_string()),
                label,
                enabled: connected,
                checked: snapshot.profile.active,
            }],
        });
    }
    entries.push(item(MenuItemId::Exit, "Выход", true));
    entries
}

/// Подсказка трея из снимка: четыре состояния ТЗ R3.
///
/// Переходы сеанса: Starting → «Сеанс работает» (процесс идёт),
/// Stopping → «Сеанс остановлен» (сеанс завершается); Unknown/Error при
/// живом канале → «Ядро недоступно» (данных о сеансе нет).
pub fn tooltip(snapshot: &StateSnapshot) -> String {
    let state = match &snapshot.link {
        LinkState::Disconnected => "Ядро недоступно",
        LinkState::Connecting | LinkState::Reconnecting { .. } => "Подключение к ядру…",
        LinkState::Connected => match &snapshot.session {
            SessionState::Running | SessionState::Starting => "Сеанс работает",
            SessionState::Stopped | SessionState::Stopping => "Сеанс остановлен",
            SessionState::Unknown | SessionState::Error { .. } => "Ядро недоступно",
        },
    };
    format!("Bypass Tray — {state}")
}

/// Идентификаторы `ApplyProfile`-пунктов в обходе (id команды = база + позиция).
pub fn profile_positions(entries: &[MenuEntry]) -> Vec<String> {
    let mut ids = Vec::new();
    collect_profiles(entries, &mut ids);
    ids
}

fn collect_profiles(entries: &[MenuEntry], ids: &mut Vec<String>) {
    for entry in entries {
        match entry {
            MenuEntry::Item {
                id: MenuItemId::ApplyProfile(profile_id),
                ..
            } => ids.push(profile_id.clone()),
            MenuEntry::Submenu { entries, .. } => collect_profiles(entries, ids),
            MenuEntry::Item { .. } => {}
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use state::{ProfileInfo, SessionState};

    fn snapshot(link: LinkState, session: SessionState) -> StateSnapshot {
        StateSnapshot {
            link,
            session,
            profile: ProfileInfo {
                id: Some("default".into()),
                name: Some("Основной".into()),
                active: true,
            },
            ..StateSnapshot::initial()
        }
    }

    fn enabled_by_id(entries: &[MenuEntry], id: &MenuItemId) -> bool {
        entries.iter().any(|entry| {
            matches!(
                entry,
                MenuEntry::Item {
                    id: entry_id,
                    enabled: true,
                    ..
                } if entry_id == id
            )
        })
    }

    #[test]
    fn stopped_session_start_enabled() {
        let entries = menu_model(&snapshot(LinkState::Connected, SessionState::Stopped));
        assert!(enabled_by_id(&entries, &MenuItemId::Open));
        assert!(!enabled_by_id(&entries, &MenuItemId::Connect));
        assert!(enabled_by_id(&entries, &MenuItemId::Start));
        assert!(!enabled_by_id(&entries, &MenuItemId::Stop));
        assert!(!enabled_by_id(&entries, &MenuItemId::Restart));
        assert!(enabled_by_id(&entries, &MenuItemId::Exit));
    }

    #[test]
    fn running_session_stop_and_restart_enabled() {
        let entries = menu_model(&snapshot(LinkState::Connected, SessionState::Running));
        assert!(!enabled_by_id(&entries, &MenuItemId::Start));
        assert!(enabled_by_id(&entries, &MenuItemId::Stop));
        assert!(enabled_by_id(&entries, &MenuItemId::Restart));
        assert!(!enabled_by_id(&entries, &MenuItemId::Connect));
    }

    #[test]
    fn transitions_disable_session_commands() {
        for session in [SessionState::Starting, SessionState::Stopping] {
            let entries = menu_model(&snapshot(LinkState::Connected, session.clone()));
            assert!(
                !enabled_by_id(&entries, &MenuItemId::Start)
                    && !enabled_by_id(&entries, &MenuItemId::Stop)
                    && !enabled_by_id(&entries, &MenuItemId::Restart),
                "переход {session:?} не должен активировать команды сеанса"
            );
        }
    }

    #[test]
    fn disconnected_enables_connect_only() {
        let entries = menu_model(&snapshot(LinkState::Disconnected, SessionState::Running));
        assert!(enabled_by_id(&entries, &MenuItemId::Connect));
        assert!(!enabled_by_id(&entries, &MenuItemId::Start));
        assert!(!enabled_by_id(&entries, &MenuItemId::Stop));
        assert!(enabled_by_id(&entries, &MenuItemId::Open));
        assert!(enabled_by_id(&entries, &MenuItemId::Exit));
    }

    #[test]
    fn reconnecting_enables_connect() {
        let link = LinkState::Reconnecting {
            attempt: 2,
            next_retry_ms: 500,
        };
        let entries = menu_model(&snapshot(link, SessionState::Running));
        assert!(enabled_by_id(&entries, &MenuItemId::Connect));
    }

    #[test]
    fn profile_submenu_present_and_checked() {
        let entries = menu_model(&snapshot(LinkState::Connected, SessionState::Stopped));
        let submenu = entries.iter().find_map(|entry| match entry {
            MenuEntry::Submenu { label, entries } if label == "Профиль" => Some(entries),
            _ => None,
        });
        let submenu = submenu.expect("подменю «Профиль» при наличии профиля");
        assert_eq!(submenu.len(), 1);
        assert!(matches!(
            &submenu[0],
            MenuEntry::Item {
                id: MenuItemId::ApplyProfile(profile_id),
                label,
                enabled: true,
                checked: true,
            } if profile_id == "default" && label == "Основной"
        ));
        assert_eq!(profile_positions(&entries), vec!["default".to_string()]);
    }

    #[test]
    fn profile_submenu_absent_without_profile() {
        let mut snapshot = snapshot(LinkState::Connected, SessionState::Stopped);
        snapshot.profile = ProfileInfo {
            id: None,
            name: None,
            active: false,
        };
        let entries = menu_model(&snapshot);
        assert!(
            !entries
                .iter()
                .any(|entry| matches!(entry, MenuEntry::Submenu { .. }))
        );
        assert!(profile_positions(&entries).is_empty());
    }

    #[test]
    fn tooltip_labels() {
        assert_eq!(
            tooltip(&snapshot(LinkState::Connected, SessionState::Running)),
            "Bypass Tray — Сеанс работает"
        );
        assert_eq!(
            tooltip(&snapshot(LinkState::Connected, SessionState::Stopped)),
            "Bypass Tray — Сеанс остановлен"
        );
        assert_eq!(
            tooltip(&snapshot(LinkState::Disconnected, SessionState::Unknown)),
            "Bypass Tray — Ядро недоступно"
        );
        assert_eq!(
            tooltip(&snapshot(LinkState::Connecting, SessionState::Unknown)),
            "Bypass Tray — Подключение к ядру…"
        );
        let reconnecting = LinkState::Reconnecting {
            attempt: 1,
            next_retry_ms: 100,
        };
        assert_eq!(
            tooltip(&snapshot(reconnecting, SessionState::Unknown)),
            "Bypass Tray — Подключение к ядру…"
        );
    }
}
