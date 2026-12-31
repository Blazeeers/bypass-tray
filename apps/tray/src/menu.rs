//! Чистая модель меню трея (ТЗ R50): состав, порядок и активность пунктов
//! из снимка. Win32-слой ([`crate::win32`]) только рисует модель.
//!
//! Первый пункт — статусная строка (серая, некликабельная): текст статуса
//! без второй строки эталона (отклонение, см. README). Далее «Открыть окно»
//! (подсказка `Enter`), подменю «Профили», «Проверить всё», «Подключиться»
//! (когда не подключено), «Остановить сеанс» (подсказка `F2`),
//! «Перезапустить сеанс», «Настройки», «Выйти…».
//!
//! «Подключиться к ядру» никогда не останавливает сеанс; «Остановить
//! сеанс»/«Перезапустить сеанс» в переходе (Starting/Stopping) отключены.
//! Горячая клавиша F2 (глобальная, [`crate::win32`]) останавливает сеанс
//! через [`stop_allowed`]: тот же гейт, что у пункта меню.

use state::{LinkState, SessionState, StateSnapshot};

/// Идентификатор пункта меню (команда).
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum MenuItemId {
    /// Статусная строка: серая, некликабельная.
    Status,
    Open,
    Connect,
    Stop,
    Restart,
    /// «Проверить всё» — актуализация снимка (Intent::Refresh).
    CheckAll,
    /// «Настройки» — открыть окно UI (переход на раздел не передаётся,
    /// см. README/отклонения R50).
    Settings,
    ApplyProfile(String),
    Exit,
}

/// Пункт меню: элемент, разделитель или подменю.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum MenuEntry {
    Item {
        id: MenuItemId,
        label: String,
        enabled: bool,
        checked: bool,
    },
    Separator,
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

/// Текст статусной строки по снимку: четыре состояния ТЗ R50.
///
/// Переходы сеанса: Starting/Stopping при живом канале — «Подключено»
/// (канал жив, сеанс в переходе); Unknown/Error при живом канале —
/// «Ядро недоступно» (данных о сеансе нет).
pub fn status_label(snapshot: &StateSnapshot) -> &'static str {
    match &snapshot.link {
        LinkState::Disconnected => "Ядро недоступно",
        LinkState::Connecting | LinkState::Reconnecting { .. } => "Подключение к ядру…",
        LinkState::Connected => match &snapshot.session {
            SessionState::Running | SessionState::Starting | SessionState::Stopping => "Подключено",
            SessionState::Stopped | SessionState::Degraded => "Сеанс остановлен",
            SessionState::Unknown | SessionState::Error { .. } => "Ядро недоступно",
        },
    }
}

/// Гейт «Остановить сеанс»: канал жив и сеанс работает. Используется
/// пунктом меню и глобальной клавишей F2.
pub fn stop_allowed(snapshot: &StateSnapshot) -> bool {
    snapshot.link == LinkState::Connected && snapshot.session == SessionState::Running
}

/// Модель меню по снимку: состав, порядок и активность пунктов.
pub fn menu_model(snapshot: &StateSnapshot) -> Vec<MenuEntry> {
    let connected = snapshot.link == LinkState::Connected;
    let mut entries = vec![
        MenuEntry::Item {
            id: MenuItemId::Status,
            label: status_label(snapshot).to_string(),
            enabled: false,
            checked: false,
        },
        MenuEntry::Separator,
        item(MenuItemId::Open, "Открыть окно\tEnter", true),
    ];
    if let Some(profile_id) = snapshot.profile.id.as_deref() {
        let label = snapshot
            .profile
            .name
            .clone()
            .or_else(|| snapshot.profile.id.clone())
            .unwrap_or_default();
        entries.push(MenuEntry::Submenu {
            label: "Профили".to_string(),
            entries: vec![MenuEntry::Item {
                id: MenuItemId::ApplyProfile(profile_id.to_string()),
                label,
                enabled: connected,
                checked: snapshot.profile.active,
            }],
        });
    }
    entries.push(item(MenuItemId::CheckAll, "Проверить всё", true));
    entries.push(item(MenuItemId::Connect, "Подключиться", !connected));
    entries.push(item(
        MenuItemId::Stop,
        "Остановить сеанс\tF2",
        stop_allowed(snapshot),
    ));
    entries.push(item(
        MenuItemId::Restart,
        "Перезапустить сеанс",
        connected && snapshot.session == SessionState::Running,
    ));
    entries.push(item(MenuItemId::Settings, "Настройки", true));
    entries.push(MenuEntry::Separator);
    entries.push(item(MenuItemId::Exit, "Выйти…", true));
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
            SessionState::Stopped | SessionState::Stopping | SessionState::Degraded => {
                "Сеанс остановлен"
            }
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
            MenuEntry::Item { .. } | MenuEntry::Separator => {}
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

    fn label_by_id(entries: &[MenuEntry], id: &MenuItemId) -> Option<String> {
        entries.iter().find_map(|entry| match entry {
            MenuEntry::Item {
                id: entry_id,
                label,
                ..
            } if entry_id == id => Some(label.clone()),
            _ => None,
        })
    }

    /// Статусная строка — первый пункт, некликабельная, текст по состоянию.
    #[test]
    fn status_line_first_and_matches_state() {
        let cases: [(LinkState, SessionState, &str); 4] = [
            (LinkState::Connected, SessionState::Running, "Подключено"),
            (
                LinkState::Connecting,
                SessionState::Unknown,
                "Подключение к ядру…",
            ),
            (
                LinkState::Connected,
                SessionState::Stopped,
                "Сеанс остановлен",
            ),
            (
                LinkState::Disconnected,
                SessionState::Unknown,
                "Ядро недоступно",
            ),
        ];
        for (link, session, expected) in cases {
            let entries = menu_model(&snapshot(link.clone(), session.clone()));
            match &entries[0] {
                MenuEntry::Item {
                    id, label, enabled, ..
                } => {
                    assert_eq!(
                        id,
                        &MenuItemId::Status,
                        "статус первым, {link:?}/{session:?}"
                    );
                    assert_eq!(label, expected);
                    assert!(!enabled, "статусная строка некликабельна");
                }
                other => panic!("первый пункт — статусная строка, получен {other:?}"),
            }
        }
    }

    /// Подсказки эталона: «Открыть окно» — Enter, «Остановить сеанс» — F2,
    /// «Выйти…» с многоточием.
    #[test]
    fn hints_and_exit_label() {
        let entries = menu_model(&snapshot(LinkState::Connected, SessionState::Stopped));
        assert_eq!(
            label_by_id(&entries, &MenuItemId::Open).as_deref(),
            Some("Открыть окно\tEnter")
        );
        assert_eq!(
            label_by_id(&entries, &MenuItemId::Stop).as_deref(),
            Some("Остановить сеанс\tF2")
        );
        assert_eq!(
            label_by_id(&entries, &MenuItemId::Exit).as_deref(),
            Some("Выйти…")
        );
    }

    /// «Проверить всё» и «Настройки» — кликабельны в любом состоянии.
    #[test]
    fn check_all_and_settings_present() {
        for link in [
            LinkState::Connected,
            LinkState::Disconnected,
            LinkState::Connecting,
        ] {
            let entries = menu_model(&snapshot(link.clone(), SessionState::Unknown));
            assert!(enabled_by_id(&entries, &MenuItemId::CheckAll), "{link:?}");
            assert!(enabled_by_id(&entries, &MenuItemId::Settings), "{link:?}");
            assert_eq!(
                label_by_id(&entries, &MenuItemId::CheckAll).as_deref(),
                Some("Проверить всё")
            );
            assert_eq!(
                label_by_id(&entries, &MenuItemId::Settings).as_deref(),
                Some("Настройки")
            );
        }
    }

    /// Порядок пунктов — эталон R50 (с профилем).
    #[test]
    fn menu_order_matches_reference() {
        let entries = menu_model(&snapshot(LinkState::Connected, SessionState::Running));
        let shape: Vec<&str> = entries
            .iter()
            .map(|entry| match entry {
                MenuEntry::Item { id, .. } => match id {
                    MenuItemId::Status => "status",
                    MenuItemId::Open => "open",
                    MenuItemId::Connect => "connect",
                    MenuItemId::Stop => "stop",
                    MenuItemId::Restart => "restart",
                    MenuItemId::CheckAll => "check",
                    MenuItemId::Settings => "settings",
                    MenuItemId::ApplyProfile(_) => "profile",
                    MenuItemId::Exit => "exit",
                },
                MenuEntry::Separator => "sep",
                MenuEntry::Submenu { .. } => "submenu",
            })
            .collect();
        assert_eq!(
            shape,
            vec![
                "status", "sep", "open", "submenu", "check", "connect", "stop", "restart",
                "settings", "sep", "exit"
            ]
        );
    }

    /// «Остановить сеанс» отключён в переходах и при Unknown;
    /// «Перезапустить» — только когда сеанс работает.
    #[test]
    fn stop_disabled_during_transitions_and_unknown() {
        for session in [
            SessionState::Starting,
            SessionState::Stopping,
            SessionState::Unknown,
        ] {
            let entries = menu_model(&snapshot(LinkState::Connected, session.clone()));
            assert!(
                !enabled_by_id(&entries, &MenuItemId::Stop)
                    && !enabled_by_id(&entries, &MenuItemId::Restart),
                "переход {session:?} не активирует команды сеанса"
            );
        }
        let entries = menu_model(&snapshot(LinkState::Connected, SessionState::Running));
        assert!(enabled_by_id(&entries, &MenuItemId::Stop));
        assert!(enabled_by_id(&entries, &MenuItemId::Restart));
    }

    /// Гейт F2: Stop только когда канал жив и сеанс работает.
    #[test]
    fn f2_stop_gate_only_when_allowed() {
        assert!(stop_allowed(&snapshot(
            LinkState::Connected,
            SessionState::Running
        )));
        for session in [
            SessionState::Stopped,
            SessionState::Starting,
            SessionState::Stopping,
            SessionState::Unknown,
            SessionState::Error {
                message: "x".into(),
            },
        ] {
            assert!(
                !stop_allowed(&snapshot(LinkState::Connected, session.clone())),
                "{session:?}: F2 не должен останавливать"
            );
        }
        for link in [
            LinkState::Disconnected,
            LinkState::Connecting,
            LinkState::Reconnecting {
                attempt: 1,
                next_retry_ms: 100,
            },
        ] {
            assert!(!stop_allowed(&snapshot(link, SessionState::Running)));
        }
    }

    /// «Подключиться» активна только когда ядро не подключено.
    #[test]
    fn connect_enabled_only_when_disconnected() {
        let entries = menu_model(&snapshot(LinkState::Disconnected, SessionState::Unknown));
        assert!(enabled_by_id(&entries, &MenuItemId::Connect));
        let entries = menu_model(&snapshot(LinkState::Connected, SessionState::Stopped));
        assert!(!enabled_by_id(&entries, &MenuItemId::Connect));
        let reconnecting = LinkState::Reconnecting {
            attempt: 2,
            next_retry_ms: 500,
        };
        let entries = menu_model(&snapshot(reconnecting, SessionState::Stopped));
        assert!(enabled_by_id(&entries, &MenuItemId::Connect));
    }

    /// Подменю «Профили» сохраняется: профиль отмечен, позиция для id.
    #[test]
    fn profiles_submenu_preserved() {
        let entries = menu_model(&snapshot(LinkState::Connected, SessionState::Stopped));
        let submenu = entries.iter().find_map(|entry| match entry {
            MenuEntry::Submenu { label, entries } if label == "Профили" => Some(entries),
            _ => None,
        });
        let submenu = submenu.expect("подменю «Профили» при наличии профиля");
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
