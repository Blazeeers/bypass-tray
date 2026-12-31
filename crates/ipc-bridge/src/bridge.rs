//! Именованный канал Windows: сервер (трей) и клиент (UI).
//!
//! Сервер: `PipeServer::bind(session_id)` + `serve` — accept до [`MAX_CLIENTS`]
//! клиентов; на каждого клиента — подписка на снимки (`watch`), отмена при
//! разрыве (Drop приёмника). Права: default DACL `CreateNamedPipeW` (только
//! текущий пользователь), `PIPE_REJECT_REMOTE_CLIENTS`, `PIPE_TYPE_BYTE`,
//! `PIPE_READMODE_BYTE` — значения по умолчанию [`ServerOptions`].
//!
//! Клиент: `PipeClient::connect(session_id, timeout)` + `recv`/`send_intent`.

use std::fmt;
use std::future::Future;
use std::io;
use std::pin::Pin;
use std::sync::Arc;
use std::time::Duration;

use serde_json::{Value, json};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::windows::named_pipe::{
    ClientOptions, NamedPipeClient, NamedPipeServer, ServerOptions,
};
use tokio::sync::{mpsc, watch};
use windows_sys::Win32::Foundation::{ERROR_FILE_NOT_FOUND, ERROR_PIPE_BUSY};

use crate::protocol::{
    FrameError, FrameKind, Intent, MAX_CLIENTS, MAX_LINE_BYTES, Outcome, PROTOCOL_VERSION,
    QueryOutcome, ServerMessage, parse_client_frame,
};
use crate::session::pipe_name;

/// Будущее обработчика намерения (трей-обработчик асинхронный: CommandGuard).
pub type OutcomeFuture = Pin<Box<dyn Future<Output = Outcome> + Send>>;

/// Обработчик намерений клиента: намерение → итог команды.
pub type IntentHandler = Arc<dyn Fn(Intent) -> OutcomeFuture + Send + Sync>;

/// Будущее обработчика запроса чтения (трей-обработчик асинхронный).
pub type QueryOutcomeFuture = Pin<Box<dyn Future<Output = QueryOutcome> + Send>>;

/// Обработчик запросов чтения (ТЗ R7): метод и параметры → итог запроса.
/// `id` запроса обработчик не видит: кадр `query_result` сервер собирает сам.
pub type QueryHandler = Arc<dyn Fn(String, Value) -> QueryOutcomeFuture + Send + Sync>;

/// Ошибка канала.
#[derive(Debug)]
pub enum PipeError {
    /// Ошибка ввода-вывода канала.
    Io(io::Error),
    /// Тайм-аут ожидания.
    Timeout,
    /// Соединение закрыто (EOF или кадр не разобран).
    Closed,
    /// Строка превысила [`MAX_LINE_BYTES`] — соединение разорвано.
    TooLong,
}

impl fmt::Display for PipeError {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::Io(error) => write!(formatter, "ошибка канала: {error}"),
            Self::Timeout => write!(formatter, "тайм-аут канала"),
            Self::Closed => write!(formatter, "канал закрыт"),
            Self::TooLong => write!(
                formatter,
                "строка канала превысила лимит {MAX_LINE_BYTES} байт"
            ),
        }
    }
}

impl std::error::Error for PipeError {}

impl From<io::Error> for PipeError {
    fn from(error: io::Error) -> Self {
        Self::Io(error)
    }
}

/// Сервер канала (трей): имя — [`pipe_name`] от session id.
pub struct PipeServer {
    name: String,
}

impl PipeServer {
    /// Привязать канал сеанса: проверить, что имя свободно (одна инстанция
    /// создаётся и освобождается). Ошибка → имя занято чужим процессом.
    pub async fn bind(session_id: u32) -> Result<Self, PipeError> {
        let name = pipe_name(session_id);
        let _probe = ServerOptions::new().create(name.as_str())?;
        Ok(Self { name })
    }

    /// Имя канала сервера.
    pub fn name(&self) -> &str {
        &self.name
    }

    /// Цикл accept: до [`MAX_CLIENTS`] клиентов одновременно; каждый получает
    /// текущий снимок (в `welcome`) и затем изменения; намерения клиента идут
    /// через [`IntentHandler`], запросы чтения (ТЗ R7) — через [`QueryHandler`].
    /// Подписка снимков освобождается при разрыве клиента (Drop приёмника в
    /// задаче клиента). Работает, пока жив runtime.
    pub async fn serve(
        &self,
        snapshots: watch::Receiver<Value>,
        handler: IntentHandler,
        queries: QueryHandler,
    ) -> Result<(), PipeError> {
        let mut active: Vec<tokio::task::JoinHandle<()>> = Vec::new();
        let (done_tx, mut done_rx) = mpsc::channel::<()>(MAX_CLIENTS);
        loop {
            active.retain(|handle| !handle.is_finished());
            while active.len() < MAX_CLIENTS {
                let server = ServerOptions::new().create(self.name.as_str())?;
                server.connect().await?;
                let rx = snapshots.clone();
                let handle = tokio::spawn(client_loop(
                    server,
                    rx,
                    Arc::clone(&handler),
                    Arc::clone(&queries),
                    done_tx.clone(),
                ));
                active.push(handle);
            }
            // Ждать освобождения слота (разрыв клиента).
            if done_rx.recv().await.is_none() {
                return Ok(());
            }
        }
    }
}

/// Задача клиента: обработка кадров + рассылка снимков; сигнал об освобождении слота.
async fn client_loop(
    mut pipe: NamedPipeServer,
    mut snapshots: watch::Receiver<Value>,
    handler: IntentHandler,
    queries: QueryHandler,
    done: mpsc::Sender<()>,
) {
    let _ = run_client(&mut pipe, &mut snapshots, &handler, &queries).await;
    let _ = done.send(()).await;
}

/// Один клиентский поток: select чтения кадров и изменений снимка.
/// Запросы и намерения обрабатываются обычным await: тайм-аут ядра (layer
/// состояния) ограничивает ожидание, опрос ядра при этом не блокируется.
async fn run_client(
    pipe: &mut NamedPipeServer,
    snapshots: &mut watch::Receiver<Value>,
    handler: &IntentHandler,
    queries: &QueryHandler,
) -> Result<(), PipeError> {
    let mut read_buf: Vec<u8> = Vec::new();
    loop {
        tokio::select! {
            line = read_line(pipe, &mut read_buf) => {
                let line = line?;
                let value: Value = match serde_json::from_slice(&line) {
                    Ok(value) => value,
                    Err(_) => {
                        // Битый кадр: ответ ошибкой, соединение сохраняется.
                        write_frame(pipe, &error_frame(&FrameError::Malformed)).await?;
                        continue;
                    }
                };
                match parse_client_frame(&value) {
                    Ok(FrameKind::Hello { .. }) => {
                        let snapshot = snapshots.borrow_and_update().clone();
                        let seq = snapshot_seq(&snapshot);
                        write_frame(pipe, &ServerMessage::Welcome { seq, snapshot }).await?;
                    }
                    Ok(FrameKind::Intent { id, intent }) => {
                        let result = handler(intent).await;
                        write_frame(pipe, &ServerMessage::Ack { id, result }).await?;
                    }
                    Ok(FrameKind::Query { id, method, params }) => {
                        let result = queries(method, params).await;
                        write_frame(pipe, &ServerMessage::QueryResult { id, result }).await?;
                    }
                    Err(FrameError::UnsupportedVersion) => {
                        // Несовпадающая версия: ответ и закрытие соединения.
                        write_frame(pipe, &error_frame(&FrameError::UnsupportedVersion)).await?;
                        return Ok(());
                    }
                    Err(error) => {
                        // Неизвестный тип и прочее: ответ ошибкой, соединение живо.
                        write_frame(pipe, &error_frame(&error)).await?;
                    }
                }
            }
            changed = snapshots.changed() => {
                if changed.is_err() {
                    return Ok(()); // watch закрыт — сервер завершается.
                }
                let snapshot = snapshots.borrow_and_update().clone();
                let seq = snapshot_seq(&snapshot);
                write_frame(pipe, &ServerMessage::Snapshot { seq, snapshot }).await?;
            }
        }
    }
}

fn error_frame(error: &FrameError) -> ServerMessage {
    ServerMessage::Error {
        code: error.code().to_string(),
        message: error.message(),
    }
}

fn snapshot_seq(snapshot: &Value) -> u64 {
    snapshot.get("seq").and_then(Value::as_u64).unwrap_or(0)
}

/// Кадр = строка до `\n`; остаток чанка после первого кадра остаётся в `buf`
/// (R-D5: кадры, записанные одной записью, не теряются). Накопленный объём
/// текущей строки сверх [`MAX_LINE_BYTES`] → разрыв.
async fn read_line<R: AsyncReadExt + Unpin>(
    reader: &mut R,
    buf: &mut Vec<u8>,
) -> Result<Vec<u8>, PipeError> {
    let mut chunk = [0u8; 4096];
    loop {
        if let Some(end) = buf.iter().position(|&byte| byte == b'\n') {
            let line = buf[..end].to_vec();
            buf.drain(..=end);
            if line.len() > MAX_LINE_BYTES {
                return Err(PipeError::TooLong);
            }
            return Ok(line);
        }
        // '\n' в буфере нет: весь buf — текущая строка.
        if buf.len() > MAX_LINE_BYTES {
            return Err(PipeError::TooLong);
        }
        let read = reader.read(&mut chunk).await?;
        if read == 0 {
            return Err(PipeError::Closed);
        }
        buf.extend_from_slice(&chunk[..read]);
    }
}

async fn write_frame<W: AsyncWriteExt + Unpin>(
    writer: &mut W,
    message: &ServerMessage,
) -> Result<(), PipeError> {
    let mut line = message.to_frame().into_bytes();
    line.push(b'\n');
    writer.write_all(&line).await?;
    Ok(())
}

/// Клиент канала (UI): подключение к имени [`pipe_name`] сеанса.
pub struct PipeClient {
    pipe: NamedPipeClient,
    read_buf: Vec<u8>,
}

impl PipeClient {
    /// Подключиться к каналу трея; переходные ошибки (`ERROR_PIPE_BUSY`,
    /// `ERROR_FILE_NOT_FOUND` — инстанция ещё не создана) — повтор до `timeout`.
    pub async fn connect(session_id: u32, timeout: Duration) -> Result<Self, PipeError> {
        let name = pipe_name(session_id);
        let deadline = tokio::time::Instant::now() + timeout;
        loop {
            match ClientOptions::new().open(name.as_str()) {
                Ok(pipe) => {
                    return Ok(Self {
                        pipe,
                        read_buf: Vec::new(),
                    });
                }
                Err(error) => {
                    let code = error.raw_os_error();
                    let transient = code == Some(ERROR_PIPE_BUSY as i32)
                        || code == Some(ERROR_FILE_NOT_FOUND as i32);
                    if transient && tokio::time::Instant::now() < deadline {
                        tokio::time::sleep(Duration::from_millis(25)).await;
                        continue;
                    }
                    return Err(PipeError::Io(error));
                }
            }
        }
    }

    /// Кадр `hello` (клиент + версия приложения).
    pub async fn send_hello(&mut self, client: &str, version: &str) -> Result<(), PipeError> {
        let frame = json!({
            "v": PROTOCOL_VERSION,
            "type": "hello",
            "client": client,
            "version": version,
        });
        self.write_value(&frame).await
    }

    /// Кадр `intent` с `id` (UUID намерения) и типизированным намерением.
    pub async fn send_intent(&mut self, id: &str, intent: &Intent) -> Result<(), PipeError> {
        let frame = json!({
            "v": PROTOCOL_VERSION,
            "type": "intent",
            "id": id,
            "intent": serde_json::to_value(intent).unwrap_or(Value::Null),
        });
        self.write_value(&frame).await
    }

    /// Кадр `query` (ТЗ R7): `id` запроса, метод чтения и параметры.
    pub async fn send_query(
        &mut self,
        id: &str,
        method: &str,
        params: &Value,
    ) -> Result<(), PipeError> {
        let frame = json!({
            "v": PROTOCOL_VERSION,
            "type": "query",
            "id": id,
            "method": method,
            "params": params,
        });
        self.write_value(&frame).await
    }

    /// Сырая запись байтов (тесты: превышение лимита, битый кадр).
    pub async fn send_bytes(&mut self, bytes: &[u8]) -> Result<(), PipeError> {
        self.pipe.write_all(bytes).await?;
        Ok(())
    }

    /// Следующее сообщение сервера; разрыв → [`PipeError::Closed`].
    pub async fn recv(&mut self) -> Result<ServerMessage, PipeError> {
        let line = read_line(&mut self.pipe, &mut self.read_buf).await?;
        let value: Value = serde_json::from_slice(&line).map_err(|_| PipeError::Closed)?;
        ServerMessage::from_value(&value).ok_or(PipeError::Closed)
    }

    async fn write_value(&mut self, value: &Value) -> Result<(), PipeError> {
        let mut line = value.to_string().into_bytes();
        line.push(b'\n');
        self.pipe.write_all(&line).await?;
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// R-D5: три кадра одной записью читаются подряд — остаток чанка не теряется.
    #[tokio::test]
    async fn glued_frames_read_back_to_back() {
        let (mut writer, mut reader) = tokio::io::duplex(4096);
        writer
            .write_all(b"{\"n\":1}\n{\"n\":2}\n{\"n\":3}\n")
            .await
            .unwrap();
        let mut buf = Vec::new();
        for expected in [b"{\"n\":1}", b"{\"n\":2}", b"{\"n\":3}"] {
            let line = read_line(&mut reader, &mut buf).await.unwrap();
            assert_eq!(line, expected);
        }
        assert!(buf.is_empty());
    }

    /// Кадр, разрезанный посреди строки на два чтения, собирается.
    #[tokio::test]
    async fn frame_split_across_reads_assembles() {
        let (mut writer, mut reader) = tokio::io::duplex(64);
        writer.write_all(b"{\"n\":12").await.unwrap();
        let rest = tokio::spawn(async move {
            writer.write_all(b"3}\n").await.unwrap();
        });
        let mut buf = Vec::new();
        let line = read_line(&mut reader, &mut buf).await.unwrap();
        assert_eq!(line, b"{\"n\":123}");
        rest.await.unwrap();
    }

    /// EOF как прежде: пустой поток и хвост без '\n' → Closed.
    #[tokio::test]
    async fn eof_is_closed_as_before() {
        let (writer, mut reader) = tokio::io::duplex(64);
        drop(writer);
        let mut buf = Vec::new();
        assert!(matches!(
            read_line(&mut reader, &mut buf).await,
            Err(PipeError::Closed)
        ));

        let (mut writer, mut reader) = tokio::io::duplex(64);
        writer.write_all(b"partial").await.unwrap();
        drop(writer);
        assert!(matches!(
            read_line(&mut reader, &mut buf).await,
            Err(PipeError::Closed)
        ));
    }
}
