//! Аргументы командной строки: `tray.exe [--data-dir <path>] [--version] [--smoke]`.

use std::ffi::OsString;
use std::path::PathBuf;

/// Разобранные аргументы.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Args {
    /// Каталог данных ядра (`--data-dir`); иначе env/`%LOCALAPPDATA%`.
    pub data_dir: Option<PathBuf>,
    /// `--version`: напечатать версию и выйти.
    pub version: bool,
    /// `--smoke`: автотест запуска (окно + иконка + pipe, выход через 1500 мс).
    pub smoke: bool,
}

/// Ошибка разбора аргументов.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum ArgsError {
    /// Неизвестный аргумент.
    Unknown(String),
    /// У `--data-dir` не указано значение.
    MissingValue(String),
}

impl std::fmt::Display for ArgsError {
    fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::Unknown(arg) => write!(formatter, "неизвестный аргумент: {arg}"),
            Self::MissingValue(arg) => write!(formatter, "у аргумента {arg} не указано значение"),
        }
    }
}

impl std::error::Error for ArgsError {}

/// Разбор аргументов (первый элемент — путь exe, пропускается).
pub fn parse<I: IntoIterator<Item = OsString>>(args: I) -> Result<Args, ArgsError> {
    let mut data_dir = None;
    let mut version = false;
    let mut smoke = false;
    let mut args = args.into_iter().skip(1);
    while let Some(arg) = args.next() {
        let text = match arg.clone().into_string() {
            Ok(text) => text,
            Err(_) => return Err(ArgsError::Unknown(arg.to_string_lossy().into_owned())),
        };
        match text.as_str() {
            "--version" => version = true,
            "--smoke" => smoke = true,
            "--data-dir" => {
                let value = args
                    .next()
                    .ok_or_else(|| ArgsError::MissingValue(text.clone()))?;
                data_dir = Some(PathBuf::from(value));
            }
            other => return Err(ArgsError::Unknown(other.to_string())),
        }
    }
    Ok(Args {
        data_dir,
        version,
        smoke,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn parse_str(args: &[&str]) -> Result<Args, ArgsError> {
        parse(args.iter().map(OsString::from))
    }

    #[test]
    fn defaults() {
        let args = parse_str(&["tray.exe"]).unwrap();
        assert_eq!(
            args,
            Args {
                data_dir: None,
                version: false,
                smoke: false
            }
        );
    }

    #[test]
    fn data_dir_with_value() {
        let args = parse_str(&["tray.exe", "--data-dir", r"C:\tmp\data"]).unwrap();
        assert_eq!(args.data_dir, Some(PathBuf::from(r"C:\tmp\data")));
    }

    #[test]
    fn version_and_smoke() {
        let args = parse_str(&["tray.exe", "--version", "--smoke"]).unwrap();
        assert!(args.version && args.smoke);
    }

    #[test]
    fn unknown_argument_rejected() {
        assert_eq!(
            parse_str(&["tray.exe", "--bogus"]),
            Err(ArgsError::Unknown("--bogus".into()))
        );
    }

    #[test]
    fn data_dir_without_value_rejected() {
        assert_eq!(
            parse_str(&["tray.exe", "--data-dir"]),
            Err(ArgsError::MissingValue("--data-dir".into()))
        );
    }
}
