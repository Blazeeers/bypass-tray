//! Сеанс пользователя и имя канала: детерминированная функция от session id.
//!
//! Имя канала: `\\.\pipe\bypass-tray-ui-<sessionId>` — фиксируется здесь и
//! используется обеими сторонами (трей-сервер и UI-клиент).

/// Имя именованного канала для сеанса (детерминированная функция).
pub fn pipe_name(session_id: u32) -> String {
    format!(r"\\.\pipe\bypass-tray-ui-{session_id}")
}

/// Имя мьютекса одиночного экземпляра трея для сеанса.
pub fn instance_mutex_name(session_id: u32) -> String {
    format!("Local\\BypassTrayTray-{session_id}")
}

/// Сеанс текущего процесса: `ProcessIdToSessionId(GetCurrentProcessId())`.
/// Ошибка → 0 (имя канала всё равно детерминировано).
#[cfg(windows)]
pub fn current_session_id() -> u32 {
    use windows_sys::Win32::System::RemoteDesktop::ProcessIdToSessionId;
    use windows_sys::Win32::System::Threading::GetCurrentProcessId;
    let mut session_id = 0u32;
    let ok = unsafe { ProcessIdToSessionId(GetCurrentProcessId(), &mut session_id) };
    if ok == 0 { 0 } else { session_id }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn pipe_name_is_deterministic() {
        assert_eq!(pipe_name(1), r"\\.\pipe\bypass-tray-ui-1");
        assert_eq!(pipe_name(1), pipe_name(1));
        assert_ne!(pipe_name(1), pipe_name(2));
    }

    #[test]
    fn instance_mutex_name_is_scoped_to_session() {
        assert_eq!(instance_mutex_name(1), r"Local\BypassTrayTray-1");
        assert_ne!(instance_mutex_name(1), instance_mutex_name(2));
    }

    #[cfg(windows)]
    #[test]
    fn current_session_id_is_nonzero() {
        assert_ne!(current_session_id(), 0);
    }
}
