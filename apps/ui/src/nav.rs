//! Навигация оболочки (R8): разделы, вкладки разделов, память последней
//! вкладки, режим разработчика (скрывает вкладки 11–13). Вкладка → id экрана
//! Атласа; реализованы «01», «40», «14», «18», остальные — заглушка.

/// Вкладка второго ряда: заголовок и id экрана Атласа.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Tab {
    pub title: &'static str,
    pub screen: &'static str,
}

/// Разделы верхней строки (порядок и имена — ТЗ R8).
pub const SECTIONS: [&str; 5] = [
    "Главная",
    "Маршруты",
    "Подключения",
    "Диагностика",
    "Настройки",
];

const MAIN: [Tab; 3] = [
    Tab {
        title: "Схема",
        screen: "01",
    },
    Tab {
        title: "Сеанс",
        screen: "02",
    },
    Tab {
        title: "Настроить главную",
        screen: "24",
    },
];
const ROUTES: [Tab; 4] = [
    Tab {
        title: "Профили",
        screen: "03",
    },
    Tab {
        title: "Автоматика",
        screen: "04",
    },
    Tab {
        title: "Сервисы",
        screen: "05",
    },
    Tab {
        title: "Сценарии",
        screen: "28",
    },
];
const CONNECTIONS: [Tab; 3] = [
    Tab {
        title: "Серверы VPN",
        screen: "06",
    },
    Tab {
        title: "Модули",
        screen: "07",
    },
    Tab {
        title: "Установка",
        screen: "08",
    },
];
const DIAGNOSTICS: [Tab; 5] = [
    Tab {
        title: "Проверки",
        screen: "09",
    },
    Tab {
        title: "События",
        screen: "10",
    },
    Tab {
        title: "Маркеры",
        screen: "11",
    },
    Tab {
        title: "Испытания",
        screen: "12",
    },
    Tab {
        title: "Контракт",
        screen: "13",
    },
];
const SETTINGS: [Tab; 5] = [
    Tab {
        title: "Общие",
        screen: "14",
    },
    Tab {
        title: "Сеть",
        screen: "15",
    },
    Tab {
        title: "Перенос",
        screen: "16",
    },
    Tab {
        title: "Обновления",
        screen: "17",
    },
    Tab {
        title: "О программе",
        screen: "18",
    },
];

const TABS: [&[Tab]; 5] = [&MAIN, &ROUTES, &CONNECTIONS, &DIAGNOSTICS, &SETTINGS];

/// Индексы вкладок «Маркеры/Испытания/Контракт» (11–13) — скрываются
/// при выключенном режиме разработчика.
const DEV_TABS: usize = 2;

/// Состояние навигации в памяти процесса: раздел, последняя вкладка каждого
/// раздела, режим разработчика, временная заглушка (кнопки «Настроить» и т.п.).
#[derive(Debug, Clone, Default)]
pub struct Nav {
    pub section: usize,
    pub last_tab: [usize; 5],
    pub developer: bool,
    pub stub: Option<String>,
}

impl Nav {
    /// Вкладки текущего раздела; при выключенном режиме разработчика
    /// в раздел «Диагностика» без вкладок 11–13.
    pub fn tabs(&self) -> &[Tab] {
        if self.section == 3 && !self.developer {
            &DIAGNOSTICS[..DEV_TABS]
        } else {
            TABS[self.section.min(4)]
        }
    }

    /// Индекс текущей вкладки (не дальше последней доступной).
    pub fn current_tab(&self) -> usize {
        self.last_tab[self.section.min(4)].min(self.tabs().len() - 1)
    }

    pub fn tab_titles(&self) -> Vec<&'static str> {
        self.tabs().iter().map(|tab| tab.title).collect()
    }

    /// Id экрана текущей вкладки.
    pub fn screen(&self) -> &'static str {
        self.tabs()[self.current_tab()].screen
    }

    /// Переход к разделу: открывается его последняя вкладка; заглушка сбрасывается.
    pub fn set_section(&mut self, index: usize) {
        self.section = index.min(4);
        self.stub = None;
    }

    /// Клик по вкладке: запоминается как последняя для раздела.
    pub fn set_tab(&mut self, index: usize) {
        self.last_tab[self.section.min(4)] = index.min(self.tabs().len() - 1);
        self.stub = None;
    }

    /// Режим разработчика: выключение уводит с скрытых вкладок 11–13.
    pub fn set_developer(&mut self, on: bool) {
        self.developer = on;
        if !on && self.section == 3 {
            self.last_tab[3] = self.last_tab[3].min(DEV_TABS - 1);
        }
    }

    /// Временная заглушка экрана (кнопки, ведущие на неготовые экраны).
    pub fn open_stub(&mut self, title: &str) {
        self.stub = Some(title.to_string());
    }
}

/// Локальные настройки экрана 14 в памяти процесса (реальное сохранение в
/// ядро не подключено — ТЗ R8). `None` — значение берётся из `settings.get`
/// или по умолчанию.
#[derive(Debug, Clone, Default)]
pub struct Settings {
    pub autostart: Option<bool>,
    pub tray_on_close: Option<bool>,
    pub developer: Option<bool>,
    /// 0 — Системное, 1 — Полное, 2 — Уменьшенное.
    pub motion_idx: usize,
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn tabs_per_section_match_tz() {
        let expected: [&[&str]; 5] = [
            &["Схема", "Сеанс", "Настроить главную"],
            &["Профили", "Автоматика", "Сервисы", "Сценарии"],
            &["Серверы VPN", "Модули", "Установка"],
            &["Проверки", "События", "Маркеры", "Испытания", "Контракт"],
            &["Общие", "Сеть", "Перенос", "Обновления", "О программе"],
        ];
        for (section, titles) in expected.into_iter().enumerate() {
            let nav = Nav {
                section,
                developer: true,
                ..Default::default()
            };
            let got: Vec<&str> = nav.tab_titles();
            assert_eq!(got, titles, "раздел {section}");
        }
        // Раздел «Диагностика» без режима разработчика: 11–13 скрыты.
        let nav = Nav {
            section: 3,
            ..Default::default()
        };
        assert_eq!(nav.tab_titles(), ["Проверки", "События"]);
    }

    #[test]
    fn last_tab_remembered_per_section() {
        let mut nav = Nav::default();
        nav.set_section(4);
        nav.set_tab(4);
        assert_eq!(nav.current_tab(), 4);
        nav.set_section(0);
        assert_eq!(nav.current_tab(), 0);
        nav.set_section(4);
        assert_eq!(nav.current_tab(), 4, "последняя вкладка запомнена");
    }

    #[test]
    fn developer_mode_hides_tabs_11_13() {
        let mut nav = Nav {
            section: 3,
            ..Default::default()
        };
        assert_eq!(nav.tabs().len(), 2, "выключен — 11–13 скрыты");
        nav.set_developer(true);
        assert_eq!(nav.tabs().len(), 5);
        nav.set_tab(4);
        nav.set_developer(false);
        assert_eq!(nav.current_tab(), 1, "уход со скрытой вкладки");
    }

    #[test]
    fn tab_to_screen_mapping() {
        let mut nav = Nav::default();
        assert_eq!(nav.screen(), "01");
        nav.set_section(4);
        nav.set_tab(0);
        assert_eq!(nav.screen(), "14");
        nav.set_tab(4);
        assert_eq!(nav.screen(), "18");
        nav.set_section(3);
        nav.set_developer(true);
        nav.set_tab(2);
        assert_eq!(nav.screen(), "11");
    }
}
