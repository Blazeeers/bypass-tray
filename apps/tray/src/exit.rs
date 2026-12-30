//! Модель решений выхода (чистая функция + тесты, ТЗ R3 п.6).
//!
//! «Выход» из меню: сеанс не Running → `ExitKeepConnection` сразу;
//! Running → диалог выбора (в R3 — MessageBoxW; экран выбора в UI — позже).
//! При ошибке StopSession сеанс не теряется: трей остаётся, ошибка — в лог.

use state::{CommandOutcome, SessionState};

/// Решение о закрытии окна/выходе.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum CloseDecision {
    /// Закрыть окно (в R3 у трея нет видимого окна — выход без остановки).
    CloseWindow,
    /// Выйти, оставив подключение к ядру.
    ExitKeepConnection,
    /// Остановить сеанс и выйти.
    ExitStopSession,
    /// Не выходить.
    Cancel,
}

/// Ответ пользователя на диалог выхода.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ExitDialogAnswer {
    CloseWindow,
    ExitKeepConnection,
    ExitStopSession,
    Cancel,
}

/// План выхода: немедленное решение либо запрос выбора.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ExitPlan {
    Immediate(CloseDecision),
    AskUser,
}

/// План по состоянию сеанса: не Running → выход с сохранением соединения;
/// Running → диалог.
pub fn exit_plan(session: &SessionState) -> ExitPlan {
    match session {
        SessionState::Running => ExitPlan::AskUser,
        _ => ExitPlan::Immediate(CloseDecision::ExitKeepConnection),
    }
}

/// Решение по ответу диалога.
pub fn apply_answer(answer: ExitDialogAnswer) -> CloseDecision {
    match answer {
        ExitDialogAnswer::CloseWindow => CloseDecision::CloseWindow,
        ExitDialogAnswer::ExitKeepConnection => CloseDecision::ExitKeepConnection,
        ExitDialogAnswer::ExitStopSession => CloseDecision::ExitStopSession,
        ExitDialogAnswer::Cancel => CloseDecision::Cancel,
    }
}

/// Итог StopSession, при котором выход разрешён: только `Applied`.
/// Прочее (Busy/Failed/OutcomeUnknown/StaleRevision) — трей остаётся,
/// сеанс не теряется, ошибка пишется в лог.
pub fn stop_allows_exit(outcome: &CommandOutcome) -> bool {
    matches!(outcome, CommandOutcome::Applied(_))
}

#[cfg(test)]
mod tests {
    use super::*;
    use state::CoreCallError;

    #[test]
    fn stopped_session_exits_keep_connection() {
        assert_eq!(
            exit_plan(&SessionState::Stopped),
            ExitPlan::Immediate(CloseDecision::ExitKeepConnection)
        );
        assert_eq!(
            exit_plan(&SessionState::Starting),
            ExitPlan::Immediate(CloseDecision::ExitKeepConnection)
        );
        assert_eq!(
            exit_plan(&SessionState::Stopping),
            ExitPlan::Immediate(CloseDecision::ExitKeepConnection)
        );
    }

    #[test]
    fn running_session_asks_user() {
        assert_eq!(exit_plan(&SessionState::Running), ExitPlan::AskUser);
    }

    #[test]
    fn dialog_answers_map_to_decisions() {
        assert_eq!(
            apply_answer(ExitDialogAnswer::CloseWindow),
            CloseDecision::CloseWindow
        );
        assert_eq!(
            apply_answer(ExitDialogAnswer::ExitKeepConnection),
            CloseDecision::ExitKeepConnection
        );
        assert_eq!(
            apply_answer(ExitDialogAnswer::ExitStopSession),
            CloseDecision::ExitStopSession
        );
        assert_eq!(
            apply_answer(ExitDialogAnswer::Cancel),
            CloseDecision::Cancel
        );
    }

    #[test]
    fn stop_failure_keeps_tray_alive() {
        assert!(stop_allows_exit(&CommandOutcome::Applied(
            serde_json::json!({})
        )));
        assert!(!stop_allows_exit(&CommandOutcome::Busy));
        assert!(!stop_allows_exit(&CommandOutcome::StaleRevision {
            config_rev: None
        }));
        assert!(!stop_allows_exit(&CommandOutcome::OutcomeUnknown {
            reconciled: SessionState::Running
        }));
        assert!(!stop_allows_exit(&CommandOutcome::Failed {
            kind: "TIMEOUT".to_string(),
            message: CoreCallError::Timeout.to_string()
        }));
        assert!(!stop_allows_exit(&CommandOutcome::Denied {
            reason: "method_not_allowed".to_string()
        }));
    }
}
