//! Слой состояния клиента bypass-manager: единый автомат состояния, опрос/подписка
//! на ядро и безопасные команды (ТЗ R2, P2).
//!
//! Без UI-зависимостей и без Win32. Реальная сеть — [`live::LiveCoreApi`] (фича
//! `live`, по умолчанию); тесты и симуляция — [`fake::FakeCoreApi`].

pub mod api;
pub mod commands;
pub mod fake;
pub mod gateway;
pub mod machine;
pub mod model;

#[cfg(feature = "live")]
pub mod live;

pub use api::{ApiProvider, CoreApi, CoreCallError, Event};
pub use commands::{
    CommandKind, CommandOutcome, Intent, ReadOutcome, RespondActionKind, new_operation_id,
};
pub use gateway::{Access, DenyReason};
pub use machine::{AppState, Backoff, Config, Subscription};
pub use model::{CoreViewError, LinkState, ProfileInfo, SessionState, StateSnapshot};
