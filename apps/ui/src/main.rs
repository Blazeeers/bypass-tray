//! apps/ui — Slint-оболочка (R4/R8): подключение к трею по pipe, снимки
//! [`StateSnapshot`], намерения кнопок, навигация [`nav::Nav`]. Логика —
//! в Rust-модулях; разметка `ui/app.slint` только из свойств и колбэков.
//! Канал чтения (R7): запросы `core.hello`/`routing.state` и кэш [`data::UiData`].

mod args;
mod capture;
mod data;
mod first_run;
mod fixtures;
mod home_layout;
mod log;
mod model;
mod nav;
mod pipe;
mod scenarios;
mod single_instance;
mod theme;
mod traffic;

use std::sync::{Arc, Mutex};
use std::time::Duration;

use args::{RendererChoice, ThemeChoice};
use pipe::QueuedIntent;
use raw_window_handle::{HasWindowHandle, RawWindowHandle};
use windows_sys::Win32::UI::WindowsAndMessaging::{IsIconic, IsWindowVisible};

slint::include_modules!();

/// P6-fix D12: минимум окна (DIP). Slint-компилятор не допускает `width`
/// и `min-width` на одном Window — минимум задаётся через WM_GETMINMAXINFO
/// ([`min_window_size::enforce`]).
pub const MIN_WINDOW_WIDTH: i32 = 1100;
pub const MIN_WINDOW_HEIGHT: i32 = 700;

/// P6-fix D12: минимум окна через WM_GETMINMAXINFO (subclass wndproc).
/// Окно полностью отрисовывается (winit + femtovg/software), нативных
/// дочерних контролов нет — подкласс безопасен, оригинальный wndproc
/// вызывается по цепочке. Ограничение: подкласс ставится на текущий HWND;
/// при пересоздании HWND winit (смена монитора/DPI) подкласс теряется —
/// минимум перестанет действовать до перезапуска.
#[cfg(windows)]
mod min_window_size {
    use std::sync::atomic::{AtomicI32, AtomicUsize, Ordering};
    use windows_sys::Win32::Foundation::{HWND, LPARAM, LRESULT, WPARAM};
    use windows_sys::Win32::UI::HiDpi::GetDpiForWindow;
    use windows_sys::Win32::UI::WindowsAndMessaging::{
        GWLP_WNDPROC, GetWindowLongPtrW, MINMAXINFO, SetWindowLongPtrW, WM_GETMINMAXINFO,
    };

    type WndFn = unsafe extern "system" fn(HWND, u32, WPARAM, LPARAM) -> LRESULT;

    static ORIG_PROC: AtomicUsize = AtomicUsize::new(0);
    static MIN_W: AtomicI32 = AtomicI32::new(0);
    static MIN_H: AtomicI32 = AtomicI32::new(0);

    /// DIP → физические пиксели при данном DPI (округление, минимум 1).
    fn scaled_dip_to_px(dip: i32, dpi: u32) -> i32 {
        (((dip as f64) * (dpi as f64) / 96.0).round() as i32).max(1)
    }

    unsafe extern "system" fn wndproc(hwnd: HWND, msg: u32, wp: WPARAM, lp: LPARAM) -> LRESULT {
        unsafe {
            if msg == WM_GETMINMAXINFO {
                let mmi = lp as *mut MINMAXINFO;
                if !mmi.is_null() {
                    // ptMinTrackSize — в физических пикселях: DIP-минимум
                    // масштабируется DPI окна (0 — резерв 96).
                    let dpi = GetDpiForWindow(hwnd);
                    let dpi = if dpi == 0 { 96 } else { dpi };
                    (*mmi).ptMinTrackSize.x = scaled_dip_to_px(MIN_W.load(Ordering::Relaxed), dpi);
                    (*mmi).ptMinTrackSize.y = scaled_dip_to_px(MIN_H.load(Ordering::Relaxed), dpi);
                }
            }
            let orig: WndFn = std::mem::transmute(ORIG_PROC.load(Ordering::Relaxed));
            orig(hwnd, msg, wp, lp)
        }
    }

    /// Установить минимум окна `hwnd` (вызывать до показа окна).
    pub fn enforce(hwnd: HWND, min_w: i32, min_h: i32) {
        MIN_W.store(min_w, Ordering::Relaxed);
        MIN_H.store(min_h, Ordering::Relaxed);
        unsafe {
            let orig = GetWindowLongPtrW(hwnd, GWLP_WNDPROC);
            ORIG_PROC.store(orig as usize, Ordering::Relaxed);
            SetWindowLongPtrW(hwnd, GWLP_WNDPROC, (wndproc as WndFn) as usize as isize);
        }
    }

    #[cfg(test)]
    mod tests {
        use super::scaled_dip_to_px;

        /// P6-fix D12 (ревью): DIP-минимум 1100×700 масштабируется DPI.
        #[test]
        fn scaled_dip_to_px_scales_by_dpi() {
            assert_eq!(scaled_dip_to_px(1100, 96), 1100);
            assert_eq!(scaled_dip_to_px(700, 96), 700);
            assert_eq!(scaled_dip_to_px(1100, 120), 1375);
            assert_eq!(scaled_dip_to_px(700, 120), 875);
            assert_eq!(scaled_dip_to_px(1100, 144), 1650);
            assert_eq!(scaled_dip_to_px(700, 144), 1050);
            assert_eq!(scaled_dip_to_px(0, 96), 1, "минимум 1");
        }
    }
}

/// Каталог журнала: `%LOCALAPPDATA%\BypassTray\logs` (как у трея).
fn log_dir() -> std::path::PathBuf {
    std::env::var_os("LOCALAPPDATA")
        .map(std::path::PathBuf::from)
        .unwrap_or_else(std::env::temp_dir)
        .join("BypassTray")
        .join("logs")
}

/// Каталог экспорта экрана 10: `%LOCALAPPDATA%\BypassTray\exports`.
fn export_dir() -> std::path::PathBuf {
    std::env::var_os("LOCALAPPDATA")
        .map(std::path::PathBuf::from)
        .unwrap_or_else(std::env::temp_dir)
        .join("BypassTray")
        .join("exports")
}

/// Порядок проб рендерера: программный по умолчанию; аппаратный — опция
/// (`--renderer hardware`), при ошибке — падение на программный.
pub fn renderer_order(requested: RendererChoice) -> Vec<&'static str> {
    match requested {
        RendererChoice::Software => vec!["software"],
        RendererChoice::Hardware => vec!["femtovg", "software"],
    }
}

/// Выбрать платформу Slint по порядку рендереров; имя использованного.
fn select_platform(renderer: RendererChoice, log: &log::UiLog) -> &'static str {
    let order = renderer_order(renderer);
    for (index, name) in order.iter().enumerate() {
        if index > 0 {
            log.warn(&format!(
                "рендерер {} недоступен — падение на {name}",
                order[index - 1]
            ));
        }
        match slint::BackendSelector::new()
            .renderer_name((*name).to_string())
            .select()
        {
            Ok(()) => return name,
            Err(error) => log.error(&format!("рендерер {name}: {error}")),
        }
    }
    panic!("рендерер недоступен: ни программный, ни аппаратный");
}

/// Подпись темы для чипа экрана 14: выбор пользователя либо «Системная».
fn theme_chip(choice: ThemeChoice) -> &'static str {
    match choice {
        ThemeChoice::Dark => "Тёмная",
        ThemeChoice::Light => "Светлая",
        ThemeChoice::System => "Системная",
    }
}

/// Подпись движения для чипа экрана 14 (ТЗ R8).
fn motion_chip(index: usize) -> &'static str {
    ["Системное", "Полное", "Уменьшенное"]
        .get(index)
        .copied()
        .unwrap_or("Системное")
}

/// Открытие мастера с экрана 03 (ТЗ R25): черновик сбрасывается к дефолту.
fn wizard_open(shared: &mut pipe::Shared) {
    shared.wizard_open = true;
    shared.wizard_draft = model::WizardDraft::default();
    shared.wizard_menu = None;
    shared.exc_dialog = model::ExceptionDialog::default();
    shared.exc_menu = None;
}

/// «Отмена»: возврат на 03, черновик сбрасывается, ничего не отправляется.
fn wizard_cancel(shared: &mut pipe::Shared) {
    shared.wizard_open = false;
    shared.wizard_draft = model::WizardDraft::default();
    shared.wizard_menu = None;
    shared.exc_dialog = model::ExceptionDialog::default();
    shared.exc_menu = None;
}

/// Модалка 38 «Добавить исключение» (ТЗ R34): пересчёт `error`/`warn`/
/// `can_submit` по черновику и правилам экрана 23.
fn exc_refresh(shared: &mut pipe::Shared) {
    model::exc_refresh(
        &mut shared.exc_dialog,
        &shared.wizard_draft,
        &shared.adv_data.rules,
    );
}

/// Данные модалки 38 из модели в свойства Slint (capture и опрос).
pub fn apply_exception_dialog(ui: &AppShell, dialog: &model::ExceptionDialog, menu: Option<usize>) {
    ui.set_exc_visible(dialog.open);
    ui.set_exc_kind_label(
        model::EXC_KINDS
            .get(dialog.kind)
            .copied()
            .unwrap_or_default()
            .into(),
    );
    ui.set_exc_target(dialog.target.clone().into());
    ui.set_exc_conn_label(
        model::EXC_CONNECTIONS
            .get(dialog.connection)
            .copied()
            .unwrap_or_default()
            .into(),
    );
    ui.set_exc_warn(dialog.warn.clone().unwrap_or_default().into());
    ui.set_exc_error(dialog.error.clone().unwrap_or_default().into());
    ui.set_exc_can_submit(dialog.can_submit);
    ui.set_exc_kind_menu_open(menu == Some(0));
    ui.set_exc_conn_menu_open(menu == Some(1));
}

/// Данные диалога 47 «Добавить сайт» из модели в свойства Slint (capture и
/// опрос): ошибки полей, конфликт по правилам экрана 05 и строки
/// предпросмотра.
pub fn apply_add_site_dialog(
    ui: &AppShell,
    dialog: &model::AddSiteDialog,
    rows: &[model::ServiceRow],
) {
    ui.set_as_open(dialog.open);
    ui.set_as_name(dialog.name.clone().into());
    ui.set_as_domain(dialog.domain.clone().into());
    ui.set_as_path_label(
        model::WHY_CONNECTIONS
            .get(dialog.path)
            .copied()
            .unwrap_or_default()
            .into(),
    );
    ui.set_as_pin(dialog.pin);
    ui.set_as_preview(dialog.preview);
    let (now, after) = model::add_site_preview_lines(dialog);
    ui.set_as_preview_now(now.into());
    ui.set_as_preview_after(after.into());
    ui.set_as_submitting(dialog.submitting);
    ui.set_as_banner(dialog.banner.clone().into());
    ui.set_as_name_error(
        model::add_site_name_error(dialog)
            .unwrap_or_default()
            .into(),
    );
    ui.set_as_domain_error(
        model::add_site_domain_error(dialog)
            .unwrap_or_default()
            .into(),
    );
    let conflict = model::add_site_conflict(
        rows,
        &model::add_site_normalize(&dialog.domain),
        dialog.path,
    )
    .map(|(title, method)| model::add_site_conflict_text(&title, &method));
    ui.set_as_conflict(conflict.unwrap_or_default().into());
    ui.set_as_can_check(model::add_site_can_check(dialog, rows));
}

/// Данные диалога 48 «Уведомления» из модели в свойства Slint (capture и
/// опрос): четыре тумблера и флаг изменений (кнопка «Сохранить»).
pub fn apply_notifications_dialog(ui: &AppShell, dialog: &model::NotificationsDialog) {
    ui.set_notif_open(dialog.open);
    ui.set_notif_on_disconnect(dialog.form.on_disconnect);
    ui.set_notif_need_decision(dialog.form.need_decision);
    ui.set_notif_success_checks(dialog.form.success_checks);
    ui.set_notif_during_stream(dialog.form.during_stream);
    ui.set_notif_save_enabled(dialog.dirty);
}

/// «Сохранить»/«Сохранить и применить»: тост «Сохранено (локально)» и
/// возврат на 03. В registry нет `profiles.save` (есть `profiles.list`/
/// `apply`) — сохранение профиля ждёт контракта ядра (ТЗ R25).
fn wizard_save(shared: &mut pipe::Shared) {
    shared.wizard_open = false;
    shared.wizard_menu = None;
    shared.toast = "Сохранено (локально)".to_string();
}

/// Экран 24 «Настроить главную» (ТЗ R27): локальная раскладка — обработчики
/// меняют только `Shared::home24` и тост, намерений в очередь не кладут.
fn s24_preset(shared: &mut pipe::Shared, index: usize) {
    let fixture = fixtures::screen_24();
    let id = shared
        .home24
        .presets
        .get(index)
        .map(|preset| preset.id.clone());
    if let Some(id) = id {
        model::home24_apply_preset(&mut shared.home24, &fixture, &id);
    }
}

/// «Отменить»: перечитать сохранённое состояние (или пресет по умолчанию).
fn s24_cancel(shared: &mut pipe::Shared, path: &std::path::Path) {
    let fixture = fixtures::screen_24();
    model::home24_cancel(&mut shared.home24, &fixture, path);
}

/// «Сохранить»: атомарная запись файла и тост «Сохранено».
fn s24_save(shared: &mut pipe::Shared, path: &std::path::Path) {
    match model::home24_save(&mut shared.home24, path) {
        Ok(()) => shared.toast = shared.home24.toast.clone(),
        Err(error) => shared.toast = format!("Не удалось сохранить: {error}"),
    }
}

/// Данные экрана 01 из модели в свойства Slint (capture и опрос).
pub fn apply_screen_01(ui: &AppShell, data: &model::Screen01Data, group: &serde_json::Value) {
    ui.set_mode_idx(data.mode.index() as i32);
    ui.set_caption(data.caption.clone().into());
    let chips: Vec<crate::Chip01> = data
        .profiles
        .iter()
        .map(|chip| crate::Chip01 {
            name: chip.name.clone().into(),
            selected: chip.selected,
        })
        .collect();
    ui.set_profiles(slint::ModelRc::from(chips.as_slice()));
    ui.set_info_text(data.info_text.clone().into());
    ui.set_src_available(data.available as i32);
    ui.set_src_total(data.total as i32);
    ui.set_src_unchecked(data.unchecked as i32);
    ui.set_src_nopath(data.no_path as i32);
    let manual = data.mode == model::ModeKind::Manual;
    let paths: Vec<crate::Path01> = data
        .paths
        .iter()
        .enumerate()
        .map(|(index, path)| crate::Path01 {
            icon: path.icon.clone().into(),
            name: path.name.clone().into(),
            caption: path.caption.clone().into(),
            status: path.status.clone().into(),
            toggle: manual && (1..=3).contains(&index),
            on: manual && data.routes_enabled[index.saturating_sub(1)],
        })
        .collect();
    ui.set_paths(slint::ModelRc::from(paths.as_slice()));
    let services: Vec<crate::Service01> = data
        .services
        .iter()
        .map(|service| crate::Service01 {
            icon: service.icon.clone().into(),
            name: service.name.clone().into(),
            state: service.status_info.state.index(),
            status: service.status.clone().into(),
        })
        .collect();
    ui.set_services(slint::ModelRc::from(services.as_slice()));
    ui.set_reserve(data.reserve);
    ui.set_group_header(group["header"].as_str().unwrap_or_default().into());
    ui.set_group_icon(group["icon"].as_str().unwrap_or_default().into());
}

/// Данные экрана 02 из модели в свойства Slint (capture и опрос).
pub fn apply_screen_02(ui: &AppShell, data: &model::Screen02Data) {
    ui.set_s02_state(data.state_text.clone().into());
    ui.set_s02_uptime(data.uptime_text.clone().into());
    ui.set_s02_profile(data.profile_name.clone().into());
    ui.set_s02_core_ok(data.core_ok);
    ui.set_s02_mode(data.mode_text.clone().into());
    ui.set_s02_capture(data.capture.clone().into());
    ui.set_s02_vpn_node(data.vpn_node.clone().into());
    ui.set_s02_vpn_latency(data.vpn_latency.clone().into());
    let events: Vec<crate::Change02> = data
        .events
        .iter()
        .map(|event| crate::Change02 {
            title: event.title.clone().into(),
            caption: event.caption.clone().into(),
            right: event.right.clone().into(),
            right_ok: event.right_ok,
        })
        .collect();
    ui.set_s02_events(slint::ModelRc::from(events.as_slice()));
    ui.set_s02_stop_enabled(data.stop_enabled);
    ui.set_s02_restart_enabled(data.restart_enabled);
}

/// Данные экрана 03 из модели в свойства Slint (capture и опрос).
pub fn apply_screen_03(ui: &AppShell, data: &model::Screen03Data) {
    let templates: Vec<crate::Template03> = data
        .templates
        .iter()
        .map(|template| crate::Template03 {
            id: template.id.clone().into(),
            name: template.name.clone().into(),
            icon: template.icon.clone().into(),
            description: template.description.clone().into(),
            explain: template.explain.clone().into(),
            active: template.active,
            selected: template.selected,
        })
        .collect();
    ui.set_s03_templates(slint::ModelRc::from(templates.as_slice()));
    let own: Vec<crate::OwnProfile03> = data
        .own
        .iter()
        .map(|profile| crate::OwnProfile03 {
            name: profile.name.clone().into(),
            note: profile.note.clone().into(),
        })
        .collect();
    ui.set_s03_own(slint::ModelRc::from(own.as_slice()));
}

/// Данные шторки 37 «Сравнение профилей» из модели в свойства Slint
/// (capture и опрос).
pub fn apply_compare(ui: &AppShell, drawer: &model::CompareDrawer) {
    let items: Vec<crate::CompareItem> = drawer
        .items
        .iter()
        .map(|item| crate::CompareItem {
            name: item.name.clone().into(),
            description: item.description.clone().into(),
        })
        .collect();
    ui.set_compare_items(slint::ModelRc::from(items.as_slice()));
}

/// Данные шторки 29 «YouTube · почему через VPN?» из модели в свойства
/// Slint (capture и опрос).
pub fn apply_why(ui: &AppShell, drawer: &model::WhyDrawer) {
    ui.set_why_title(drawer.title.clone().into());
    ui.set_why_note(drawer.note.clone().into());
    ui.set_why_connection(
        model::WHY_CONNECTIONS[drawer.connection.min(model::WHY_CONNECTIONS.len() - 1)].into(),
    );
    let modes = model::why_save_modes(drawer.temp_rules);
    ui.set_why_save_mode(modes[drawer.save_mode.min(modes.len() - 1)].into());
    ui.set_why_last_check(drawer.last_check.clone().into());
    ui.set_why_submitting(drawer.submitting);
    ui.set_why_banner(drawer.banner.clone().into());
    ui.set_why_stale(drawer.stale);
}

/// Данные диалога 43 «Новое правило · предпросмотр» из модели в свойства
/// Slint (capture и опрос).
pub fn apply_rule_preview(ui: &AppShell, dialog: &model::RulePreviewDialog) {
    ui.set_rule_preview_open(dialog.open);
    ui.set_rule_preview_current(dialog.current.clone().into());
    ui.set_rule_preview_after(dialog.after.clone().into());
    ui.set_rule_preview_if_vpn_down(dialog.if_vpn_down.clone().into());
    ui.set_rule_preview_copy_name(dialog.copy_name.clone().into());
    ui.set_rule_preview_submitting(dialog.submitting);
    ui.set_rule_preview_banner(dialog.banner.clone().into());
}

/// Данные диалога 45 «Проверка резервной копии» из модели в свойства Slint
/// (capture и опрос); серверы-замены — из кэша/фикстуры.
pub fn apply_backup_check(ui: &AppShell, dialog: &model::BackupCheckDialog, servers: &[String]) {
    ui.set_bc_open(dialog.open);
    let (add, unchanged, note) = match &dialog.report {
        Some(report) => (
            report.profiles_add,
            report.profiles_unchanged,
            report.appearance_note.clone(),
        ),
        None => (0, 0, String::new()),
    };
    ui.set_bc_profiles_caption(
        format!("Добавить {add}, оставить {unchanged} без изменений").into(),
    );
    ui.set_bc_appearance_note(note.into());
    ui.set_bc_missing(
        dialog
            .report
            .as_ref()
            .and_then(|report| report.missing_server.as_ref())
            .is_some(),
    );
    ui.set_bc_missing_caption(model::backup_missing_caption(dialog).into());
    ui.set_bc_blocked(
        dialog
            .report
            .as_ref()
            .map(|report| !report.blocked_links.is_empty())
            .unwrap_or(false),
    );
    ui.set_bc_ready(model::backup_ready(dialog));
    ui.set_bc_block_note(model::backup_block_note(dialog).into());
    ui.set_bc_submitting(dialog.submitting);
    ui.set_bc_analyzing(dialog.analyzing);
    ui.set_bc_banner(dialog.banner.clone().into());
    ui.set_bc_picker_open(dialog.picker_open);
    let servers: Vec<slint::SharedString> =
        servers.iter().map(|name| name.as_str().into()).collect();
    ui.set_bc_servers(servers.as_slice().into());
}

/// Данные диалога 46 «Обновление ядра» из модели в свойства Slint
/// (capture и опрос); `pipe_connected`/`update_lost` — заморозка связи
/// (подпись «Нет связи с ядром. Ожидаем ответ…» вместо названия стадии).
pub fn apply_update_dialog(
    ui: &AppShell,
    dialog: &model::UpdateDialog,
    pipe_connected: bool,
    update_lost: bool,
) {
    ui.set_ud_open(dialog.open);
    ui.set_ud_error(dialog.error.clone().unwrap_or_default().into());
    let frozen = update_lost || !pipe_connected;
    ui.set_ud_headline(dialog.progress.headline.clone().into());
    ui.set_ud_stage_caption(
        match dialog.progress.stage_total {
            Some(total) => format!("Этап {} из {total}", dialog.progress.stage_index),
            None => String::new(),
        }
        .into(),
    );
    ui.set_ud_stage_title(
        if frozen {
            model::UPDATE_LOST_CAPTION
        } else {
            &dialog.progress.stage_title
        }
        .into(),
    );
    ui.set_ud_session_note(dialog.progress.session_note.clone().into());
    ui.set_ud_percent(
        dialog
            .progress
            .percent
            .map(|percent| percent as f32)
            .unwrap_or(-1.0),
    );
    ui.set_ud_indeterminate(dialog.progress.stage_total.is_none());
    ui.set_ud_can_collapse(dialog.error.is_none());
}

/// Данные диалога 30 «Переход на игровой профиль» из модели в свойства
/// Slint (capture и опрос).
pub fn apply_profile_switch(ui: &AppShell, dialog: &model::ProfileSwitchDialog) {
    let titles: Vec<slint::SharedString> = dialog
        .changes
        .iter()
        .map(|(title, _)| title.clone().into())
        .collect();
    let values: Vec<slint::SharedString> = dialog
        .changes
        .iter()
        .map(|(_, value)| value.clone().into())
        .collect();
    ui.set_pswitch_open(dialog.open);
    ui.set_pswitch_title(dialog.target_title.clone().into());
    ui.set_pswitch_change_titles(slint::ModelRc::from(titles.as_slice()));
    ui.set_pswitch_change_values(slint::ModelRc::from(values.as_slice()));
    ui.set_pswitch_submitting(dialog.submitting);
    ui.set_pswitch_banner(dialog.banner.clone().into());
    ui.set_pswitch_stale(dialog.stale);
}

/// Данные диалога 31 «Профиль ожидает применения» из модели в свойства
/// Slint (capture и опрос).
pub fn apply_pending_profile(ui: &AppShell, dialog: &model::PendingProfileDialog) {
    ui.set_pending_open(model::pending_visible(dialog));
    ui.set_pending_current(dialog.current_name.clone().into());
    ui.set_pending_next(dialog.pending_name.clone().into());
    ui.set_pending_restarting(dialog.restarting);
    ui.set_pending_banner(dialog.banner.clone().into());
}

/// Данные мастера 19–22 из черновика в свойства Slint (capture и опрос).
pub fn apply_wizard(ui: &AppShell, draft: &model::WizardDraft, menu: Option<usize>) {
    ui.set_wz_step(draft.step.index() as i32);
    let templates: Vec<crate::WizardTemplateItem> = model::WIZARD_TEMPLATES
        .iter()
        .map(|template| crate::WizardTemplateItem {
            id: template.id.into(),
            name: template.name.into(),
            icon: template.icon.into(),
            description: template.description.into(),
            selected: template.id == draft.template,
        })
        .collect();
    ui.set_wz_row1(slint::ModelRc::from(&templates[..3]));
    ui.set_wz_row2(slint::ModelRc::from(&templates[3..]));
    let mut services: Vec<crate::WizardServiceItem> = model::WIZARD_SERVICES
        .iter()
        .map(|service| crate::WizardServiceItem {
            name: service.name.into(),
            subtitle: service.subtitle.into(),
            action: draft.service_action(service.name).into(),
        })
        .collect();
    for exception in &draft.exceptions {
        services.push(crate::WizardServiceItem {
            name: exception.target.clone().into(),
            subtitle: "Моё правило".into(),
            action: exception.action.clone().into(),
        });
    }
    ui.set_wz_services(slint::ModelRc::from(services.as_slice()));
    ui.set_wz_fallback(draft.fallback as i32);
    ui.set_wz_name(draft.name.clone().into());
    ui.set_wz_pin(draft.pin_home);
    ui.set_wz_tray(draft.tray_menu);
    ui.set_wz_start(draft.use_at_start);
    ui.set_wz_summary(draft.summary_text().into());
    ui.set_wz_preview(draft.preview_text().into());
    // P6-fix D6c: подпись «Значок и цвет» — от выбранного шаблона.
    ui.set_wz_icon_label(model::icon_label_for(&draft.template).into());
    let menu_open = menu.is_some();
    ui.set_wz_menu_open(menu_open);
    ui.set_wz_menu_index(menu.map_or(-1, |index| index as i32));
    if let Some(index) = menu {
        let title = if index < model::WIZARD_SERVICES.len() {
            model::WIZARD_SERVICES[index].name
        } else {
            draft
                .exceptions
                .get(index - model::WIZARD_SERVICES.len())
                .map(|exception| exception.target.as_str())
                .unwrap_or_default()
        };
        ui.set_wz_menu_title(title.into());
    }
    let actions: Vec<slint::SharedString> = model::WIZARD_ACTIONS
        .iter()
        .map(|action| (*action).into())
        .collect();
    ui.set_wz_menu_actions(actions.as_slice().into());
}

/// Данные экрана 23 из модели в свойства Slint (capture и опрос).
pub fn apply_screen_23(ui: &AppShell, data: &model::Screen23Data, menu: Option<usize>) {
    let rules: Vec<crate::Rule23Item> = data
        .rules
        .iter()
        .enumerate()
        .map(|(index, rule)| crate::Rule23Item {
            num_text: format!("{:02}", rule.num).into(),
            name: rule.name.clone().into(),
            subtitle: rule.subtitle.clone().into(),
            action: rule.action.clone().into(),
            selected: index == data.selected,
        })
        .collect();
    ui.set_s23_rules(slint::ModelRc::from(rules.as_slice()));
    let paths: Vec<slint::SharedString> = data
        .rules
        .get(data.selected)
        .map(|rule| rule.paths.iter().map(|path| path.clone().into()).collect())
        .unwrap_or_default();
    ui.set_s23_paths(slint::ModelRc::from(paths.as_slice()));
    ui.set_s23_title(model::rule_panel_title(&data.rules, data.selected).into());
    let selected = data.rules.get(data.selected);
    ui.set_s23_fail(
        selected
            .map(|rule| rule.fail_threshold.to_string())
            .unwrap_or_default()
            .into(),
    );
    ui.set_s23_pause(
        selected
            .map(|rule| format!("{} с", rule.retry_pause_sec))
            .unwrap_or_default()
            .into(),
    );
    ui.set_s23_return(selected.is_some_and(|rule| rule.return_on_recovery));
    let issue = model::validate_rules(&data.rules)
        .first()
        .map(model::rule_issue_banner)
        .unwrap_or_default();
    ui.set_s23_issue(issue.into());
    let menu_open = menu.is_some();
    ui.set_s23_menu_open(menu_open);
    if let Some(index) = menu {
        let title = data
            .rules
            .get(index)
            .map(model::rule_label)
            .unwrap_or_default();
        ui.set_s23_menu_title(title.into());
    }
    let actions: Vec<slint::SharedString> = model::RULE_ACTIONS
        .iter()
        .map(|action| (*action).into())
        .collect();
    ui.set_s23_menu_actions(actions.as_slice().into());
}

/// Данные экрана 24 из модели в свойства Slint (capture и опрос).
pub fn apply_screen_24(ui: &AppShell, data: &model::Screen24Data) {
    let tiles: Vec<crate::HomeTile24Item> = data
        .tiles
        .iter()
        .map(|tile| crate::HomeTile24Item {
            title: tile.title.clone().into(),
            caption: tile.caption.clone().into(),
            selected: tile.selected,
            scheme: tile.kind == "scheme",
        })
        .collect();
    ui.set_s24_tiles(slint::ModelRc::from(tiles.as_slice()));
    let library: Vec<crate::HomeLibrary24Item> = data
        .library
        .iter()
        .map(|row| crate::HomeLibrary24Item {
            title: row.title.clone().into(),
            added: row.added,
        })
        .collect();
    ui.set_s24_library(slint::ModelRc::from(library.as_slice()));
    let presets: Vec<slint::SharedString> = data
        .presets
        .iter()
        .map(|preset| preset.title.clone().into())
        .collect();
    ui.set_s24_presets(presets.as_slice().into());
    ui.set_s24_preset_label(model::home24_preset_title(data, &data.preset).into());
    ui.set_s24_preset_open(data.preset_open);
    ui.set_s24_banner(data.banner.clone().into());
    ui.set_s24_save_enabled(data.dirty);
    ui.set_s24_preview_open(data.preview_open);
    let preview: Vec<slint::SharedString> = data
        .tiles
        .iter()
        .map(|tile| tile.title.clone().into())
        .collect();
    ui.set_s24_preview_tiles(preview.as_slice().into());
}

/// Данные экрана 25 из модели в свойства Slint (capture и опрос): сводки,
/// ломаные графика, «По маршрутам», заметка и выделение строки.
pub fn apply_screen_25(
    ui: &AppShell,
    data: &model::TrafficViewData,
    view_idx: usize,
    path_selected: Option<usize>,
) {
    ui.set_s25_view_idx(view_idx as i32);
    let titles: Vec<slint::SharedString> = model::VIEW_TITLES
        .iter()
        .map(|title| (*title).into())
        .collect();
    ui.set_s25_view_titles(titles.as_slice().into());
    ui.set_s25_rx(data.summary_rx.clone().into());
    ui.set_s25_tx(data.summary_tx.clone().into());
    ui.set_s25_count(data.flows_count.clone().into());
    ui.set_s25_rx_path(data.rx_commands.clone().into());
    ui.set_s25_tx_path(data.tx_commands.clone().into());
    let rows: Vec<crate::PathRow25> = data
        .by_path
        .iter()
        .map(|row| crate::PathRow25 {
            name: row.name.clone().into(),
            count: row.count.clone().into(),
            mbps: row.mbps.clone().into(),
        })
        .collect();
    ui.set_s25_by_path(slint::ModelRc::from(rows.as_slice()));
    ui.set_s25_path_selected(path_selected.map_or(-1, |idx| idx as i32));
    ui.set_s25_note(data.note.clone().into());
    ui.set_s25_no_data(data.no_data);
}

/// Данные экрана 26 из модели в свойства Slint (capture и опрос): строки
/// таблицы, суммы «Итого», число потоков, заметка и подробности выбранной
/// строки.
pub fn apply_screen_26(ui: &AppShell, data: &model::Screen26Data, view_idx: usize) {
    ui.set_s26_view_idx(view_idx as i32);
    let titles: Vec<slint::SharedString> = model::VIEW_TITLES
        .iter()
        .map(|title| (*title).into())
        .collect();
    ui.set_s26_view_titles(titles.as_slice().into());
    ui.set_s26_snapshot_time(data.snapshot.clone().into());
    let rows: Vec<crate::FlowRow26> = data
        .rows
        .iter()
        .map(|row| crate::FlowRow26 {
            target: row.target.clone().into(),
            path: row.path.into(),
            rx: row.rx.clone().into(),
            tx: row.tx.clone().into(),
        })
        .collect();
    ui.set_s26_rows(slint::ModelRc::from(rows.as_slice()));
    ui.set_s26_total_rx(data.total_rx.clone().into());
    ui.set_s26_total_tx(data.total_tx.clone().into());
    ui.set_s26_count(data.count.clone().into());
    ui.set_s26_note(data.note.clone().into());
    ui.set_s26_selected(data.selected);
    ui.set_s26_empty(data.empty);
    let selected = data
        .rows
        .get(usize::try_from(data.selected).unwrap_or(usize::MAX));
    let (sel_target, sel_path, sel_rx, sel_tx) = match selected {
        Some(row) => (
            row.target.clone(),
            row.path.to_string(),
            row.rx.clone(),
            row.tx.clone(),
        ),
        None => (String::new(), String::new(), String::new(), String::new()),
    };
    ui.set_s26_sel_target(sel_target.into());
    ui.set_s26_sel_path(sel_path.into());
    ui.set_s26_sel_rx(sel_rx.into());
    ui.set_s26_sel_tx(sel_tx.into());
}

/// Данные экрана 27 из модели в свойства Slint (capture и опрос): шаги
/// со статусами, выбор и переключатель вида.
pub fn apply_screen_27(ui: &AppShell, data: &model::ExplainViewData, view_idx: usize) {
    ui.set_s27_view_idx(view_idx as i32);
    let titles: Vec<slint::SharedString> = model::VIEW_TITLES
        .iter()
        .map(|title| (*title).into())
        .collect();
    ui.set_s27_view_titles(titles.as_slice().into());
    ui.set_s27_target(data.target.clone().into());
    ui.set_s27_subtitle(data.subtitle.clone().into());
    ui.set_s27_note(data.note.clone().into());
    ui.set_s27_checked_at(data.checked_at.clone().into());
    ui.set_s27_source_label(data.source_label.clone().into());
    ui.set_s27_empty(data.empty);
    ui.set_s27_selected(data.selected);
    let rows: Vec<crate::ExplainStep27> = data
        .steps
        .iter()
        .enumerate()
        .map(|(index, step)| crate::ExplainStep27 {
            num: format!("{:02}", step.index).into(),
            title: step.title.clone().into(),
            detail: step.detail.clone().into(),
            status: step.status.label().into(),
            warn: step.status.tone() == 1,
            selected: index as i32 == data.selected,
            explain: step.explain.clone().into(),
        })
        .collect();
    ui.set_s27_steps(slint::ModelRc::from(rows.as_slice()));
}

/// Данные экрана 28 из модели в свойства Slint (capture и опрос).
pub fn apply_screen_28(ui: &AppShell, data: &model::Screen28Data) {
    let rows: Vec<crate::ScenarioRow> = data
        .items
        .iter()
        .map(|item| crate::ScenarioRow {
            title: item.title.clone().into(),
            caption: item.caption.clone().into(),
            enabled: item.enabled,
            selected: item.selected,
        })
        .collect();
    ui.set_s28_rows(slint::ModelRc::from(rows.as_slice()));
    let selected = data.items.get(data.selected);
    ui.set_s28_title(
        selected
            .map(|item| item.title.clone())
            .unwrap_or_default()
            .into(),
    );
    ui.set_s28_trigger(
        selected
            .map(|item| item.trigger.clone())
            .unwrap_or_default()
            .into(),
    );
    ui.set_s28_action(
        selected
            .map(|item| item.action.clone())
            .unwrap_or_default()
            .into(),
    );
    ui.set_s28_profile(
        selected
            .map(|item| item.profile.clone())
            .unwrap_or_default()
            .into(),
    );
    ui.set_s28_return(selected.is_some_and(|item| item.return_prev));
    ui.set_s28_banner(data.banner.clone().into());
}

/// Данные диалога 44 из модели в свойства Slint (capture и опрос).
pub fn apply_create_scenario(ui: &AppShell, form: &model::NewScenarioForm) {
    ui.set_cs_open(form.open);
    ui.set_cs_event(form.event_kind.clone().into());
    ui.set_cs_value(model::new_scenario_value(form).into());
    ui.set_cs_value_label(model::new_scenario_value_label(&form.event_kind).into());
    ui.set_cs_program(matches!(
        form.event_kind.as_str(),
        "Запуск программы" | "Закрытие программы"
    ));
    ui.set_cs_profile(form.profile.clone().into());
    ui.set_cs_action(form.action.clone().into());
    ui.set_cs_return(form.return_prev);
    ui.set_cs_error(form.error.clone().into());
    ui.set_cs_picker_open(form.picker_open);
    let programs: Vec<slint::SharedString> = model::NEW_SCENARIO_PROGRAMS
        .iter()
        .map(|program| (*program).into())
        .collect();
    ui.set_cs_programs(programs.as_slice().into());
}

/// Тексты экрана 33 (ТЗ R29) из фикстуры в свойства Slint (capture и старт).
pub fn apply_welcome_texts(ui: &AppShell) {
    let fixture = fixtures::screen_33();
    let text = |key: &str| fixture[key].as_str().unwrap_or_default().to_string();
    ui.set_welcome_title(text("title").into());
    ui.set_welcome_subtitle(text("subtitle").into());
    ui.set_welcome_core_title(text("core_title").into());
    ui.set_welcome_core_caption(text("core_caption").into());
    ui.set_welcome_core_done(text("core_done").into());
    ui.set_welcome_profile_title(text("profile_title").into());
    ui.set_welcome_autostart_title(text("autostart_title").into());
    ui.set_welcome_change(text("change").into());
    ui.set_welcome_later(text("later").into());
    ui.set_welcome_open(text("open").into());
    let profiles: Vec<slint::SharedString> = model::welcome_profiles()
        .into_iter()
        .map(Into::into)
        .collect();
    ui.set_welcome_profiles(profiles.as_slice().into());
}

/// Данные модалки «Разрешить VPN один раз?» из модели в свойства Slint
/// (capture и опрос): видимость, отсчёт, кнопки по `allowed`, отправка.
pub fn apply_vpn_prompt(ui: &AppShell, view: &model::VpnPromptView) {
    ui.set_vpn_visible(view.open);
    ui.set_vpn_remaining(view.remaining.clone().into());
    ui.set_vpn_allow_visible(view.allow);
    ui.set_vpn_change_visible(view.change);
    ui.set_vpn_skip_visible(view.skip);
    ui.set_vpn_sending(view.sending);
}

/// «Пропустить»/Esc модалки «Разрешить VPN один раз?» (ТЗ R32): Ignore
/// разрешён — намерение, окно закрыто, тост «Решение пропущено»; пустой
/// `allowed` — закрытие без отправки с тостом; иначе закрытие с баннером.
pub fn vpn_skip(shared: &mut pipe::Shared) {
    match model::vpn_prompt_skip(&mut shared.vpn_prompt) {
        model::VpnSkip::Send => {
            let token = shared.vpn_prompt.token.clone();
            let rev = shared.vpn_prompt.config_rev;
            shared.queue.push_back(QueuedIntent::RespondAction {
                action: model::VpnAction::Ignore,
                token,
                expected_config_rev: rev,
            });
            shared.toast = model::VPN_SKIPPED_TOAST.to_string();
        }
        model::VpnSkip::Close => {
            shared.toast = model::VPN_SKIPPED_TOAST.to_string();
        }
        model::VpnSkip::Banner => {
            shared.vpn_banner = model::VPN_SKIPPED_BANNER.to_string();
        }
    }
}

/// «Диагностика» в модалке потери связи (ТЗ R31): закрыть модалку, перейти
/// в раздел Диагностика → вкладка «Проверки»; если связи нет — тост
/// «Ядро недоступно».
pub fn link_lost_diagnostics(shared: &mut pipe::Shared) {
    shared.link_lost.open = false;
    shared.link_lost.retrying = false;
    shared.nav.set_section(3);
    shared.nav.set_tab(0);
    let lost = !shared.pipe_connected
        || shared
            .snapshot
            .as_ref()
            .is_none_or(|value| value["link"].as_str() != Some("connected"));
    if lost {
        shared.toast = "Ядро недоступно".to_string();
    }
}

/// Данные экрана 04 из модели в свойства Slint (capture и опрос).
pub fn apply_screen_04(ui: &AppShell, data: &model::Screen04Data) {
    ui.set_s04_chose(data.chose as i32);
    ui.set_s04_fallback(data.fallback_try);
    ui.set_s04_ask(data.ask_before);
    ui.set_s04_checks_label(data.checks_label.clone().into());
    ui.set_s04_unknown_label(data.unknown_label.clone().into());
    ui.set_s04_save_enabled(data.save_enabled);
    ui.set_s04_reset_enabled(data.reset_enabled);
    ui.set_s04_stale(data.stale);
}

/// Данные экрана 05 из модели в свойства Slint (capture и опрос).
pub fn apply_screen_05(ui: &AppShell, data: &model::Screen05Data) {
    let titles: Vec<slint::SharedString> = data
        .visible
        .iter()
        .map(|row| row.title.clone().into())
        .collect();
    ui.set_s05_visible_titles(slint::ModelRc::from(titles.as_slice()));
    let subtitles: Vec<slint::SharedString> = data
        .visible
        .iter()
        .map(|row| row.subtitle.clone().into())
        .collect();
    ui.set_s05_visible_subtitles(slint::ModelRc::from(subtitles.as_slice()));
    let actions: Vec<slint::SharedString> =
        data.visible.iter().map(|row| row.action().into()).collect();
    ui.set_s05_visible_actions(slint::ModelRc::from(actions.as_slice()));
    ui.set_s05_selected(data.selected as i32);
    ui.set_s05_selected_title(data.selected_title.clone().into());
    ui.set_s05_selected_address(data.selected_address.clone().into());
    ui.set_s05_show_on_scheme(data.show_on_scheme);
}

/// Данные экрана 06 из модели в свойства Slint (capture и опрос);
/// `note_error` — заметка экрана красным (ошибка, а не справка).
pub fn apply_screen_06(ui: &AppShell, data: &model::Screen06Data, note_error: bool) {
    let names: Vec<slint::SharedString> = data
        .nodes
        .iter()
        .map(|node| node.name.clone().into())
        .collect();
    ui.set_s06_names(slint::ModelRc::from(names.as_slice()));
    let subtitles: Vec<slint::SharedString> = data
        .nodes
        .iter()
        .map(|node| node.subtitle.clone().into())
        .collect();
    ui.set_s06_subtitles(slint::ModelRc::from(subtitles.as_slice()));
    // Правый слот (§3.4): первая ping-строка — основной узел (точка +
    // акцент), остальные ping — чип; не проверен без TCP — «Проверить»,
    // не проверен с TCP — чип «TCP N мс»; недоступен — «Повторить».
    let mut kinds: Vec<i32> = Vec::new();
    let mut texts: Vec<slint::SharedString> = Vec::new();
    let mut first_ping = true;
    for node in &data.nodes {
        match node.status {
            model::NodeStatus::Ping(ms) => {
                kinds.push(if first_ping { 0 } else { 1 });
                first_ping = false;
                texts.push(format!("{ms} мс").into());
            }
            model::NodeStatus::Unchecked => match node.tcp_ok_ms {
                Some(ms) => {
                    kinds.push(1);
                    texts.push(format!("TCP {ms} мс").into());
                }
                None => {
                    kinds.push(2);
                    texts.push("Проверить".into());
                }
            },
            model::NodeStatus::Unavailable => {
                kinds.push(3);
                texts.push("Повторить".into());
            }
        }
    }
    ui.set_s06_right_kind(slint::ModelRc::from(kinds.as_slice()));
    ui.set_s06_right_text(slint::ModelRc::from(texts.as_slice()));
    ui.set_s06_auto(data.auto_select);
    ui.set_s06_counter(format!("{} / {}", data.ready_count, data.total_count).into());
    // Проверка узлов и плашка перезапуска (§3.4).
    ui.set_s06_check_busy(data.check_busy);
    ui.set_s06_check_progress(data.check_progress.clone().into());
    ui.set_s06_check_note(data.check_note.clone().into());
    ui.set_s06_check_note_error(note_error);
    ui.set_s06_restart_visible(!data.restart_reason.is_empty());
    ui.set_s06_restart_reason(data.restart_reason.clone().into());
    // Блок подписки (ТЗ §3.3): нет записи — блок скрыт.
    match &data.subscription {
        Some(sub) => {
            ui.set_s06_sub_visible(true);
            ui.set_s06_sub_name(if sub.name.trim().is_empty() {
                sub.host.clone().into()
            } else {
                sub.name.clone().into()
            });
            ui.set_s06_sub_status(sub.last_ok_label.clone().into());
            ui.set_s06_sub_next(sub.next_label.clone().into());
            ui.set_s06_sub_interval_text(format!("{} ч", sub.interval_hours).into());
            ui.set_s06_sub_enabled(sub.enabled);
            ui.set_s06_sub_busy(sub.busy);
        }
        None => {
            ui.set_s06_sub_visible(false);
        }
    }
}

/// Данные модалки 32 «Добавить сервер» из модели в свойства Slint (capture
/// и опрос): каталог источников, поле-выбор, маскируемый адрес (значение
/// в журнал не попадает), название, ошибка и фокус; предпросмотр импорта
/// (ТЗ P0-h): сводка, записи, предупреждения и блокировка кнопок.
pub fn apply_screen32(ui: &AppShell, data: &model::Screen32Data) {
    let sources: Vec<slint::SharedString> = model::SCREEN32_SOURCES
        .iter()
        .map(|source| (*source).into())
        .collect();
    ui.set_s32_sources(sources.as_slice().into());
    ui.set_s32_open(data.open);
    ui.set_s32_source(data.source.clone().into());
    ui.set_s32_address(data.address.clone().into());
    ui.set_s32_name(data.name.clone().into());
    ui.set_s32_error(data.error.clone().into());
    ui.set_s32_list_open(data.list_open);
    ui.set_s32_focused_field(data.focus as i32);
    ui.set_s32_preview_note(model::screen32_preview_note(data).into());
    let entries: Vec<slint::SharedString> = model::screen32_preview_entries(data)
        .iter()
        .map(|entry| entry.as_str().into())
        .collect();
    ui.set_s32_preview_entries(slint::ModelRc::from(entries.as_slice()));
    let warnings: Vec<slint::SharedString> = model::screen32_preview_warnings(data)
        .iter()
        .map(|warning| warning.as_str().into())
        .collect();
    ui.set_s32_preview_warnings(slint::ModelRc::from(warnings.as_slice()));
    ui.set_s32_busy(data.checking || data.committing);
    ui.set_s32_commit_enabled(
        !data.committing
            && data
                .preview
                .as_ref()
                .map(model::import_commit_enabled)
                .unwrap_or(false),
    );
}

/// Данные экрана 07 из модели в свойства Slint (capture и опрос).
pub fn apply_screen_07(ui: &AppShell, data: &model::Screen07Data) {
    let names: Vec<slint::SharedString> = data
        .modules
        .iter()
        .map(|module| module.name.clone().into())
        .collect();
    ui.set_s07_names(slint::ModelRc::from(names.as_slice()));
    let subtitles: Vec<slint::SharedString> = data
        .modules
        .iter()
        .map(|module| module.subtitle.clone().into())
        .collect();
    ui.set_s07_subtitles(slint::ModelRc::from(subtitles.as_slice()));
    let status_text: Vec<slint::SharedString> = data
        .modules
        .iter()
        .map(|module| model::module_status_text(module.status).into())
        .collect();
    ui.set_s07_status_text(slint::ModelRc::from(status_text.as_slice()));
    let accent: Vec<bool> = data
        .modules
        .iter()
        .map(|module| module.status == model::ModuleStatus::Running)
        .collect();
    ui.set_s07_status_accent(slint::ModelRc::from(accent.as_slice()));
    let selected: Vec<bool> = data.modules.iter().map(|module| module.selected).collect();
    ui.set_s07_selected(slint::ModelRc::from(selected.as_slice()));
    let detail = data.modules.get(data.selected);
    ui.set_s07_detail_name(
        detail
            .map(|module| module.name.clone())
            .unwrap_or_default()
            .into(),
    );
    ui.set_s07_detail_state(
        detail
            .map(|module| module.detail_state.clone())
            .unwrap_or_default()
            .into(),
    );
    ui.set_s07_detail_dependents(
        detail
            .map(|module| module.detail_dependents.clone())
            .unwrap_or_default()
            .into(),
    );
    ui.set_s07_detail_control(
        detail
            .map(|module| module.detail_control.clone())
            .unwrap_or_default()
            .into(),
    );
}

/// Данные экрана 08 из модели в свойства Slint (capture и опрос).
pub fn apply_screen_08(ui: &AppShell, data: &model::Screen08Data) {
    let names: Vec<slint::SharedString> = data
        .packages
        .iter()
        .map(|package| package.name.clone().into())
        .collect();
    ui.set_s08_names(slint::ModelRc::from(names.as_slice()));
    let subtitles: Vec<slint::SharedString> = data
        .packages
        .iter()
        .map(|package| package.subtitle.clone().into())
        .collect();
    ui.set_s08_subtitles(slint::ModelRc::from(subtitles.as_slice()));
    let status_text: Vec<slint::SharedString> = data
        .packages
        .iter()
        .map(|package| model::install_state_text(package.state).into())
        .collect();
    ui.set_s08_status_text(slint::ModelRc::from(status_text.as_slice()));
    let accent: Vec<bool> = data
        .packages
        .iter()
        .map(|package| package.state == model::InstallState::Current)
        .collect();
    ui.set_s08_status_accent(slint::ModelRc::from(accent.as_slice()));
    let toggle_row: Vec<bool> = data
        .packages
        .iter()
        .map(|package| model::package_selectable(package.kind))
        .collect();
    ui.set_s08_toggle_row(slint::ModelRc::from(toggle_row.as_slice()));
    ui.set_s08_selected(slint::ModelRc::from(data.selected.as_slice()));
    // Правая панель: выбранные пакеты и счётчик («Всё актуально» при нуле).
    let targets = model::screen_08_targets(&data.packages, &data.selected);
    let target_names: Vec<slint::SharedString> = targets
        .iter()
        .map(|package| {
            if package.short.is_empty() {
                package.name.clone()
            } else {
                package.short.clone()
            }
            .into()
        })
        .collect();
    ui.set_s08_target_names(slint::ModelRc::from(target_names.as_slice()));
    let target_subtitles: Vec<slint::SharedString> = targets
        .iter()
        .map(|package| format!("{} · Windows x64", model::package_kind_label(package.kind)).into())
        .collect();
    ui.set_s08_target_subtitles(slint::ModelRc::from(target_subtitles.as_slice()));
    ui.set_s08_target_empty(targets.is_empty());
    let count = if targets.is_empty() {
        "Всё актуально".to_string()
    } else {
        model::packages_count_label(data.target_count)
    };
    ui.set_s08_target_count(count.into());
    ui.set_s08_note(
        fixtures::screen_08()["note"]
            .as_str()
            .unwrap_or_default()
            .into(),
    );
    ui.set_s08_install_enabled(!targets.is_empty());
}

/// Данные экрана 09 из модели в свойства Slint (capture и опрос).
pub fn apply_screen_09(
    ui: &AppShell,
    data: &model::Screen09Data,
    hidden: usize,
    check_all: bool,
    expanded: bool,
) {
    let rows: Vec<crate::CheckRow09> = data
        .rows
        .iter()
        .map(|row| crate::CheckRow09 {
            name: row.name.clone().into(),
            detail: row.detail.clone().into(),
            status: match row.status {
                model::CheckStatus::Available => 0,
                model::CheckStatus::NeedsCheck => 1,
                model::CheckStatus::Checking => 2,
            },
        })
        .collect();
    ui.set_s09_rows(slint::ModelRc::from(rows.as_slice()));
    ui.set_s09_available(model::available_label(data.available, data.total).into());
    ui.set_s09_need_check(model::services_count_label(data.need_check as usize).into());
    ui.set_s09_last_at(data.last_at.clone().into());
    ui.set_s09_more(model::more_results_label(hidden).into());
    ui.set_s09_check_all_text(
        if check_all {
            "Проверка всех…"
        } else {
            "Проверить всё"
        }
        .into(),
    );
    ui.set_s09_check_all_blocked(check_all);
    ui.set_s09_show_hidden_text(
        if expanded {
            "Скрыть"
        } else {
            "Показать"
        }
        .into(),
    );
}

/// Данные экрана 10 из модели в свойства Slint (capture и опрос).
pub fn apply_screen_10(
    ui: &AppShell,
    data: &model::Screen10Data,
    source_label: &str,
    level_label: &str,
) {
    let rows: Vec<crate::EventRow10> = data
        .rows
        .iter()
        .map(|row| crate::EventRow10 {
            time: row.time.clone().into(),
            source: row.source.label().into(),
            level: match row.level {
                model::EventLevel10::Info => 0,
                model::EventLevel10::Warning => 1,
                model::EventLevel10::Error => 2,
            },
            event: row.event.clone().into(),
            result: row.result.clone().into(),
        })
        .collect();
    ui.set_s10_rows(slint::ModelRc::from(rows.as_slice()));
    ui.set_s10_buffer_label(model::buffer_label(data.buffer_len).into());
    ui.set_s10_source_label(source_label.into());
    ui.set_s10_level_label(level_label.into());
    ui.set_s10_paused(data.paused);
}

/// Данные экрана 11 из модели в свойства Slint (capture и опрос).
pub fn apply_screen_11(
    ui: &AppShell,
    rows: &[model::Node11],
    selected: Option<&model::Selected11>,
) {
    let rows: Vec<crate::TreeNode11> = rows
        .iter()
        .map(|row| crate::TreeNode11 {
            path: row.path.clone().into(),
            title: row.title.clone().into(),
            subtitle: row.subtitle.clone().into(),
            depth: row.depth as i32,
            kind: row.kind as i32,
            expanded: row.expanded,
            right_kind: row.right_kind as i32,
            right_accent: row.right_accent,
            right_text: row.right_text.clone().into(),
        })
        .collect();
    ui.set_s11_rows(slint::ModelRc::from(rows.as_slice()));
    match selected {
        Some(selected) => {
            ui.set_s11_selected(true);
            ui.set_s11_path(selected.path.clone().into());
            ui.set_s11_type(selected.type_label.clone().into());
            ui.set_s11_value(selected.value.clone().into());
        }
        None => {
            ui.set_s11_selected(false);
            ui.set_s11_path(String::new().into());
            ui.set_s11_type(String::new().into());
            ui.set_s11_value(String::new().into());
        }
    }
}

/// Данные экрана 12 из модели в свойства Slint (capture и опрос): строки
/// T01–T04 и сводные T05–T19 раздельно, каталог и заметка из фикстуры.
pub fn apply_screen_12(ui: &AppShell, rows: &[model::TestRow12], expanded: bool) {
    let to_slint = |rows: &[model::TestRow12]| -> Vec<crate::TestRow12> {
        rows.iter()
            .map(|row| crate::TestRow12 {
                code: row.code.clone().into(),
                title: row.title.clone().into(),
                state: match row.state {
                    model::TestState12::Passed => 0,
                    model::TestState12::Blocked => 1,
                    model::TestState12::Pending => 2,
                    model::TestState12::Idle => 3,
                },
                selected: row.selected,
            })
            .collect()
    };
    let head: Vec<model::TestRow12> = rows.iter().take(4).cloned().collect();
    let extra: Vec<model::TestRow12> = rows.iter().skip(4).cloned().collect();
    let fixture = fixtures::screen_12();
    ui.set_s12_rows(slint::ModelRc::from(to_slint(&head).as_slice()));
    ui.set_s12_extra(slint::ModelRc::from(to_slint(&extra).as_slice()));
    ui.set_s12_expanded(expanded);
    ui.set_s12_run_enabled(model::screen_12_selected_count(rows) > 0);
    ui.set_s12_catalog(fixture["catalog"].as_str().unwrap_or_default().into());
    ui.set_s12_note(fixture["note"].as_str().unwrap_or_default().into());
}

/// Данные экрана 13 из модели в свойства Slint (capture и опрос).
pub fn apply_screen_13(ui: &AppShell, data: &model::Screen13Data) {
    let rows: Vec<crate::MethodRow13> = data
        .rows
        .iter()
        .map(|row| crate::MethodRow13 {
            method: row.method.clone().into(),
            family: row.family.clone().into(),
            action: row.action.clone().into(),
            state: row.state.clone().into(),
        })
        .collect();
    ui.set_s13_rows(slint::ModelRc::from(rows.as_slice()));
    ui.set_s13_protocol(data.protocol.clone().into());
    ui.set_s13_incompatible(data.incompatible);
}

/// Данные экрана 15 из модели в свойства Slint (capture и опрос).
pub fn apply_screen_15(ui: &AppShell, data: &model::Screen15Data) {
    ui.set_s15_capture(data.capture as i32);
    ui.set_s15_core_dir(data.core_dir.clone().into());
    ui.set_s15_apply_enabled(data.apply_enabled);
    ui.set_s15_reset_enabled(data.reset_enabled);
    ui.set_s15_stale(data.stale);
}

/// Данные экрана 16 из модели в свойства Slint (capture и опрос).
pub fn apply_screen_16(ui: &AppShell, data: &model::Screen16Data) {
    ui.set_s16_appearance(data.appearance);
    ui.set_s16_profiles(data.profiles);
    ui.set_s16_scenarios(data.scenarios);
}

/// Данные экрана 17 из модели в свойства Slint (capture и опрос).
pub fn apply_screen_17(ui: &AppShell, data: &model::Screen17Data) {
    ui.set_s17_core_available(data.core_available.clone().into());
    ui.set_s17_components_available(data.components_available.clone().into());
    ui.set_s17_auto_check(data.auto_check);
}

/// Копирование строки в буфер обмена Windows (ТЗ R19 «Копировать»):
/// CF_UNICODETEXT. `false` — буфер недоступен (вызывающий показывает тост
/// «Скопировано»).
fn copy_to_clipboard(text: &str) -> bool {
    use windows_sys::Win32::Foundation::GlobalFree;
    use windows_sys::Win32::System::DataExchange::{
        CloseClipboard, EmptyClipboard, OpenClipboard, SetClipboardData,
    };
    use windows_sys::Win32::System::Memory::{
        GMEM_MOVEABLE, GlobalAlloc, GlobalLock, GlobalUnlock,
    };
    use windows_sys::Win32::System::Ole::CF_UNICODETEXT;
    // SAFETY: вызовы буфера обмена Win32 с валидным дескриптором окна.
    unsafe {
        if OpenClipboard(std::ptr::null_mut()) == 0 || EmptyClipboard() == 0 {
            CloseClipboard();
            return false;
        }
        let encoded: Vec<u16> = text.encode_utf16().chain(std::iter::once(0)).collect();
        let handle = GlobalAlloc(GMEM_MOVEABLE, encoded.len() * 2);
        let result = if handle.is_null() {
            false
        } else {
            let ptr = GlobalLock(handle) as *mut u16;
            if ptr.is_null() {
                GlobalFree(handle);
                false
            } else {
                std::ptr::copy_nonoverlapping(encoded.as_ptr(), ptr, encoded.len());
                GlobalUnlock(handle);
                // При успехе владение дескриптором переходит буферу обмена.
                if SetClipboardData(CF_UNICODETEXT.into(), handle).is_null() {
                    GlobalFree(handle);
                    false
                } else {
                    true
                }
            }
        };
        CloseClipboard();
        result
    }
}

/// «Копировать»/«Скопировать путь» (ТЗ R19): путь выбранного значения в
/// буфер обмена; ничего не выбрано — молча; буфер недоступен — тост
/// «Скопировано».
fn copy_selected_path(shared: &mut pipe::Shared) {
    let Some(path) = shared.screen11_selected.as_deref() else {
        return;
    };
    let copied = copy_to_clipboard(path);
    shared.toast = if copied {
        "Путь скопирован".to_string()
    } else {
        "Скопировано".to_string()
    };
}

fn main() {
    let args = match args::parse(std::env::args_os()) {
        Ok(args) => args,
        Err(error) => {
            eprintln!("{error}");
            std::process::exit(2);
        }
    };
    if args.version {
        println!("ui {}", env!("CARGO_PKG_VERSION"));
        return;
    }
    // Режим захвата (R6): до pipe/мьютекса — трей не нужен, данные — фикстуры.
    if let Some(capture_args) = &args.capture {
        std::process::exit(capture::run(&args, capture_args));
    }
    let session = pipe::session_id(args.pipe.as_deref());
    if !single_instance::try_acquire(&format!(r"Local\BypassTrayUI-{session}")) {
        // Второй экземпляр: трей уже знает об окне и фокусирует его.
        println!("UI уже запущен");
        return;
    }
    let log = Arc::new(log::UiLog::open(log_dir()).expect("журнал ui.log недоступен"));
    let renderer = select_platform(args.renderer, &log);
    log.info(&format!(
        "запуск ui {}; сеанс {session}; рендерер {renderer}",
        env!("CARGO_PKG_VERSION")
    ));

    let system_light = theme::system_is_light(&theme::read_windows_apps_use_light_theme);
    let theme_choice = args.theme;
    let dark = theme::resolve(theme_choice, system_light);
    let theme_name = if dark { "dark" } else { "light" };

    let ui = AppShell::new().expect("окно UI не создано");
    let window = ui.window();
    // HWND окна как usize: проверка «окно видно и не свёрнуто» (экран 25,
    // ТЗ R35) — скрытое окно не опрашивает connections.list; указатель не
    // `Send`, а замыкание опроса должно им быть.
    let hwnd = window
        .window_handle()
        .window_handle()
        .ok()
        .and_then(|raw| match raw.as_raw() {
            RawWindowHandle::Win32(win32) => Some(win32.hwnd.get() as usize),
            _ => None,
        });
    // P6-fix D12: минимум окна — Windows не даст сжать меньше (760×480
    // больше не получает «обрезанный» вид).
    #[cfg(windows)]
    if let Some(hwnd) = hwnd {
        min_window_size::enforce(
            hwnd as windows_sys::Win32::Foundation::HWND,
            MIN_WINDOW_WIDTH,
            MIN_WINDOW_HEIGHT,
        );
    }
    ui.set_dark(dark);
    ui.set_sections(
        nav::SECTIONS
            .iter()
            .map(|name| (*name).into())
            .collect::<Vec<slint::SharedString>>()
            .as_slice()
            .into(),
    );

    let shared = Arc::new(Mutex::new(pipe::Shared::new()));

    // Первый запуск (ТЗ R29): нет отметки в ui-first-run.json — показать
    // модалку «Добро пожаловать»; тексты — из фикстуры.
    shared.lock().unwrap().welcome.visible =
        !first_run::first_run_completed(&first_run::default_path());
    apply_welcome_texts(&ui);

    // «Подключить» (экран 40): один start-session; повторный клик блокируется,
    // пока состояние сеанса не изменилось (снимок/ack).
    let shared_connect = Arc::clone(&shared);
    ui.on_connect(move || {
        let mut shared = shared_connect.lock().unwrap();
        if !shared.connect_pending {
            shared.connect_pending = true;
            shared.queue.push_back(QueuedIntent::StartSession);
        }
    });

    // Экран 02: «Остановить»/«Перезапустить» — intent с guard'ом ожидания
    // (двойной клик не шлёт две команды; снятие — при изменении сеанса).
    let shared_stop = Arc::clone(&shared);
    ui.on_stop_session(move || {
        let mut shared = shared_stop.lock().unwrap();
        let running = shared
            .snapshot
            .as_ref()
            .map(|value| model::session_is_running(&value["session"]))
            .unwrap_or(false);
        if running && shared.screen02_pending.is_none() {
            shared.screen02_pending_session = shared
                .snapshot
                .as_ref()
                .and_then(|value| value["session"].as_str().map(str::to_string));
            shared.screen02_pending = Some("Остановка…".to_string());
            shared.queue.push_back(QueuedIntent::StopSession);
        }
    });
    let shared_restart = Arc::clone(&shared);
    ui.on_restart_session(move || {
        let mut shared = shared_restart.lock().unwrap();
        let running = shared
            .snapshot
            .as_ref()
            .map(|value| model::session_is_running(&value["session"]))
            .unwrap_or(false);
        if running && shared.screen02_pending.is_none() {
            shared.screen02_pending_session = shared
                .snapshot
                .as_ref()
                .and_then(|value| value["session"].as_str().map(str::to_string));
            shared.screen02_pending = Some("Перезапуск…".to_string());
            shared.queue.push_back(QueuedIntent::RestartSession);
        }
    });

    // Диалог 31 (ТЗ R40): «Позже» закрывает окно (pending остаётся);
    // «Перезапустить сейчас» шлёт один RestartSession с блокировкой.
    let shared_pending_later = Arc::clone(&shared);
    ui.on_pending_later(move || {
        model::pending_profile_later(&mut shared_pending_later.lock().unwrap());
    });
    let shared_pending_restart = Arc::clone(&shared);
    ui.on_pending_restart(move || {
        let mut shared = shared_pending_restart.lock().unwrap();
        let crate::pipe::Shared {
            pending_profile,
            queue,
            ..
        } = &mut *shared;
        model::pending_profile_restart(pending_profile, queue);
    });

    // Навигация (R8): раздел и вкладка — память процесса.
    let shared_section = Arc::clone(&shared);
    ui.on_section_changed(move |index| {
        shared_section
            .lock()
            .unwrap()
            .nav
            .set_section(index as usize);
    });
    let shared_tab = Arc::clone(&shared);
    ui.on_tab_changed(move |index| {
        shared_tab.lock().unwrap().nav.set_tab(index as usize);
    });

    // Экран 14: сохранение/сброс — локально в памяти модели (тост).
    let shared_save = Arc::clone(&shared);
    ui.on_settings_save(move || {
        shared_save.lock().unwrap().toast = "Сохранено".to_string();
    });
    let shared_reset = Arc::clone(&shared);
    ui.on_settings_reset(move || {
        let mut shared = shared_reset.lock().unwrap();
        shared.settings = nav::Settings::default();
        shared.nav.set_developer(false);
        shared.toast = "Сброшено".to_string();
    });
    let shared_autostart = Arc::clone(&shared);
    ui.on_toggle_autostart(move || {
        let mut shared = shared_autostart.lock().unwrap();
        let current = shared.settings.autostart.unwrap_or(true);
        shared.settings.autostart = Some(!current);
    });
    let shared_tray = Arc::clone(&shared);
    ui.on_toggle_tray(move || {
        let mut shared = shared_tray.lock().unwrap();
        let current = shared.settings.tray_on_close.unwrap_or(true);
        shared.settings.tray_on_close = Some(!current);
    });
    let shared_developer = Arc::clone(&shared);
    ui.on_toggle_developer(move || {
        let mut shared = shared_developer.lock().unwrap();
        let current = shared.settings.developer.unwrap_or(false);
        shared.settings.developer = Some(!current);
        shared.nav.set_developer(!current);
    });
    let shared_motion = Arc::clone(&shared);
    ui.on_motion_chosen(move |index| {
        shared_motion.lock().unwrap().settings.motion_idx = index.max(0) as usize;
    });

    // Экран 48 (ТЗ R48): «Уведомления → Настроить» открывает диалог;
    // значения — из локального файла ui-settings.json; «Сохранить» пишет
    // файл атомарно и тост «Сохранено (локально)» (ключей notifications.*
    // в registry.json нет — сетевых команд нет).
    let shared_notif = Arc::clone(&shared);
    ui.on_notifications_open(move || {
        let mut shared = shared_notif.lock().unwrap();
        model::notifications_open(&mut shared.notifications, &model::ui_settings_path());
    });
    let shared_notif = Arc::clone(&shared);
    ui.on_notif_cancel(move || {
        model::notifications_cancel(&mut shared_notif.lock().unwrap().notifications);
    });
    let shared_notif = Arc::clone(&shared);
    ui.on_notif_save(move || {
        let mut shared = shared_notif.lock().unwrap();
        model::notifications_save_flow(&mut shared, &model::ui_settings_path());
    });
    let shared_notif = Arc::clone(&shared);
    ui.on_notif_toggle_disconnect(move || {
        model::notifications_toggle(
            &mut shared_notif.lock().unwrap().notifications,
            model::NotificationField::OnDisconnect,
        );
    });
    let shared_notif = Arc::clone(&shared);
    ui.on_notif_toggle_decision(move || {
        model::notifications_toggle(
            &mut shared_notif.lock().unwrap().notifications,
            model::NotificationField::NeedDecision,
        );
    });
    let shared_notif = Arc::clone(&shared);
    ui.on_notif_toggle_success(move || {
        model::notifications_toggle(
            &mut shared_notif.lock().unwrap().notifications,
            model::NotificationField::SuccessChecks,
        );
    });
    let shared_notif = Arc::clone(&shared);
    ui.on_notif_toggle_stream(move || {
        model::notifications_toggle(
            &mut shared_notif.lock().unwrap().notifications,
            model::NotificationField::DuringStream,
        );
    });

    // Выбор темы (экран 14): применяется сразу.
    let ui_weak = ui.as_weak();
    let theme_choice = Arc::new(Mutex::new(theme_choice));
    let theme_choice_write = Arc::clone(&theme_choice);
    ui.on_theme_chosen(move |index| {
        let choice = match index {
            0 => ThemeChoice::Dark,
            1 => ThemeChoice::Light,
            _ => ThemeChoice::System,
        };
        *theme_choice_write.lock().unwrap() = choice;
        if let Some(ui) = ui_weak.upgrade() {
            let system_light = theme::system_is_light(&theme::read_windows_apps_use_light_theme);
            ui.set_dark(theme::resolve(choice, system_light));
        }
    });

    // Модальные слои: открытие/закрытие.
    let ui_weak = ui.as_weak();
    ui.on_theme_pick(move || {
        if let Some(ui) = ui_weak.upgrade() {
            ui.set_theme_modal_open(true);
        }
    });
    let ui_weak = ui.as_weak();
    ui.on_close_theme_modal(move || {
        if let Some(ui) = ui_weak.upgrade() {
            ui.set_theme_modal_open(false);
        }
    });
    let ui_weak = ui.as_weak();
    ui.on_motion_pick(move || {
        if let Some(ui) = ui_weak.upgrade() {
            ui.set_motion_modal_open(true);
        }
    });
    let ui_weak = ui.as_weak();
    ui.on_close_motion_modal(move || {
        if let Some(ui) = ui_weak.upgrade() {
            ui.set_motion_modal_open(false);
        }
    });
    let ui_weak = ui.as_weak();
    ui.on_client_info(move || {
        if let Some(ui) = ui_weak.upgrade() {
            ui.set_client_modal_open(true);
        }
    });
    let ui_weak = ui.as_weak();
    ui.on_close_client_modal(move || {
        if let Some(ui) = ui_weak.upgrade() {
            ui.set_client_modal_open(false);
        }
    });

    // Кнопки без экрана и заглушки: тост «Скоро» / переход на заглушку.
    let shared_soon = Arc::clone(&shared);
    ui.on_soon(move || {
        shared_soon.lock().unwrap().toast = "Скоро".to_string();
    });
    let shared_stub = Arc::clone(&shared);
    ui.on_open_stub(move |title| {
        shared_stub.lock().unwrap().nav.open_stub(&title);
    });

    // Экран 01: локальный выбор режима/профиля и тосты кнопок без команды ядру.
    let shared_mode = Arc::clone(&shared);
    ui.on_mode_changed(move |index| {
        let mut shared = shared_mode.lock().unwrap();
        shared.screen01_mode = Some(index.max(0) as usize);
        shared.toast = "Режим изменится после применения".to_string();
    });
    // Тумблеры путей экрана 01 в ручном режиме (ТЗ R41): переключение
    // локально (оптимистично); если ядро подтверждает `routes` в
    // capabilities — `routes.apply` без выбора пути (в контракте его нет —
    // docs/core-gaps), иначе тост.
    let shared_path = Arc::clone(&shared);
    ui.on_path_toggled(move |index| {
        let mut shared = shared_path.lock().unwrap();
        let idx = index as usize;
        if !(1..=3).contains(&idx) {
            return;
        }
        let current = shared.screen01_routes.unwrap_or([true, true, true]);
        let mut next = current;
        next[idx - 1] = !next[idx - 1];
        shared.screen01_routes = Some(next);
        if model::routes_supported(shared.data.get("core.hello").as_ref()) {
            shared.queue.push_back(QueuedIntent::RoutesApply);
        } else {
            shared.toast = model::ROUTES_UNSUPPORTED_TOAST.to_string();
        }
    });
    let shared_profile = Arc::clone(&shared);
    ui.on_profile_picked(move |index| {
        shared_profile.lock().unwrap().screen01_profile = Some(index.max(0) as usize);
    });
    let shared_soon = Arc::clone(&shared);
    ui.on_check_all(move || {
        shared_soon.lock().unwrap().toast = "Скоро".to_string();
    });
    let shared_soon = Arc::clone(&shared);
    ui.on_more_profiles(move || {
        shared_soon.lock().unwrap().toast = "Скоро".to_string();
    });
    let shared_soon = Arc::clone(&shared);
    ui.on_service_check(move |_| {
        shared_soon.lock().unwrap().toast = "Скоро".to_string();
    });
    // Экран 01 (ТЗ R38): «Почему?» на карточке YouTube открывает шторку
    // «YouTube · почему через VPN?»; остальные сервисы — тост «Скоро».
    let shared_why = Arc::clone(&shared);
    ui.on_service_why(move |index| {
        let mut shared = shared_why.lock().unwrap();
        // Имя сервиса — из показанного списка карточек графа (порядок экрана
        // 42 отличается от 01); без списка — фикстура экрана 01 (P6-fix D10).
        let name = model::service_why_name(&shared.screen01_service_names, index.max(0) as usize);
        if name == "YouTube" {
            model::why_open(
                &mut shared.why,
                &fixtures::screen_01_youtube_dpi_down(),
                "youtube",
                "YouTube",
            );
            shared.why_close_at = None;
        } else {
            shared.toast = "Скоро".to_string();
        }
    });
    // Шторка 29 (ТЗ R38): поля-выборы циклические; «Повторить» перечитывает
    // `reachability.status`; «Применить» шлёт settings.patch только при
    // изменении и разрешённом способе; «Отмена»/Esc/фон — без отправки.
    let shared_why = Arc::clone(&shared);
    ui.on_why_connection_picked(move || {
        let mut shared = shared_why.lock().unwrap();
        if shared.why.open {
            shared.why.connection = (shared.why.connection + 1) % model::WHY_CONNECTIONS.len();
        }
    });
    let shared_why = Arc::clone(&shared);
    ui.on_why_save_picked(move || {
        let mut shared = shared_why.lock().unwrap();
        if shared.why.open {
            let modes = model::why_save_modes(shared.why.temp_rules);
            shared.why.save_mode = (shared.why.save_mode + 1) % modes.len();
        }
    });
    let shared_why = Arc::clone(&shared);
    ui.on_why_retry(move || {
        let mut shared = shared_why.lock().unwrap();
        if !shared.why.open {
            return;
        }
        if shared.pipe_connected {
            shared.why_retry_pending = true;
            shared
                .queue
                .push_back(QueuedIntent::Query("reachability.status".to_string()));
        } else {
            let secs = std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap_or_default()
                .as_secs();
            shared.why.last_check = model::format_clock_secs_local(secs);
            shared.toast = model::WHY_CHECKED_TOAST.to_string();
        }
    });
    let shared_why = Arc::clone(&shared);
    ui.on_why_apply(move || {
        let mut shared = shared_why.lock().unwrap();
        if !shared.why.open || shared.why.submitting {
            return;
        }
        let profile_id = shared
            .snapshot
            .as_ref()
            .and_then(|value| value["profile"]["id"].as_str())
            .unwrap_or_default()
            .to_string();
        match model::why_apply(&shared.why, &profile_id) {
            model::WhyApply::NoChange => {
                model::why_close(&mut shared.why);
                shared.why_close_at = Some(std::time::Instant::now());
            }
            model::WhyApply::Denied => {
                shared.toast = model::WHY_DENIED_TOAST.to_string();
            }
            model::WhyApply::Send(patch) => {
                // ТЗ R43: правило встроенного шаблона в копии профиля — не
                // шлём settings.patch вслепую, открываем предпросмотр 43.
                let copy = shared.why.save_mode == 0;
                let connection = shared.why.connection;
                if copy && model::rule_preview_builtin(&profile_id) {
                    model::rule_preview_open(&mut shared.rule_preview, connection);
                } else {
                    shared.why.submitting = true;
                    shared.queue.push_back(QueuedIntent::WhyRule { patch });
                }
            }
        }
    });
    let shared_why = Arc::clone(&shared);
    ui.on_why_cancel(move || {
        let mut shared = shared_why.lock().unwrap();
        model::why_close(&mut shared.why);
        shared.why_close_at = Some(std::time::Instant::now());
    });
    let shared_why = Arc::clone(&shared);
    ui.on_why_reread(move || {
        let mut shared = shared_why.lock().unwrap();
        if shared.why.open {
            model::why_reread(&mut shared);
        }
    });
    // Диалог 43 (ТЗ R43): «Назад»/Esc возвращают в шторку 29 без отправки;
    // «Создать копию» шлёт одну команду ProfileCopy.
    let ui_weak = ui.as_weak();
    let shared_preview = Arc::clone(&shared);
    ui.on_rule_preview_back(move || {
        let mut shared = shared_preview.lock().unwrap();
        model::rule_preview_back(&mut shared.rule_preview);
        if let Some(ui) = ui_weak.upgrade() {
            apply_rule_preview(&ui, &shared.rule_preview);
        }
    });
    let ui_weak = ui.as_weak();
    let shared_preview = Arc::clone(&shared);
    ui.on_rule_preview_create(move || {
        let mut shared = shared_preview.lock().unwrap();
        let rev = shared
            .snapshot
            .as_ref()
            .and_then(|value| value["config_rev"].as_u64())
            .unwrap_or(0);
        let source_id = shared
            .snapshot
            .as_ref()
            .and_then(|value| value["profile"]["id"].as_str())
            .unwrap_or_default()
            .to_string();
        let copy_id = format!("{source_id}-copy");
        let crate::pipe::Shared {
            rule_preview,
            queue,
            ..
        } = &mut *shared;
        model::rule_preview_submit(rule_preview, queue, copy_id, source_id, rev);
        if let Some(ui) = ui_weak.upgrade() {
            apply_rule_preview(&ui, rule_preview);
        }
    });
    // Переключатель вида экрана 01 (ТЗ R35/R36/R37): «Схема» — экран 01,
    // «Трафик» — экран 25, «Таблица» — экран 26, «Разбор» — экран 27.
    let shared_view = Arc::clone(&shared);
    ui.on_view_picked(move |index| {
        shared_view.lock().unwrap().screen01_view = index.max(0) as usize;
    });
    // Экран 25 (ТЗ R35): тот же переключатель вида; клик по строке
    // «По маршрутам» выделяет строку (показ без перехода).
    let shared_view25 = Arc::clone(&shared);
    ui.on_s25_view_picked(move |index| {
        shared_view25.lock().unwrap().screen01_view = index.max(0) as usize;
    });
    // Экран 26 (ТЗ R36): тот же переключатель вида; клик по заголовку
    // колонки сортирует (повторный — обратный порядок), клик по строке
    // выбирает её (сброс — «Сбросить выбор» и Esc).
    let shared_view26 = Arc::clone(&shared);
    ui.on_s26_view_picked(move |index| {
        shared_view26.lock().unwrap().screen01_view = index.max(0) as usize;
    });
    // Экран 27 (ТЗ R37): тот же переключатель вида; клик по шагу
    // выбирает его (повторный клик — сброс), «Повторить» перечитывает
    // `reachability.status`, «События» — переход в Диагностика с
    // фильтром «Маршрутизация».
    let shared_view27 = Arc::clone(&shared);
    ui.on_s27_view_picked(move |index| {
        shared_view27.lock().unwrap().screen01_view = index.max(0) as usize;
    });
    let shared_step27 = Arc::clone(&shared);
    ui.on_s27_step_picked(move |index| {
        let mut shared = shared_step27.lock().unwrap();
        let idx = index.max(0) as usize;
        shared.screen27_selected = if shared.screen27_selected == Some(idx) {
            None
        } else {
            Some(idx)
        };
    });
    let shared_retry27 = Arc::clone(&shared);
    ui.on_s27_retry(move || {
        let mut shared = shared_retry27.lock().unwrap();
        if shared.pipe_connected {
            shared.screen27_retry_pending = true;
            shared
                .queue
                .push_back(QueuedIntent::Query("reachability.status".to_string()));
        } else {
            let secs = std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap_or_default()
                .as_secs();
            shared.screen27_checked_at = Some(model::format_clock_secs_local(secs));
            shared.toast = "Проверено".to_string();
        }
    });
    let shared_events27 = Arc::clone(&shared);
    ui.on_s27_events(move || {
        let mut shared = shared_events27.lock().unwrap();
        let (section, tab, source) = model::explain_events_nav();
        shared.nav.set_section(section);
        shared.nav.set_tab(tab);
        shared.screen10_source = source;
        shared.screen10_level = 0;
        shared.screen10_query.clear();
    });
    let shared_sort26 = Arc::clone(&shared);
    ui.on_s26_sort_picked(move |index| {
        let mut shared = shared_sort26.lock().unwrap();
        let column = match index.max(0) as usize {
            0 => crate::traffic::SortColumn::Target,
            1 => crate::traffic::SortColumn::Path,
            2 => crate::traffic::SortColumn::Rx,
            _ => crate::traffic::SortColumn::Tx,
        };
        if shared.table_sort == column {
            shared.table_sort_desc = !shared.table_sort_desc;
        } else {
            shared.table_sort = column;
            shared.table_sort_desc = matches!(
                column,
                crate::traffic::SortColumn::Rx | crate::traffic::SortColumn::Tx
            );
        }
    });
    let shared_row26 = Arc::clone(&shared);
    ui.on_s26_row_picked(move |index| {
        let mut shared = shared_row26.lock().unwrap();
        let idx = index.max(0) as usize;
        // Ключ строки — из текущего порядка таблицы (сортировка и потоки).
        let table = crate::traffic::table_data(
            &shared.traffic_flows,
            "",
            "",
            shared.table_sort,
            shared.table_sort_desc,
            None,
        );
        shared.table_selected = table.rows.get(idx).map(|row| row.key.clone());
    });
    let shared_reset26 = Arc::clone(&shared);
    ui.on_s26_reset(move || {
        shared_reset26.lock().unwrap().table_selected = None;
    });
    let shared_path25 = Arc::clone(&shared);
    ui.on_s25_path_picked(move |index| {
        let mut shared = shared_path25.lock().unwrap();
        let idx = index.max(0) as usize;
        shared.traffic_path_selected = if shared.traffic_path_selected == Some(idx) {
            None
        } else {
            Some(idx)
        };
    });
    // Экран 03: клик по неактивной карточке шаблона открывает диалог 30
    // (ТЗ R39) с изменениями относительно активного профиля; активный —
    // локальный выбор (подтверждать нечего).
    let ui_weak = ui.as_weak();
    let shared_card = Arc::clone(&shared);
    ui.on_s03_card_picked(move |index| {
        let mut shared = shared_card.lock().unwrap();
        let idx = index.max(0) as usize;
        let catalog = fixtures::profiles03();
        let Some(id) = catalog["templates"]
            .get(idx)
            .and_then(|template| template["id"].as_str())
        else {
            return;
        };
        let active = shared
            .snapshot
            .as_ref()
            .and_then(|value| value["profile"]["id"].as_str())
            .unwrap_or_default()
            .to_string();
        if id != active {
            let crate::pipe::Shared { profile_switch, .. } = &mut *shared;
            model::profile_switch_open(profile_switch, id, active.as_str());
        }
        if let Some(ui) = ui_weak.upgrade() {
            apply_profile_switch(&ui, &shared.profile_switch);
        }
    });
    let ui_weak = ui.as_weak();
    let shared_modal = Arc::clone(&shared);
    ui.on_s03_more(move |index| {
        let idx = index.max(0) as usize;
        shared_modal.lock().unwrap().screen03_modal = Some(idx);
        let (title, description, explain) = model::template_modal_03(idx);
        if let Some(ui) = ui_weak.upgrade() {
            ui.set_s03_modal_title(title.into());
            ui.set_s03_modal_description(description.into());
            ui.set_s03_modal_explain(explain.into());
            ui.set_s03_modal_open(true);
        }
    });
    let ui_weak = ui.as_weak();
    let shared_close = Arc::clone(&shared);
    ui.on_s03_close_modal(move || {
        shared_close.lock().unwrap().screen03_modal = None;
        if let Some(ui) = ui_weak.upgrade() {
            ui.set_s03_modal_open(false);
        }
    });
    // «Применить» в модалке «Подробнее» открывает диалог 30 (ТЗ R39):
    // отправка происходит из диалога.
    let ui_weak = ui.as_weak();
    let shared_apply = Arc::clone(&shared);
    ui.on_s03_apply(move || {
        let mut shared = shared_apply.lock().unwrap();
        let Some(idx) = shared.screen03_modal else {
            return;
        };
        shared.screen03_modal = None;
        let catalog = fixtures::profiles03();
        let Some(id) = catalog["templates"]
            .get(idx)
            .and_then(|template| template["id"].as_str())
        else {
            return;
        };
        let active = shared
            .snapshot
            .as_ref()
            .and_then(|value| value["profile"]["id"].as_str())
            .unwrap_or_default()
            .to_string();
        let crate::pipe::Shared { profile_switch, .. } = &mut *shared;
        model::profile_switch_open(profile_switch, id, active.as_str());
        if let Some(ui) = ui_weak.upgrade() {
            ui.set_s03_modal_open(false);
            apply_profile_switch(&ui, profile_switch);
        }
    });
    // Диалог 30 (ТЗ R39): отмена, схема, отправка и перечитывание.
    let ui_weak = ui.as_weak();
    let shared_switch = Arc::clone(&shared);
    ui.on_pswitch_cancel(move || {
        let mut shared = shared_switch.lock().unwrap();
        model::profile_switch_close(&mut shared.profile_switch);
        if let Some(ui) = ui_weak.upgrade() {
            apply_profile_switch(&ui, &shared.profile_switch);
        }
    });
    let ui_weak = ui.as_weak();
    let shared_switch = Arc::clone(&shared);
    ui.on_pswitch_scheme(move || {
        let mut shared = shared_switch.lock().unwrap();
        model::profile_switch_close(&mut shared.profile_switch);
        shared.nav.section = 0;
        shared.nav.set_tab(0);
        if let Some(ui) = ui_weak.upgrade() {
            apply_profile_switch(&ui, &shared.profile_switch);
        }
    });
    let ui_weak = ui.as_weak();
    let shared_switch = Arc::clone(&shared);
    ui.on_pswitch_apply(move || {
        let mut shared = shared_switch.lock().unwrap();
        let rev = shared
            .snapshot
            .as_ref()
            .and_then(|value| value["config_rev"].as_u64())
            .unwrap_or(0);
        let crate::pipe::Shared {
            profile_switch,
            queue,
            ..
        } = &mut *shared;
        model::profile_switch_submit(profile_switch, queue, rev);
        if let Some(ui) = ui_weak.upgrade() {
            apply_profile_switch(&ui, profile_switch);
        }
    });
    let ui_weak = ui.as_weak();
    let shared_switch = Arc::clone(&shared);
    ui.on_pswitch_reread(move || {
        let mut shared = shared_switch.lock().unwrap();
        model::profile_switch_reread(&mut shared);
        if let Some(ui) = ui_weak.upgrade() {
            apply_profile_switch(&ui, &shared.profile_switch);
        }
    });
    // Шторка 37 «Сравнение профилей» (ТЗ R33): «Сравнить» открывает,
    // «Закрыть»/Esc/фон закрывают; поверх модалок не открывается.
    let shared_compare = Arc::clone(&shared);
    ui.on_compare_request(move || {
        let mut shared = shared_compare.lock().unwrap();
        if shared.screen03_modal.is_some()
            || shared.welcome.visible
            || shared.exit.open
            || shared.link_lost.open
            || shared.vpn_prompt.open
        {
            return;
        }
        model::compare_open(&mut shared.compare);
    });
    let shared_compare = Arc::clone(&shared);
    ui.on_compare_close_request(move || {
        let mut shared = shared_compare.lock().unwrap();
        model::compare_close(&mut shared.compare);
        shared.compare_close_at = Some(std::time::Instant::now());
    });
    // Мастер «Создать профиль» (ТЗ R25, экраны 19–22): черновик в памяти
    // процесса; сохранение — тост «Сохранено (локально)» без вызова ядра.
    let shared_wizard = Arc::clone(&shared);
    ui.on_create_profile(move || {
        wizard_open(&mut shared_wizard.lock().unwrap());
    });
    let shared_wizard = Arc::clone(&shared);
    ui.on_wizard_cancel(move || {
        wizard_cancel(&mut shared_wizard.lock().unwrap());
    });
    let shared_wizard = Arc::clone(&shared);
    ui.on_wizard_next(move || {
        let mut shared = shared_wizard.lock().unwrap();
        shared.wizard_draft.step = shared.wizard_draft.step.next();
    });
    let shared_wizard = Arc::clone(&shared);
    ui.on_wizard_back(move || {
        let mut shared = shared_wizard.lock().unwrap();
        shared.wizard_draft.step = shared.wizard_draft.step.back();
    });
    let shared_wizard = Arc::clone(&shared);
    ui.on_wizard_soon(move || {
        shared_wizard.lock().unwrap().toast = "Скоро".to_string();
    });
    let shared_wizard = Arc::clone(&shared);
    ui.on_wizard_pick_template(move |index| {
        let mut shared = shared_wizard.lock().unwrap();
        if let Some(template) = model::WIZARD_TEMPLATES.get(index.max(0) as usize) {
            shared.wizard_draft.pick_template(template.id);
        }
    });
    let shared_wizard = Arc::clone(&shared);
    ui.on_wizard_service_menu(move |index| {
        shared_wizard.lock().unwrap().wizard_menu = Some(index.max(0) as usize);
    });
    let shared_wizard = Arc::clone(&shared);
    ui.on_wizard_service_action(move |index| {
        let mut shared = shared_wizard.lock().unwrap();
        if let Some(row) = shared.wizard_menu.take() {
            let action = model::WIZARD_ACTIONS
                .get(index.max(0) as usize)
                .copied()
                .unwrap_or("Автоматически");
            if row < model::WIZARD_SERVICES.len() {
                shared
                    .wizard_draft
                    .set_service_action(model::WIZARD_SERVICES[row].name, action);
            } else {
                shared
                    .wizard_draft
                    .set_exception_action(row - model::WIZARD_SERVICES.len(), action);
            }
        }
    });
    let shared_wizard = Arc::clone(&shared);
    ui.on_wizard_fallback(move |value| {
        shared_wizard
            .lock()
            .unwrap()
            .wizard_draft
            .set_fallback(value.max(0) as u8);
    });
    let shared_wizard = Arc::clone(&shared);
    ui.on_wizard_name_edited(move |text| {
        shared_wizard.lock().unwrap().wizard_draft.name = text.to_string();
    });
    let shared_wizard = Arc::clone(&shared);
    ui.on_wizard_toggle_pin(move || {
        let mut shared = shared_wizard.lock().unwrap();
        shared.wizard_draft.pin_home = !shared.wizard_draft.pin_home;
    });
    let shared_wizard = Arc::clone(&shared);
    ui.on_wizard_toggle_tray(move || {
        let mut shared = shared_wizard.lock().unwrap();
        shared.wizard_draft.tray_menu = !shared.wizard_draft.tray_menu;
    });
    let shared_wizard = Arc::clone(&shared);
    ui.on_wizard_toggle_start(move || {
        let mut shared = shared_wizard.lock().unwrap();
        shared.wizard_draft.use_at_start = !shared.wizard_draft.use_at_start;
    });
    let shared_wizard = Arc::clone(&shared);
    ui.on_wizard_save(move || {
        wizard_save(&mut shared_wizard.lock().unwrap());
    });
    let shared_wizard = Arc::clone(&shared);
    ui.on_wizard_menu_close(move || {
        shared_wizard.lock().unwrap().wizard_menu = None;
    });
    // Модалка 38 «Добавить исключение» (ТЗ R34): вход — кнопки панели
    // «Новое исключение» шага 20; «Открыть правило» ведёт на экран 23.
    let shared_exc = Arc::clone(&shared);
    ui.on_exc_open(move |kind| {
        let mut shared = shared_exc.lock().unwrap();
        shared.exc_dialog.open = true;
        shared.exc_dialog.kind = (kind.max(0) as usize).min(model::EXC_KINDS.len() - 1);
        exc_refresh(&mut shared);
    });
    let shared_exc = Arc::clone(&shared);
    ui.on_exc_cancel(move || {
        shared_exc.lock().unwrap().exc_dialog.open = false;
    });
    let shared_exc = Arc::clone(&shared);
    ui.on_exc_target_edited(move |text| {
        let mut shared = shared_exc.lock().unwrap();
        shared.exc_dialog.target = text.to_string();
        exc_refresh(&mut shared);
    });
    let shared_exc = Arc::clone(&shared);
    ui.on_exc_kind_menu(move || {
        shared_exc.lock().unwrap().exc_menu = Some(0);
    });
    let shared_exc = Arc::clone(&shared);
    ui.on_exc_conn_menu(move || {
        shared_exc.lock().unwrap().exc_menu = Some(1);
    });
    let shared_exc = Arc::clone(&shared);
    ui.on_exc_kind_pick(move |index| {
        let mut shared = shared_exc.lock().unwrap();
        shared.exc_menu = None;
        shared.exc_dialog.kind = (index.max(0) as usize).min(model::EXC_KINDS.len() - 1);
        exc_refresh(&mut shared);
    });
    let shared_exc = Arc::clone(&shared);
    ui.on_exc_conn_pick(move |index| {
        let mut shared = shared_exc.lock().unwrap();
        shared.exc_menu = None;
        shared.exc_dialog.connection =
            (index.max(0) as usize).min(model::EXC_CONNECTIONS.len() - 1);
        exc_refresh(&mut shared);
    });
    let shared_exc = Arc::clone(&shared);
    ui.on_exc_add(move || {
        let mut guard = shared_exc.lock().unwrap();
        if let Some(rule) = model::exc_take(&guard.exc_dialog) {
            guard.wizard_draft.exceptions.push(rule);
            guard.exc_dialog.open = false;
        }
    });
    let shared_exc = Arc::clone(&shared);
    ui.on_exc_open_rule(move || {
        let mut shared = shared_exc.lock().unwrap();
        shared.exc_dialog.open = false;
        let target = model::exception_target(&shared.exc_dialog);
        let connection = model::EXC_CONNECTIONS
            .get(shared.exc_dialog.connection)
            .copied()
            .unwrap_or_default();
        if shared.adv_data.rules.is_empty() {
            shared.adv_data = model::screen_23_fixture();
        }
        let conflict = model::find_conflict(
            &shared.wizard_draft,
            &shared.adv_data.rules,
            &target,
            connection,
        );
        shared.adv_open = true;
        shared.adv_menu = None;
        match conflict {
            Some(_) => {
                let selected =
                    shared.adv_data.rules.iter().position(|rule| {
                        format!("{} {}", rule.name, rule.subtitle).contains(&target)
                    });
                match selected {
                    Some(index) => shared.adv_data.selected = index,
                    None => shared.toast = "Правило открыто в редакторе".to_string(),
                }
            }
            None => shared.toast = "Правило открыто в редакторе".to_string(),
        }
    });
    let shared_exc = Arc::clone(&shared);
    ui.on_exc_menu_close(move || {
        shared_exc.lock().unwrap().exc_menu = None;
    });
    // Экран 23 «Расширенные правила» (ТЗ R26): вход из шага 20 мастера;
    // правила — FIXTURE на том же черновике, связь с ядром — будущий этап.
    let shared_adv = Arc::clone(&shared);
    ui.on_wizard_advanced(move || {
        let mut shared = shared_adv.lock().unwrap();
        if shared.adv_data.rules.is_empty() {
            shared.adv_data = model::screen_23_fixture();
        }
        shared.adv_open = true;
        shared.adv_menu = None;
    });
    let shared_adv = Arc::clone(&shared);
    ui.on_s23_simple(move || {
        shared_adv.lock().unwrap().adv_open = false;
    });
    let shared_adv = Arc::clone(&shared);
    ui.on_s23_done(move || {
        let mut shared = shared_adv.lock().unwrap();
        shared.adv_open = false;
        shared.wizard_open = false;
        shared.toast = "Сохранено (локально)".to_string();
    });
    let shared_adv = Arc::clone(&shared);
    ui.on_s23_select(move |index| {
        let mut shared = shared_adv.lock().unwrap();
        let last = shared.adv_data.rules.len().saturating_sub(1);
        shared.adv_data.selected = (index.max(0) as usize).min(last);
    });
    let shared_adv = Arc::clone(&shared);
    ui.on_s23_menu(move |index| {
        shared_adv.lock().unwrap().adv_menu = Some(index.max(0) as usize);
    });
    let shared_adv = Arc::clone(&shared);
    ui.on_s23_menu_chosen(move |index| {
        let mut shared = shared_adv.lock().unwrap();
        if let Some(row) = shared.adv_menu.take() {
            model::rule_cycle_action(&mut shared.adv_data.rules, row, index.max(0) as usize);
        }
    });
    let shared_adv = Arc::clone(&shared);
    ui.on_s23_add(move || {
        let mut shared = shared_adv.lock().unwrap();
        model::add_rule(&mut shared.adv_data.rules);
        shared.toast = "Правило добавлено".to_string();
    });
    let shared_adv = Arc::clone(&shared);
    ui.on_s23_move(move |rule, path, up| {
        model::move_path(
            &mut shared_adv.lock().unwrap().adv_data.rules,
            rule.max(0) as usize,
            path.max(0) as usize,
            up,
        );
    });
    let shared_adv = Arc::clone(&shared);
    ui.on_s23_cycle_threshold(move || {
        let mut shared = shared_adv.lock().unwrap();
        let selected = shared.adv_data.selected;
        if let Some(rule) = shared.adv_data.rules.get_mut(selected) {
            model::cycle_fail_threshold(rule);
        }
    });
    let shared_adv = Arc::clone(&shared);
    ui.on_s23_cycle_pause(move || {
        let mut shared = shared_adv.lock().unwrap();
        let selected = shared.adv_data.selected;
        if let Some(rule) = shared.adv_data.rules.get_mut(selected) {
            model::cycle_retry_pause_sec(rule);
        }
    });
    let shared_adv = Arc::clone(&shared);
    ui.on_s23_toggle_return(move || {
        let mut shared = shared_adv.lock().unwrap();
        let selected = shared.adv_data.selected;
        if let Some(rule) = shared.adv_data.rules.get_mut(selected) {
            model::toggle_return_on_recovery(rule);
        }
    });
    let shared_adv = Arc::clone(&shared);
    ui.on_s23_show_issue(move || {
        let mut shared = shared_adv.lock().unwrap();
        if let Some(issue) = model::validate_rules(&shared.adv_data.rules).first()
            && let Some(position) = shared
                .adv_data
                .rules
                .iter()
                .position(|rule| model::rule_label(rule) == issue.rule)
        {
            shared.adv_data.selected = position;
        }
    });
    let shared_adv = Arc::clone(&shared);
    ui.on_s23_menu_close(move || {
        shared_adv.lock().unwrap().adv_menu = None;
    });
    // Экран 24 «Настроить главную» (ТЗ R27): локальная раскладка главной —
    // пресеты, плитки, библиотека, предпросмотр; сетевых команд нет.
    let shared_s24 = Arc::clone(&shared);
    ui.on_s24_preset_toggle(move || {
        let mut shared = shared_s24.lock().unwrap();
        shared.home24.preset_open = !shared.home24.preset_open;
    });
    let shared_s24 = Arc::clone(&shared);
    ui.on_s24_preset_picked(move |index| {
        s24_preset(&mut shared_s24.lock().unwrap(), index.max(0) as usize);
    });
    let shared_s24 = Arc::clone(&shared);
    ui.on_s24_tile_selected(move |index| {
        model::home24_select(
            &mut shared_s24.lock().unwrap().home24,
            index.max(0) as usize,
        );
    });
    let shared_s24 = Arc::clone(&shared);
    ui.on_s24_tile_params(move || {
        shared_s24.lock().unwrap().toast = "Скоро".to_string();
    });
    let shared_s24 = Arc::clone(&shared);
    ui.on_s24_tile_move(move |up| {
        model::home24_move(&mut shared_s24.lock().unwrap().home24, up);
    });
    let shared_s24 = Arc::clone(&shared);
    ui.on_s24_tile_remove(move |index| {
        let fixture = fixtures::screen_24();
        let mut shared = shared_s24.lock().unwrap();
        model::home24_select(&mut shared.home24, index.max(0) as usize);
        model::home24_remove(&mut shared.home24, &fixture);
    });
    let shared_s24 = Arc::clone(&shared);
    ui.on_s24_library_add(move |index| {
        let fixture = fixtures::screen_24();
        let mut shared = shared_s24.lock().unwrap();
        let kind = shared
            .home24
            .library
            .get(index.max(0) as usize)
            .map(|row| row.kind.clone());
        if let Some(kind) = kind {
            model::home24_add(&mut shared.home24, &fixture, &kind);
        }
    });
    let shared_s24 = Arc::clone(&shared);
    ui.on_s24_save(move || {
        let path = home_layout::default_path();
        s24_save(&mut shared_s24.lock().unwrap(), &path);
    });
    let shared_s24 = Arc::clone(&shared);
    ui.on_s24_cancel(move || {
        let path = home_layout::default_path();
        s24_cancel(&mut shared_s24.lock().unwrap(), &path);
    });
    let shared_s24 = Arc::clone(&shared);
    ui.on_s24_preview(move || {
        shared_s24.lock().unwrap().home24.preview_open = true;
    });
    let shared_s24 = Arc::clone(&shared);
    ui.on_s24_preview_close(move || {
        shared_s24.lock().unwrap().home24.preview_open = false;
    });
    let shared_s24 = Arc::clone(&shared);
    ui.on_s24_preview_save(move || {
        let path = home_layout::default_path();
        let mut shared = shared_s24.lock().unwrap();
        shared.home24.preview_open = false;
        s24_save(&mut shared, &path);
    });
    let shared_s24 = Arc::clone(&shared);
    ui.on_s24_find(move || {
        shared_s24.lock().unwrap().toast = "Скоро".to_string();
    });
    let shared_s24 = Arc::clone(&shared);
    ui.on_s24_open_rest(move || {
        shared_s24.lock().unwrap().toast = "Скоро".to_string();
    });
    // Экран 28 «Сценарии» (ТЗ R28): список и редактор — локально, хранение
    // в `%LOCALAPPDATA%\BypassTray\scenarios.json`; сетевых команд нет.
    let shared_s28 = Arc::clone(&shared);
    ui.on_s28_create(move || {
        shared_s28.lock().unwrap().new_scenario = model::new_scenario_form_open();
    });
    let shared_s28 = Arc::clone(&shared);
    ui.on_s28_select(move |index| {
        model::screen_28_select(
            &mut shared_s28.lock().unwrap().screen28,
            index.max(0) as usize,
        );
    });
    let shared_s28 = Arc::clone(&shared);
    ui.on_s28_toggle(move |index| {
        model::screen_28_toggle(
            &mut shared_s28.lock().unwrap().screen28,
            index.max(0) as usize,
        );
    });
    let shared_s28 = Arc::clone(&shared);
    ui.on_s28_trigger_cycle(move || {
        let mut shared = shared_s28.lock().unwrap();
        let (triggers, _actions, _profiles) = model::screen_28_catalogs(&fixtures::screen_28());
        model::screen_28_cycle_trigger(&mut shared.screen28, &triggers);
    });
    let shared_s28 = Arc::clone(&shared);
    ui.on_s28_action_cycle(move || {
        let mut shared = shared_s28.lock().unwrap();
        let (_triggers, actions, _profiles) = model::screen_28_catalogs(&fixtures::screen_28());
        model::screen_28_cycle_action(&mut shared.screen28, &actions);
    });
    let shared_s28 = Arc::clone(&shared);
    ui.on_s28_profile_cycle(move || {
        let mut shared = shared_s28.lock().unwrap();
        let (_triggers, _actions, profiles) = model::screen_28_catalogs(&fixtures::screen_28());
        model::screen_28_cycle_profile(&mut shared.screen28, &profiles);
    });
    let shared_s28 = Arc::clone(&shared);
    ui.on_s28_toggle_return(move || {
        model::screen_28_toggle_return(&mut shared_s28.lock().unwrap().screen28);
    });
    let shared_s28 = Arc::clone(&shared);
    ui.on_s28_save(move || {
        let path = scenarios::default_path();
        let mut shared = shared_s28.lock().unwrap();
        match model::screen_28_save(&mut shared.screen28, &path) {
            Ok(()) => shared.toast = shared.screen28.toast.clone(),
            Err(error) => shared.toast = format!("Не удалось сохранить: {error}"),
        }
    });
    // Диалог 44 «Создать сценарий» (ТЗ R44): поверх экрана 28; сохранение
    // локальное (scenarios.json), сетевых команд нет.
    let shared_cs = Arc::clone(&shared);
    ui.on_cs_cancel(move || {
        model::new_scenario_form_close(&mut shared_cs.lock().unwrap().new_scenario);
    });
    let shared_cs = Arc::clone(&shared);
    ui.on_cs_save(move || {
        let path = scenarios::default_path();
        let mut shared = shared_cs.lock().unwrap();
        let form = shared.new_scenario.clone();
        match model::new_scenario_save(&form, &mut shared.screen28, &path) {
            Ok(()) => {
                shared.toast = shared.screen28.toast.clone();
                model::new_scenario_form_close(&mut shared.new_scenario);
            }
            Err(error) => shared.toast = format!("Не удалось сохранить: {error}"),
        }
    });
    let shared_cs = Arc::clone(&shared);
    ui.on_cs_event_cycle(move || {
        model::new_scenario_cycle_event(&mut shared_cs.lock().unwrap().new_scenario);
    });
    let shared_cs = Arc::clone(&shared);
    ui.on_cs_profile_cycle(move || {
        model::new_scenario_cycle_profile(&mut shared_cs.lock().unwrap().new_scenario);
    });
    let shared_cs = Arc::clone(&shared);
    ui.on_cs_action_cycle(move || {
        model::new_scenario_cycle_action(&mut shared_cs.lock().unwrap().new_scenario);
    });
    let shared_cs = Arc::clone(&shared);
    ui.on_cs_toggle_return(move || {
        let form = &mut shared_cs.lock().unwrap().new_scenario;
        form.return_prev = !form.return_prev;
    });
    let shared_cs = Arc::clone(&shared);
    ui.on_cs_value_edited(move |text| {
        model::new_scenario_set_value(&mut shared_cs.lock().unwrap().new_scenario, &text);
    });
    let shared_cs = Arc::clone(&shared);
    ui.on_cs_browse(move || {
        shared_cs.lock().unwrap().new_scenario.picker_open = true;
    });
    let shared_cs = Arc::clone(&shared);
    ui.on_cs_pick(move |index| {
        let mut shared = shared_cs.lock().unwrap();
        if let Some(program) = model::NEW_SCENARIO_PROGRAMS.get(index.max(0) as usize) {
            shared.new_scenario.program = program.to_string();
            shared.new_scenario.error = model::new_scenario_validate(&shared.new_scenario);
        }
        shared.new_scenario.picker_open = false;
    });
    let shared_cs = Arc::clone(&shared);
    ui.on_cs_picker_close(move || {
        shared_cs.lock().unwrap().new_scenario.picker_open = false;
    });
    // Экран 33 (ТЗ R29): «Открыть главную» — отметка атомарно, модалка
    // закрыта, переход Главная→Схема; «Настроить позже» — отметка, остаться
    // на текущем экране; тумблер и выбор профиля — локально.
    let shared_welcome = Arc::clone(&shared);
    ui.on_welcome_go_home(move || {
        let mut shared = shared_welcome.lock().unwrap();
        shared.welcome.visible = false;
        shared.welcome.profile_picker_open = false;
        if first_run::mark_completed_atomic(&first_run::default_path()).is_err() {
            shared.toast = "Не удалось сохранить отметку первого запуска".to_string();
        }
        shared.nav.set_section(0);
        shared.nav.set_tab(0);
    });
    let shared_welcome = Arc::clone(&shared);
    ui.on_welcome_close_later(move || {
        let mut shared = shared_welcome.lock().unwrap();
        shared.welcome.visible = false;
        shared.welcome.profile_picker_open = false;
        if first_run::mark_completed_atomic(&first_run::default_path()).is_err() {
            shared.toast = "Не удалось сохранить отметку первого запуска".to_string();
        }
    });
    let shared_welcome = Arc::clone(&shared);
    ui.on_welcome_autostart_toggled(move || {
        let mut shared = shared_welcome.lock().unwrap();
        shared.welcome.autostart = !shared.welcome.autostart;
    });
    let shared_welcome = Arc::clone(&shared);
    ui.on_welcome_open_picker(move || {
        shared_welcome.lock().unwrap().welcome.profile_picker_open = true;
    });
    let shared_welcome = Arc::clone(&shared);
    ui.on_welcome_picker_picked(move |index| {
        let mut shared = shared_welcome.lock().unwrap();
        let names = model::welcome_profiles();
        let idx = index.max(0) as usize;
        model::welcome_pick_profile(&mut shared.welcome, idx);
        if let Some(name) = names.get(idx) {
            shared.toast = format!("Профиль: {name}");
        }
    });
    let shared_welcome = Arc::clone(&shared);
    ui.on_welcome_picker_closed(move || {
        shared_welcome.lock().unwrap().welcome.profile_picker_open = false;
    });
    // Диалог выхода (ТЗ R30): запрос закрытия окна (крестик / Alt+F4)
    // открывает диалог вместо выхода; «Выйти» завершает процесс UI (сеанс
    // и ядро остаются), «Остановить и выйти» шлёт StopSession и ждёт Ack,
    // «Отмена»/Esc закрывает диалог.
    let shared_exit = Arc::clone(&shared);
    window.on_close_requested(move || {
        let mut shared = shared_exit.lock().unwrap();
        if !shared.exit.open {
            shared.exit = model::exit_open();
        }
        slint::CloseRequestResponse::KeepWindowShown
    });
    let shared_exit = Arc::clone(&shared);
    ui.on_exit_leave(move || {
        let mut shared = shared_exit.lock().unwrap();
        if model::exit_leave(&mut shared.exit) {
            shared.quit_pending = true;
        }
    });
    let shared_exit = Arc::clone(&shared);
    ui.on_exit_stop(move || {
        let mut shared = shared_exit.lock().unwrap();
        if model::exit_stop_and_exit(&mut shared.exit) {
            shared.queue.push_back(QueuedIntent::StopSession);
        }
    });
    let shared_exit = Arc::clone(&shared);
    ui.on_exit_cancel(move || {
        model::exit_cancel(&mut shared_exit.lock().unwrap().exit);
    });
    // Модалка «Связь с ядром потеряна» (ТЗ R31): «Повторить» сбрасывает
    // backoff реконнекта и просит refresh (hello уходит при подключении);
    // «Диагностика» закрывает модалку и переходит в раздел Диагностика →
    // «Проверки» (тост «Ядро недоступно», если связи нет); Esc закрывает.
    let shared_link_lost = Arc::clone(&shared);
    ui.on_link_lost_retry(move || {
        let mut shared = shared_link_lost.lock().unwrap();
        if model::link_lost_retry(&mut shared.link_lost) {
            shared.reconnect_reset = true;
            shared.link_lost_retry_at = Some(std::time::Instant::now());
            shared.queue.push_back(QueuedIntent::Refresh);
        }
    });
    let shared_link_lost = Arc::clone(&shared);
    ui.on_link_lost_diagnostics(move || {
        link_lost_diagnostics(&mut shared_link_lost.lock().unwrap())
    });
    let shared_link_lost = Arc::clone(&shared);
    ui.on_link_lost_cancel(move || {
        model::link_lost_cancel(&mut shared_link_lost.lock().unwrap().link_lost);
    });
    // Модалка «Разрешить VPN один раз?» (ТЗ R32): кнопки шлют
    // `routing.respond` с токеном и ревизией решения; «Пропустить»/Esc —
    // Ignore если разрешён, иначе закрытие (тост или баннер).
    let shared_vpn = Arc::clone(&shared);
    ui.on_vpn_allow(move || {
        let mut shared = shared_vpn.lock().unwrap();
        if model::vpn_prompt_respond(&mut shared.vpn_prompt, model::VpnAction::AllowOnce) {
            let token = shared.vpn_prompt.token.clone();
            let rev = shared.vpn_prompt.config_rev;
            shared.queue.push_back(QueuedIntent::RespondAction {
                action: model::VpnAction::AllowOnce,
                token,
                expected_config_rev: rev,
            });
        }
    });
    let shared_vpn = Arc::clone(&shared);
    ui.on_vpn_change(move || {
        let mut shared = shared_vpn.lock().unwrap();
        if model::vpn_prompt_respond(&mut shared.vpn_prompt, model::VpnAction::ChangeProfile) {
            let token = shared.vpn_prompt.token.clone();
            let rev = shared.vpn_prompt.config_rev;
            shared.queue.push_back(QueuedIntent::RespondAction {
                action: model::VpnAction::ChangeProfile,
                token,
                expected_config_rev: rev,
            });
        }
    });
    let shared_vpn = Arc::clone(&shared);
    ui.on_vpn_skip(move || vpn_skip(&mut shared_vpn.lock().unwrap()));
    let shared_vpn = Arc::clone(&shared);
    ui.on_vpn_escape(move || vpn_skip(&mut shared_vpn.lock().unwrap()));
    let ui_weak = ui.as_weak();
    ui.on_disable_bypasses(move || {
        if let Some(ui) = ui_weak.upgrade() {
            ui.set_disable_modal_open(true);
        }
    });
    let shared_disable = Arc::clone(&shared);
    let ui_weak = ui.as_weak();
    ui.on_disable_chosen(move |index| {
        if let Some(ui) = ui_weak.upgrade() {
            ui.set_disable_modal_open(false);
        }
        if index == 1 {
            shared_disable.lock().unwrap().toast = "Скоро".to_string();
        }
    });
    // Экран 04 (ТЗ R12): выбор строки и переключатели — локально с признаком
    // изменений; «Отменить» возвращает сохранённое состояние; «Сохранить»
    // шлёт settings.patch только изменёнными ключами (или локальный тост).
    let shared_s04 = Arc::clone(&shared);
    ui.on_s04_chose_picked(move |index| {
        let mut shared = shared_s04.lock().unwrap();
        shared.screen04_form.chose = index.max(0) as usize;
        shared.screen04_dirty = shared.screen04_form != shared.screen04_saved;
    });
    let shared_s04 = Arc::clone(&shared);
    ui.on_s04_fallback_toggled(move || {
        let mut shared = shared_s04.lock().unwrap();
        shared.screen04_form.fallback_try = !shared.screen04_form.fallback_try;
        shared.screen04_dirty = shared.screen04_form != shared.screen04_saved;
    });
    let shared_s04 = Arc::clone(&shared);
    ui.on_s04_ask_toggled(move || {
        let mut shared = shared_s04.lock().unwrap();
        shared.screen04_form.ask_before = !shared.screen04_form.ask_before;
        shared.screen04_dirty = shared.screen04_form != shared.screen04_saved;
    });
    let shared_s04 = Arc::clone(&shared);
    ui.on_s04_checks_picked(move || {
        let mut shared = shared_s04.lock().unwrap();
        let count = fixtures::screen_04()["checks"]
            .as_array()
            .map_or(1, |v| v.len());
        shared.screen04_form.checks = (shared.screen04_form.checks + 1) % count.max(1);
        shared.screen04_dirty = shared.screen04_form != shared.screen04_saved;
    });
    let shared_s04 = Arc::clone(&shared);
    ui.on_s04_unknown_picked(move || {
        let mut shared = shared_s04.lock().unwrap();
        let count = fixtures::screen_04()["unknown"]
            .as_array()
            .map_or(1, |v| v.len());
        shared.screen04_form.unknown = (shared.screen04_form.unknown + 1) % count.max(1);
        shared.screen04_dirty = shared.screen04_form != shared.screen04_saved;
    });
    let shared_s04 = Arc::clone(&shared);
    ui.on_s04_reset(move || {
        let mut shared = shared_s04.lock().unwrap();
        shared.screen04_form = shared.screen04_saved;
        shared.screen04_dirty = false;
    });
    let shared_s04 = Arc::clone(&shared);
    ui.on_s04_save(move || {
        let mut shared = shared_s04.lock().unwrap();
        if shared.screen04_save_pending {
            return;
        }
        match model::screen_04_patch(&shared.screen04_form, &shared.screen04_saved) {
            None => {
                shared.screen04_saved = shared.screen04_form;
                shared.screen04_dirty = false;
                shared.toast = "Сохранено (локально)".to_string();
            }
            Some(patch) => {
                shared.screen04_save_pending = true;
                shared
                    .queue
                    .push_back(QueuedIntent::SettingsPatch { patch });
            }
        }
    });
    let shared_s04 = Arc::clone(&shared);
    ui.on_s04_more(move || {
        shared_s04.lock().unwrap().toast = "Скоро".to_string();
    });

    // Экран 05 (ТЗ R13): поиск, выбор строки, мини-меню действия, переключатель.
    let shared_s05 = Arc::clone(&shared);
    ui.on_s05_search_changed(move |text| {
        shared_s05.lock().unwrap().screen05_filter = text.to_string();
    });
    let shared_s05 = Arc::clone(&shared);
    ui.on_s05_row_picked(move |index| {
        let mut shared = shared_s05.lock().unwrap();
        // Индекс клика — в видимом списке; выбор храним в полном.
        let visible = model::screen_05_filter(&shared.screen05_rows, &shared.screen05_filter);
        if let Some(row) = visible.get(index.max(0) as usize)
            && let Some(full) = shared.screen05_rows.iter().position(|r| r.id == row.id)
        {
            shared.screen05_selected = full;
        }
    });
    let ui_weak = ui.as_weak();
    let shared_s05 = Arc::clone(&shared);
    ui.on_s05_action_picked(move |index| {
        // Клик по чипу: мини-меню применимых действий строки.
        let mut shared = shared_s05.lock().unwrap();
        let visible = model::screen_05_filter(&shared.screen05_rows, &shared.screen05_filter);
        let Some(row) = visible.get(index.max(0) as usize) else {
            return;
        };
        shared.screen05_menu = shared.screen05_rows.iter().position(|r| r.id == row.id);
        let Some(full) = shared.screen05_menu else {
            return;
        };
        let actions: Vec<slint::SharedString> = shared.screen05_rows[full]
            .actions
            .iter()
            .map(|action| action.as_str().into())
            .collect();
        if let Some(ui) = ui_weak.upgrade() {
            ui.set_s05_menu_title(shared.screen05_rows[full].title.clone().into());
            ui.set_s05_menu_actions(slint::ModelRc::from(actions.as_slice()));
            ui.set_s05_menu_open(true);
        }
    });
    let ui_weak = ui.as_weak();
    let shared_s05 = Arc::clone(&shared);
    ui.on_s05_menu_chosen(move |index| {
        let mut shared = shared_s05.lock().unwrap();
        if let Some(full) = shared.screen05_menu
            && model::screen_05_set_action(&mut shared.screen05_rows, full, index.max(0) as usize)
        {
            shared.toast = "Изменение применится после сохранения".to_string();
        }
        shared.screen05_menu = None;
        if let Some(ui) = ui_weak.upgrade() {
            ui.set_s05_menu_open(false);
        }
    });
    let ui_weak = ui.as_weak();
    let shared_s05 = Arc::clone(&shared);
    ui.on_s05_menu_close(move || {
        shared_s05.lock().unwrap().screen05_menu = None;
        if let Some(ui) = ui_weak.upgrade() {
            ui.set_s05_menu_open(false);
        }
    });
    let shared_s05 = Arc::clone(&shared);
    ui.on_s05_toggle_scheme(move || {
        let mut shared = shared_s05.lock().unwrap();
        shared.screen05_show_on_scheme = !shared.screen05_show_on_scheme;
    });

    // Диалог 47 «Добавить сайт» (ТЗ R47): вход — «+ Добавить сайт» экрана
    // 05; «Проверить правило» — предпросмотр, «Применить» — одна команда;
    // «Отмена»/Esc/фон закрывают без изменений.
    let shared_as = Arc::clone(&shared);
    ui.on_s05_add_site(move || {
        let mut shared = shared_as.lock().unwrap();
        model::add_site_open(&mut shared.add_site);
    });
    let shared_as = Arc::clone(&shared);
    ui.on_as_name_edited(move |text| {
        shared_as.lock().unwrap().add_site.name = text.to_string();
    });
    let shared_as = Arc::clone(&shared);
    ui.on_as_domain_edited(move |text| {
        shared_as.lock().unwrap().add_site.domain = text.to_string();
    });
    let shared_as = Arc::clone(&shared);
    ui.on_as_path_menu(move || {
        shared_as.lock().unwrap().as_path_menu = true;
    });
    let shared_as = Arc::clone(&shared);
    ui.on_as_path_pick(move |index| {
        let mut shared = shared_as.lock().unwrap();
        shared.as_path_menu = false;
        shared.add_site.path = (index.max(0) as usize).min(model::WHY_CONNECTIONS.len() - 1);
    });
    let shared_as = Arc::clone(&shared);
    ui.on_as_path_menu_close(move || {
        shared_as.lock().unwrap().as_path_menu = false;
    });
    let shared_as = Arc::clone(&shared);
    ui.on_as_toggle_pin(move || {
        let mut shared = shared_as.lock().unwrap();
        shared.add_site.pin = !shared.add_site.pin;
    });
    let shared_as = Arc::clone(&shared);
    ui.on_as_check(move || {
        let mut shared = shared_as.lock().unwrap();
        if model::add_site_can_check(&shared.add_site, &shared.screen05_rows) {
            shared.add_site.preview = true;
        }
    });
    let shared_as = Arc::clone(&shared);
    ui.on_as_preview_back(move || {
        model::add_site_preview_back(&mut shared_as.lock().unwrap().add_site);
    });
    let shared_as = Arc::clone(&shared);
    ui.on_as_apply(move || {
        let mut shared = shared_as.lock().unwrap();
        let profile_id = shared
            .snapshot
            .as_ref()
            .and_then(|value| value["profile"]["id"].as_str())
            .unwrap_or_default()
            .to_string();
        let patch = model::add_site_patch(&shared.add_site, &profile_id);
        model::add_site_submit(&mut shared, patch);
    });
    let shared_as = Arc::clone(&shared);
    ui.on_as_cancel(move || {
        model::add_site_cancel(&mut shared_as.lock().unwrap().add_site);
    });
    let shared_as = Arc::clone(&shared);
    ui.on_as_go_rule(move || {
        let mut shared = shared_as.lock().unwrap();
        // Конфликт: закрыть модалку и выделить существующую строку,
        // дубль правила не создаётся.
        let domain = model::add_site_normalize(&shared.add_site.domain);
        let conflict =
            model::add_site_conflict(&shared.screen05_rows, &domain, shared.add_site.path);
        model::add_site_cancel(&mut shared.add_site);
        if let Some((title, _)) = conflict
            && let Some(index) = shared
                .screen05_rows
                .iter()
                .position(|row| row.title == title)
        {
            shared.screen05_selected = index;
        }
    });

    // Экран 06 (§3.4): «Автоматически» — выбор узла политикой ядра
    // (connection.select с recommended_node); выбор строки — manual;
    // проверка узлов, отмена и перезапуск — connection.node_test/restart.
    let shared_s06 = Arc::clone(&shared);
    ui.on_s06_auto_toggled(move || {
        let mut shared = shared_s06.lock().unwrap();
        let nodes_reply = shared.data.get("connection.nodes");
        if !shared.screen06_auto {
            // Включение: рекомендованный узел ядра, иначе — заметка.
            let Some(recommended) = nodes_reply
                .as_ref()
                .and_then(|reply| reply["recommended_node"].as_str())
                .filter(|id| !id.is_empty())
            else {
                shared.screen06_check_note = "Ядро не предложило узел для автовыбора".to_string();
                shared.screen06_check_note_is_error = true;
                return;
            };
            shared.screen06_select_mode = "auto".to_string();
            shared.queue.push_back(pipe::QueuedIntent::NodeSelect {
                node_id: recommended.to_string(),
                mode: "auto".to_string(),
            });
        } else if let Some(active) = nodes_reply
            .as_ref()
            .and_then(|reply| reply["active_node"].as_str())
            .filter(|id| !id.is_empty())
        {
            // Выключение: возврат к активному узлу в ручном режиме.
            shared.screen06_select_mode = "manual".to_string();
            shared.queue.push_back(pipe::QueuedIntent::NodeSelect {
                node_id: active.to_string(),
                mode: "manual".to_string(),
            });
        } else {
            shared.screen06_auto = false;
        }
    });
    let shared_s06 = Arc::clone(&shared);
    ui.on_s06_node_picked(move |index| {
        let mut shared = shared_s06.lock().unwrap();
        let Some(node_id) =
            model::screen06_node_id(shared.data.get("connection.nodes").as_ref(), index as usize)
        else {
            return;
        };
        // Повторный выбор текущего без ожидающего — без команды.
        let snapshot = shared.snapshot.as_ref();
        let active = snapshot.and_then(|snap| snap["active_node"].as_str());
        let pending = snapshot.and_then(|snap| snap["pending_node"].as_str());
        if active == Some(node_id.as_str()) && pending.is_none_or(str::is_empty) {
            return;
        }
        shared.screen06_select_mode = "manual".to_string();
        shared.queue.push_back(pipe::QueuedIntent::NodeSelect {
            node_id,
            mode: "manual".to_string(),
        });
    });
    let shared_s06 = Arc::clone(&shared);
    ui.on_s06_check_node(move |index| {
        let mut shared = shared_s06.lock().unwrap();
        if shared.screen06_check_busy {
            return;
        }
        let Some(node_id) =
            model::screen06_node_id(shared.data.get("connection.nodes").as_ref(), index as usize)
        else {
            return;
        };
        shared.screen06_check_busy = true;
        shared.queue.push_back(pipe::QueuedIntent::NodeTestStart {
            node_id: Some(node_id),
        });
    });
    let shared_s06 = Arc::clone(&shared);
    ui.on_s06_check_all(move || {
        let mut shared = shared_s06.lock().unwrap();
        if shared.screen06_check_busy {
            return;
        }
        shared.screen06_check_busy = true;
        shared
            .queue
            .push_back(pipe::QueuedIntent::NodeTestStart { node_id: None });
    });
    let shared_s06 = Arc::clone(&shared);
    ui.on_s06_check_cancel(move || {
        let mut shared = shared_s06.lock().unwrap();
        let Some(operation_id) = shared.screen06_check_op.clone() else {
            return;
        };
        shared
            .queue
            .push_back(pipe::QueuedIntent::NodeTestCancel { operation_id });
    });
    let shared_s06 = Arc::clone(&shared);
    ui.on_s06_restart_now(move || {
        shared_s06
            .lock()
            .unwrap()
            .queue
            .push_back(pipe::QueuedIntent::NodeRestart);
    });
    let shared_s06 = Arc::clone(&shared);
    ui.on_s06_restart_later(move || {
        shared_s06.lock().unwrap().screen06_restart_dismissed = true;
    });

    // Блок подписки экрана 06 (ТЗ §3.3): «Обновить» — subscriptions.refresh
    // (busy до ответа); интервал −/+ и «Автообновление» — subscriptions.patch;
    // «Удалить» — subscriptions.remove (один клик). Все действия — по первой
    // записи subscriptions.list; ошибки ядра — тостом (в pipe.rs).
    let shared_s06 = Arc::clone(&shared);
    ui.on_s06_sub_refresh(move || {
        let mut shared = shared_s06.lock().unwrap();
        if shared.screen06_sub_busy {
            return;
        }
        let Some(id) = shared
            .data
            .get("subscriptions.list")
            .as_ref()
            .and_then(model::subscription_first_id)
        else {
            return;
        };
        shared.screen06_sub_busy = true;
        shared
            .queue
            .push_back(pipe::QueuedIntent::SubscriptionRefresh { id });
    });
    let shared_s06 = Arc::clone(&shared);
    ui.on_s06_sub_interval_changed(move |delta| {
        let mut shared = shared_s06.lock().unwrap();
        if shared.screen06_sub_busy {
            return;
        }
        let Some(reply) = shared.data.get("subscriptions.list") else {
            return;
        };
        let Some(id) = model::subscription_first_id(&reply) else {
            return;
        };
        let current = model::subscription_first_interval(&reply).unwrap_or(24);
        let hours = model::screen06_next_interval(current, delta);
        shared
            .queue
            .push_back(pipe::QueuedIntent::SubscriptionPatch {
                id,
                name: None,
                interval_hours: Some(hours),
                enabled: None,
            });
    });
    let shared_s06 = Arc::clone(&shared);
    ui.on_s06_sub_enabled_toggled(move || {
        let mut shared = shared_s06.lock().unwrap();
        if shared.screen06_sub_busy {
            return;
        }
        let Some(reply) = shared.data.get("subscriptions.list") else {
            return;
        };
        let Some(id) = model::subscription_first_id(&reply) else {
            return;
        };
        let enabled = model::subscription_first_enabled(&reply).unwrap_or(true);
        shared
            .queue
            .push_back(pipe::QueuedIntent::SubscriptionPatch {
                id,
                name: None,
                interval_hours: None,
                enabled: Some(!enabled),
            });
    });
    let shared_s06 = Arc::clone(&shared);
    ui.on_s06_sub_remove(move || {
        let mut shared = shared_s06.lock().unwrap();
        if shared.screen06_sub_busy {
            return;
        }
        let Some(id) = shared
            .data
            .get("subscriptions.list")
            .as_ref()
            .and_then(model::subscription_first_id)
        else {
            return;
        };
        shared
            .queue
            .push_back(pipe::QueuedIntent::SubscriptionRemove { id });
    });

    // Модалка 32 «Добавить сервер» (ТЗ R49, P0-h): вход — «+ Добавить»
    // экрана 06; «Проверить» — предпросмотр импорта
    // (`connection.import.preview`, ошибка валидации — под полем);
    // «Добавить» — commit (`connection.import.commit`) по digest
    // предпросмотра; «Отмена»/Esc/фон — закрыть без изменений. Адрес не
    // логируется и не попадает в тосты.
    let shared_s32 = Arc::clone(&shared);
    ui.on_s06_add_server(move || {
        let mut shared = shared_s32.lock().unwrap();
        model::screen32_open(&mut shared.screen32);
    });
    let shared_s32 = Arc::clone(&shared);
    ui.on_s32_cancel(move || {
        model::screen32_close(&mut shared_s32.lock().unwrap().screen32);
    });
    let shared_s32 = Arc::clone(&shared);
    ui.on_s32_source_clicked(move || {
        model::screen32_toggle_list(&mut shared_s32.lock().unwrap().screen32);
    });
    let shared_s32 = Arc::clone(&shared);
    ui.on_s32_source_pick(move |index| {
        let mut shared = shared_s32.lock().unwrap();
        if let Some(source) = model::SCREEN32_SOURCES.get(index.max(0) as usize) {
            model::screen32_set_source(&mut shared.screen32, source);
        }
    });
    let shared_s32 = Arc::clone(&shared);
    ui.on_s32_address_edited(move |text| {
        model::screen32_set_address(&mut shared_s32.lock().unwrap().screen32, text.as_str());
    });
    let shared_s32 = Arc::clone(&shared);
    ui.on_s32_name_edited(move |text| {
        model::screen32_set_name(&mut shared_s32.lock().unwrap().screen32, text.as_str());
    });
    let shared_s32 = Arc::clone(&shared);
    ui.on_s32_check(move || {
        let mut shared = shared_s32.lock().unwrap();
        match model::screen32_check_request(&shared.screen32) {
            Ok(input) => {
                model::screen32_begin_check(&mut shared.screen32);
                shared.data.clear("connection.import.preview");
                shared
                    .queue
                    .push_back(pipe::QueuedIntent::ImportPreview { input });
            }
            Err(error) => {
                shared.screen32.error = error;
            }
        }
    });
    let shared_s32 = Arc::clone(&shared);
    ui.on_s32_commit(move || {
        let mut shared = shared_s32.lock().unwrap();
        if let Some((input, digest)) = model::screen32_commit_request(&shared.screen32) {
            model::screen32_begin_commit(&mut shared.screen32);
            // Подписка (ТЗ §3.3): после успешного commit — переименование
            // до закрытия (subscriptions.list → subscriptions.patch).
            shared.screen32.rename = model::screen32_rename_request(&shared.screen32);
            shared
                .queue
                .push_back(pipe::QueuedIntent::ImportCommit { input, digest });
        }
    });

    // Экран 07 (ТЗ R15): выбор строки — локальный; «Установка →» — переход
    // на вкладку «Установка»; остальные кнопки — тост «Скоро» через `soon`.
    let shared_s07 = Arc::clone(&shared);
    ui.on_s07_row_picked(move |index| {
        shared_s07.lock().unwrap().screen07_selected = Some(index.max(0) as usize);
    });
    let shared_s07 = Arc::clone(&shared);
    ui.on_s07_install(move || {
        let mut shared = shared_s07.lock().unwrap();
        shared.nav.set_section(2);
        shared.nav.set_tab(2);
    });

    // Экран 08 (ТЗ R16): выбор пакетов — локальный; «Обновить список»
    // перечитывает modules.list (тост — по ответу запроса); «Проверить и
    // установить» — тост «Скоро» (операция install появится позже).
    let shared_s08 = Arc::clone(&shared);
    ui.on_s08_refresh(move || {
        let mut shared = shared_s08.lock().unwrap();
        shared.screen08_refresh_pending = true;
        shared
            .queue
            .push_back(QueuedIntent::Query("modules.list".to_string()));
    });
    let shared_s08 = Arc::clone(&shared);
    ui.on_s08_toggle(move |index| {
        let mut shared = shared_s08.lock().unwrap();
        if let Some(slot) = shared.screen08_selected.get_mut(index.max(0) as usize) {
            *slot = !*slot;
        }
    });
    let shared_s08 = Arc::clone(&shared);
    ui.on_s08_install(move || {
        shared_s08.lock().unwrap().toast = "Скоро".to_string();
    });

    // Экран 09 (ТЗ R17): проверка строки и «Проверить всё» — локально
    // (таймер на стороне Slint, исход по его колбэку); «Показать» —
    // раскрытие скрытых результатов.
    let shared_s09 = Arc::clone(&shared);
    ui.on_s09_check(move |index| {
        let mut shared = shared_s09.lock().unwrap();
        if shared.screen09_checking.is_some() || shared.screen09_check_all {
            return;
        }
        let index = index.max(0) as usize;
        if model::screen_09_start_check(&mut shared.screen09_rows, index) {
            shared.screen09_checking = Some(index);
        }
    });
    let shared_s09 = Arc::clone(&shared);
    ui.on_s09_check_done(move || {
        let mut shared = shared_s09.lock().unwrap();
        if let Some(index) = shared.screen09_checking.take() {
            model::screen_09_finish_check(&mut shared.screen09_rows, index);
            shared.toast = "Проверка завершена".to_string();
        }
    });
    let shared_s09 = Arc::clone(&shared);
    ui.on_s09_check_all(move || {
        let mut shared = shared_s09.lock().unwrap();
        if shared.screen09_check_all || shared.screen09_checking.is_some() {
            return;
        }
        if model::screen_09_start_all(&mut shared.screen09_rows) {
            shared.screen09_check_all = true;
        }
    });
    let shared_s09 = Arc::clone(&shared);
    ui.on_s09_check_all_done(move || {
        let mut shared = shared_s09.lock().unwrap();
        if shared.screen09_check_all {
            shared.screen09_check_all = false;
            model::screen_09_finish_all(&mut shared.screen09_rows);
            shared.toast = "Проверка завершена".to_string();
        }
    });
    let shared_s09 = Arc::clone(&shared);
    ui.on_s09_show_hidden(move || {
        let mut shared = shared_s09.lock().unwrap();
        shared.screen09_show_hidden = !shared.screen09_show_hidden;
    });

    // Экран 10 (ТЗ R18): «Пауза» копит события в pending, возобновление
    // переносит их в буфер и тостом показывает число; фильтры — локальные.
    let shared_s10 = Arc::clone(&shared);
    ui.on_s10_pause_toggle(move || {
        let mut shared = shared_s10.lock().unwrap();
        shared.screen10_paused = !shared.screen10_paused;
        if !shared.screen10_paused {
            let pipe::Shared {
                screen10_buffer,
                screen10_pending,
                ..
            } = &mut *shared;
            let shown = model::screen_10_resume(screen10_buffer, screen10_pending);
            shared.toast = model::shown_events_label(shown);
        }
    });
    let ui_weak = ui.as_weak();
    ui.on_s10_source_open(move || {
        if let Some(ui) = ui_weak.upgrade() {
            ui.set_s10_source_modal(true);
        }
    });
    let ui_weak = ui.as_weak();
    ui.on_s10_level_open(move || {
        if let Some(ui) = ui_weak.upgrade() {
            ui.set_s10_level_modal(true);
        }
    });
    let ui_weak = ui.as_weak();
    let shared_s10 = Arc::clone(&shared);
    ui.on_s10_source_chosen(move |index| {
        let mut shared = shared_s10.lock().unwrap();
        if let Some(ui) = ui_weak.upgrade() {
            ui.set_s10_source_modal(false);
        }
        shared.screen10_source = index.max(0) as usize;
    });
    let ui_weak = ui.as_weak();
    let shared_s10 = Arc::clone(&shared);
    ui.on_s10_level_chosen(move |index| {
        let mut shared = shared_s10.lock().unwrap();
        if let Some(ui) = ui_weak.upgrade() {
            ui.set_s10_level_modal(false);
        }
        shared.screen10_level = index.max(0) as usize;
    });
    let ui_weak = ui.as_weak();
    ui.on_s10_source_modal_close(move || {
        if let Some(ui) = ui_weak.upgrade() {
            ui.set_s10_source_modal(false);
        }
    });
    let ui_weak = ui.as_weak();
    ui.on_s10_level_modal_close(move || {
        if let Some(ui) = ui_weak.upgrade() {
            ui.set_s10_level_modal(false);
        }
    });
    let shared_s10 = Arc::clone(&shared);
    ui.on_s10_search_changed(move |text| {
        shared_s10.lock().unwrap().screen10_query = text.to_string();
    });
    let shared_s10 = Arc::clone(&shared);
    ui.on_s10_reset_filters(move || {
        let mut shared = shared_s10.lock().unwrap();
        shared.screen10_source = 0;
        shared.screen10_level = 0;
        shared.screen10_query = String::new();
    });
    let ui_weak = ui.as_weak();
    let shared_s10 = Arc::clone(&shared);
    ui.on_s10_export_open(move || {
        let shared = shared_s10.lock().unwrap();
        let visible = model::screen_10_filter(
            &shared.screen10_buffer,
            shared.screen10_source,
            shared.screen10_level,
            &shared.screen10_query,
        );
        let preview = model::export_csv(&visible);
        drop(shared);
        if let Some(ui) = ui_weak.upgrade() {
            ui.set_s10_export_preview(preview.into());
            ui.set_s10_export_modal(true);
        }
    });
    let ui_weak = ui.as_weak();
    let shared_s10 = Arc::clone(&shared);
    ui.on_s10_export_download(move || {
        let mut shared = shared_s10.lock().unwrap();
        let visible = model::screen_10_filter(
            &shared.screen10_buffer,
            shared.screen10_source,
            shared.screen10_level,
            &shared.screen10_query,
        );
        let csv = model::export_csv(&visible);
        let dir = export_dir();
        let path = dir.join("events.csv");
        let result = std::fs::create_dir_all(&dir).and_then(|_| std::fs::write(&path, csv));
        shared.toast = match result {
            Ok(()) => format!("Сохранено: {}", path.display()),
            Err(error) => format!("Экспорт: {error}"),
        };
        if let Some(ui) = ui_weak.upgrade() {
            ui.set_s10_export_modal(false);
        }
    });
    let ui_weak = ui.as_weak();
    ui.on_s10_export_close(move || {
        if let Some(ui) = ui_weak.upgrade() {
            ui.set_s10_export_modal(false);
        }
    });

    // Экран 11 (ТЗ R19): «Обновить» перечитывает routing.state и тостом
    // подтверждает; клик по строке раскрывает узел или выбирает примитив;
    // «Открыть» раскрывает и выбирает; «Копировать» — путь в буфер обмена.
    let shared_s11 = Arc::clone(&shared);
    ui.on_s11_refresh(move || {
        let mut shared = shared_s11.lock().unwrap();
        shared.toast = "Обновлено".to_string();
        shared
            .queue
            .push_back(QueuedIntent::Query("routing.state".to_string()));
    });
    let shared_s11 = Arc::clone(&shared);
    ui.on_s11_row_clicked(move |index| {
        let mut shared = shared_s11.lock().unwrap();
        let tree = model::screen_11_tree(&shared.data);
        let rows = model::screen_11_rows(&tree, &shared.screen11_expanded);
        let Some(row) = rows.get(index.max(0) as usize) else {
            return;
        };
        if row.kind != 0 {
            model::screen_11_toggle(&mut shared.screen11_expanded, &row.path);
        } else {
            shared.screen11_selected = Some(row.path.clone());
        }
    });
    let shared_s11 = Arc::clone(&shared);
    ui.on_s11_open(move |index| {
        let mut shared = shared_s11.lock().unwrap();
        let tree = model::screen_11_tree(&shared.data);
        let rows = model::screen_11_rows(&tree, &shared.screen11_expanded);
        let Some(row) = rows.get(index.max(0) as usize) else {
            return;
        };
        let pipe::Shared {
            screen11_expanded,
            screen11_selected,
            ..
        } = &mut *shared;
        model::screen_11_open(screen11_expanded, screen11_selected, &row.path);
    });
    let shared_s11 = Arc::clone(&shared);
    ui.on_s11_copy(move || {
        copy_selected_path(&mut shared_s11.lock().unwrap());
    });
    let shared_s11 = Arc::clone(&shared);
    ui.on_s11_copy_path(move || {
        copy_selected_path(&mut shared_s11.lock().unwrap());
    });

    // Экран 12 (ТЗ R20): выбор теста — локальный; «Запустить выбранные»
    // помечает выбранные «Ожидает запуска» и тостом сообщает о будущем
    // прогоне; «Отчёт» и «Проверить каталог» — тосты-заглушки (FIXTURE).
    let shared_s12 = Arc::clone(&shared);
    ui.on_s12_select(move |index| {
        let mut shared = shared_s12.lock().unwrap();
        let expanded = shared.screen12_expanded;
        model::screen_12_toggle_select(&mut shared.screen12_rows, index.max(0) as usize, expanded);
    });
    let shared_s12 = Arc::clone(&shared);
    ui.on_s12_expand(move || {
        let mut shared = shared_s12.lock().unwrap();
        shared.screen12_expanded = !shared.screen12_expanded;
    });
    let shared_s12 = Arc::clone(&shared);
    ui.on_s12_run(move || {
        let mut shared = shared_s12.lock().unwrap();
        if model::screen_12_selected_count(&shared.screen12_rows) == 0 {
            return;
        }
        model::screen_12_start(&mut shared.screen12_rows);
        shared.toast = "Тестовый прогон будет подключён позже".to_string();
    });
    let shared_s12 = Arc::clone(&shared);
    ui.on_s12_report(move || {
        shared_s12.lock().unwrap().toast = "Отчёт будет позже".to_string();
    });
    let shared_s12 = Arc::clone(&shared);
    ui.on_s12_check_catalog(move || {
        shared_s12.lock().unwrap().toast = "Каталог недоступен в этой сборке".to_string();
    });

    // Экран 13 (ТЗ R21): «Сверить заново» перечитывает core.hello и тостом
    // «Сверено» подтверждает; опрос пересобирает экран из кэша чтений.
    let shared_s13 = Arc::clone(&shared);
    ui.on_s13_recheck(move || {
        let mut shared = shared_s13.lock().unwrap();
        shared.toast = "Сверено".to_string();
        shared
            .queue
            .push_back(QueuedIntent::Query("core.hello".to_string()));
    });

    // Экран 15 (ТЗ R22): выбор способа захвата — локально с признаком
    // изменений; «Отменить» возвращает сохранённое состояние; «Применить»
    // шлёт settings.patch только изменёнными ключами (или локальный тост).
    let shared_s15 = Arc::clone(&shared);
    ui.on_s15_capture_picked(move |index| {
        shared_s15.lock().unwrap().screen15_form.capture = index.max(0) as usize;
    });
    let shared_s15 = Arc::clone(&shared);
    ui.on_s15_reset(move || {
        let mut shared = shared_s15.lock().unwrap();
        shared.screen15_form = shared.screen15_saved.clone();
    });
    let shared_s15 = Arc::clone(&shared);
    ui.on_s15_apply(move || {
        let mut shared = shared_s15.lock().unwrap();
        if shared.screen15_save_pending {
            return;
        }
        match model::screen_15_patch(&shared.screen15_form, &shared.screen15_saved) {
            None => {
                shared.screen15_saved = shared.screen15_form.clone();
                shared.toast = "Сохранено (локально)".to_string();
            }
            Some(patch) => {
                shared.screen15_save_pending = true;
                shared
                    .queue
                    .push_back(QueuedIntent::SettingsPatch15 { patch });
            }
        }
    });
    let shared_s15 = Arc::clone(&shared);
    ui.on_s15_browse(move || {
        shared_s15.lock().unwrap().toast = "Скоро".to_string();
    });
    let shared_s15 = Arc::clone(&shared);
    ui.on_s15_check(move || {
        shared_s15.lock().unwrap().toast = "Скоро".to_string();
    });
    let shared_s15 = Arc::clone(&shared);
    ui.on_s15_install(move || {
        let mut shared = shared_s15.lock().unwrap();
        shared.nav.set_section(2);
        shared.nav.set_tab(2);
    });

    // Экран 16 (ТЗ R23): переключатели разделов копии — локальная форма;
    // «Создать копию» — тост «Скоро» (FIXTURE): у контрактного
    // `transfer.export` нет параметра разделов; «Выбрать файл...» —
    // диалог 45 «Проверка резервной копии» (ТЗ R45).
    let shared_s16 = Arc::clone(&shared);
    ui.on_s16_toggle_appearance(move || {
        let mut shared = shared_s16.lock().unwrap();
        shared.screen16_form.appearance = !shared.screen16_form.appearance;
    });
    let shared_s16 = Arc::clone(&shared);
    ui.on_s16_toggle_profiles(move || {
        let mut shared = shared_s16.lock().unwrap();
        shared.screen16_form.profiles = !shared.screen16_form.profiles;
    });
    let shared_s16 = Arc::clone(&shared);
    ui.on_s16_toggle_scenarios(move || {
        let mut shared = shared_s16.lock().unwrap();
        shared.screen16_form.scenarios = !shared.screen16_form.scenarios;
    });
    let shared_s16 = Arc::clone(&shared);
    ui.on_s16_create(move || {
        shared_s16.lock().unwrap().toast = "Скоро".to_string();
    });
    // Диалог 45 (ТЗ R45): «Выбрать файл...» открывает проверку резервной
    // копии (чтение `transfer.analyze`); путь — соглашение фикстуры 45,
    // в UI не показывается.
    let ui_weak = ui.as_weak();
    let shared_s16 = Arc::clone(&shared);
    ui.on_s16_pick_file(move || {
        let mut shared = shared_s16.lock().unwrap();
        model::backup_open(&mut shared);
        if let Some(ui) = ui_weak.upgrade() {
            apply_backup_check(&ui, &shared.backup_check, &model::backup_servers(&shared));
        }
    });
    // Диалог 45: отмена/перепроверка/восстановление и пикер серверов-замен.
    let ui_weak = ui.as_weak();
    let shared_bc = Arc::clone(&shared);
    ui.on_bc_cancel(move || {
        let mut shared = shared_bc.lock().unwrap();
        model::backup_cancel(&mut shared);
        if let Some(ui) = ui_weak.upgrade() {
            apply_backup_check(&ui, &shared.backup_check, &model::backup_servers(&shared));
        }
    });
    let ui_weak = ui.as_weak();
    let shared_bc = Arc::clone(&shared);
    ui.on_bc_recheck(move || {
        let mut shared = shared_bc.lock().unwrap();
        model::backup_recheck(&mut shared);
        if let Some(ui) = ui_weak.upgrade() {
            apply_backup_check(&ui, &shared.backup_check, &model::backup_servers(&shared));
        }
    });
    let ui_weak = ui.as_weak();
    let shared_bc = Arc::clone(&shared);
    ui.on_bc_restore(move || {
        let mut shared = shared_bc.lock().unwrap();
        model::backup_restore(&mut shared);
        if let Some(ui) = ui_weak.upgrade() {
            apply_backup_check(&ui, &shared.backup_check, &model::backup_servers(&shared));
        }
    });
    let ui_weak = ui.as_weak();
    let shared_bc = Arc::clone(&shared);
    ui.on_bc_pick_server(move || {
        let mut shared = shared_bc.lock().unwrap();
        model::backup_pick_server(&mut shared);
        if let Some(ui) = ui_weak.upgrade() {
            apply_backup_check(&ui, &shared.backup_check, &model::backup_servers(&shared));
        }
    });
    let ui_weak = ui.as_weak();
    let shared_bc = Arc::clone(&shared);
    ui.on_bc_server_picked(move |index| {
        let mut shared = shared_bc.lock().unwrap();
        let servers = model::backup_servers(&shared);
        if let Some(name) = servers.get(index.max(0) as usize) {
            model::backup_server_picked(&mut shared, name);
        }
        if let Some(ui) = ui_weak.upgrade() {
            apply_backup_check(&ui, &shared.backup_check, &servers);
        }
    });
    let ui_weak = ui.as_weak();
    let shared_bc = Arc::clone(&shared);
    ui.on_bc_picker_close(move || {
        let mut shared = shared_bc.lock().unwrap();
        model::backup_picker_close(&mut shared);
        if let Some(ui) = ui_weak.upgrade() {
            apply_backup_check(&ui, &shared.backup_check, &model::backup_servers(&shared));
        }
    });

    // Экран 17 (ТЗ R24): «Проверить обновления» шлёт `updater.check`
    // (Intent::Call); «Подробнее»/«Выбрать» — тост «Скоро»; primary-кнопка
    // панели «Обновление ядра» (ТЗ R46) открывает диалог 46; тумблер
    // «Проверять автоматически» — локальный (ключа в настройках ядра нет).
    let shared_s17 = Arc::clone(&shared);
    ui.on_s17_check(move || {
        shared_s17
            .lock()
            .unwrap()
            .queue
            .push_back(QueuedIntent::UpdaterCheck);
    });
    let shared_s17 = Arc::clone(&shared);
    ui.on_s17_more(move || {
        shared_s17.lock().unwrap().toast = "Скоро".to_string();
    });
    let shared_s17 = Arc::clone(&shared);
    ui.on_s17_choose(move || {
        shared_s17.lock().unwrap().toast = "Скоро".to_string();
    });
    let shared_s17 = Arc::clone(&shared);
    ui.on_s17_update_later(move || {
        model::update_open(&mut shared_s17.lock().unwrap());
    });
    let shared_s17 = Arc::clone(&shared);
    ui.on_s17_show_update(move || {
        model::update_show(&mut shared_s17.lock().unwrap());
    });
    let shared_ud = Arc::clone(&shared);
    ui.on_ud_collapse(move || {
        model::update_collapse(&mut shared_ud.lock().unwrap());
    });
    let shared_ud = Arc::clone(&shared);
    ui.on_ud_retry(move || {
        model::update_retry(&mut shared_ud.lock().unwrap());
    });
    let shared_ud = Arc::clone(&shared);
    ui.on_ud_close(move || {
        model::update_close_error(&mut shared_ud.lock().unwrap());
    });
    let shared_s17 = Arc::clone(&shared);
    ui.on_s17_toggle_auto(move || {
        let mut shared = shared_s17.lock().unwrap();
        shared.screen17_auto_check = !shared.screen17_auto_check;
    });

    // «Версия» ядра (экран 18): из кэша core.hello, иначе «недоступно».
    let shared_version = Arc::clone(&shared);
    ui.on_core_version_request(move || {
        let mut shared = shared_version.lock().unwrap();
        let version = shared
            .data
            .get("core.hello")
            .and_then(|hello| hello["core_version"].as_str().map(str::to_string));
        shared.toast = match version {
            Some(version) => format!("Ядро: {version}"),
            None => "Ядро: недоступно".to_string(),
        };
    });

    // Опрашивание общего состояния: снимок/баннер/тост/навигация → свойства UI.
    // Опрос общего состояния: поток шлёт обновления в цикл событий
    // (`invoke_from_event_loop`); `Timer::start` вне контекста компонента не работает.
    let ui_weak = ui.as_weak();
    let shared_poll = Arc::clone(&shared);
    let theme_choice_poll = Arc::clone(&theme_choice);
    std::thread::spawn(move || {
        loop {
            std::thread::sleep(Duration::from_millis(100));
            let ui_weak = ui_weak.clone();
            let shared_poll = Arc::clone(&shared_poll);
            let theme_choice_poll = Arc::clone(&theme_choice_poll);
            if slint::invoke_from_event_loop(move || {
                let Some(ui) = ui_weak.upgrade() else { return };
                let mut shared = shared_poll.lock().unwrap();
                // Запрос выхода (ТЗ R30): «Выйти» либо Ack Applied остановки.
                if shared.quit_pending {
                    let _ = slint::quit_event_loop();
                    return;
                }
                // Экран 25 (ТЗ R35): скрытое или свёрнутое окно не
                // опрашивает connections.list.
                shared.traffic_poll = hwnd.is_none_or(|hwnd| unsafe {
                    IsWindowVisible(hwnd as windows_sys::Win32::Foundation::HWND) != 0
                        && IsIconic(hwnd as windows_sys::Win32::Foundation::HWND) == 0
                });
                let ui_model = shared.ui_model();
                let snapshot = shared.snapshot.clone();
                // Блокировка «Подключить» снимается при изменении сеанса.
                if shared.connect_pending
                    && snapshot
                        .as_ref()
                        .and_then(|value| value["session"].as_str())
                        != Some("stopped")
                {
                    shared.connect_pending = false;
                }
                ui.set_link_chip(ui_model.link_chip.into());
                // Баннер экрана 36 (ТЗ R32: истечение/смена/пропуск)
                // перекрывает баннер снимка, пока установлен.
                let (banner_text, banner_tone) = if !shared.vpn_banner.is_empty() {
                    (shared.vpn_banner.clone(), 1u8)
                } else if !shared.routes_banner.is_empty() {
                    (shared.routes_banner.clone(), 1u8)
                } else {
                    (ui_model.banner_text, ui_model.banner_tone)
                };
                ui.set_banner_text(banner_text.into());
                ui.set_banner_tone(i32::from(banner_tone));
                ui.set_link_lost(ui_model.link_lost);
                ui.set_snapshot_stale(ui_model.snapshot_stale);
                // Модалка «Разрешить VPN один раз?» (ТЗ R32): отсчёт раз в
                // секунду (опрос 100 мс); истечение закрывает окно с баннером;
                // кнопки — только из `allowed`.
                let elapsed = shared
                    .vpn_prompt
                    .started_at
                    .map(|at| at.elapsed().as_secs().min(u64::from(u32::MAX)) as u32)
                    .unwrap_or(0);
                let remaining = model::vpn_prompt_remaining(&shared.vpn_prompt, elapsed);
                if shared.vpn_prompt.open && remaining == 0 {
                    model::vpn_prompt_expire(&mut shared.vpn_prompt);
                    shared.vpn_banner = model::VPN_EXPIRED_BANNER.to_string();
                }
                let view = model::vpn_prompt_view(&shared.vpn_prompt, remaining);
                apply_vpn_prompt(&ui, &view);
                // Модалка «Связь с ядром потеряна» (ТЗ R31): открывается
                // переходом в потерянное состояние (link lost / snapshot
                // stale), закрывается новым успешным снимком; Esc закрывает
                // и оставляет баннер; «Повторить» — 5 с без успеха.
                let lost = ui_model.link_lost || ui_model.snapshot_stale;
                if lost && !shared.link_lost_was {
                    shared.link_lost = model::link_lost_open(snapshot.as_ref());
                    shared.link_lost_was = true;
                } else if !lost {
                    shared.link_lost_was = false;
                    if shared.link_lost.open {
                        model::link_lost_success(&mut shared.link_lost);
                    }
                }
                if shared.link_lost.retrying
                    && shared
                        .link_lost_retry_at
                        .is_some_and(|at| at.elapsed() >= Duration::from_secs(5))
                {
                    model::link_lost_retry_failed(&mut shared.link_lost);
                    shared.link_lost_retry_at = None;
                }
                ui.set_link_lost_visible(shared.link_lost.open);
                ui.set_link_lost_body(model::link_lost_body(&shared.link_lost).into());
                ui.set_link_lost_retrying(shared.link_lost.retrying);
                // Тост экрана 24 (ТЗ R27): «Сохранено» показывается 3 с.
                if let Some(at) = shared.home24.toast_at
                    && at.elapsed() >= Duration::from_secs(3)
                {
                    shared.home24.toast_at = None;
                    if shared.toast == shared.home24.toast {
                        shared.toast = String::new();
                    }
                }
                // Тост экрана 28 (ТЗ R28): «Сохранено» показывается 3 с.
                if let Some(at) = shared.screen28.toast_at
                    && at.elapsed() >= Duration::from_secs(3)
                {
                    shared.screen28.toast_at = None;
                    if shared.toast == shared.screen28.toast {
                        shared.toast = String::new();
                    }
                }
                ui.set_toast(shared.toast.clone().into());
                // Экран 33 (ТЗ R29): видимость, автозапуск и профиль —
                // локальное состояние; тексты ставятся на старте.
                ui.set_welcome_visible(shared.welcome.visible);
                ui.set_welcome_autostart(shared.welcome.autostart);
                ui.set_welcome_profile_name(shared.welcome.profile_name.clone().into());
                ui.set_welcome_picker_open(shared.welcome.profile_picker_open);
                // Диалог выхода (ТЗ R30): видимость, фаза, баннер.
                ui.set_exit_visible(shared.exit.open);
                ui.set_exit_phase(shared.exit.phase.index());
                ui.set_exit_message(shared.exit.message.clone().into());
                // Шторка 37 (ТЗ R33): с модалками не стекается — при открытом
                // диалоге закрывается; видимость держится 170 мс после
                // закрытия (анимация исчезновения); уменьшенное движение —
                // без анимации.
                if shared.welcome.visible
                    || shared.exit.open
                    || shared.link_lost.open
                    || shared.vpn_prompt.open
                {
                    model::compare_close(&mut shared.compare);
                }
                let closing = shared
                    .compare_close_at
                    .is_some_and(|at| at.elapsed() < Duration::from_millis(170));
                if !closing {
                    shared.compare_close_at = None;
                }
                apply_compare(&ui, &shared.compare);
                ui.set_compare_open(shared.compare.open);
                ui.set_compare_closing(closing);
                ui.set_compare_animate(shared.settings.motion_idx != 2);
                // Шторка 29 (ТЗ R38): с модалками не стекается — при открытом
                // диалоге закрывается; видимость держится 170 мс после
                // закрытия; уменьшенное движение — без анимации.
                if shared.welcome.visible
                    || shared.exit.open
                    || shared.link_lost.open
                    || shared.vpn_prompt.open
                {
                    model::why_close(&mut shared.why);
                }
                let why_closing = shared
                    .why_close_at
                    .is_some_and(|at| at.elapsed() < Duration::from_millis(170));
                if !why_closing {
                    shared.why_close_at = None;
                }
                apply_why(&ui, &shared.why);
                ui.set_why_open(shared.why.open);
                ui.set_why_closing(why_closing);
                ui.set_why_animate(shared.settings.motion_idx != 2);
                // Диалог 43 (ТЗ R43): предпросмотр правила перед копией.
                apply_rule_preview(&ui, &shared.rule_preview);
                // Диалог 44 (ТЗ R44): «Создать сценарий» поверх экрана 28.
                apply_create_scenario(&ui, &shared.new_scenario);
                // Диалог 30 (ТЗ R39): подтверждение перехода на профиль
                // поверх экрана 03; ack ставит закрытие/баннер/тост.
                apply_profile_switch(&ui, &shared.profile_switch);
                // Диалог 31 (ТЗ R40): pending в снимке — открыть/закрыть
                // диалог; заметка в шапке схемы — до следующей генерации.
                model::pending_profile_sync(&mut shared, snapshot.as_ref());
                apply_pending_profile(&ui, &shared.pending_profile);
                ui.set_pending_note(
                    snapshot
                        .as_ref()
                        .and_then(model::pending_note)
                        .unwrap_or_default()
                        .into(),
                );
                // Навигация (R8): вкладки раздела и экран.
                let nav = &shared.nav;
                ui.set_current_section(nav.section as i32);
                ui.set_current_tab(nav.current_tab() as i32);
                let titles: Vec<slint::SharedString> =
                    nav.tab_titles().into_iter().map(Into::into).collect();
                ui.set_tabs(titles.as_slice().into());
                let show_40 = snapshot
                    .as_ref()
                    .map(|value| model::screen_40(&value["link"], &value["session"]))
                    .unwrap_or(false);
                let screen = nav.screen();
                let (
                    show40,
                    show14,
                    show18,
                    show01,
                    show02,
                    show03,
                    show04,
                    show05,
                    show06,
                    show07,
                    stub,
                ) = match nav.stub.clone() {
                    Some(stub) => (
                        false, false, false, false, false, false, false, false, false, false, stub,
                    ),
                    None => match screen {
                        "40" => (
                            show_40,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            String::new(),
                        ),
                        "01" => {
                            let running = snapshot
                                .as_ref()
                                .map(|value| model::session_is_running(&value["session"]))
                                .unwrap_or(false);
                            if running {
                                (
                                    false,
                                    false,
                                    false,
                                    true,
                                    false,
                                    false,
                                    false,
                                    false,
                                    false,
                                    false,
                                    String::new(),
                                )
                            } else if show_40 {
                                (
                                    true,
                                    false,
                                    false,
                                    false,
                                    false,
                                    false,
                                    false,
                                    false,
                                    false,
                                    false,
                                    String::new(),
                                )
                            } else {
                                (
                                    false,
                                    false,
                                    false,
                                    false,
                                    false,
                                    false,
                                    false,
                                    false,
                                    false,
                                    false,
                                    nav.tabs()[nav.current_tab()].title.to_string(),
                                )
                            }
                        }
                        // «Сеанс» показывается при любом состоянии сеанса:
                        // stopped — «Остановлено», «—», кнопки неактивны.
                        "02" => (
                            false,
                            false,
                            false,
                            false,
                            true,
                            false,
                            false,
                            false,
                            false,
                            false,
                            String::new(),
                        ),
                        "03" => (
                            false,
                            false,
                            false,
                            false,
                            false,
                            true,
                            false,
                            false,
                            false,
                            false,
                            String::new(),
                        ),
                        "04" => (
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            true,
                            false,
                            false,
                            false,
                            String::new(),
                        ),
                        "05" => (
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            true,
                            false,
                            false,
                            String::new(),
                        ),
                        "06" => (
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            true,
                            false,
                            String::new(),
                        ),
                        "07" => (
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            true,
                            String::new(),
                        ),
                        // Вкладки «Установка»/«События»/«Маркеры»/
                        // «Испытания»/«Контракт»/«Сеть»/«Перенос»: экраны
                        // реализованы, заглушки нет (ТЗ POLISH 2 — раньше
                        // их перехватывала ветка `_` с заголовком вкладки).
                        "08" | "10" | "11" | "12" | "13" | "15" | "17" => (
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            String::new(),
                        ),
                        "09" => (
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            String::new(),
                        ),
                        "14" => (
                            false,
                            true,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            String::new(),
                        ),
                        "16" => (
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            String::new(),
                        ),
                        "18" => (
                            false,
                            false,
                            true,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            String::new(),
                        ),
                        // «Настроить главную» (ТЗ R27): экран 24, заглушки нет.
                        "24" => (
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            String::new(),
                        ),
                        // «Сценарии» (ТЗ R28): экран 28, заглушки нет.
                        "28" => (
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            String::new(),
                        ),
                        _ => (
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            false,
                            nav.tabs()[nav.current_tab()].title.to_string(),
                        ),
                    },
                };
                ui.set_show_40(show40);
                ui.set_show_14(show14);
                ui.set_show_18(show18);
                ui.set_show_02(show02);
                // Экран 23 перекрывает мастер и экран 03 (ТЗ R26).
                ui.set_show_03(show03 && !shared.adv_open);
                ui.set_show_04(show04);
                ui.set_show_05(show05);
                ui.set_show_06(show06);
                ui.set_show_07(show07);
                // Экран 08: вкладка «Установка» без заглушки.
                let show08 = stub.is_empty() && screen == "08";
                ui.set_show_08(show08);
                // Экран 09: вкладка «Проверки» без заглушки.
                let show09 = stub.is_empty() && screen == "09";
                ui.set_show_09(show09);
                // Экран 10: вкладка «События» без заглушки.
                let show10 = stub.is_empty() && screen == "10";
                ui.set_show_10(show10);
                // Экран 11: вкладка «Маркеры» без заглушки.
                let show11 = stub.is_empty() && screen == "11";
                ui.set_show_11(show11);
                // Экран 12: вкладка «Испытания» без заглушки.
                let show12 = stub.is_empty() && screen == "12";
                ui.set_show_12(show12);
                // Экран 13: вкладка «Контракт» без заглушки.
                let show13 = stub.is_empty() && screen == "13";
                ui.set_show_13(show13);
                // Экран 15: вкладка «Сеть» без заглушки.
                let show15 = stub.is_empty() && screen == "15";
                ui.set_show_15(show15);
                // Экран 16: вкладка «Перенос» без заглушки.
                let show16 = stub.is_empty() && screen == "16";
                ui.set_show_16(show16);
                // Экран 17: вкладка «Обновления» без заглушки.
                let show17 = stub.is_empty() && screen == "17";
                ui.set_show_17(show17);
                // Экран 24 «Настроить главную» (ТЗ R27): вкладка «Настроить
                // главную»; раскладка локальная, сетевых команд нет.
                let show24 = stub.is_empty() && screen == "24";
                // Экран 28 «Сценарии» (ТЗ R28): вкладка «Сценарии»; список
                // локальный, сетевых команд нет.
                let show28 = stub.is_empty() && screen == "28";
                ui.set_stub_title(stub.into());
                // Мастер «Создать профиль» (ТЗ R25): поверх экрана 03;
                // черновик и меню — в памяти процесса. Экран 23 (ТЗ R26)
                // перекрывает мастер; «К простому виду» возвращает к шагу 20.
                ui.set_show_wizard(shared.wizard_open && !shared.adv_open);
                ui.set_show_23(shared.adv_open);
                if shared.adv_open {
                    apply_screen_23(&ui, &shared.adv_data, shared.adv_menu);
                }
                ui.set_show_24(show24);
                if show24 {
                    apply_screen_24(&ui, &shared.home24);
                }
                ui.set_show_28(show28);
                if show28 {
                    apply_screen_28(&ui, &shared.screen28);
                }
                if shared.wizard_open {
                    apply_wizard(&ui, &shared.wizard_draft, shared.wizard_menu);
                }
                apply_exception_dialog(&ui, &shared.exc_dialog, shared.exc_menu);
                apply_add_site_dialog(&ui, &shared.add_site, &shared.screen05_rows);
                ui.set_as_path_menu_open(shared.as_path_menu);
                // Модалка 32 (ТЗ R49, P0-h): «Добавить сервер» поверх
                // экрана 06; ответ предпросмотра разбирается из кэша
                // (повторное заимствование — дискретные поля guard'а).
                let s32_shared: &mut pipe::Shared = &mut shared;
                model::screen32_sync(&mut s32_shared.screen32, &s32_shared.data);
                apply_screen32(&ui, &s32_shared.screen32);
                // Диалог 48 (ТЗ R48): «Уведомления» поверх экрана 14.
                apply_notifications_dialog(&ui, &shared.notifications);
                // Данные экрана 01: профили из кэша (P0-a: без кэша — чипы
                // пусты, без фикстура), режим/профиль — локальный выбор
                // поверх снимка; пути и сервисы — из кэша routing.state
                // (REAL), без него — фикстура.
                let data01 = if show01 {
                    snapshot.as_ref().and_then(|value| {
                        let profiles_list = shared.data.get("profiles.list");
                        model::screen_01_with_routing(
                            value,
                            profiles_list.as_ref(),
                            shared.screen01_profile,
                            shared.screen01_mode,
                            shared.data.get("routing.state").as_ref(),
                            shared.data.get("state.get").as_ref(),
                        )
                    })
                } else {
                    None
                };
                // Экран 25 «Трафик» (ТЗ R35): вид «Трафик» вкладки
                // «Схема»; опрос connections.list живёт в потоке pipe и
                // идёт только пока экран активен и окно не свёрнуто.
                let view = model::view_kind(shared.screen01_view);
                let show25 = data01.is_some() && view == model::ViewKind::Traffic;
                let show26 = data01.is_some() && view == model::ViewKind::Table;
                let show27 = data01.is_some() && view == model::ViewKind::Explain;
                shared.traffic_view_active = show25 || show26;
                ui.set_show_01(data01.is_some() && view == model::ViewKind::Schema);
                ui.set_show_25(show25);
                ui.set_show_26(show26);
                ui.set_show_27(show27);
                if let Some(mut data) = data01 {
                    // Ручной режим (ТЗ R41): тумблеры — локальное состояние
                    // Shared, сбрасывается на следующем снимке.
                    if data.mode == model::ModeKind::Manual
                        && let Some(routes) = shared.screen01_routes
                    {
                        model::set_routes(&mut data, routes);
                    }
                    shared.screen01_service_names = data
                        .services
                        .iter()
                        .map(|service| service.name.clone())
                        .collect();
                    let group = if data.mode == model::ModeKind::Manual {
                        fixtures::screen_41()["group"].clone()
                    } else {
                        fixtures::screen_01()["group"].clone()
                    };
                    apply_screen_01(&ui, &data, &group);
                    ui.set_disable_text(model::disable_scope_text(&data.paths).into());
                }
                if show25 {
                    let fixture25 = fixtures::screen_25();
                    let note = fixture25["note"].as_str().unwrap_or_default();
                    let data25 =
                        model::traffic_view(&shared.traffic_flows, &shared.traffic_history, note);
                    apply_screen_25(
                        &ui,
                        &data25,
                        shared.screen01_view,
                        shared.traffic_path_selected,
                    );
                }
                // Экран 26 «Активные потоки» (ТЗ R36): вид «Таблица»;
                // потоки — из кэша `connections.list` (опрос тот же, что у
                // экрана 25), заметка — фикстура или ошибка ядра.
                if show26 {
                    let fixture26 = fixtures::screen_26();
                    let note = match shared.data.error("connections.list") {
                        Some(reason) => format!("Ядро не ответило: {reason}"),
                        None => fixture26["note"].as_str().unwrap_or_default().to_string(),
                    };
                    let secs = std::time::SystemTime::now()
                        .duration_since(std::time::UNIX_EPOCH)
                        .unwrap_or_default()
                        .as_secs();
                    let table = crate::traffic::table_data(
                        &shared.traffic_flows,
                        &note,
                        &model::format_clock_secs_local(secs),
                        shared.table_sort,
                        shared.table_sort_desc,
                        shared.table_selected.as_deref(),
                    );
                    apply_screen_26(&ui, &model::screen_26_data(&table), shared.screen01_view);
                }
                // Экран 27 «Разбор маршрута» (ТЗ R37): вид «Разбор»; шаги —
                // из кэша `reachability.explain` (если есть), иначе фикстура;
                // выбор и время «Проверено» — локальные.
                if show27 {
                    let response = shared.data.get("reachability.explain");
                    let data27 = model::screen_27_data(
                        response.as_ref(),
                        shared.screen27_selected,
                        shared.screen27_checked_at.as_deref(),
                    );
                    apply_screen_27(&ui, &data27, shared.screen01_view);
                }
                // Данные экрана 02: ожидание снимается при изменении сеанса;
                // uptime — из снимка либо локальный тик (раз в 30 с); фикстур
                // больше нет: захват — settings.get, задержка — health.get,
                // узел — state.get/снимок, события — пусто.
                if show02 {
                    if shared.screen02_pending.is_some()
                        && snapshot
                            .as_ref()
                            .and_then(|value| value["session"].as_str())
                            != shared.screen02_pending_session.as_deref()
                    {
                        shared.screen02_pending = None;
                        shared.screen02_pending_session = None;
                    }
                    let running = snapshot
                        .as_ref()
                        .map(|value| model::session_is_running(&value["session"]))
                        .unwrap_or(false);
                    let now = std::time::SystemTime::now();
                    let uptime = match snapshot.as_ref().and_then(model::uptime_seconds) {
                        Some(secs) => Some(secs),
                        None if running => {
                            let need = shared.uptime_shown_at.is_none_or(|at| {
                                now.duration_since(at).unwrap_or_default().as_secs() >= 30
                            });
                            if need {
                                shared.uptime_shown_at = Some(now);
                                // P6-fix: uptime — от локального момента
                                // наблюдения сеанса в running; фикстура
                                // (5040 с) больше не даёт базу.
                                shared.s02_uptime = shared
                                    .session_running_since
                                    .map(|since| since.elapsed().as_secs());
                            }
                            shared.s02_uptime
                        }
                        None => {
                            shared.s02_uptime = None;
                            shared.uptime_shown_at = None;
                            None
                        }
                    };
                    // P0-a: имя профиля — из снимка; список — только из кэша.
                    let data = model::screen_02(
                        snapshot.as_ref(),
                        shared.data.get("state.get").as_ref(),
                        shared.data.get("settings.get").as_ref(),
                        shared.screen02_pending.as_deref(),
                        uptime,
                        shared.data.get("profiles.list").as_ref(),
                        shared
                            .data
                            .get("health.get")
                            .and_then(|h| h["latency_ms"].as_u64()),
                    );
                    apply_screen_02(&ui, &data);
                }
                // Данные экрана 03: шаблоны — каталог, активный — по снимку,
                // «Мои профили» — из кэша profiles.list (не-builtin).
                if show03 {
                    let profiles_list = shared.data.get("profiles.list");
                    let data03 = model::screen_03(snapshot.as_ref(), profiles_list.as_ref(), None);
                    apply_screen_03(&ui, &data03);
                }
                // Данные экрана 04: источник — снимок и settings.get; пока
                // форма не изменена, она следует за источником.
                if show04 {
                    let settings_get = shared.data.get("settings.get");
                    let source = model::screen_04_source(snapshot.as_ref(), settings_get.as_ref());
                    if !shared.screen04_dirty && source != shared.screen04_saved {
                        shared.screen04_saved = source;
                        shared.screen04_form = source;
                    }
                    let data04 = model::screen_04_data(
                        &shared.screen04_form,
                        shared.screen04_dirty,
                        shared.screen04_save_pending,
                        shared.screen04_stale,
                    );
                    apply_screen_04(&ui, &data04);
                }
                // Данные экрана 05: строки и выбор — локальные (FIXTURE),
                // реальных методов списка сервисов в контракте нет.
                if show05 {
                    let data05 = model::screen_05_data(
                        &shared.screen05_rows,
                        &shared.screen05_filter,
                        shared.screen05_selected,
                        shared.screen05_show_on_scheme,
                    );
                    apply_screen_05(&ui, &data05);
                }
                // Данные экрана 06: узлы — из кэша connection.nodes (REAL)
                // или каталога снимка; готовность — по свежим проверкам
                // запроса (§3.4); «Автоматически» — локальный переключатель;
                // подписка (ТЗ §3.3) — кэш subscriptions.list; без данных —
                // фикстура. Плашка перезапуска — из снимка, пока
                // pending_node отличается от applied_node (§3.4).
                if show06 {
                    if !shared.screen06_restart_dismissed
                        && let Some(snap) = snapshot.as_ref()
                        && let Some(pending) =
                            snap["pending_node"].as_str().filter(|id| !id.is_empty())
                        && snap["applied_node"].as_str() != Some(pending)
                    {
                        let name = model::screen06_node_name(
                            shared.data.get("connection.nodes").as_ref(),
                            pending,
                        );
                        shared.screen06_restart_reason = format!(
                            "Выбран узел «{name}», ожидает применения — нужен перезапуск сеанса."
                        );
                    }
                    let now_secs = std::time::SystemTime::now()
                        .duration_since(std::time::UNIX_EPOCH)
                        .unwrap_or_default()
                        .as_secs();
                    let mut data06 = model::screen_06_live(
                        shared.screen06_auto,
                        shared.data.get("connection.nodes").as_ref(),
                        snapshot.as_ref(),
                        shared.data.get("subscriptions.list").as_ref(),
                        shared.screen06_sub_busy,
                        now_secs,
                    )
                    .unwrap_or_else(|| model::screen_06_data(shared.screen06_auto));
                    data06.check_busy = shared.screen06_check_busy;
                    data06.check_progress = shared.screen06_check_progress.clone();
                    data06.check_note = shared.screen06_check_note.clone();
                    data06.restart_reason = shared.screen06_restart_reason.clone();
                    apply_screen_06(&ui, &data06, shared.screen06_check_note_is_error);
                }
                // Данные экрана 07: строки — фикстура (FIXTURE; реального
                // источника списка под эталон нет), статусы — из кэша
                // modules.list по id; выбор — локальный.
                if show07 {
                    let rows = model::screen_07_rows(shared.data.get("modules.list").as_ref());
                    let selected = shared
                        .screen07_selected
                        .unwrap_or_else(|| model::screen_07_default_selected(&rows));
                    let data07 = model::screen_07_data(&rows, selected);
                    apply_screen_07(&ui, &data07);
                }
                // Данные экрана 08: строки — фикстура (FIXTURE), состояния —
                // из кэша modules.list по id; выбор пакетов — локальный.
                if show08 {
                    let rows = model::screen_08_rows(shared.data.get("modules.list").as_ref());
                    let data08 = model::screen_08_data(&rows, &shared.screen08_selected);
                    apply_screen_08(&ui, &data08);
                }
                // Данные экрана 09: строки — локальные (FIXTURE), проверка —
                // локальная (таймер Slint), скрытые результаты — за «Показать».
                if show09 {
                    let hidden = shared.screen09_rows.iter().filter(|row| row.hidden).count();
                    let data09 =
                        model::screen_09_data(&shared.screen09_rows, shared.screen09_show_hidden);
                    apply_screen_09(
                        &ui,
                        &data09,
                        hidden,
                        shared.screen09_check_all,
                        shared.screen09_show_hidden,
                    );
                }
                // Данные экрана 10: буфер локальный (FIXTURE), поток новых
                // событий раз в 4 с; на паузе события копятся в pending.
                if show10 {
                    let now = std::time::Instant::now();
                    if shared.screen10_trickle_at.is_none() {
                        shared.screen10_trickle_at = Some(now + Duration::from_secs(4));
                    }
                    if let Some(at) = shared.screen10_trickle_at
                        && now >= at
                    {
                        shared.screen10_trickle_at = Some(now + Duration::from_secs(4));
                        let row = shared
                            .screen10_stream
                            .get(shared.screen10_stream_idx)
                            .cloned();
                        if let Some(row) = row {
                            shared.screen10_stream_idx += 1;
                            let paused = shared.screen10_paused;
                            let pipe::Shared {
                                screen10_buffer,
                                screen10_pending,
                                ..
                            } = &mut *shared;
                            model::screen_10_receive(
                                screen10_buffer,
                                screen10_pending,
                                row,
                                paused,
                            );
                        }
                    }
                    let visible = model::screen_10_filter(
                        &shared.screen10_buffer,
                        shared.screen10_source,
                        shared.screen10_level,
                        &shared.screen10_query,
                    );
                    let data10 = model::screen_10_data(
                        &visible,
                        shared.screen10_buffer.len(),
                        shared.screen10_paused,
                    );
                    apply_screen_10(
                        &ui,
                        &data10,
                        model::screen_10_source_label(shared.screen10_source),
                        model::screen_10_level_label(shared.screen10_level),
                    );
                }
                // Данные экрана 11: дерево из кэша routing.state (REAL), без
                // него — фикстура (FIXTURE); раскрытие и выбор — локальные.
                if show11 {
                    let tree = model::screen_11_tree(&shared.data);
                    let rows = model::screen_11_rows(&tree, &shared.screen11_expanded);
                    let selected = shared
                        .screen11_selected
                        .as_deref()
                        .and_then(|path| model::screen_11_selected(&tree, path));
                    apply_screen_11(&ui, &rows, selected.as_ref());
                }
                // Данные экрана 12: строки локальные (FIXTURE), выбор и
                // раскрытие локальные; реальных методов испытаний нет.
                if show12 {
                    apply_screen_12(&ui, &shared.screen12_rows, shared.screen12_expanded);
                }
                // Данные экрана 13: протокол из кэша core.hello, таблица —
                // из классификатора шлюза (REAL).
                if show13 {
                    apply_screen_13(&ui, &model::screen_13_data(&shared.data));
                }
                // Данные экрана 15: захват — settings.get (`capture_mode`),
                // без ключа — фикстура; каталог — фикстура (FIXTURE). Пока
                // форма не изменена, захват следует за источником.
                if show15 {
                    let settings_get = shared.data.get("settings.get");
                    let source = model::screen_15_source(settings_get.as_ref());
                    if shared.screen15_form == shared.screen15_saved
                        && source.capture != shared.screen15_saved.capture
                    {
                        shared.screen15_saved.capture = source.capture;
                        shared.screen15_form.capture = source.capture;
                    }
                    let data15 = model::screen_15_data(
                        &shared.screen15_form,
                        &shared.screen15_saved,
                        shared.screen15_save_pending,
                        shared.screen15_stale,
                    );
                    apply_screen_15(&ui, &data15);
                }
                // Данные экрана 16: форма локальная (FIXTURE); контрактный
                // `transfer.export` без параметра разделов — кнопка-заглушка.
                if show16 {
                    apply_screen_16(&ui, &model::screen_16_data(&shared.screen16_form));
                }
                // Диалог 45 (ТЗ R45): оверлей поверх экрана — применяется,
                // пока открыт (ответ analyze/restore обновляет подписи).
                if shared.backup_check.open {
                    apply_backup_check(&ui, &shared.backup_check, &model::backup_servers(&shared));
                }
                // Диалог 46 (ТЗ R46): опрос `updater.status` раз в секунду,
                // пока операция активна; диалог и баннер экрана 17 — каждый
                // тик опроса общего состояния.
                if shared.update.active {
                    let now = std::time::Instant::now();
                    if shared.update_poll_at.is_none_or(|at| now >= at) {
                        shared.update_poll_at = Some(now + Duration::from_secs(1));
                        shared
                            .queue
                            .push_back(QueuedIntent::Query("updater.status".to_string()));
                    }
                }
                // Экран 06 (§3.4): опрос статуса `connection.node_test`
                // раз в секунду, пока проверка в полёте.
                if shared.screen06_check_op.is_some() {
                    let now = std::time::Instant::now();
                    if shared.screen06_check_poll_at.is_none_or(|at| now >= at) {
                        shared.screen06_check_poll_at = Some(now + Duration::from_secs(1));
                        if let Some(operation_id) = shared.screen06_check_op.clone() {
                            shared
                                .queue
                                .push_back(QueuedIntent::NodeTestStatus { operation_id });
                        }
                    }
                }
                apply_update_dialog(
                    &ui,
                    &shared.update,
                    shared.pipe_connected,
                    shared.update_lost,
                );
                ui.set_s17_update_banner(model::update_banner(&shared.update).into());
                // Данные экрана 17: подписи строк 2–3 — из кэша `updater.check`
                // (REAL) с текущей версией ядра из `core.hello`, без кэша —
                // эталонные (FIXTURE); тумблер — локальный.
                if show17 {
                    let hello = shared.data.get("core.hello");
                    let core_version = hello
                        .as_ref()
                        .and_then(|value| value["core_version"].as_str())
                        .unwrap_or_default();
                    apply_screen_17(
                        &ui,
                        &model::screen_17_data(
                            shared.screen17_check.as_ref(),
                            core_version,
                            shared.screen17_auto_check,
                        ),
                    );
                }
                // Данные экрана 40: профиль/режим из снимка, захват из settings.get.
                // P6-fix D1: `state.get` имя профиля не отдаёт — имя активного
                // берётся из кэша `profiles.list` (по id снимка либо active);
                // P0-a: без кэша — только имя снимка, без фикстура.
                if let Some(value) = snapshot.as_ref() {
                    let profiles_list = shared.data.get("profiles.list");
                    ui.set_profile_name(
                        model::active_profile_name(value, profiles_list.as_ref()).into(),
                    );
                    ui.set_routing_text(model::routing_mode_text(&value["routing_mode"]).into());
                }
                let capture = shared
                    .data
                    .get("settings.get")
                    .and_then(|settings| settings["capture"].as_str().map(str::to_string));
                ui.set_capture_text(capture.unwrap_or_else(|| "Системный прокси".into()).into());
                // Данные экрана 14: локальные значения поверх settings.get.
                let settings_get = shared.data.get("settings.get");
                let autostart = shared.settings.autostart.or_else(|| {
                    settings_get
                        .as_ref()
                        .and_then(|value| value["autostart"].as_bool())
                });
                ui.set_autostart_on(autostart.unwrap_or(true));
                ui.set_tray_on(shared.settings.tray_on_close.unwrap_or(true));
                ui.set_developer_on(shared.settings.developer.unwrap_or(false));
                ui.set_theme_chip(theme_chip(*theme_choice_poll.lock().unwrap()).into());
                ui.set_motion_chip(motion_chip(shared.settings.motion_idx).into());
                // Данные экрана 18: версия клиента из build env, ядра из кэша.
                ui.set_client_version(env!("CARGO_PKG_VERSION").into());
                let hello = shared.data.get("core.hello");
                ui.set_core_version(
                    hello
                        .as_ref()
                        .and_then(|value| value["core_version"].as_str())
                        .unwrap_or_default()
                        .into(),
                );
                ui.set_ipc_compatible(
                    hello
                        .as_ref()
                        .and_then(|value| value["api_version"].as_u64())
                        .map(|version| version == 1)
                        .unwrap_or(false),
                );
            })
            .is_err()
            {
                return; // цикл событий закрыт — поток завершается
            }
        }
    });

    // Системная тема: перечитывание AppsUseLightTheme раз в N секунд.
    let ui_weak = ui.as_weak();
    let theme_choice = Arc::clone(&theme_choice);
    std::thread::spawn(move || {
        loop {
            std::thread::sleep(Duration::from_secs(theme::SYSTEM_THEME_POLL_SECS));
            if *theme_choice.lock().unwrap() != ThemeChoice::System {
                continue;
            }
            let light = theme::system_is_light(&theme::read_windows_apps_use_light_theme);
            let ui_weak = ui_weak.clone();
            if slint::invoke_from_event_loop(move || {
                if let Some(ui) = ui_weak.upgrade() {
                    ui.set_dark(!light);
                }
            })
            .is_err()
            {
                return;
            }
        }
    });

    // Автотест запуска: окно + срез, выход через ms со строкой SMOKE.
    if let Some(ms) = args.smoke_ms {
        let line = model::smoke_line(renderer, theme_name);
        std::thread::spawn(move || {
            std::thread::sleep(Duration::from_millis(ms));
            let _ = slint::invoke_from_event_loop(move || {
                println!("{line}");
                let _ = slint::quit_event_loop();
            });
        });
    }

    window.show().expect("окно UI не показано");
    let runtime = tokio::runtime::Builder::new_multi_thread()
        .enable_all()
        .build()
        .expect("tokio runtime");
    let shared_pipe = Arc::clone(&shared);
    let log_pipe = Arc::clone(&log);
    runtime.spawn(pipe::run(shared_pipe, session, log_pipe));
    slint::run_event_loop().expect("цикл событий Slint");
    // Pipe-задача живёт вечно: Drop runtime ждал бы её завершения вечно.
    runtime.shutdown_background();
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn renderer_order_software_first_by_default() {
        assert_eq!(renderer_order(RendererChoice::Software), vec!["software"]);
    }

    #[test]
    fn renderer_order_hardware_falls_back_to_software() {
        assert_eq!(
            renderer_order(RendererChoice::Hardware),
            vec!["femtovg", "software"]
        );
    }

    #[test]
    fn chips_for_theme_and_motion() {
        assert_eq!(theme_chip(ThemeChoice::Dark), "Тёмная");
        assert_eq!(theme_chip(ThemeChoice::Light), "Светлая");
        assert_eq!(theme_chip(ThemeChoice::System), "Системная");
        assert_eq!(motion_chip(0), "Системное");
        assert_eq!(motion_chip(2), "Уменьшенное");
        assert_eq!(motion_chip(9), "Системное");
    }

    /// «Сохранить» закрывает мастер и показывает тост «Сохранено (локально)»
    /// (возврат на 03 — wizard_open=false, экран 03 активен по навигации).
    #[test]
    fn wizard_save_closes_and_toasts() {
        let mut shared = pipe::Shared::default();
        wizard_open(&mut shared);
        assert!(shared.wizard_open);
        wizard_save(&mut shared);
        assert!(!shared.wizard_open);
        assert_eq!(shared.toast, "Сохранено (локально)");
        assert!(shared.wizard_menu.is_none());
    }

    /// «Отмена» закрывает мастер и сбрасывает черновик к дефолту.
    #[test]
    fn wizard_cancel_resets_draft() {
        let mut shared = pipe::Shared::default();
        wizard_open(&mut shared);
        shared.wizard_draft.step = model::WizardStep::Summary;
        shared.wizard_draft.pick_template("bez-vpn");
        shared.wizard_draft.name = "x".to_string();
        wizard_cancel(&mut shared);
        assert!(!shared.wizard_open);
        assert_eq!(shared.wizard_draft, model::WizardDraft::default());
    }

    /// «Диагностика» в модалке потери связи (ТЗ R31): закрыть модалку,
    /// перейти в раздел Диагностика → «Проверки»; без связи — тост
    /// «Ядро недоступно», при связи — тоста нет.
    #[test]
    fn link_lost_diagnostics_goes_to_checks() {
        let mut shared = pipe::Shared::new();
        shared.link_lost = model::link_lost_open(None);
        shared.pipe_connected = false;
        link_lost_diagnostics(&mut shared);
        assert!(!shared.link_lost.open);
        assert_eq!(shared.nav.section, 3);
        assert_eq!(shared.nav.current_tab(), 0);
        assert_eq!(shared.toast, "Ядро недоступно");
        let mut shared = pipe::Shared::new();
        shared.pipe_connected = true;
        shared.snapshot = Some(serde_json::json!({"link": "connected"}));
        link_lost_diagnostics(&mut shared);
        assert_eq!(shared.nav.section, 3);
        assert_eq!(shared.nav.current_tab(), 0);
        assert_eq!(shared.toast, "");
    }

    /// Экран 24 (ТЗ R27): ни одна операция раскладки не отправляет намерений —
    /// очередь и полёт остаются пустыми (zero network commands).
    #[test]
    fn screen_24_is_zero_network() {
        let dir = std::env::temp_dir().join(format!(
            "bypasstray-main-24-{}-{:?}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap_or_default()
                .as_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("home-layout.json");
        let fixture = fixtures::screen_24();
        let mut shared = pipe::Shared {
            home24: model::screen_24_fixture(),
            ..Default::default()
        };
        s24_preset(&mut shared, 3);
        let kind = shared.home24.library[0].kind.clone();
        model::home24_add(&mut shared.home24, &fixture, &kind);
        model::home24_select(&mut shared.home24, 0);
        model::home24_move(&mut shared.home24, true);
        model::home24_remove(&mut shared.home24, &fixture);
        shared.home24.preset_open = true;
        shared.home24.preview_open = true;
        s24_save(&mut shared, &path);
        assert_eq!(shared.toast, "Сохранено");
        s24_cancel(&mut shared, &path);
        assert!(shared.queue.is_empty(), "экран 24 не шлёт намерений");
        assert!(shared.pending.is_empty());
        let _ = std::fs::remove_dir_all(&dir);
    }
}
