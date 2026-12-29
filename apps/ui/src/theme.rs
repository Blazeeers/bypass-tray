//! Тема окна: ручной выбор (`--theme dark|light`) или системный
//! (`HKCU\...\Themes\Personalize\AppsUseLightTheme`, перечитывание раз в N сек).

use crate::args::ThemeChoice;

/// Период перечитывания системной темы, секунды.
pub const SYSTEM_THEME_POLL_SECS: u64 = 5;

/// Системная тема: `true` — светлая. Читатель внедряется для тестов.
pub fn system_is_light(read: &dyn Fn() -> Option<bool>) -> bool {
    read().unwrap_or(false)
}

/// Чтение `AppsUseLightTheme` из HKCU; ошибки → `None` (тема тёмная).
#[cfg(windows)]
pub fn read_windows_apps_use_light_theme() -> Option<bool> {
    use winreg::RegKey;
    use winreg::enums::HKEY_CURRENT_USER;
    let key = RegKey::predef(HKEY_CURRENT_USER)
        .open_subkey(r"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize")
        .ok()?;
    let value: u32 = key.get_value("AppsUseLightTheme").ok()?;
    Some(value != 0)
}

/// Выбор темы → признак тёмной темы окна.
pub fn resolve(choice: ThemeChoice, system_light: bool) -> bool {
    match choice {
        ThemeChoice::Dark => true,
        ThemeChoice::Light => false,
        ThemeChoice::System => !system_light,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn manual_choices_ignore_system() {
        assert!(resolve(ThemeChoice::Dark, true));
        assert!(!resolve(ThemeChoice::Light, true));
        assert!(!resolve(ThemeChoice::Light, false));
    }

    #[test]
    fn system_choice_follows_windows_theme() {
        let light = || Some(true);
        let dark = || Some(false);
        let missing = || None;
        assert!(!resolve(ThemeChoice::System, system_is_light(&light)));
        assert!(resolve(ThemeChoice::System, system_is_light(&dark)));
        // Читатель недоступен (нет реестра/ключа) — тёмная тема по умолчанию.
        assert!(resolve(ThemeChoice::System, system_is_light(&missing)));
    }
}
