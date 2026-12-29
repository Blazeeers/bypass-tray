//! Клиент ядра bypass-manager: чтение endpoint.json, TCP-подключение,
//! рукопожатие `core.hello`, запросы JSON-RPC 2.0 и поток событий.
//!
//! Токен локального сеанса нигде не логируется и не печатается (Debug маскирует его).

pub mod client;
pub mod endpoint;
pub mod error;

pub use client::{ClientConfig, ConnectionState, CoreClient, HelloResult, MAX_PENDING_REQUESTS};
pub use endpoint::{EndpointError, EndpointInfo, read_endpoint};
pub use error::RpcError;
