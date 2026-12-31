//! Win32-слой трея: скрытое окно-получатель, иконка трея, меню
//! (`TrackPopupMenuEx`), глобальная клавиша F2, цикл сообщений, сон/возврат,
//! одиночный экземпляр.
//!
//! Без Slint: меню — чистая [`crate::menu::menu_model`], Win32 только рисует.

use std::sync::{Arc, OnceLock};
use std::time::Duration;

use state::StateSnapshot;
use tokio::runtime::Handle;
use windows_sys::Win32::Foundation::{
    ERROR_ALREADY_EXISTS, GetLastError, HANDLE, HWND, LPARAM, LRESULT, POINT, WPARAM,
};
use windows_sys::Win32::System::LibraryLoader::GetModuleHandleW;
use windows_sys::Win32::System::Threading::CreateMutexW;
use windows_sys::Win32::UI::Input::KeyboardAndMouse::{RegisterHotKey, UnregisterHotKey, VK_F2};
use windows_sys::Win32::UI::Shell::{
    NIF_ICON, NIF_MESSAGE, NIF_TIP, NIM_ADD, NIM_DELETE, NIM_MODIFY, NOTIFYICONDATAW,
    Shell_NotifyIconW,
};
use windows_sys::Win32::UI::WindowsAndMessaging::{
    AppendMenuW, CreatePopupMenu, CreateWindowExW, DefWindowProcW, DestroyMenu, DispatchMessageW,
    FindWindowW, GetCursorPos, GetMessageW, IDC_ARROW, IDI_APPLICATION, IDNO, IDYES, LoadCursorW,
    LoadIconW, MB_YESNO, MB_YESNOCANCEL, MF_CHECKED, MF_DISABLED, MF_ENABLED, MF_GRAYED, MF_POPUP,
    MF_SEPARATOR, MF_STRING, MSG, MessageBoxW, PBT_APMRESUMEAUTOMATIC, PostMessageW,
    PostQuitMessage, RegisterClassExW, RegisterWindowMessageW, SetForegroundWindow,
    TPM_RIGHTBUTTON, TrackPopupMenuEx, TranslateMessage, WM_APP, WM_CLOSE, WM_COMMAND, WM_DESTROY,
    WM_HOTKEY, WM_LBUTTONDBLCLK, WM_POWERBROADCAST, WM_RBUTTONUP, WNDCLASSEXW,
};

use crate::app::AppShared;
use crate::exit::{self, CloseDecision, ExitDialogAnswer};
use crate::menu::{self, MenuEntry, MenuItemId};
use state::Intent;
use state::new_operation_id;

/// Класс окна-получателя (по нему второй экземпляр находит окно).
pub const CLASS_NAME: &str = "BypassTrayTrayWindow";
/// Заголовок окна-получателя.
pub const WINDOW_TITLE: &str = "Bypass Tray";
/// `WM_APP+1` — Открыть UI (посылает второй экземпляр).
pub const WM_OPEN_UI: u32 = WM_APP + 1;
/// Callback-сообщение иконки трея.
pub const WM_TRAY_CALLBACK: u32 = WM_APP + 2;
/// Снимок изменился — обновить подсказку.
pub const WM_SNAPSHOT_CHANGED: u32 = WM_APP + 3;
/// uID иконки трея.
pub const TRAY_ID: u32 = 1;

pub const IDM_OPEN: usize = 101;
pub const IDM_CONNECT: usize = 102;
pub const IDM_STOP: usize = 103;
pub const IDM_RESTART: usize = 104;
pub const IDM_EXIT: usize = 105;
pub const IDM_STATUS: usize = 106;
pub const IDM_CHECK_ALL: usize = 107;
pub const IDM_SETTINGS: usize = 108;
/// База id пунктов подменю «Профиль» (id = база + позиция).
pub const IDM_PROFILE_BASE: usize = 200;
/// Идентификатор глобальной горячей клавиши F2 (RegisterHotKey).
pub const HOTKEY_F2_ID: usize = 1;

/// Состояние одиночного экземпляра.
pub enum InstanceState {
    /// Мьютекс захвачен этим процессом (дескриптор держать до выхода).
    Owned(HANDLE),
    /// Экземпляр уже запущен.
    AlreadyRunning,
}

/// Именованный мьютекс `Local\BypassTrayTray-<sessionId>`.
pub fn acquire_instance(session_id: u32) -> InstanceState {
    let name = wide(&ipc_bridge::session::instance_mutex_name(session_id));
    let handle = unsafe { CreateMutexW(std::ptr::null(), 1, name.as_ptr()) };
    if handle.is_null() {
        return InstanceState::AlreadyRunning;
    }
    if unsafe { GetLastError() } == ERROR_ALREADY_EXISTS {
        return InstanceState::AlreadyRunning;
    }
    InstanceState::Owned(handle)
}

/// Найти окно первого экземпляра (класс [`CLASS_NAME`]).
pub fn find_window() -> Option<HWND> {
    let class_name = wide(CLASS_NAME);
    let hwnd = unsafe { FindWindowW(class_name.as_ptr(), std::ptr::null()) };
    if hwnd.is_null() { None } else { Some(hwnd) }
}

/// Послать существующему окну `WM_APP+1` (Открыть UI).
pub fn send_open_ui(hwnd: HWND) {
    unsafe { windows_sys::Win32::UI::WindowsAndMessaging::SendMessageW(hwnd, WM_OPEN_UI, 0, 0) };
}

/// Контекст окна: приложение, runtime, сообщение TaskbarCreated.
struct Win32Context {
    app: Arc<AppShared>,
    handle: Handle,
    taskbar_created: u32,
}

static CONTEXT: OnceLock<Win32Context> = OnceLock::new();

fn ctx() -> Option<&'static Win32Context> {
    CONTEXT.get()
}

/// Сообщение перезапуска Explorer.
pub fn register_taskbar_message() -> u32 {
    let name = wide("TaskbarCreated");
    unsafe { RegisterWindowMessageW(name.as_ptr()) }
}

/// Создать скрытое окно-получатель (не top-level в панели задач) и контекст.
pub fn create_window(app: Arc<AppShared>, handle: Handle, taskbar_created: u32) -> HWND {
    let log = Arc::clone(&app.log);
    let context = Win32Context {
        app,
        handle,
        taskbar_created,
    };
    if CONTEXT.set(context).is_err() {
        panic!("окно создаётся один раз");
    }
    unsafe {
        let hinstance = GetModuleHandleW(std::ptr::null());
        let class_name = wide(CLASS_NAME);
        let wcx = WNDCLASSEXW {
            cbSize: std::mem::size_of::<WNDCLASSEXW>() as u32,
            lpfnWndProc: Some(wndproc),
            hInstance: hinstance,
            hCursor: LoadCursorW(std::ptr::null_mut(), IDC_ARROW),
            lpszClassName: class_name.as_ptr(),
            ..Default::default()
        };
        if RegisterClassExW(&wcx) == 0 {
            panic!("не удалось зарегистрировать класс окна");
        }
        let title = wide(WINDOW_TITLE);
        let hwnd = CreateWindowExW(
            0,
            class_name.as_ptr(),
            title.as_ptr(),
            0,
            0,
            0,
            0,
            0,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            hinstance,
            std::ptr::null(),
        );
        // Глобальная клавиша F2 (остановить сеанс): при конфликте —
        // предупреждение в журнал, не падение (ТЗ R50).
        if RegisterHotKey(hwnd, HOTKEY_F2_ID as i32, 0, VK_F2 as u32) == 0 {
            log.warn(&format!(
                "F2: RegisterHotKey не удался (ошибка {})",
                GetLastError()
            ));
        }
        hwnd
    }
}

unsafe extern "system" fn wndproc(hwnd: HWND, msg: u32, wparam: WPARAM, lparam: LPARAM) -> LRESULT {
    let Some(ctx) = ctx() else {
        return unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) };
    };
    match msg {
        WM_OPEN_UI => {
            ctx.app.open_ui();
            0
        }
        WM_TRAY_CALLBACK => {
            match lparam as u32 {
                WM_LBUTTONDBLCLK => ctx.app.open_ui(),
                WM_RBUTTONUP => show_menu(ctx, hwnd),
                _ => {}
            }
            0
        }
        WM_SNAPSHOT_CHANGED => {
            let snapshot = ctx.app.latest.lock().unwrap().clone();
            update_tooltip(hwnd, &snapshot);
            0
        }
        WM_COMMAND => {
            handle_command(ctx, hwnd, wparam & 0xFFFF);
            0
        }
        WM_HOTKEY => {
            // F2: остановить сеанс, только если это разрешено (гейт как у
            // пункта меню) и стоп не задублирован (P6-fix D4: быстрый повтор
            // F2 не отправляет второй connection.stop).
            if wparam == HOTKEY_F2_ID {
                let snapshot = ctx.app.latest.lock().unwrap().clone();
                if menu::stop_allowed(&snapshot) && !ctx.app.stop_debounced() {
                    // Отметка до отправки (отправка асинхронная): при разрыве
                    // канала stop_allowed по состоянию снимка всё равно не
                    // пустит — лишняя отметка безвредна.
                    ctx.app.note_stop_sent();
                    let app = Arc::clone(&ctx.app);
                    let handle = ctx.handle.clone();
                    handle.spawn(async move {
                        app.command(Intent::StopSession {
                            operation_id: new_operation_id(),
                        })
                        .await;
                    });
                }
            }
            0
        }
        WM_POWERBROADCAST => {
            if (wparam as u32) == PBT_APMRESUMEAUTOMATIC {
                // Сон/возврат: актуализировать состояние.
                let app = Arc::clone(&ctx.app);
                let handle = ctx.handle.clone();
                handle.spawn(async move { app.refresh().await });
            }
            1 // TRUE — обработано
        }
        WM_CLOSE | WM_DESTROY => {
            unsafe { UnregisterHotKey(hwnd, HOTKEY_F2_ID as i32) };
            unsafe { PostQuitMessage(0) };
            0
        }
        _ => {
            if msg == ctx.taskbar_created {
                // Перезапуск Explorer: иконку добавить заново.
                let snapshot = ctx.app.latest.lock().unwrap().clone();
                tray_add(hwnd, &snapshot);
                0
            } else {
                unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) }
            }
        }
    }
}

fn handle_command(ctx: &Win32Context, hwnd: HWND, id: usize) {
    match id {
        IDM_OPEN => ctx.app.open_ui(),
        IDM_CONNECT => {
            let app = Arc::clone(&ctx.app);
            let handle = ctx.handle.clone();
            handle.spawn(async move { app.connect_core().await });
        }
        // Стоп из меню: тот же анти-дребезг, что у F2 (P6-fix D4).
        IDM_STOP => {
            if !ctx.app.stop_debounced() {
                // Отметка до отправки (отправка асинхронная): при разрыве
                // канала stop_allowed по состоянию снимка всё равно не
                // пустит — лишняя отметка безвредна.
                ctx.app.note_stop_sent();
                send_intent(
                    ctx,
                    Intent::StopSession {
                        operation_id: new_operation_id(),
                    },
                );
            }
        }
        IDM_RESTART => send_intent(
            ctx,
            Intent::RestartSession {
                operation_id: new_operation_id(),
            },
        ),
        // «Проверить всё»: актуализация снимка (тот же путь, что у UI).
        IDM_CHECK_ALL => send_intent(ctx, Intent::Refresh),
        // «Настройки»: открыть окно UI; переход на раздел «Настройки»
        // не передаётся (отклонение R50, см. README).
        IDM_SETTINGS => ctx.app.open_ui(),
        IDM_EXIT => handle_exit(ctx, hwnd),
        id if id >= IDM_PROFILE_BASE => {
            let position = id - IDM_PROFILE_BASE;
            let profile_id = {
                let model = ctx.app.menu_model.lock().unwrap();
                menu::profile_positions(&model).into_iter().nth(position)
            };
            if let Some(profile_id) = profile_id {
                let expected_config_rev = ctx.app.latest.lock().unwrap().config_rev.unwrap_or(0);
                send_intent(
                    ctx,
                    Intent::ApplyProfile {
                        operation_id: new_operation_id(),
                        profile_id,
                        expected_config_rev,
                    },
                );
            }
        }
        _ => {}
    }
}

/// Команда меню — тем же путём, что и intent из UI: CommandGuard (state).
fn send_intent(ctx: &Win32Context, intent: Intent) {
    let app = Arc::clone(&ctx.app);
    let handle = ctx.handle.clone();
    handle.spawn(async move { app.command(intent).await });
}

/// «Выход»: не Running → выход сразу; Running → диалог (MessageBoxW).
/// Четыре варианта: «Закрыть окно» / «Выйти, оставив подключение» /
/// «Остановить и выйти» / «Отмена» (MessageBox — максимум три кнопки,
/// остановка уточняется вторым диалогом).
fn handle_exit(ctx: &Win32Context, hwnd: HWND) {
    let session = ctx.app.latest.lock().unwrap().session.clone();
    match exit::exit_plan(&session) {
        exit::ExitPlan::Immediate(decision) => execute_decision(ctx, hwnd, decision),
        exit::ExitPlan::AskUser => {
            let text = wide(
                "Bypass Tray — выход.\n\n\
                 Да — закрыть окно\n\
                 Нет — выйти, оставив подключение\n\
                 Отмена — не выходить",
            );
            let caption = wide(WINDOW_TITLE);
            let answer =
                unsafe { MessageBoxW(hwnd, text.as_ptr(), caption.as_ptr(), MB_YESNOCANCEL) };
            let answer = match answer {
                IDYES => ExitDialogAnswer::CloseWindow,
                IDNO => {
                    let stop_text = wide(
                        "Остановить сеанс перед выходом?\n\nДа — остановить и выйти\nНет — выйти, оставив подключение",
                    );
                    let stop_answer = unsafe {
                        MessageBoxW(hwnd, stop_text.as_ptr(), caption.as_ptr(), MB_YESNO)
                    };
                    if stop_answer == IDYES {
                        ExitDialogAnswer::ExitStopSession
                    } else {
                        ExitDialogAnswer::ExitKeepConnection
                    }
                }
                _ => ExitDialogAnswer::Cancel,
            };
            execute_decision(ctx, hwnd, exit::apply_answer(answer));
        }
    }
}

fn execute_decision(ctx: &Win32Context, hwnd: HWND, decision: CloseDecision) {
    match decision {
        CloseDecision::CloseWindow | CloseDecision::ExitKeepConnection => {
            // В R3 у трея нет видимого окна: CloseWindow = выход без остановки.
            ctx.app
                .log
                .info(&format!("выход: {decision:?} (сеанс не останавливается)"));
            unsafe { PostQuitMessage(0) };
        }
        CloseDecision::ExitStopSession => {
            let app = Arc::clone(&ctx.app);
            let handle = ctx.handle.clone();
            // HWND — сырой указатель (!Send): в задачу передаём как usize.
            let hwnd_raw = hwnd as usize;
            handle.spawn(async move {
                let outcome = app.stop_session().await;
                if exit::stop_allows_exit(&outcome) {
                    app.log.info("сеанс остановлен, выход");
                    let hwnd = hwnd_raw as HWND;
                    unsafe { PostMessageW(hwnd, WM_CLOSE, 0, 0) };
                } else {
                    // Сеанс не теряется: трей остаётся, ошибка — в лог.
                    app.log.error(&format!(
                        "остановка сеанса не удалась: {} — трей остаётся",
                        crate::app::outcome_summary(&outcome)
                    ));
                }
            });
        }
        CloseDecision::Cancel => {}
    }
}

// ——— Иконка трея ———

fn tray_nid(hwnd: HWND, snapshot: &StateSnapshot) -> NOTIFYICONDATAW {
    let tip = wide(&crate::menu::tooltip(snapshot));
    let mut nid = NOTIFYICONDATAW {
        cbSize: std::mem::size_of::<NOTIFYICONDATAW>() as u32,
        hWnd: hwnd,
        uID: TRAY_ID,
        uFlags: NIF_MESSAGE | NIF_ICON | NIF_TIP,
        uCallbackMessage: WM_TRAY_CALLBACK,
        hIcon: unsafe { LoadIconW(std::ptr::null_mut(), IDI_APPLICATION) },
        ..Default::default()
    };
    let take = tip.len().min(nid.szTip.len() - 1);
    nid.szTip[..take].copy_from_slice(&tip[..take]);
    nid.szTip[take] = 0;
    nid
}

pub fn tray_add(hwnd: HWND, snapshot: &StateSnapshot) {
    let nid = tray_nid(hwnd, snapshot);
    unsafe { Shell_NotifyIconW(NIM_ADD, &nid) };
}

fn update_tooltip(hwnd: HWND, snapshot: &StateSnapshot) {
    let nid = tray_nid(hwnd, snapshot);
    unsafe { Shell_NotifyIconW(NIM_MODIFY, &nid) };
}

pub fn tray_remove(hwnd: HWND) {
    let nid = NOTIFYICONDATAW {
        cbSize: std::mem::size_of::<NOTIFYICONDATAW>() as u32,
        hWnd: hwnd,
        uID: TRAY_ID,
        uFlags: NIF_MESSAGE,
        ..Default::default()
    };
    unsafe { Shell_NotifyIconW(NIM_DELETE, &nid) };
}

// ——— Меню ———

fn show_menu(ctx: &Win32Context, hwnd: HWND) {
    let snapshot = ctx.app.latest.lock().unwrap().clone();
    let model = menu::menu_model(&snapshot);
    *ctx.app.menu_model.lock().unwrap() = model.clone();
    let menu = unsafe { build_menu(&model) };
    let mut point = POINT { x: 0, y: 0 };
    unsafe { GetCursorPos(&mut point) };
    // Меню закрывается корректно только у foreground-окна.
    unsafe { SetForegroundWindow(hwnd) };
    unsafe {
        TrackPopupMenuEx(
            menu,
            TPM_RIGHTBUTTON,
            point.x,
            point.y,
            hwnd,
            std::ptr::null(),
        )
    };
    unsafe { DestroyMenu(menu) };
}

unsafe fn build_menu(entries: &[MenuEntry]) -> windows_sys::Win32::UI::WindowsAndMessaging::HMENU {
    unsafe {
        let menu = CreatePopupMenu();
        for (index, entry) in entries.iter().enumerate() {
            match entry {
                MenuEntry::Item {
                    id,
                    label,
                    enabled,
                    checked,
                } => {
                    let mut flags = if *enabled { MF_ENABLED } else { MF_DISABLED };
                    // Статусная строка — серая (эталон R50): некликабельна.
                    if matches!(id, MenuItemId::Status) {
                        flags |= MF_GRAYED;
                    }
                    flags |= MF_STRING;
                    if *checked {
                        flags |= MF_CHECKED;
                    }
                    // `\t` в тексте AppendMenuW разделяет колонки (подсказки
                    // «Enter»/«F2» справа, как в эталоне).
                    let label = wide(label);
                    AppendMenuW(menu, flags, menu_id(id, index), label.as_ptr());
                }
                MenuEntry::Separator => {
                    AppendMenuW(menu, MF_SEPARATOR, 0, std::ptr::null());
                }
                MenuEntry::Submenu { label, entries } => {
                    let submenu = build_menu(entries);
                    let label = wide(label);
                    AppendMenuW(menu, MF_POPUP, submenu as usize, label.as_ptr());
                }
            }
        }
        menu
    }
}

fn menu_id(id: &MenuItemId, index: usize) -> usize {
    match id {
        MenuItemId::Status => IDM_STATUS,
        MenuItemId::Open => IDM_OPEN,
        MenuItemId::Connect => IDM_CONNECT,
        MenuItemId::Stop => IDM_STOP,
        MenuItemId::Restart => IDM_RESTART,
        MenuItemId::CheckAll => IDM_CHECK_ALL,
        MenuItemId::Settings => IDM_SETTINGS,
        MenuItemId::Exit => IDM_EXIT,
        MenuItemId::ApplyProfile(_) => IDM_PROFILE_BASE + index,
    }
}

// ——— Цикл сообщений ———

/// Цикл GetMessageW/DispatchMessageW (главный поток).
pub fn run_message_loop() {
    let mut msg = MSG::default();
    loop {
        let result = unsafe { GetMessageW(&mut msg, std::ptr::null_mut(), 0, 0) };
        if result <= 0 {
            break; // 0 — WM_QUIT, -1 — ошибка.
        }
        unsafe {
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        };
    }
}

/// Закрыть окно из другого потока (WM_CLOSE → PostQuitMessage).
pub fn post_close(hwnd: HWND) {
    unsafe { PostMessageW(hwnd, WM_CLOSE, 0, 0) };
}

/// Уведомить окно об изменении снимка (подсказка) из потока runtime.
pub fn post_snapshot_changed(hwnd: HWND) {
    unsafe { PostMessageW(hwnd, WM_SNAPSHOT_CHANGED, 0, 0) };
}

/// Тайм-аут выхода smoke-режима.
pub const SMOKE_EXIT_DELAY: Duration = Duration::from_millis(1500);

fn wide(text: &str) -> Vec<u16> {
    text.encode_utf16().chain(std::iter::once(0)).collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn wide_string_is_nul_terminated() {
        let text = wide("тест");
        assert_eq!(text.last(), Some(&0u16));
        assert_eq!(
            &text[..text.len() - 1],
            "тест".encode_utf16().collect::<Vec<_>>().as_slice()
        );
    }

    #[test]
    fn message_ids_distinct() {
        assert_ne!(WM_OPEN_UI, WM_TRAY_CALLBACK);
        assert_ne!(WM_TRAY_CALLBACK, WM_SNAPSHOT_CHANGED);
        assert_eq!(WM_OPEN_UI, WM_APP + 1);
    }

    #[test]
    fn menu_id_mapping() {
        assert_eq!(menu_id(&MenuItemId::Status, 0), IDM_STATUS);
        assert_eq!(menu_id(&MenuItemId::Open, 1), IDM_OPEN);
        assert_eq!(menu_id(&MenuItemId::Connect, 2), IDM_CONNECT);
        assert_eq!(menu_id(&MenuItemId::Stop, 3), IDM_STOP);
        assert_eq!(menu_id(&MenuItemId::Restart, 4), IDM_RESTART);
        assert_eq!(menu_id(&MenuItemId::CheckAll, 5), IDM_CHECK_ALL);
        assert_eq!(menu_id(&MenuItemId::Settings, 6), IDM_SETTINGS);
        assert_eq!(menu_id(&MenuItemId::Exit, 7), IDM_EXIT);
        assert_eq!(
            menu_id(&MenuItemId::ApplyProfile("p".into()), 0),
            IDM_PROFILE_BASE
        );
        assert_eq!(
            menu_id(&MenuItemId::ApplyProfile("p".into()), 2),
            IDM_PROFILE_BASE + 2
        );
    }

    /// Id горячей клавиши F2 не пересекается с id команд меню и сообщениями WM_APP.
    #[test]
    fn hotkey_id_distinct() {
        assert_ne!(HOTKEY_F2_ID, IDM_OPEN);
        assert_ne!(HOTKEY_F2_ID, WM_OPEN_UI as usize);
        assert_ne!(HOTKEY_F2_ID, WM_TRAY_CALLBACK as usize);
        assert_ne!(HOTKEY_F2_ID, WM_SNAPSHOT_CHANGED as usize);
    }
}
