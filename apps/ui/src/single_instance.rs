//! Одиночный экземпляр UI: мьютекс `Local\BypassTrayUI-<session>` на сеанс.
//!
//! Решение (ТЗ §4, вариант «проще»): второй `ui.exe` проверяет мьютекс,
//! печатает «UI уже запущен» и выходит с кодом 0; фокус окна делает трей
//! (`open_ui` запускает ui.exe, а не второй экземпляр). Мьютекс держится до
//! завершения процесса (handle не закрывается).

use windows_sys::Win32::Foundation::{ERROR_ALREADY_EXISTS, GetLastError, HANDLE};
use windows_sys::Win32::System::Threading::CreateMutexW;

/// Захватить мьютекс сеанса; `false` — экземпляр уже запущен.
pub fn try_acquire(name: &str) -> bool {
    let wide: Vec<u16> = name.encode_utf16().chain(std::iter::once(0)).collect();
    unsafe {
        let handle: HANDLE = CreateMutexW(std::ptr::null(), 0, wide.as_ptr());
        if handle.is_null() {
            return false;
        }
        if GetLastError() == ERROR_ALREADY_EXISTS {
            return false;
        }
        // Handle намеренно не закрывается: мьютекс жив до завершения процесса.
        let _ = handle;
        true
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn second_acquire_of_same_name_fails() {
        let name = format!(r"Local\BypassTrayUI-test-{}", std::process::id());
        assert!(try_acquire(&name));
        // Тот же мьютекс в процессе же: второй CreateMutex вернёт уже существующий.
        assert!(!try_acquire(&name));
    }
}
