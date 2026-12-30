//! Протокольные тесты демона test-core (без GUI): рукопожатие `core.hello`,
//! разбор снимка `state`-крайтом, мутации, `calls.log`, `control.txt`
//! (drop/down/up/quit), неизвестный метод, персистентность после рестарта.
//! Клиент — настоящий `core-client` (те же кадры и лимиты, что у UI).

use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use core_client::{ClientConfig, CoreClient, EndpointInfo, RpcError, read_endpoint};
use serde_json::{Value, json};
use state::fake::{FakeProvider, FakeShared};
use state::{AppState, Config as StateConfig, LinkState, SessionState};
use test_core::{Config, Fixture, run};
use tokio::task::JoinHandle;

fn temp_dir(name: &str) -> PathBuf {
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap()
        .subsec_nanos();
    let dir = std::env::temp_dir().join(format!(
        "bypasstray-test-core-{}-{nanos}-{name}",
        std::process::id()
    ));
    std::fs::create_dir_all(&dir).unwrap();
    dir
}

fn spawn(dir: &Path) -> JoinHandle<()> {
    let config = Config {
        data_dir: dir.to_path_buf(),
        port: 0,
        fixture: Fixture::Ui,
        quiet: true,
    };
    tokio::spawn(async move {
        run(config)
            .await
            .expect("демон test-core завершился с ошибкой");
    })
}

async fn wait_endpoint(dir: &Path) -> EndpointInfo {
    for _ in 0..100 {
        if let Ok(info) = read_endpoint(dir) {
            return info;
        }
        tokio::time::sleep(Duration::from_millis(50)).await;
    }
    panic!("endpoint.json так и не появился");
}

async fn connect(dir: &Path) -> CoreClient {
    let endpoint = wait_endpoint(dir).await;
    CoreClient::connect(&endpoint, &ClientConfig::default())
        .await
        .unwrap()
}

/// Команда в control.txt + ожидание, пока демон её обработает (файл затёрт).
async fn control(dir: &Path, command: &str) {
    std::fs::write(dir.join("control.txt"), command).unwrap();
    for _ in 0..40 {
        let text = std::fs::read_to_string(dir.join("control.txt")).unwrap_or_default();
        if text.trim().is_empty() {
            return;
        }
        tokio::time::sleep(Duration::from_millis(50)).await;
    }
    panic!("команда {command} не обработана");
}

async fn session_of(client: &CoreClient) -> Value {
    client
        .request("state.get", None, Duration::from_secs(2), None)
        .await
        .unwrap()
}

async fn wait_session(client: &CoreClient, expected: &str) {
    for _ in 0..60 {
        let state = session_of(client).await;
        if state["data"]["connection"]["status"] == json!(expected) {
            return;
        }
        tokio::time::sleep(Duration::from_millis(50)).await;
    }
    panic!("сеанс не достиг состояния {expected}");
}

#[tokio::test]
async fn hello_and_state_get_parsed_by_state_crate() {
    let dir = temp_dir("hello");
    let daemon = spawn(&dir);
    let client = connect(&dir).await;

    let hello = client.hello();
    assert_eq!(hello.api_version, 1);
    assert_eq!(hello.core_version, "test-core 0.1");
    assert_eq!(hello.mode, "ready");
    assert!(
        hello
            .instance_id
            .as_deref()
            .unwrap()
            .starts_with("test-core-")
    );

    let state = session_of(&client).await;
    assert_eq!(state["data"]["connection"]["status"], json!("stopped"));
    assert_eq!(state["config_rev"], json!(12));

    // Снимок разбирается краем state (machine.rs apply_state → StateSnapshot).
    let shared = FakeShared::new();
    shared.set_state_default(state).await;
    let app = AppState::new(FakeProvider::new(shared), StateConfig::default());
    app.start().await.unwrap();
    let snapshot = app.snapshot().await;
    assert_eq!(snapshot.link, LinkState::Connected);
    assert_eq!(snapshot.session, SessionState::Stopped);
    assert_eq!(snapshot.config_rev, Some(12));
    assert_eq!(snapshot.profile.id.as_deref(), Some("povsednevny"));
    assert!(snapshot.profile.active);
    assert!(snapshot.instance_id.unwrap().starts_with("test-core-"));

    control(&dir, "quit").await;
    daemon.await.unwrap();
    assert!(!dir.join("endpoint.json").exists());
}

#[tokio::test]
async fn hello_wrong_token_rejected() {
    let dir = temp_dir("token");
    let daemon = spawn(&dir);
    let endpoint = wait_endpoint(&dir).await;
    let wrong = EndpointInfo {
        transport: endpoint.transport.clone(),
        host: endpoint.host.clone(),
        port: endpoint.port,
        token: "0000000000000000000000000000000000000000000000000000000000000000".into(),
    };
    let error = CoreClient::connect(&wrong, &ClientConfig::default())
        .await
        .unwrap_err();
    assert_eq!(error.code(), Some(protocol::rpc::CODE_PERMISSION_DENIED));

    // Демон жив: верный токен подключается.
    let client = CoreClient::connect(&endpoint, &ClientConfig::default())
        .await
        .unwrap();
    assert_eq!(session_of(&client).await["config_rev"], json!(12));
    control(&dir, "quit").await;
    daemon.await.unwrap();
}

#[tokio::test]
async fn start_stop_and_profile_apply_reflected_in_state_get() {
    let dir = temp_dir("mutate");
    let daemon = spawn(&dir);
    let client = connect(&dir).await;

    let start = client
        .request(
            "connection.start",
            Some(json!({"operation_id": "op-1", "expected_config_rev": 12})),
            Duration::from_secs(2),
            None,
        )
        .await
        .unwrap();
    assert_eq!(start["ok"], json!(true));
    assert_eq!(start["operation_id"], json!("op-1"));

    wait_session(&client, "running").await;
    let state = session_of(&client).await;
    // Запуск сеанса ревизию не меняет.
    assert_eq!(state["config_rev"], json!(12));

    let apply = client
        .request(
            "profiles.apply",
            Some(json!({
                "operation_id": "op-2",
                "profile_id": "igrovoy",
                "expected_config_rev": 12,
            })),
            Duration::from_secs(2),
            None,
        )
        .await
        .unwrap();
    assert_eq!(apply["ok"], json!(true));
    let state = session_of(&client).await;
    assert_eq!(state["data"]["active_profile"], json!("igrovoy"));
    assert_eq!(state["config_rev"], json!(13));

    client
        .request(
            "connection.stop",
            Some(json!({"operation_id": "op-3", "expected_config_rev": 13})),
            Duration::from_secs(2),
            None,
        )
        .await
        .unwrap();
    wait_session(&client, "stopped").await;

    control(&dir, "quit").await;
    daemon.await.unwrap();
}

#[tokio::test]
async fn calls_log_written_with_masked_token() {
    let dir = temp_dir("calls");
    let daemon = spawn(&dir);
    let endpoint = wait_endpoint(&dir).await;
    let client = connect(&dir).await;
    session_of(&client).await;

    let log = std::fs::read_to_string(dir.join("calls.log")).unwrap();
    let lines: Vec<Value> = log
        .lines()
        .map(|line| serde_json::from_str(line).unwrap())
        .collect();
    assert!(lines.len() >= 2);
    assert_eq!(lines[0]["method"], json!("core.hello"));
    assert_eq!(lines[0]["params"]["token"], json!("***"));
    assert_eq!(lines[1]["method"], json!("state.get"));
    assert!(lines[0]["ts"].as_str().unwrap().ends_with('Z'));
    // Токен в журнале не встречается.
    assert!(!log.contains(&endpoint.token));

    control(&dir, "quit").await;
    daemon.await.unwrap();
}

#[tokio::test]
async fn drop_closes_connection_but_listener_stays() {
    let dir = temp_dir("drop");
    let daemon = spawn(&dir);
    let client = connect(&dir).await;

    control(&dir, "drop").await;
    tokio::time::sleep(Duration::from_millis(300)).await;
    let outcome = client
        .request("state.get", None, Duration::from_secs(2), None)
        .await;
    assert!(
        matches!(outcome, Err(RpcError::ConnectionClosed(_))),
        "ожидался обрыв соединения: {outcome:?}"
    );

    // Listener жив: новое соединение работает.
    let client2 = connect(&dir).await;
    assert_eq!(
        session_of(&client2).await["data"]["connection"]["status"],
        json!("stopped")
    );

    control(&dir, "quit").await;
    daemon.await.unwrap();
}

#[tokio::test]
async fn down_removes_endpoint_up_restores() {
    let dir = temp_dir("downup");
    let daemon = spawn(&dir);
    let endpoint = wait_endpoint(&dir).await;
    connect(&dir).await;

    control(&dir, "down").await;
    assert!(!dir.join("endpoint.json").exists());
    // Старый эндпоинт недоступен: отказ приходит не сразу (на машине
    // разработчика loopback-отказ занимает ~2 с — запас до 6 с).
    let error = tokio::time::timeout(
        Duration::from_secs(6),
        CoreClient::connect(&endpoint, &ClientConfig::default()),
    )
    .await
    .expect("подключение не зависло")
    .unwrap_err();
    assert!(matches!(error, RpcError::Transport(_)), "{error:?}");

    control(&dir, "up").await;
    let endpoint2 = wait_endpoint(&dir).await;
    let client = CoreClient::connect(&endpoint2, &ClientConfig::default())
        .await
        .unwrap();
    assert_eq!(session_of(&client).await["config_rev"], json!(12));

    control(&dir, "quit").await;
    daemon.await.unwrap();
}

#[tokio::test]
async fn unknown_method_error_and_connection_alive() {
    let dir = temp_dir("unknown");
    let daemon = spawn(&dir);
    let client = connect(&dir).await;

    let error = client
        .request("bogus.method", None, Duration::from_secs(2), None)
        .await
        .unwrap_err();
    assert_eq!(error.code(), Some(protocol::rpc::CODE_METHOD_NOT_FOUND));

    // Соединение живо после ошибки.
    assert_eq!(session_of(&client).await["config_rev"], json!(12));
    control(&dir, "quit").await;
    daemon.await.unwrap();
}

#[tokio::test]
async fn state_persists_across_restart() {
    let dir = temp_dir("persist");
    let daemon = spawn(&dir);
    let client = connect(&dir).await;
    client
        .request(
            "profiles.apply",
            Some(json!({
                "operation_id": "op-1",
                "profile_id": "igrovoy",
                "expected_config_rev": 12,
            })),
            Duration::from_secs(2),
            None,
        )
        .await
        .unwrap();
    control(&dir, "quit").await;
    daemon.await.unwrap();

    // Перезапуск в том же каталоге: данные не потеряны.
    let daemon2 = spawn(&dir);
    let client2 = connect(&dir).await;
    let state = session_of(&client2).await;
    assert_eq!(state["data"]["active_profile"], json!("igrovoy"));
    assert_eq!(state["config_rev"], json!(13));
    control(&dir, "quit").await;
    daemon2.await.unwrap();
}

#[tokio::test]
async fn endpoint_json_matches_core_client_reader() {
    let dir = temp_dir("endpoint");
    let daemon = spawn(&dir);
    let endpoint = wait_endpoint(&dir).await;
    assert_eq!(endpoint.transport, "tcp");
    assert_eq!(endpoint.host, "127.0.0.1");
    assert!(endpoint.port > 0);
    assert!(endpoint.token.len() >= 32);
    control(&dir, "quit").await;
    daemon.await.unwrap();
}

#[tokio::test]
async fn fake_fixture_minimal_state() {
    let dir = temp_dir("fake");
    let config = Config {
        data_dir: dir.to_path_buf(),
        port: 0,
        fixture: Fixture::Fake,
        quiet: true,
    };
    let daemon = tokio::spawn(async move {
        run(config)
            .await
            .expect("демон test-core завершился с ошибкой");
    });
    let client = connect(&dir).await;
    let state = session_of(&client).await;
    // Формы state::fake::default_state: ревизия 5, профиль default.
    assert_eq!(state["config_rev"], json!(5));
    assert_eq!(state["data"]["connection"]["status"], json!("stopped"));
    assert_eq!(state["data"]["active_profile"], json!("default"));
    control(&dir, "quit").await;
    daemon.await.unwrap();
}
