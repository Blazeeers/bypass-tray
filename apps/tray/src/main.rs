//! `tray.exe` — Win32-трей Bypass Tray (ТЗ R3, часть 2).
//!
//! Один экземпляр на сеанс, цикл сообщений Win32, иконка трея, меню из
//! [`menu::menu_model`], pipe-сервер для UI, команды через CommandGuard.
//! Аргументы: `[--data-dir <path>] [--version] [--smoke]`.

mod app;
mod args;
mod exit;
mod log;
mod menu;
mod win32;

use std::process::ExitCode;
use std::sync::Arc;

use state::StateSnapshot;
use tokio::sync::watch;
use windows_sys::Win32::Foundation::HWND;

fn main() -> ExitCode {
    let args = match args::parse(std::env::args_os()) {
        Ok(args) => args,
        Err(error) => {
            eprintln!("tray: {error}");
            return ExitCode::from(2);
        }
    };
    if args.version {
        println!("{}", env!("CARGO_PKG_VERSION"));
        return ExitCode::SUCCESS;
    }
    match run(args) {
        Ok(code) => code,
        Err(error) => {
            eprintln!("tray: {error}");
            ExitCode::FAILURE
        }
    }
}

fn run(args: args::Args) -> std::io::Result<ExitCode> {
    let session_id = ipc_bridge::session::current_session_id();

    // Один экземпляр на сеанс: мьютекс занят — активировать окно первого экземпляра.
    let _instance = match win32::acquire_instance(session_id) {
        win32::InstanceState::AlreadyRunning => {
            if let Some(hwnd) = win32::find_window() {
                win32::send_open_ui(hwnd);
            }
            return Ok(ExitCode::SUCCESS);
        }
        win32::InstanceState::Owned(handle) => handle,
    };

    let data_dir = args.data_dir.clone().unwrap_or_else(app::default_data_dir);
    let log = Arc::new(log::TrayLog::open(app::log_dir())?);
    log.info(&format!(
        "запуск tray {}; сеанс {session_id}; данные: {}",
        env!("CARGO_PKG_VERSION"),
        data_dir.display()
    ));

    let app = Arc::new(app::AppShared::new(
        data_dir,
        Arc::clone(&log),
        ipc_bridge::session::pipe_name(session_id),
        app::ui_path()?,
    ));

    let runtime = tokio::runtime::Builder::new_multi_thread()
        .enable_all()
        .build()?;
    let handle = runtime.handle().clone();

    // Окно и иконка — в главном потоке (цикл сообщений ниже).
    let initial = StateSnapshot::initial();
    let taskbar_created = win32::register_taskbar_message();
    let hwnd = win32::create_window(Arc::clone(&app), handle.clone(), taskbar_created);
    win32::tray_add(hwnd, &initial);

    // Pipe-сервер: каждый клиент получает снимок и затем изменения.
    let server = Arc::new(
        runtime
            .block_on(ipc_bridge::bridge::PipeServer::bind(session_id))
            .map_err(|error| std::io::Error::other(error.to_string()))?,
    );
    let pipe_name = server.name().to_string();
    let (snapshots_tx, snapshots_rx) = watch::channel(serde_json::to_value(&initial).unwrap());
    {
        let server = Arc::clone(&server);
        let app = Arc::clone(&app);
        runtime.spawn(async move {
            let _ = server
                .serve(
                    snapshots_rx,
                    app::intent_handler(Arc::clone(&app)),
                    app::query_handler(app),
                )
                .await;
        });
    }

    // Подключение к ядру (endpoint.json может появиться позже) и цикл снимков.
    {
        let app = Arc::clone(&app);
        runtime.spawn(async move { app.connect_loop().await });
    }
    runtime.spawn(app::snapshot_loop(
        Arc::clone(&app),
        hwnd as usize,
        snapshots_tx,
    ));

    if args.smoke {
        // Автотест: окно + иконка + pipe подняты; выход через 1500 мс.
        println!("{}", app::smoke_line(std::process::id(), &pipe_name));
        // HWND — сырой указатель (!Send): в поток передаём как usize.
        let hwnd_raw = hwnd as usize;
        std::thread::spawn(move || {
            std::thread::sleep(win32::SMOKE_EXIT_DELAY);
            win32::post_close(hwnd_raw as HWND);
        });
    }

    win32::run_message_loop();

    win32::tray_remove(hwnd);
    runtime.shutdown_background();
    Ok(ExitCode::SUCCESS)
}
