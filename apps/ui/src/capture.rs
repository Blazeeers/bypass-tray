//! Режим `--capture` (R6): рендер окна в PNG без подключения к трею.
//! Данные — фикстуры ([`crate::fixtures`], FIXTURE, не REAL).
//!
//! Захват: Win32 `BitBlt` из DC окна — программный рендерер Slint рисует
//! через GDI (softbuffer), поэтому кадр окна доступен из DC. PNG кодирует
//! крейт `png`. Окно показывается без системной рамки (`no-frame`);
//! масштаб задаётся `SLINT_SCALE_FACTOR` до создания бэкенда.
//!
//! `slint::Window::take_snapshot()` в 1.19 не реализован для software/femtovg
//! (возвращает Err), поэтому используется BitBlt.

use std::fs::File;
use std::path::Path;
use std::time::Duration;

use windows_sys::Win32::Foundation::HWND;
use windows_sys::Win32::Graphics::Gdi::{
    self as Gdi, BI_RGB, BITMAPINFO, BITMAPINFOHEADER, DIB_RGB_COLORS, SRCCOPY,
};

use slint::ComponentHandle;

use crate::args::{CaptureArgs, RendererChoice, ThemeChoice};
use crate::{fixtures, model};

/// Ожидание первого кадра после `show()` (ТЗ: ≤ 5 с).
const SETTLE_MS: u64 = 1000;

/// Точка входа `--capture`: код возврата процесса.
pub fn run(args: &crate::args::Args, spec: &CaptureArgs) -> i32 {
    if !matches!(
        spec.target.as_str(),
        "shell"
            | "components"
            | "01"
            | "02"
            | "03"
            | "04"
            | "05"
            | "06"
            | "07"
            | "08"
            | "09"
            | "10"
            | "11"
            | "12"
            | "13"
            | "15"
            | "16"
            | "17"
            | "19"
            | "20"
            | "21"
            | "22"
            | "23"
            | "24"
            | "25"
            | "26"
            | "27"
            | "28"
            | "29"
            | "30"
            | "31"
            | "32"
            | "33"
            | "34"
            | "35"
            | "36"
            | "37"
            | "38"
            | "40"
            | "41"
            | "42"
            | "43"
            | "44"
            | "45"
            | "46"
            | "47"
            | "48"
            | "14"
            | "18"
    ) {
        eprintln!("capture: screen {} not implemented", spec.target);
        return 2;
    }
    // Тема без явного выбора — тёмная (детерминированный снимок).
    let dark = match args.theme {
        ThemeChoice::Dark => true,
        ThemeChoice::Light => false,
        ThemeChoice::System => true,
    };
    match capture(dark, spec) {
        Ok(()) => 0,
        Err(error) => {
            eprintln!("capture: {error}");
            1
        }
    }
}

/// Рендерер по порядку (как в обычном режиме), без журнала.
fn select_renderer(renderer: RendererChoice) -> &'static str {
    for name in crate::renderer_order(renderer) {
        if slint::BackendSelector::new()
            .renderer_name((*name).to_string())
            .select()
            .is_ok()
        {
            return name;
        }
    }
    panic!("рендерер недоступен");
}

fn profiles_from_fixtures() -> Vec<crate::ProfileItem> {
    fixtures::data()["profiles.list"]["profiles"]
        .as_array()
        .map(|profiles| {
            profiles
                .iter()
                .map(|profile| crate::ProfileItem {
                    id: profile["id"].as_str().unwrap_or_default().into(),
                    name: profile["name"].as_str().unwrap_or_default().into(),
                    active: profile["active"].as_bool().unwrap_or(false),
                })
                .collect()
        })
        .unwrap_or_default()
}

/// Демо-изменения экрана 02 из фикстуры (только режим захвата):
/// «время · заголовок», подпись и правый слот.
fn s02_events_from_fixture(fixture: &serde_json::Value) -> Vec<crate::Change02> {
    fixture["events"]
        .as_array()
        .map(|events| {
            events
                .iter()
                .map(|event| crate::Change02 {
                    title: format!(
                        "{} · {}",
                        event["time"].as_str().unwrap_or_default(),
                        event["title"].as_str().unwrap_or_default()
                    )
                    .into(),
                    caption: event["caption"].as_str().unwrap_or_default().into(),
                    right: event["right"].as_str().unwrap_or_default().into(),
                    right_ok: event["right_ok"].as_bool().unwrap_or(false),
                })
                .collect()
        })
        .unwrap_or_default()
}

fn populate_shell(dark: bool, spec: &CaptureArgs) -> crate::AppShell {
    let ui = crate::AppShell::new().expect("окно UI не создано");
    ui.set_dark(dark);
    ui.set_frameless(true);
    ui.set_screen("shell".into());
    ui.set_win_width(spec.width as f32);
    ui.set_win_height(spec.height as f32);
    let sections: Vec<slint::SharedString> = crate::nav::SECTIONS
        .iter()
        .map(|name| (*name).into())
        .collect();
    ui.set_sections(sections.as_slice().into());
    let titles: Vec<slint::SharedString> = crate::nav::Nav::default()
        .tab_titles()
        .into_iter()
        .map(Into::into)
        .collect();
    ui.set_tabs(titles.as_slice().into());
    // «Главная → Схема»: сеанс остановлен — экран 40 (ТЗ R8).
    ui.set_show_40(true);
    ui.set_link_chip(model::link_chip(&fixtures::snapshot_stopped()["link"]).into());
    ui.set_profile_name("Повседневный".into());
    ui.set_routing_text("Автоматически".into());
    ui.set_capture_text("Системный прокси".into());
    ui
}

fn populate_gallery(dark: bool, spec: &CaptureArgs) -> crate::Gallery {
    let ui = crate::Gallery::new().expect("окно витрины не создано");
    ui.set_dark(dark);
    ui.set_frameless(true);
    ui.set_screen("components".into());
    ui.set_win_width(spec.width as f32);
    ui.set_win_height(spec.height as f32);
    // Колонки таблицы — представление витрины; строки — из фикстур.
    let columns = [
        crate::TableColumn {
            title: "Процесс".into(),
            width: 0,
        },
        crate::TableColumn {
            title: "Домен".into(),
            width: 260,
        },
        crate::TableColumn {
            title: "Адрес".into(),
            width: 180,
        },
        crate::TableColumn {
            title: "Режим".into(),
            width: 120,
        },
    ];
    ui.set_connection_columns(columns.as_slice().into());
    let rows: Vec<Vec<_>> = fixtures::data()["connections.list"]["connections"]
        .as_array()
        .map(|connections| {
            connections
                .iter()
                .map(|connection| {
                    vec![
                        connection["process"]
                            .as_str()
                            .unwrap_or_default()
                            .to_string(),
                        connection["domain"]
                            .as_str()
                            .unwrap_or_default()
                            .to_string(),
                        connection["address"]
                            .as_str()
                            .unwrap_or_default()
                            .to_string(),
                        connection["mode"].as_str().unwrap_or_default().to_string(),
                    ]
                })
                .map(|row| {
                    row.into_iter()
                        .map(slint::SharedString::from)
                        .collect::<Vec<_>>()
                })
                .collect()
        })
        .unwrap_or_default();
    let rows: Vec<slint::ModelRc<slint::SharedString>> = rows
        .iter()
        .map(|row| slint::ModelRc::from(row.as_slice()))
        .collect();
    ui.set_connection_rows(rows.as_slice().into());
    ui.set_rule_actions(
        ["Прямой".into(), "VPN".into(), "Блок".into()]
            .as_slice()
            .into(),
    );
    ui.set_rule_expression("example.com".into());
    ui.set_profiles(profiles_from_fixtures().as_slice().into());
    ui
}

/// Оболочка на экране Атласа (ТЗ R8): навигация + экран «40»/«14»/«18»
/// на фикстурах (`snapshot_stopped` для «40»).
fn populate_screen(dark: bool, spec: &CaptureArgs, target: &str) -> crate::AppShell {
    let ui = crate::AppShell::new().expect("окно UI не создано");
    ui.set_dark(dark);
    ui.set_frameless(true);
    ui.set_screen(target.into());
    ui.set_win_width(spec.width as f32);
    ui.set_win_height(spec.height as f32);
    let sections: Vec<slint::SharedString> = crate::nav::SECTIONS
        .iter()
        .map(|name| (*name).into())
        .collect();
    ui.set_sections(sections.as_slice().into());
    let mut nav = crate::nav::Nav::default();
    match target {
        "01" => {
            nav.set_section(0);
            let snapshot = fixtures::snapshot();
            let profiles_list = fixtures::data()["profiles.list"].clone();
            ui.set_show_01(true);
            if let Some(data) = model::screen_01(&snapshot, Some(&profiles_list), None, None) {
                crate::apply_screen_01(&ui, &data, &fixtures::screen_01()["group"]);
                ui.set_disable_text(model::disable_scope_text(&data.paths).into());
            }
            ui.set_link_chip(model::link_chip(&snapshot["link"]).into());
        }
        "33" => {
            // Экран 33 «Добро пожаловать» (ТЗ R29): экран 01 в состоянии
            // фикстуры + модалка первого запуска (эталон 33.png).
            nav.set_section(0);
            let snapshot = fixtures::snapshot();
            let profiles_list = fixtures::data()["profiles.list"].clone();
            ui.set_show_01(true);
            if let Some(data) = model::screen_01(&snapshot, Some(&profiles_list), None, None) {
                crate::apply_screen_01(&ui, &data, &fixtures::screen_01()["group"]);
                ui.set_disable_text(model::disable_scope_text(&data.paths).into());
            }
            ui.set_link_chip(model::link_chip(&snapshot["link"]).into());
            crate::apply_welcome_texts(&ui);
            // Значение «Профиль» в строке модалки (ТЗ POLISH 1): из модели,
            // как и в живом режиме (пикер меняет shared.welcome.profile_name).
            ui.set_welcome_profile_name(model::welcome_init().profile_name.clone().into());
            ui.set_welcome_visible(true);
        }
        "34" => {
            // Экран 34 «Выйти из Bypass Tray?» (ТЗ R30): экран 02 в
            // состоянии фикстуры («Подключено») + диалог выхода (эталон
            // 34.png).
            nav.set_section(0);
            nav.set_tab(1);
            let snapshot = fixtures::snapshot();
            let fixture = fixtures::screen_02();
            let profiles_list = fixtures::data()["profiles.list"].clone();
            ui.set_show_02(true);
            let data = model::screen_02(
                Some(&snapshot),
                None,
                None,
                None,
                fixture["uptime_sec"].as_u64(),
                Some(&profiles_list),
                None,
            );
            crate::apply_screen_02(&ui, &data);
            // Демо-значения эталона (режим захвата): узел, задержка,
            // захват и список изменений — из фикстуры.
            ui.set_s02_vpn_node(fixture["vpn_node"].as_str().unwrap_or_default().into());
            ui.set_s02_vpn_latency(fixture["vpn_latency"].as_str().unwrap_or_default().into());
            ui.set_s02_capture(fixture["capture"].as_str().unwrap_or_default().into());
            let events = s02_events_from_fixture(&fixture);
            ui.set_s02_events(slint::ModelRc::from(events.as_slice()));
            ui.set_link_chip(model::link_chip(&snapshot["link"]).into());
            ui.set_exit_visible(true);
            ui.set_exit_phase(0);
            ui.set_exit_message("".into());
        }
        "35" => {
            // Экран 35 «Связь с ядром потеряна» (ТЗ R31): экран 02 в
            // состоянии фикстуры («Подключено», «01 ч 24 мин»,
            // «Повседневный») + модалка потери связи (эталон 35.png).
            nav.set_section(0);
            nav.set_tab(1);
            let snapshot = fixtures::screen_02_connected();
            let fixture = fixtures::screen_02();
            let profiles_list = fixtures::data()["profiles.list"].clone();
            ui.set_show_02(true);
            let data = model::screen_02(
                Some(&snapshot),
                None,
                None,
                None,
                snapshot["uptime_sec"].as_u64(),
                Some(&profiles_list),
                None,
            );
            crate::apply_screen_02(&ui, &data);
            // Демо-значения эталона (режим захвата): узел, задержка,
            // захват и список изменений — из фикстуры.
            ui.set_s02_vpn_node(fixture["vpn_node"].as_str().unwrap_or_default().into());
            ui.set_s02_vpn_latency(fixture["vpn_latency"].as_str().unwrap_or_default().into());
            ui.set_s02_capture(fixture["capture"].as_str().unwrap_or_default().into());
            let events = s02_events_from_fixture(&fixture);
            ui.set_s02_events(slint::ModelRc::from(events.as_slice()));
            ui.set_link_chip(model::link_chip(&snapshot["link"]).into());
            let dialog = model::link_lost_open(Some(&snapshot));
            ui.set_link_lost_visible(dialog.open);
            ui.set_link_lost_body(model::link_lost_body(&dialog).into());
            ui.set_link_lost_retrying(dialog.retrying);
        }
        "36" => {
            // Экран 36 «Разрешить VPN один раз?» (ТЗ R32): экран 01 в
            // состоянии фикстуры + модалка решения (эталон 36.png); отсчёт —
            // полный срок фикстуры (102 с → «Осталось 1 мин 42 с»).
            nav.set_section(0);
            let snapshot = fixtures::snapshot();
            let profiles_list = fixtures::data()["profiles.list"].clone();
            ui.set_show_01(true);
            if let Some(data) = model::screen_01(&snapshot, Some(&profiles_list), None, None) {
                crate::apply_screen_01(&ui, &data, &fixtures::screen_01()["group"]);
                ui.set_disable_text(model::disable_scope_text(&data.paths).into());
            }
            ui.set_link_chip(model::link_chip(&snapshot["link"]).into());
            let mut shared = crate::pipe::Shared::new();
            model::vpn_prompt_event(&mut shared, &fixtures::screen_36());
            let view = model::vpn_prompt_view(&shared.vpn_prompt, shared.vpn_prompt.deadline_secs);
            crate::apply_vpn_prompt(&ui, &view);
        }
        "37" => {
            // Экран 37 «Сравнение профилей» (ТЗ R33): экран 03 в состоянии
            // фикстуры + открытая шторка (эталон 37.png — статичный кадр,
            // анимация выключена).
            nav.set_section(1);
            let snapshot = fixtures::snapshot();
            ui.set_show_03(true);
            let data = model::screen_03(Some(&snapshot), None, None);
            crate::apply_screen_03(&ui, &data);
            ui.set_link_chip(model::link_chip(&snapshot["link"]).into());
            let drawer = model::compare_drawer();
            crate::apply_compare(&ui, &drawer);
            ui.set_compare_open(true);
            ui.set_compare_animate(false);
        }
        "38" => {
            // Экран 38 «Добавить исключение» (ТЗ R34): мастер шаг 20 в
            // фикстуре + модалка поверх (эталон 38.png); конфликт — правило
            // экрана 23 «Рабочий портал» («Только VPN»).
            nav.set_section(1);
            nav.set_tab(0);
            let fixture = fixtures::screen_38();
            let draft = model::WizardDraft {
                step: model::WizardStep::Exceptions,
                ..Default::default()
            };
            let rules = model::screen_23_fixture();
            ui.set_show_03(true);
            ui.set_show_wizard(true);
            crate::apply_wizard(&ui, &draft, None);
            let mut dialog = model::ExceptionDialog {
                open: true,
                kind: fixture["kind"].as_u64().unwrap_or(0) as usize,
                target: fixture["target"].as_str().unwrap_or_default().to_string(),
                connection: fixture["connection"].as_u64().unwrap_or(0) as usize,
                ..Default::default()
            };
            model::exc_refresh(&mut dialog, &draft, &rules.rules);
            crate::apply_exception_dialog(&ui, &dialog, None);
            ui.set_link_chip(model::link_chip(&fixtures::snapshot()["link"]).into());
        }
        "30" => {
            // Экран 30 «Переход на игровой профиль» (ТЗ R39): экран 03 в
            // состоянии фикстуры + диалог подтверждения (эталон 30.png);
            // изменения — «Игровой» относительно активного «Повседневный».
            nav.set_section(1);
            let snapshot = fixtures::snapshot();
            ui.set_show_03(true);
            let data = model::screen_03(Some(&snapshot), None, None);
            crate::apply_screen_03(&ui, &data);
            ui.set_link_chip(model::link_chip(&snapshot["link"]).into());
            let mut dialog = model::ProfileSwitchDialog::default();
            model::profile_switch_open(&mut dialog, "igrovoy", "povsednevny");
            crate::apply_profile_switch(&ui, &dialog);
        }
        "31" => {
            // Экран 31 «Профиль ожидает применения» (ТЗ R40): экран 01 в
            // фикстуре «Повседневный» + диалог отложенного применения
            // (эталон 31.png); схема держит старый профиль (A6).
            nav.set_section(0);
            let snapshot = fixtures::screen_31();
            let profiles_list = fixtures::data()["profiles.list"].clone();
            ui.set_show_01(true);
            if let Some(data) = model::screen_01(&snapshot, Some(&profiles_list), None, None) {
                crate::apply_screen_01(&ui, &data, &fixtures::screen_01()["group"]);
                ui.set_disable_text(model::disable_scope_text(&data.paths).into());
            }
            let mut dialog = model::PendingProfileDialog::default();
            model::pending_profile_open(&mut dialog, &snapshot);
            crate::apply_pending_profile(&ui, &dialog);
            ui.set_pending_note(model::pending_note(&snapshot).unwrap_or_default().into());
            ui.set_link_chip(model::link_chip(&snapshot["link"]).into());
        }
        "32" => {
            // Экран 32 «Добавить сервер» (ТЗ R49): экран 06 в фикстуре +
            // модалка поверх (эталон 32.png); адрес маскируется точками.
            nav.set_section(2);
            nav.set_tab(0);
            ui.set_show_06(true);
            crate::apply_screen_06(&ui, &model::screen_06_data(true), false);
            let mut dialog = model::Screen32Data::default();
            model::screen32_open(&mut dialog);
            // Демо-поля эталона (32.png): модель их не ставит (ТЗ P0-h) —
            // capture заполняет фикстуре сам.
            let fixture = fixtures::screen_32();
            dialog.address = fixture["address"].as_str().unwrap_or_default().to_string();
            dialog.name = fixture["name"].as_str().unwrap_or_default().to_string();
            crate::apply_screen32(&ui, &dialog);
            ui.set_link_chip(model::link_chip(&fixtures::snapshot()["link"]).into());
        }
        "41" => {
            // Экран 41 «Ручное управление» (ТЗ R41): экран 01 «Схема» в
            // ручном режиме (эталон 41.png) — пути выбираются
            // переключателями на карточках.
            nav.set_section(0);
            let snapshot = fixtures::snapshot();
            let profiles_list = fixtures::data()["profiles.list"].clone();
            ui.set_show_01(true);
            if let Some(data) = model::screen_01(&snapshot, Some(&profiles_list), None, Some(2)) {
                crate::apply_screen_01(&ui, &data, &fixtures::screen_41()["group"]);
                ui.set_disable_text(model::disable_scope_text(&data.paths).into());
            }
            ui.set_link_chip(model::link_chip(&snapshot["link"]).into());
        }
        "42" => {
            // Экран 42 «Автоматический резерв» (ТЗ R42): экран 01 «Схема»
            // в автоматическом режиме с резервом YouTube (эталон 42.png).
            // В снимке ядра поля о резерве нет — данные FIXTURE.
            nav.set_section(0);
            let snapshot = fixtures::snapshot();
            let profiles_list = fixtures::data()["profiles.list"].clone();
            ui.set_show_01(true);
            if let Some(data) = model::screen_42(&snapshot, Some(&profiles_list)) {
                crate::apply_screen_01(&ui, &data, &fixtures::screen_42()["group"]);
                ui.set_disable_text(model::disable_scope_text(&data.paths).into());
            }
            ui.set_link_chip(model::link_chip(&snapshot["link"]).into());
        }
        "43" => {
            // Экран 43 «Новое правило · предпросмотр» (ТЗ R43): экран 01 в
            // фикстуре + модалка предпросмотра правила (эталон 43.png);
            // анимация выключена (статичный кадр).
            nav.set_section(0);
            let snapshot = fixtures::snapshot();
            let profiles_list = fixtures::data()["profiles.list"].clone();
            ui.set_show_01(true);
            if let Some(data) = model::screen_01(&snapshot, Some(&profiles_list), None, None) {
                crate::apply_screen_01(&ui, &data, &fixtures::screen_01()["group"]);
                ui.set_disable_text(model::disable_scope_text(&data.paths).into());
            }
            ui.set_link_chip(model::link_chip(&snapshot["link"]).into());
            let mut dialog = model::RulePreviewDialog::default();
            model::rule_preview_open(&mut dialog, 3); // «Только VPN»
            crate::apply_rule_preview(&ui, &dialog);
            ui.set_rule_preview_open(true);
        }
        "44" => {
            // Экран 44 «Создать сценарий» (ТЗ R44): экран 28 в фикстуре +
            // модалка создания сценария (эталон 44.png).
            nav.set_section(1);
            nav.set_tab(3);
            ui.set_show_28(true);
            crate::apply_screen_28(&ui, &model::screen_28_fixture());
            let form = model::new_scenario_form_open();
            crate::apply_create_scenario(&ui, &form);
            ui.set_link_chip(model::link_chip(&fixtures::snapshot()["link"]).into());
        }
        "45" => {
            // Экран 45 «Проверка резервной копии» (ТЗ R45): экран 16 в
            // фикстуре + модалка с отчётом analyze (эталон 45.png);
            // анимация выключена (статичный кадр).
            nav.set_section(4);
            nav.set_tab(2);
            ui.set_show_16(true);
            crate::apply_screen_16(&ui, &model::screen_16_data(&model::Screen16Form::default()));
            let dialog = model::BackupCheckDialog {
                open: true,
                report: Some(model::backup_report_from(&fixtures::screen_45())),
                ..Default::default()
            };
            let servers: Vec<String> = model::BACKUP_SERVERS
                .iter()
                .map(|name| name.to_string())
                .collect();
            crate::apply_backup_check(&ui, &dialog, &servers);
            ui.set_link_chip(model::link_chip(&fixtures::snapshot()["link"]).into());
        }
        "46" => {
            // Экран 46 «Обновление ядра» (ТЗ R46): экран 17 в фикстуре +
            // модалка хода обновления (эталон 46.png); анимация выключена
            // (статичный кадр): полоса — по фикстуре (стадия 3 из 5, 45%).
            nav.set_section(4);
            nav.set_tab(3);
            ui.set_show_17(true);
            let hello = fixtures::data()["core.hello"].clone();
            let core_version = hello["core_version"].as_str().unwrap_or_default();
            crate::apply_screen_17(&ui, &model::screen_17_data(None, core_version, true));
            let dialog = model::UpdateDialog {
                open: true,
                active: true,
                progress: model::update_progress_fixture(),
                ..Default::default()
            };
            crate::apply_update_dialog(&ui, &dialog, true, false);
            ui.set_link_chip(model::link_chip(&fixtures::snapshot()["link"]).into());
        }
        "47" => {
            // Экран 47 «Добавить сайт» (ТЗ R47): экран 05 в фикстуре +
            // модалка поверх (эталон 47.png); анимация выключена
            // (статичный кадр).
            nav.set_section(1);
            nav.set_tab(2);
            ui.set_show_05(true);
            let rows = model::screen_05_rows();
            let data = model::screen_05_data(&rows, "", model::SCREEN05_DEFAULT_SELECTED, true);
            crate::apply_screen_05(&ui, &data);
            let mut dialog = model::AddSiteDialog::default();
            model::add_site_open(&mut dialog);
            crate::apply_add_site_dialog(&ui, &dialog, &rows);
            ui.set_link_chip(model::link_chip(&fixtures::snapshot()["link"]).into());
        }
        "02" => {
            nav.set_section(0);
            nav.set_tab(1);
            let snapshot = fixtures::snapshot();
            let fixture = fixtures::screen_02();
            let profiles_list = fixtures::data()["profiles.list"].clone();
            ui.set_show_02(true);
            let data = model::screen_02(
                Some(&snapshot),
                None,
                None,
                None,
                fixture["uptime_sec"].as_u64(),
                Some(&profiles_list),
                None,
            );
            crate::apply_screen_02(&ui, &data);
            // Демо-значения эталона (режим захвата): узел, задержка,
            // захват и список изменений — из фикстуры.
            ui.set_s02_vpn_node(fixture["vpn_node"].as_str().unwrap_or_default().into());
            ui.set_s02_vpn_latency(fixture["vpn_latency"].as_str().unwrap_or_default().into());
            ui.set_s02_capture(fixture["capture"].as_str().unwrap_or_default().into());
            let events = s02_events_from_fixture(&fixture);
            ui.set_s02_events(slint::ModelRc::from(events.as_slice()));
            ui.set_link_chip(model::link_chip(&snapshot["link"]).into());
        }
        "03" => {
            nav.set_section(1);
            let snapshot = fixtures::snapshot();
            ui.set_show_03(true);
            let data = model::screen_03(Some(&snapshot), None, None);
            crate::apply_screen_03(&ui, &data);
            ui.set_link_chip(model::link_chip(&snapshot["link"]).into());
        }
        "04" => {
            nav.set_section(1);
            nav.set_tab(1);
            let snapshot = fixtures::snapshot();
            ui.set_show_04(true);
            // Форма = источник (снимок routing_mode + settings.get без
            // automation — значения по умолчанию фикстуры), изменений нет.
            let source = model::screen_04_source(Some(&snapshot), None);
            let data = model::screen_04_data(&source, false, false, false);
            crate::apply_screen_04(&ui, &data);
            ui.set_link_chip(model::link_chip(&snapshot["link"]).into());
        }
        "05" => {
            nav.set_section(1);
            nav.set_tab(2);
            ui.set_show_05(true);
            let rows = model::screen_05_rows();
            let data = model::screen_05_data(&rows, "", model::SCREEN05_DEFAULT_SELECTED, true);
            crate::apply_screen_05(&ui, &data);
            ui.set_link_chip(model::link_chip(&fixtures::snapshot()["link"]).into());
        }
        "06" => {
            nav.set_section(2);
            nav.set_tab(0);
            ui.set_show_06(true);
            let data = model::screen_06_data(true);
            crate::apply_screen_06(&ui, &data, false);
            ui.set_link_chip(model::link_chip(&fixtures::snapshot()["link"]).into());
        }
        "07" => {
            nav.set_section(2);
            nav.set_tab(1);
            ui.set_show_07(true);
            let rows = model::screen_07_rows(None);
            let data = model::screen_07_data(&rows, model::screen_07_default_selected(&rows));
            crate::apply_screen_07(&ui, &data);
            ui.set_link_chip(model::link_chip(&fixtures::snapshot()["link"]).into());
        }
        "08" => {
            nav.set_section(2);
            nav.set_tab(2);
            ui.set_show_08(true);
            let rows = model::screen_08_rows(None);
            let data = model::screen_08_data(&rows, &model::screen_08_selected_default());
            crate::apply_screen_08(&ui, &data);
            ui.set_link_chip(model::link_chip(&fixtures::snapshot()["link"]).into());
        }
        "10" => {
            nav.set_section(3);
            nav.set_tab(1);
            ui.set_show_10(true);
            let rows = model::screen_10_rows();
            let data = model::screen_10_data(&rows, rows.len(), false);
            crate::apply_screen_10(
                &ui,
                &data,
                model::screen_10_source_label(0),
                model::screen_10_level_label(0),
            );
            ui.set_link_chip(model::link_chip(&fixtures::snapshot()["link"]).into());
        }
        "09" => {
            nav.set_section(3);
            nav.set_tab(0);
            ui.set_show_09(true);
            let rows = model::screen_09_rows();
            let hidden = rows.iter().filter(|row| row.hidden).count();
            let data = model::screen_09_data(&rows, false);
            crate::apply_screen_09(&ui, &data, hidden, false, false);
            ui.set_link_chip(model::link_chip(&fixtures::snapshot()["link"]).into());
        }
        "11" => {
            nav.set_section(3);
            nav.set_developer(true);
            nav.set_tab(2);
            ui.set_show_11(true);
            // Дерево — фикстура (FIXTURE): кэша чтений в capture-режиме нет.
            let tree = model::screen_11_tree(&crate::data::UiData::default());
            let expanded: Vec<String> = model::SCREEN11_DEFAULT_EXPANDED
                .iter()
                .map(|path| path.to_string())
                .collect();
            let rows = model::screen_11_rows(&tree, &expanded);
            let selected = model::screen_11_selected(&tree, model::SCREEN11_DEFAULT_SELECTED);
            crate::apply_screen_11(&ui, &rows, selected.as_ref());
            ui.set_link_chip(model::link_chip(&fixtures::snapshot()["link"]).into());
        }
        "12" => {
            nav.set_section(3);
            nav.set_developer(true);
            nav.set_tab(3);
            ui.set_show_12(true);
            // Строки — фикстура (FIXTURE): выбор и раскрытие по умолчанию.
            let rows = model::screen_12_rows();
            crate::apply_screen_12(&ui, &rows, false);
            ui.set_link_chip(model::link_chip(&fixtures::snapshot()["link"]).into());
        }
        "13" => {
            nav.set_section(3);
            nav.set_developer(true);
            nav.set_tab(4);
            ui.set_show_13(true);
            // Протокол — из core.hello фикстуры (FIXTURE); таблица —
            // классификатор шлюза (REAL).
            let mut data = crate::data::UiData::default();
            data.set("core.hello", Ok(fixtures::data()["core.hello"].clone()));
            crate::apply_screen_13(&ui, &model::screen_13_data(&data));
            ui.set_link_chip(model::link_chip(&fixtures::snapshot()["link"]).into());
        }
        "40" => {
            nav.set_section(0);
            let snapshot = fixtures::snapshot_stopped();
            ui.set_show_40(true);
            ui.set_profile_name(
                snapshot["profile"]["name"]
                    .as_str()
                    .unwrap_or_default()
                    .into(),
            );
            ui.set_routing_text(model::routing_mode_text(&snapshot["routing_mode"]).into());
            ui.set_capture_text("Системный прокси".into());
            ui.set_link_chip(model::link_chip(&snapshot["link"]).into());
        }
        "14" => {
            nav.set_section(4);
            ui.set_show_14(true);
            ui.set_autostart_on(true);
            ui.set_tray_on(true);
            ui.set_developer_on(false);
            ui.set_theme_chip("Тёмная".into());
            ui.set_motion_chip("Системное".into());
            ui.set_link_chip(model::link_chip(&fixtures::snapshot_stopped()["link"]).into());
        }
        "48" => {
            // Экран 48 «Уведомления» (ТЗ R48): экран 14 в фикстуре + модалка
            // поверх (эталон 48.png); значения тумблеров — фикстура 48.
            nav.set_section(4);
            ui.set_show_14(true);
            ui.set_autostart_on(true);
            ui.set_tray_on(true);
            ui.set_developer_on(false);
            ui.set_theme_chip("Тёмная".into());
            ui.set_motion_chip("Системное".into());
            ui.set_link_chip(model::link_chip(&fixtures::snapshot_stopped()["link"]).into());
            let mut dialog = model::NotificationsDialog::default();
            model::notifications_open_with(&mut dialog, model::notifications_fixture());
            crate::apply_notifications_dialog(&ui, &dialog);
        }
        "15" => {
            nav.set_section(4);
            nav.set_tab(1);
            ui.set_show_15(true);
            // Захват — settings.get фикстуры без `capture_mode`: «Системный
            // прокси» (как в эталоне); каталог — фикстура (FIXTURE).
            let settings_get = fixtures::data()["settings.get"].clone();
            let source = model::screen_15_source(Some(&settings_get));
            crate::apply_screen_15(&ui, &model::screen_15_data(&source, &source, false, false));
            ui.set_link_chip(model::link_chip(&fixtures::snapshot()["link"]).into());
        }
        "16" => {
            nav.set_section(4);
            nav.set_tab(2);
            ui.set_show_16(true);
            // Форма — начальная (эталон 16.png); контрактный `transfer.export`
            // без параметра разделов — «Создать копию» и «Выбрать файл...»
            // показывают «Скоро» (FIXTURE).
            crate::apply_screen_16(&ui, &model::screen_16_data(&model::Screen16Form::default()));
            ui.set_link_chip(model::link_chip(&fixtures::snapshot()["link"]).into());
        }
        "17" => {
            nav.set_section(4);
            nav.set_tab(3);
            ui.set_show_17(true);
            // Подписи строк 2–3 — эталонные (FIXTURE): в capture-режиме
            // `updater.check` не вызывается; тумблер — как в эталоне (ВКЛ).
            let hello = fixtures::data()["core.hello"].clone();
            let core_version = hello["core_version"].as_str().unwrap_or_default();
            crate::apply_screen_17(&ui, &model::screen_17_data(None, core_version, true));
            ui.set_link_chip(model::link_chip(&fixtures::snapshot()["link"]).into());
        }
        "23" => {
            // Экран 23 «Расширенные правила» (ТЗ R26): фикстура, выбран
            // «Discord» (эталон 23.png); в живом режиме вход — из шага 20.
            nav.set_section(1);
            nav.set_tab(0);
            ui.set_show_23(true);
            crate::apply_screen_23(&ui, &model::screen_23_fixture(), None);
            ui.set_link_chip(model::link_chip(&fixtures::snapshot()["link"]).into());
        }
        "24" => {
            // Экран 24 «Настроить главную» (ТЗ R27): фикстура — пресет
            // «Простой», выбрана «Схема маршрутов» (эталон 24.png).
            nav.set_section(0);
            nav.set_tab(2);
            ui.set_show_24(true);
            crate::apply_screen_24(&ui, &model::screen_24_fixture());
            ui.set_link_chip(model::link_chip(&fixtures::snapshot()["link"]).into());
        }
        "25" => {
            // Экран 25 «Трафик» (ТЗ R35): вкладка «Схема», вид «Трафик»;
            // данные — фикстура screen_25 (эталон 25.png).
            nav.set_section(0);
            ui.set_show_25(true);
            let fixture = fixtures::screen_25();
            let flows = model::traffic_flows_from(&fixture);
            let history = model::traffic_history_from(&fixture);
            let data = model::traffic_view(
                &flows,
                &history,
                fixture["note"].as_str().unwrap_or_default(),
            );
            crate::apply_screen_25(&ui, &data, 1, None);
            ui.set_link_chip(model::link_chip(&fixtures::snapshot()["link"]).into());
        }
        "26" => {
            // Экран 26 «Активные потоки» (ТЗ R36): вкладка «Схема», вид
            // «Таблица»; данные — фикстура screen_26 (эталон 26.png).
            nav.set_section(0);
            ui.set_show_26(true);
            let fixture = fixtures::screen_26();
            let flows = model::traffic_flows_from(&fixture);
            let table = crate::traffic::table_data(
                &flows,
                fixture["note"].as_str().unwrap_or_default(),
                fixture["snapshot_time"].as_str().unwrap_or_default(),
                crate::traffic::SortColumn::Rx,
                true,
                None,
            );
            crate::apply_screen_26(&ui, &model::screen_26_data(&table), 2);
            ui.set_link_chip(model::link_chip(&fixtures::snapshot()["link"]).into());
        }
        "27" => {
            // Экран 27 «Разбор маршрута» (ТЗ R37): вкладка «Схема», вид
            // «Разбор»; данные — фикстура screen_27 (эталон 27.png).
            nav.set_section(0);
            ui.set_show_27(true);
            crate::apply_screen_27(&ui, &model::screen_27_data(None, None, None), 3);
            ui.set_link_chip(model::link_chip(&fixtures::snapshot()["link"]).into());
        }
        "28" => {
            // Экран 28 «Сценарии» (ТЗ R28): фикстура — три сценария,
            // выбран «Начало трансляции» (эталон 28.png).
            nav.set_section(1);
            nav.set_tab(3);
            ui.set_show_28(true);
            crate::apply_screen_28(&ui, &model::screen_28_fixture());
            ui.set_link_chip(model::link_chip(&fixtures::snapshot()["link"]).into());
        }
        "29" => {
            // Экран 29 «YouTube · почему через VPN?» (ТЗ R38): экран 01 в
            // состоянии «Для YouTube недоступен путь через DPI» + открытая
            // шторка (эталон 29.png — статичный кадр, анимация выключена).
            nav.set_section(0);
            let snapshot = fixtures::snapshot();
            let profiles_list = fixtures::data()["profiles.list"].clone();
            ui.set_show_01(true);
            if let Some(data) = model::screen_01(&snapshot, Some(&profiles_list), None, None) {
                crate::apply_screen_01(&ui, &data, &fixtures::screen_01()["group"]);
                ui.set_disable_text(model::disable_scope_text(&data.paths).into());
            }
            let fixture = fixtures::screen_01_youtube_dpi_down();
            ui.set_caption(fixture["caption"].as_str().unwrap_or_default().into());
            ui.set_info_text(fixture["info"].as_str().unwrap_or_default().into());
            ui.set_link_chip(model::link_chip(&snapshot["link"]).into());
            let mut drawer = model::WhyDrawer::default();
            model::why_open(&mut drawer, &fixture, "youtube", "YouTube");
            crate::apply_why(&ui, &drawer);
            ui.set_why_open(true);
            ui.set_why_animate(false);
        }
        "19" | "20" | "21" | "22" => {
            // Мастер «Создать профиль» (ТЗ R25): шаг по id цели, черновик —
            // состояние по умолчанию (эталон 19–22.png).
            nav.set_section(1);
            nav.set_tab(0);
            let step = match target {
                "19" => 0,
                "20" => 1,
                "21" => 2,
                _ => 3,
            };
            let draft = model::WizardDraft {
                step: model::WizardStep::from_index(step),
                ..Default::default()
            };
            ui.set_show_03(true);
            ui.set_show_wizard(true);
            crate::apply_wizard(&ui, &draft, None);
            ui.set_link_chip(model::link_chip(&fixtures::snapshot()["link"]).into());
        }
        _ => {
            nav.set_section(4);
            nav.set_tab(4);
            ui.set_show_18(true);
            ui.set_link_chip(model::link_chip(&fixtures::snapshot_stopped()["link"]).into());
            ui.set_client_version(env!("CARGO_PKG_VERSION").into());
            ui.set_core_version(
                fixtures::data()["core.hello"]["core_version"]
                    .as_str()
                    .unwrap_or_default()
                    .into(),
            );
            ui.set_ipc_compatible(true);
        }
    }
    ui.set_current_section(nav.section as i32);
    ui.set_current_tab(nav.current_tab() as i32);
    let titles: Vec<slint::SharedString> = nav.tab_titles().into_iter().map(Into::into).collect();
    ui.set_tabs(titles.as_slice().into());
    ui
}

fn capture(dark: bool, spec: &CaptureArgs) -> Result<(), String> {
    // Масштаб пикселей: бэкенд читает переменную один раз при создании окна.
    // SAFETY: процесс однопоточен до `run_event_loop`, гонки нет.
    unsafe { std::env::set_var("SLINT_SCALE_FACTOR", spec.scale.to_string()) };
    select_renderer(RendererChoice::Software);
    match spec.target.as_str() {
        "shell" => {
            let ui = populate_shell(dark, spec);
            let window = ui.window();
            window
                .show()
                .map_err(|error| format!("окно не показано: {error}"))?;
            let ui_weak = ui.as_weak();
            let spec = spec.clone();
            std::thread::spawn(move || {
                std::thread::sleep(Duration::from_millis(SETTLE_MS));
                let _ = slint::invoke_from_event_loop(move || {
                    let Some(ui) = ui_weak.upgrade() else { return };
                    finish(ui.window(), &spec, dark);
                });
            });
        }
        "01" | "02" | "03" | "04" | "05" | "06" | "07" | "08" | "09" | "10" | "11" | "12"
        | "13" | "15" | "16" | "17" | "19" | "20" | "21" | "22" | "23" | "24" | "25" | "26"
        | "27" | "28" | "29" | "30" | "31" | "32" | "33" | "34" | "35" | "36" | "37" | "38"
        | "40" | "41" | "42" | "43" | "44" | "45" | "46" | "47" | "48" | "14" | "18" => {
            let ui = populate_screen(dark, spec, &spec.target);
            let window = ui.window();
            window
                .show()
                .map_err(|error| format!("окно не показано: {error}"))?;
            let ui_weak = ui.as_weak();
            let spec = spec.clone();
            std::thread::spawn(move || {
                std::thread::sleep(Duration::from_millis(SETTLE_MS));
                let _ = slint::invoke_from_event_loop(move || {
                    let Some(ui) = ui_weak.upgrade() else { return };
                    finish(ui.window(), &spec, dark);
                });
            });
        }
        _ => {
            let ui = populate_gallery(dark, spec);
            let window = ui.window();
            window
                .show()
                .map_err(|error| format!("окно не показано: {error}"))?;
            let ui_weak = ui.as_weak();
            let spec = spec.clone();
            std::thread::spawn(move || {
                std::thread::sleep(Duration::from_millis(SETTLE_MS));
                let _ = slint::invoke_from_event_loop(move || {
                    let Some(ui) = ui_weak.upgrade() else { return };
                    finish(ui.window(), &spec, dark);
                });
            });
        }
    }
    slint::run_event_loop().map_err(|error| format!("цикл событий: {error}"))?;
    Ok(())
}

/// Захват в потоке событий: BitBlt → PNG → строка `CAPTURE OK` → выход.
fn finish(window: &slint::Window, spec: &CaptureArgs, dark: bool) {
    let result = capture_window(window, spec)
        .and_then(|(width, height, rgba)| write_png(&spec.out, width, height, &rgba));
    match result {
        Ok((width, height)) => println!(
            "CAPTURE OK {} {width}x{height} theme={}",
            spec.out.display(),
            if dark { "dark" } else { "light" }
        ),
        Err(error) => eprintln!("capture: {error}"),
    }
    let _ = slint::quit_event_loop();
}

/// BitBlt клиентской области окна; размер проверяется против `width*scale`.
fn capture_window(
    window: &slint::Window,
    spec: &CaptureArgs,
) -> Result<(u32, u32, Vec<u8>), String> {
    use raw_window_handle::{HasWindowHandle, RawWindowHandle};
    let handle = window.window_handle();
    let raw = handle
        .window_handle()
        .map_err(|error| format!("окно ещё не создано: {error}"))?;
    let RawWindowHandle::Win32(win32) = raw.as_raw() else {
        return Err("захват только для Win32".into());
    };
    let hwnd = win32.hwnd.get() as HWND;
    let physical = window.size();
    let (width, height) = (physical.width, physical.height);
    let expected = (spec.width * spec.scale, spec.height * spec.scale);
    if (width, height) != expected {
        return Err(format!(
            "размер окна {width}x{height} ≠ ожидаемый {}x{}",
            expected.0, expected.1
        ));
    }
    let rgba = bitblt(hwnd, width, height)?;
    Ok((width, height, rgba))
}

/// Копия клиентской области в RGBA8 (альфа 255).
fn bitblt(hwnd: HWND, width: u32, height: u32) -> Result<Vec<u8>, String> {
    // SAFETY: вызовы Win32 GDI с валидным HWND окна, созданного этим процессом.
    unsafe {
        let hdc = Gdi::GetDC(hwnd);
        if hdc.is_null() {
            return Err("GetDC: пустой DC".into());
        }
        let mem = Gdi::CreateCompatibleDC(hdc);
        let bitmap = Gdi::CreateCompatibleBitmap(hdc, width as i32, height as i32);
        if mem.is_null() || bitmap.is_null() {
            Gdi::ReleaseDC(hwnd, hdc);
            return Err("CreateCompatibleDC/CreateCompatibleBitmap: ошибка".into());
        }
        let old = Gdi::SelectObject(mem, bitmap as _);
        let copied = Gdi::BitBlt(mem, 0, 0, width as i32, height as i32, hdc, 0, 0, SRCCOPY);
        let header = BITMAPINFOHEADER {
            biSize: std::mem::size_of::<BITMAPINFOHEADER>() as u32,
            biWidth: width as i32,
            biHeight: -(height as i32), // сверху вниз
            biPlanes: 1,
            biBitCount: 32,
            biCompression: BI_RGB,
            biSizeImage: 0,
            biXPelsPerMeter: 0,
            biYPelsPerMeter: 0,
            biClrUsed: 0,
            biClrImportant: 0,
        };
        let info = BITMAPINFO {
            bmiHeader: header,
            bmiColors: [windows_sys::Win32::Graphics::Gdi::RGBQUAD {
                rgbBlue: 0,
                rgbGreen: 0,
                rgbRed: 0,
                rgbReserved: 0,
            }; 1],
        };
        let mut buffer = vec![0u8; width as usize * height as usize * 4];
        let lines = Gdi::GetDIBits(
            hdc,
            bitmap,
            0,
            height,
            buffer.as_mut_ptr() as *mut _,
            &info as *const BITMAPINFO as *mut BITMAPINFO,
            DIB_RGB_COLORS,
        );
        Gdi::SelectObject(mem, old);
        Gdi::DeleteObject(bitmap as _);
        Gdi::DeleteDC(mem);
        Gdi::ReleaseDC(hwnd, hdc);
        if copied == 0 || lines == 0 {
            return Err("BitBlt/GetDIBits: кадр не получен".into());
        }
        // BGRA (GDI) → RGBA, альфа 255.
        let mut rgba = vec![0u8; buffer.len()];
        for i in (0..buffer.len()).step_by(4) {
            rgba[i] = buffer[i + 2];
            rgba[i + 1] = buffer[i + 1];
            rgba[i + 2] = buffer[i];
            rgba[i + 3] = 255;
        }
        Ok(rgba)
    }
}

fn write_png(path: &Path, width: u32, height: u32, rgba: &[u8]) -> Result<(u32, u32), String> {
    let file = File::create(path).map_err(|error| format!("{}: {error}", path.display()))?;
    let mut encoder = png::Encoder::new(file, width, height);
    encoder.set_color(png::ColorType::Rgba);
    let mut writer = encoder
        .write_header()
        .map_err(|error| format!("png: {error}"))?;
    writer
        .write_image_data(rgba)
        .map_err(|error| format!("png: {error}"))?;
    writer.finish().map_err(|error| format!("png: {error}"))?;
    let meta = std::fs::metadata(path).map_err(|error| format!("{}: {error}", path.display()))?;
    if meta.len() == 0 {
        return Err("PNG пустой".into());
    }
    Ok((width, height))
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Цель вне списка — код 2, окно не создаётся (run() выходит до бэкенда).
    #[test]
    fn unknown_target_is_not_implemented() {
        let args = crate::args::parse([
            "ui.exe".into(),
            "--capture".into(),
            "99".into(),
            "--out".into(),
            "x.png".into(),
        ])
        .unwrap();
        assert_eq!(run(&args, args.capture.as_ref().unwrap()), 2);
    }
}
