//! apps/ui — Slint-оболочка (R4): подключение к трею по pipe, снимки
//! [`StateSnapshot`], намерения кнопок. Логика — в Rust-модулях; разметка
//! `ui/app.slint` только из свойств и колбэков. Канал чтения (R7): запросы
//! `core.hello`/`routing.state` и кэш [`data::UiData`].

mod args;
mod capture;
mod data;
mod fixtures;
mod log;
mod model;
mod pipe;
mod single_instance;
mod theme;

use std::sync::{Arc, Mutex};
use std::time::Duration;

use args::{RendererChoice, ThemeChoice};
use pipe::QueuedIntent;

slint::include_modules!();

/// Каталог журнала: `%LOCALAPPDATA%\BypassTray\logs` (как у трея).
fn log_dir() -> std::path::PathBuf {
    std::env::var_os("LOCALAPPDATA")
        .map(std::path::PathBuf::from)
        .unwrap_or_else(std::env::temp_dir)
        .join("BypassTray")
        .join("logs")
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
    ui.set_dark(dark);
    ui.set_sections(
        [
            "Главная".into(),
            "Маршруты".into(),
            "Подключения".into(),
            "Диагностика".into(),
            "Настройки".into(),
        ]
        .into(),
    );

    let shared = Arc::new(Mutex::new(pipe::Shared::new()));

    // Кнопки → очередь намерений (поток pipe отправляет их трею).
    let shared_start = Arc::clone(&shared);
    ui.on_start_session(move || {
        shared_start
            .lock()
            .unwrap()
            .queue
            .push_back(QueuedIntent::StartSession)
    });
    let shared_stop = Arc::clone(&shared);
    ui.on_stop_session(move || {
        shared_stop
            .lock()
            .unwrap()
            .queue
            .push_back(QueuedIntent::StopSession)
    });
    let shared_refresh = Arc::clone(&shared);
    ui.on_refresh(move || {
        shared_refresh
            .lock()
            .unwrap()
            .queue
            .push_back(QueuedIntent::Refresh)
    });
    let shared_apply = Arc::clone(&shared);
    ui.on_apply_profile(move |id| {
        shared_apply
            .lock()
            .unwrap()
            .queue
            .push_back(QueuedIntent::ApplyProfile(id.to_string()))
    });

    // Кнопка темы в шапке: ручной выбор тёмной/светлой.
    let ui_weak = ui.as_weak();
    let theme_choice = Arc::new(Mutex::new(theme_choice));
    let theme_choice_toggle = Arc::clone(&theme_choice);
    ui.on_theme_toggled(move || {
        let Some(ui) = ui_weak.upgrade() else { return };
        let next_dark = !ui.get_dark();
        *theme_choice_toggle.lock().unwrap() = if next_dark {
            ThemeChoice::Dark
        } else {
            ThemeChoice::Light
        };
        ui.set_dark(next_dark);
    });

    // Кнопка «Разделы» (<900 DIP): показать/скрыть вкладки разделов.
    let ui_weak = ui.as_weak();
    ui.on_sections_toggled(move || {
        if let Some(ui) = ui_weak.upgrade() {
            ui.set_sections_open(!ui.get_sections_open());
        }
    });

    // Вкладки разделов: последний экран раздела — в памяти процесса.
    let ui_weak = ui.as_weak();
    let mut current_section = 0usize;
    let mut section_screens = [0usize; 5];
    ui.on_section_changed(move |index| {
        section_screens[current_section] = 0;
        current_section = index.max(0) as usize;
        if let Some(ui) = ui_weak.upgrade() {
            ui.set_current_section(index);
            ui.set_page_title("Схема подключения".into());
        }
    });

    // Опрашивание общего состояния: снимок/баннер/тост → свойства UI.
    // Опрос общего состояния: поток шлёт обновления в цикл событий
    // (`invoke_from_event_loop`); `Timer::start` вне контекста компонента не работает.
    let ui_weak = ui.as_weak();
    let shared_poll = Arc::clone(&shared);
    std::thread::spawn(move || {
        loop {
            std::thread::sleep(Duration::from_millis(100));
            let ui_weak = ui_weak.clone();
            let shared_poll = Arc::clone(&shared_poll);
            if slint::invoke_from_event_loop(move || {
                let Some(ui) = ui_weak.upgrade() else { return };
                let shared = shared_poll.lock().unwrap();
                let ui_model = shared.ui_model();
                ui.set_link_chip(ui_model.link_chip.into());
                ui.set_session_chip(ui_model.session_chip.into());
                ui.set_banner_text(ui_model.banner_text.into());
                ui.set_banner_tone(i32::from(ui_model.banner_tone));
                ui.set_link_lost(ui_model.link_lost);
                ui.set_snapshot_stale(ui_model.snapshot_stale);
                ui.set_toast(shared.toast.clone().into());
                ui.set_core_state(ui_model.core_state.into());
                ui.set_core_version(ui_model.core_version.into());
                ui.set_session_running(ui_model.session_running);
                ui.set_loading(shared.loading);
                ui.set_profiles(
                    ui_model
                        .profiles
                        .iter()
                        .map(|profile| ProfileItem {
                            id: profile.id.clone().into(),
                            name: profile.name.clone().into(),
                            active: profile.active,
                        })
                        .collect::<Vec<_>>()
                        .as_slice()
                        .into(),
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

    // «Загрузка…» показывать только первые 180 мс (A2).
    let shared_loading = Arc::clone(&shared);
    std::thread::spawn(move || {
        std::thread::sleep(Duration::from_millis(180));
        shared_loading.lock().unwrap().loading = false;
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
}
