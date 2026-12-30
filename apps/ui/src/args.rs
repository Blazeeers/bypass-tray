//! Аргументы командной строки UI: `ui.exe [--pipe <name>] [--theme dark|light|system]
//! [--renderer software|hardware] [--smoke <ms>] [--version]
//! [--capture <screen|shell> --out <path.png> [--width N] [--height N] [--scale N]]`.

use std::ffi::OsString;
use std::path::PathBuf;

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

/// Параметры захвата экрана для сверки с Атласом (dev-режим, `--capture`).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CaptureArgs {
    /// Цель: `shell` (оболочка), `components` (витрина) или id экрана «01»…«48».
    pub target: String,
    /// Путь PNG-результата (`--out`).
    pub out: PathBuf,
    /// Ширина клиентской области в DIP (по умолчанию 1360).
    pub width: u32,
    /// Высота клиентской области в DIP (по умолчанию 900).
    pub height: u32,
    /// Масштаб пикселей (по умолчанию 1: пиксели 1:1 при 100% DPI).
    pub scale: u32,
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
    /// `--capture <target> --out <path>`: режим захвата (до pipe/мьютекса).
    pub capture: Option<CaptureArgs>,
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
    let mut capture_target: Option<String> = None;
    let mut capture_out: Option<PathBuf> = None;
    let mut width = 1360u32;
    let mut height = 900u32;
    let mut scale = 1u32;
    let mut args = args.into_iter().skip(1);
    while let Some(arg) = args.next() {
        let text = arg
            .into_string()
            .map_err(|value| ArgsError::Unknown(value.to_string_lossy().into_owned()))?;
        match text.as_str() {
            "--version" => version = true,
            "--capture" | "--out" => {
                let value = args
                    .next()
                    .ok_or_else(|| ArgsError::MissingValue(text.clone()))?
                    .into_string()
                    .map_err(|value| {
                        ArgsError::MissingValue(value.to_string_lossy().into_owned())
                    })?;
                match text.as_str() {
                    "--capture" => capture_target = Some(value),
                    _ => capture_out = Some(PathBuf::from(value)),
                }
            }
            "--width" | "--height" | "--scale" => {
                let value = args
                    .next()
                    .ok_or_else(|| ArgsError::MissingValue(text.clone()))?
                    .into_string()
                    .map_err(|value| {
                        ArgsError::MissingValue(value.to_string_lossy().into_owned())
                    })?;
                let parsed = value
                    .parse::<u32>()
                    .map_err(|_| ArgsError::InvalidValue(value.clone()))?;
                if parsed == 0 {
                    return Err(ArgsError::InvalidValue(value));
                }
                match text.as_str() {
                    "--width" => width = parsed,
                    "--height" => height = parsed,
                    _ => scale = parsed,
                }
            }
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
    let capture = match capture_target {
        Some(target) => {
            let out = capture_out.ok_or_else(|| {
                ArgsError::InvalidValue("--capture: требуется --out <path.png>".into())
            })?;
            Some(CaptureArgs {
                target,
                out,
                width,
                height,
                scale,
            })
        }
        None => None,
    };
    Ok(Args {
        pipe,
        theme,
        renderer,
        smoke_ms,
        version,
        capture,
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
                capture: None,
            }
        );
    }

    #[test]
    fn capture_defaults_and_values() {
        let args = parse_str(&["ui.exe", "--capture", "shell", "--out", "a.png"]).unwrap();
        let capture = args.capture.unwrap();
        assert_eq!(capture.target, "shell");
        assert_eq!(capture.out, std::path::Path::new("a.png"));
        assert_eq!(
            (capture.width, capture.height, capture.scale),
            (1360, 900, 1)
        );
        let args = parse_str(&[
            "ui.exe",
            "--capture",
            "components",
            "--out",
            "b.png",
            "--theme",
            "light",
            "--width",
            "800",
            "--height",
            "600",
            "--scale",
            "2",
        ])
        .unwrap();
        let capture = args.capture.unwrap();
        assert_eq!(capture.target, "components");
        assert_eq!(
            (capture.width, capture.height, capture.scale),
            (800, 600, 2)
        );
        assert_eq!(args.theme, ThemeChoice::Light);
    }

    #[test]
    fn capture_requires_out_and_positive_numbers() {
        assert!(parse_str(&["ui.exe", "--capture", "shell"]).is_err());
        assert!(parse_str(&["ui.exe", "--capture", "shell", "--out"]).is_err());
        assert!(
            parse_str(&[
                "ui.exe",
                "--capture",
                "shell",
                "--out",
                "a.png",
                "--width",
                "0"
            ])
            .is_err()
        );
        assert!(
            parse_str(&[
                "ui.exe",
                "--capture",
                "shell",
                "--out",
                "a.png",
                "--scale",
                "x"
            ])
            .is_err()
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
