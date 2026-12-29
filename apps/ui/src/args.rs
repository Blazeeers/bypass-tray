//! Аргументы командной строки UI: `ui.exe [--pipe <name>] [--theme dark|light|system]
//! [--renderer software|hardware] [--smoke <ms>] [--version]`.

use std::ffi::OsString;

/// Выбор темы: ручной или системный (AppsUseLightTheme).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum ThemeChoice {
    #[default]
    System,
    Dark,
    Light,
}

/// Выбор рендерера: программный (по умолчанию) или аппаратный.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum RendererChoice {
    #[default]
    Software,
    Hardware,
}

/// Разобранные аргументы.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Args {
    /// Имя канала трея (`--pipe`); иначе — канал текущей сессии.
    pub pipe: Option<String>,
    /// Тема окна.
    pub theme: ThemeChoice,
    /// Рендерер (аппаратный при ошибке падает на программный).
    pub renderer: RendererChoice,
    /// `--smoke <ms>`: открыть окно, показать срез, выйти через ms.
    pub smoke_ms: Option<u64>,
    /// `--version`: напечатать версию и выйти.
    pub version: bool,
}

/// Ошибка разбора аргументов.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum ArgsError {
    /// Неизвестный аргумент.
    Unknown(String),
    /// У аргумента со значением не указано значение.
    MissingValue(String),
    /// Неверное значение аргумента.
    InvalidValue(String),
}

impl std::fmt::Display for ArgsError {
    fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::Unknown(arg) => write!(formatter, "неизвестный аргумент: {arg}"),
            Self::MissingValue(arg) => write!(formatter, "у аргумента {arg} не указано значение"),
            Self::InvalidValue(value) => write!(formatter, "неверное значение: {value}"),
        }
    }
}

impl std::error::Error for ArgsError {}

fn parse_theme(text: &str) -> Result<ThemeChoice, ArgsError> {
    match text {
        "dark" => Ok(ThemeChoice::Dark),
        "light" => Ok(ThemeChoice::Light),
        "system" => Ok(ThemeChoice::System),
        other => Err(ArgsError::InvalidValue(other.to_string())),
    }
}

fn parse_renderer(text: &str) -> Result<RendererChoice, ArgsError> {
    match text {
        "software" => Ok(RendererChoice::Software),
        "hardware" => Ok(RendererChoice::Hardware),
        other => Err(ArgsError::InvalidValue(other.to_string())),
    }
}

/// Разбор аргументов (первый элемент — путь exe, пропускается).
pub fn parse<I: IntoIterator<Item = OsString>>(args: I) -> Result<Args, ArgsError> {
    let mut pipe = None;
    let mut theme = ThemeChoice::System;
    let mut renderer = RendererChoice::Software;
    let mut smoke_ms = None;
    let mut version = false;
    let mut args = args.into_iter().skip(1);
    while let Some(arg) = args.next() {
        let text = arg
            .into_string()
            .map_err(|value| ArgsError::Unknown(value.to_string_lossy().into_owned()))?;
        match text.as_str() {
            "--version" => version = true,
            "--pipe" | "--theme" | "--renderer" | "--smoke" => {
                let value = args
                    .next()
                    .ok_or_else(|| ArgsError::MissingValue(text.clone()))?
                    .into_string()
                    .map_err(|value| {
                        ArgsError::MissingValue(value.to_string_lossy().into_owned())
                    })?;
                match text.as_str() {
                    "--pipe" => pipe = Some(value),
                    "--theme" => theme = parse_theme(&value)?,
                    "--renderer" => renderer = parse_renderer(&value)?,
                    _ => {
                        smoke_ms = Some(
                            value
                                .parse::<u64>()
                                .map_err(|_| ArgsError::InvalidValue(value))?,
                        )
                    }
                }
            }
            other => return Err(ArgsError::Unknown(other.to_string())),
        }
    }
    Ok(Args {
        pipe,
        theme,
        renderer,
        smoke_ms,
        version,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn parse_str(args: &[&str]) -> Result<Args, ArgsError> {
        parse(args.iter().map(OsString::from))
    }

    #[test]
    fn defaults_are_system_theme_software_renderer() {
        let args = parse_str(&["ui.exe"]).unwrap();
        assert_eq!(
            args,
            Args {
                pipe: None,
                theme: ThemeChoice::System,
                renderer: RendererChoice::Software,
                smoke_ms: None,
                version: false,
            }
        );
    }

    #[test]
    fn all_flags_parsed() {
        let args = parse_str(&[
            "ui.exe",
            "--pipe",
            r"\\.\pipe\bypass-tray-ui-7",
            "--theme",
            "dark",
            "--renderer",
            "hardware",
            "--smoke",
            "1500",
        ])
        .unwrap();
        assert_eq!(args.pipe.as_deref(), Some(r"\\.\pipe\bypass-tray-ui-7"));
        assert_eq!(args.theme, ThemeChoice::Dark);
        assert_eq!(args.renderer, RendererChoice::Hardware);
        assert_eq!(args.smoke_ms, Some(1500));
    }

    #[test]
    fn version_flag() {
        assert!(parse_str(&["ui.exe", "--version"]).unwrap().version);
    }

    #[test]
    fn invalid_values_rejected() {
        assert_eq!(
            parse_str(&["ui.exe", "--theme", "blue"]),
            Err(ArgsError::InvalidValue("blue".into()))
        );
        assert_eq!(
            parse_str(&["ui.exe", "--smoke", "abc"]),
            Err(ArgsError::InvalidValue("abc".into()))
        );
        assert_eq!(
            parse_str(&["ui.exe", "--pipe"]),
            Err(ArgsError::MissingValue("--pipe".into()))
        );
        assert_eq!(
            parse_str(&["ui.exe", "--bogus"]),
            Err(ArgsError::Unknown("--bogus".into()))
        );
    }
}
