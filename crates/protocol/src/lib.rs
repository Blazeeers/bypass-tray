//! Протокол IPC ядра bypass-manager: JSON-RPC 2.0 поверх LF-terminated кадров.
//!
//! Чистая библиотека: без сети и без побочных эффектов. Кадры — компактный JSON + `\n`,
//! лимит сообщения 1 МиБ, максимальная глубина JSON 32.

pub mod frame;
pub mod rpc;

pub use frame::{
    FrameDecoder, FrameError, MAX_JSON_DEPTH, MAX_MESSAGE_BYTES, json_depth,
    serialize_notification, serialize_request, try_serialize_notification, try_serialize_request,
};
pub use rpc::{ErrorBody, ErrorCode, Notification, Request, Response};
