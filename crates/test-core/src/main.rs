//! `test-core.exe` — тестовый демон ядра для живой приёмки GUI (P6-prep).
//!
//! Аргументы: `test-core.exe --data-dir <dir> [--port N] [--fixture ui|fake]`.
//! Токен сеанса печатается только в `<dir>\endpoint.json`.

use std::ffi::OsString;
use std::path::PathBuf;
use std::process::ExitCode;

use test_core::{Config, Fixture};

/// Разбор аргументов (первый элемент — путь exe, пропускается).
fn parse<I: IntoIterator<Item = OsString>>(args: I) -> Result<Config, String> {
    let mut data_dir = None;
    let mut port = 0u16;
    let mut fixture = Fixture::Ui;
    let mut args = args.into_iter().skip(1);
    while let Some(arg) = args.next() {
        let text = arg.into_string().map_err(|value| {
            format!("аргумент не является текстом: {}", value.to_string_lossy())
        })?;
        match text.as_str() {
            "--data-dir" | "--port" | "--fixture" => {
                let value = args
                    .next()
                    .ok_or_else(|| format!("у {text} не указано значение"))?
                    .into_string()
                    .map_err(|value| {
                        format!("значение не является текстом: {}", value.to_string_lossy())
                    })?;
                match text.as_str() {
                    "--data-dir" => data_dir = Some(PathBuf::from(value)),
                    "--port" => {
                        port = value
                            .parse::<u16>()
                            .map_err(|_| format!("неверный порт: {value}"))?
                    }
                    _ => {
                        fixture = Fixture::parse(&value)
                            .ok_or_else(|| format!("неверная фикстура: {value} (ui, fake)"))?
                    }
                }
            }
            other => return Err(format!("неизвестный аргумент: {other}")),
        }
    }
    let Some(data_dir) = data_dir else {
        return Err("--data-dir <dir> обязателен".into());
    };
    Ok(Config {
        data_dir,
        port,
        fixture,
        quiet: false,
    })
}

fn main() -> ExitCode {
    let config = match parse(std::env::args_os()) {
        Ok(config) => config,
        Err(error) => {
            eprintln!("test-core: {error}");
            return ExitCode::from(2);
        }
    };
    let runtime = match tokio::runtime::Builder::new_multi_thread()
        .enable_all()
        .build()
    {
        Ok(runtime) => runtime,
        Err(error) => {
            eprintln!("test-core: {error}");
            return ExitCode::FAILURE;
        }
    };
    match runtime.block_on(test_core::run(config)) {
        Ok(()) => ExitCode::SUCCESS,
        Err(error) => {
            eprintln!("test-core: {error}");
            ExitCode::FAILURE
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn parse_str(args: &[&str]) -> Result<Config, String> {
        parse(args.iter().map(OsString::from))
    }

    #[test]
    fn defaults() {
        let config = parse_str(&["test-core.exe", "--data-dir", r"C:\tmp\data"]).unwrap();
        assert_eq!(config.data_dir, PathBuf::from(r"C:\tmp\data"));
        assert_eq!(config.port, 0);
        assert_eq!(config.fixture, Fixture::Ui);
    }

    #[test]
    fn all_flags() {
        let config = parse_str(&[
            "test-core.exe",
            "--data-dir",
            "d",
            "--port",
            "4310",
            "--fixture",
            "fake",
        ])
        .unwrap();
        assert_eq!(config.port, 4310);
        assert_eq!(config.fixture, Fixture::Fake);
    }

    #[test]
    fn missing_and_invalid() {
        assert!(parse_str(&["test-core.exe"]).is_err());
        assert!(parse_str(&["test-core.exe", "--data-dir"]).is_err());
        assert!(parse_str(&["test-core.exe", "--data-dir", "d", "--port", "x"]).is_err());
        assert!(parse_str(&["test-core.exe", "--data-dir", "d", "--fixture", "nope"]).is_err());
        assert!(parse_str(&["test-core.exe", "--data-dir", "d", "--bogus"]).is_err());
    }
}
