//! ipc-bridge — локальный именованный канал UI↔трей (ТЗ R3, часть 1).
//!
//! Протокол: JSON-строки, кадр = одна строка UTF-8 + `\n`, максимум 1 МиБ на
//! строку (превышение → разрыв соединения). Никаких TCP-портов.
//!
//! Сервер (`PipeServer`) владеет тре, клиент (`PipeClient`) — UI. Типы намерений
//! [`protocol::Intent`] повторяют `state::Intent` 1:1 (serde tag = имя варианта);
//! результат команды [`protocol::Outcome`] повторяет `state::CommandOutcome`.
//! Канал чтения (ТЗ R7): кадры `query` → [`protocol::QueryOutcome`] (зеркало
//! `state::ReadOutcome`), обработчик — [`bridge::QueryHandler`].
//!
//! Неизвестные поля в известных объектах игнорируются (forward-compat).

pub mod protocol;
pub mod session;

#[cfg(windows)]
pub mod bridge;

pub use protocol::{
    FrameError, FrameKind, Intent, MAX_CLIENTS, MAX_LINE_BYTES, Outcome, PROTOCOL_VERSION,
    QueryOutcome, RespondAction, ServerMessage, parse_client_frame,
};

#[cfg(windows)]
pub use bridge::{IntentHandler, OutcomeFuture, PipeClient, PipeError, PipeServer, QueryHandler};
