//! Файловый журнал трея: `%LOCALAPPDATA%\BypassTray\logs\tray.log`,
//! append, ротация при >1 МиБ. Секреты (токены) не логируются: в журнал
//! передаются только готовые сообщения без содержимого endpoint.json.

use std::fs::{File, OpenOptions};
use std::io::{self, Write};
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use std::time::{SystemTime, UNIX_EPOCH};

/// Порог ротации: 1 МиБ.
pub const MAX_LOG_BYTES: u64 = 1024 * 1024;

/// Журнал трея (append + ротация).
pub struct TrayLog {
    path: PathBuf,
    file: Mutex<Option<File>>,
}

impl TrayLog {
    /// Открыть журнал в каталоге (создать каталог; ротация при превышении).
    pub fn open(log_dir: impl AsRef<Path>) -> io::Result<Self> {
        let dir = log_dir.as_ref();
        std::fs::create_dir_all(dir)?;
        let path = dir.join("tray.log");
        let log = Self {
            path,
            file: Mutex::new(None),
        };
        log.rotate_if_needed()?;
        log.open_file()?;
        Ok(log)
    }

    fn open_file(&self) -> io::Result<()> {
        let mut guard = self.file.lock().unwrap();
        *guard = Some(
            OpenOptions::new()
                .create(true)
                .append(true)
                .open(&self.path)?,
        );
        Ok(())
    }

    /// Ротация: `tray.log` → `tray.log.1` (существующий `.1` замещается).
    fn rotate_if_needed(&self) -> io::Result<()> {
        let size = std::fs::metadata(&self.path)
            .map(|meta| meta.len())
            .unwrap_or(0);
        if size > MAX_LOG_BYTES {
            let rotated = self.path.with_extension("log.1");
            std::fs::rename(&self.path, &rotated)?;
        }
        Ok(())
    }

    fn write_line(&self, level: &str, message: &str) {
        // Ротация на записи: превышение порога — новый файл, старый сохранён.
        let needs_rotation = {
            let mut guard = self.file.lock().unwrap();
            match guard.as_mut() {
                None => return,
                Some(file) => file.metadata().map(|meta| meta.len()).unwrap_or(0) > MAX_LOG_BYTES,
            }
        };
        if needs_rotation && (self.rotate_if_needed().is_err() || self.open_file().is_err()) {
            return;
        }
        let line = format!("{} {level} {message}\n", timestamp());
        let mut guard = self.file.lock().unwrap();
        if let Some(file) = guard.as_mut() {
            let _ = file.write_all(line.as_bytes());
        }
    }

    pub fn info(&self, message: &str) {
        self.write_line("INFO", message);
    }

    pub fn warn(&self, message: &str) {
        self.write_line("WARN", message);
    }

    pub fn error(&self, message: &str) {
        self.write_line("ERROR", message);
    }
}

/// Метка времени строки журнала: ISO-8601 UTC (`2026-12-30T12:00:00Z`).
fn timestamp() -> String {
    let secs = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs();
    let (year, month, day, hour, minute, second) = civil_from_secs(secs);
    format!("{year:04}-{month:02}-{day:02}T{hour:02}:{minute:02}:{second:02}Z")
}

/// Секунды UTC → (год, месяц, день, час, минута, секунда) — алгоритм
/// Howarda Hinnanta (дни от 1970-01-01, четвер).
fn civil_from_secs(secs: u64) -> (u64, u64, u64, u64, u64, u64) {
    let days = (secs / 86400) as i64;
    let rest = secs % 86400;
    let (hour, minute, second) = (rest / 3600, (rest % 3600) / 60, rest % 60);
    let z = days + 719468;
    let era = if z >= 0 { z } else { z - 146096 } / 146097;
    let doe = (z - era * 146097) as u64;
    let yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
    let year = (yoe as i64 + era * 400) as u64;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let day = doy - (153 * mp + 2) / 5 + 1;
    let month = if mp < 10 { mp + 3 } else { mp - 9 };
    let year = year + u64::from(month <= 2);
    (year, month, day, hour, minute, second)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_dir(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "bypasstray-tray-log-{}-{}-{name}",
            std::process::id(),
            SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap()
                .subsec_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    #[test]
    fn line_format_and_append() {
        let dir = temp_dir("format");
        let log = TrayLog::open(&dir).unwrap();
        log.info("запуск");
        log.error("ошибка");
        drop(log);
        let text = std::fs::read_to_string(dir.join("tray.log")).unwrap();
        let lines: Vec<&str> = text.lines().collect();
        assert_eq!(lines.len(), 2);
        assert!(lines[0].ends_with(" INFO запуск"));
        assert!(lines[1].ends_with(" ERROR ошибка"));
        for line in &lines {
            let stamp = line.split(' ').next().unwrap();
            assert!(
                stamp.len() == 20 && stamp.starts_with("20") && stamp.ends_with('Z'),
                "метка времени: {stamp}"
            );
        }
        std::fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn rotation_over_one_mebibyte() {
        let dir = temp_dir("rotate");
        let path = dir.join("tray.log");
        std::fs::write(&path, vec![b'a'; MAX_LOG_BYTES as usize + 10]).unwrap();
        let log = TrayLog::open(&dir).unwrap();
        log.info("после ротации");
        drop(log);
        assert!(dir.join("tray.log.1").exists(), "старый файл сохранён");
        let fresh = std::fs::read_to_string(&path).unwrap();
        assert!(fresh.ends_with(" INFO после ротации\n"));
        assert!(fresh.len() < 100);
        std::fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn timestamp_epoch() {
        assert_eq!(civil_from_secs(0), (1970, 1, 1, 0, 0, 0));
        // 2026-12-30T00:00:00Z = 20817 суток от эпохи.
        assert_eq!(civil_from_secs(20817 * 86400), (2026, 12, 30, 0, 0, 0));
    }

    #[test]
    fn endpoint_token_never_logged() {
        // Токен маскируется в Debug EndpointInfo; журнал получает только
        // готовые сообщения — проверям, что форматирование эндпоинта не
        // содержит секрет.
        let endpoint = core_client::EndpointInfo {
            transport: "tcp".into(),
            host: "127.0.0.1".into(),
            port: 4310,
            token: "super-secret".into(),
        };
        let debug = format!("{endpoint:?}");
        assert!(debug.contains("**"));
        assert!(!debug.contains("super-secret"));
        let dir = temp_dir("token");
        let log = TrayLog::open(&dir).unwrap();
        log.info(&format!("эндпоинт: {endpoint}"));
        drop(log);
        let text = std::fs::read_to_string(dir.join("tray.log")).unwrap();
        assert!(!text.contains("super-secret"));
        std::fs::remove_dir_all(&dir).unwrap();
    }
}
