//! [`UiModel`]: снимок [`StateSnapshot`] (JSON из pipe) → подписи, чипы,
//! баннер, тосты. Разметка Slint логики не содержит — только эти данные.

use std::collections::BTreeMap;

use ipc_bridge::protocol::Outcome;
use serde_json::{Value, json};

use crate::data::UiData;
use crate::fixtures;

/// Профиль для списка на «Главной» (источник имён — `profiles.list`, будущий
/// этап; пока `id`/`name` из снимка `state.get`).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ProfileItem {
    pub id: String,
    pub name: String,
    pub active: bool,
}

/// Данные экрана: чипы, баннер, тост, список профилей, статусы карточек.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct UiModel {
    pub link_chip: String,
    pub session_chip: String,
    pub banner_text: String,
    /// 0 — нет баннера, 1 — предупреждение, 2 — ошибка.
    pub banner_tone: u8,
    /// Потеря связи с треем: контент затенён, снимок помечен неактуальным.
    pub link_lost: bool,
    pub snapshot_stale: bool,
    pub profiles: Vec<ProfileItem>,
    pub core_state: String,
    pub core_version: String,
    pub session_running: bool,
}

/// Вид `LinkState` из JSON (внешний тег serde: строка или объект).
pub fn variant_key(value: &Value) -> String {
    if let Some(text) = value.as_str() {
        return text.to_string();
    }
    if let Some(object) = value.as_object()
        && let Some(key) = object.keys().next()
    {
        return key.clone();
    }
    String::new()
}

/// Чип статуса ядра в шапке: все [`LinkState`](state::LinkState).
pub fn link_chip(link: &Value) -> String {
    match variant_key(link).as_str() {
        "connected" => "Ядро доступно".to_string(),
        "connecting" => "Подключение…".to_string(),
        "reconnecting" => "Переподключение…".to_string(),
        // "disconnected" и неизвестные виды — ядро недоступно.
        _ => "Ядро недоступно".to_string(),
    }
}

/// Чип статуса сеанса: все [`SessionState`](state::SessionState).
pub fn session_chip(session: &Value) -> String {
    match variant_key(session).as_str() {
        "stopped" => "Сеанс остановлен".to_string(),
        // degraded — штатное состояние ядра после провала старта: сеанс не
        // работает, «Подключить» снова доступна (R-D4).
        "degraded" => "Сеанс остановлен с ошибкой".to_string(),
        "starting" => "Запуск…".to_string(),
        "running" => "Сеанс работает".to_string(),
        "stopping" => "Остановка…".to_string(),
        // "unknown" и неизвестные виды — данных нет.
        _ => "Нет данных".to_string(),
    }
}

/// Баннер состояния (ТЗ §3): потеря pipe — ошибка «Нет связи с треем»;
/// `link != Connected` при живом pipe — ошибка «Нет связи с ядром»;
/// `stale` — предупреждение «Данные устарели».
pub fn banner(pipe_connected: bool, snapshot: Option<&Value>) -> (String, u8) {
    if !pipe_connected {
        return ("Нет связи с треем".to_string(), 2);
    }
    let Some(snapshot) = snapshot else {
        return (String::new(), 0);
    };
    if variant_key(&snapshot["link"]) != "connected" {
        return ("Нет связи с ядром".to_string(), 2);
    }
    if snapshot["stale"].as_bool().unwrap_or(false) {
        return ("Данные устарели".to_string(), 1);
    }
    (String::new(), 0)
}

/// P6-fix D9b: строка ошибки сбрасывается при переходе связи в `connected`
/// (возвращает признак очистки тоста).
pub fn reconnect_clears_toast(toast: &str, was_connected: bool, connected: bool) -> bool {
    connected && !was_connected && toast.starts_with("Ошибка:")
}

/// Имя сервиса для шторки «Почему?» (P6-fix D10) по индексу карточки графа:
/// из показанного списка (`names` — текущий порядок экрана 01/41/42), если
/// списка нет — из фикстуры экрана 01. Порядок фикстур различается
/// (экран 42: Discord раньше YouTube), поэтому имя берётся из того же
/// списка, что рисует граф.
pub fn service_why_name(names: &[String], index: usize) -> String {
    names.get(index).cloned().unwrap_or_else(|| {
        crate::fixtures::screen_01()["services"]
            .as_array()
            .and_then(|services| services.get(index))
            .and_then(|service| service["name"].as_str())
            .unwrap_or_default()
            .to_string()
    })
}

/// Снимок + состояние pipe + данные чтений → модель экрана.
/// `core_version` — из `core.hello` в кэше, если есть; иначе пусто (как раньше).
pub fn map_snapshot(snapshot: Option<&Value>, pipe_connected: bool, data: &UiData) -> UiModel {
    let (banner_text, banner_tone) = banner(pipe_connected, snapshot);
    let Some(snapshot) = snapshot else {
        return UiModel {
            link_chip: "Ядро недоступно".to_string(),
            session_chip: "Нет данных".to_string(),
            banner_text,
            banner_tone,
            link_lost: !pipe_connected,
            snapshot_stale: false,
            profiles: Vec::new(),
            core_state: "Ядро недоступно".to_string(),
            core_version: core_version(data),
            session_running: false,
        };
    };
    let profile = &snapshot["profile"];
    let id = profile["id"].as_str().unwrap_or_default().to_string();
    let name = profile["name"].as_str().unwrap_or_default().to_string();
    let profiles = if id.is_empty() && name.is_empty() {
        Vec::new()
    } else {
        vec![ProfileItem {
            id: id.clone(),
            name: if name.is_empty() { id } else { name },
            active: profile["active"].as_bool().unwrap_or(false),
        }]
    };
    let link = &snapshot["link"];
    let session = &snapshot["session"];
    UiModel {
        link_chip: link_chip(link),
        session_chip: session_chip(session),
        banner_text,
        banner_tone,
        link_lost: !pipe_connected,
        snapshot_stale: snapshot["stale"].as_bool().unwrap_or(false),
        profiles,
        core_state: link_chip(link),
        core_version: core_version(data),
        session_running: variant_key(session) == "running",
    }
}

/// Чип профиля экрана 01: имя и признак выбранного.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Chip01 {
    pub name: String,
    pub selected: bool,
}

/// Путь новых соединений экрана 01: иконка, имя, подпись, статус.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Path01 {
    pub icon: String,
    pub name: String,
    pub caption: String,
    pub status: String,
}

/// Сервис экрана 01: иконка, имя, состояние, строка статуса (ТЗ R42).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Service01 {
    pub icon: String,
    pub name: String,
    pub dot: bool,
    pub status: String,
    pub status_info: ServiceStatus,
}

/// Состояние доступности сервиса экрана 01/42 (ТЗ R42).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ServiceState {
    Available,
    Unchecked,
    NoPath,
}

impl ServiceState {
    /// Индекс для Slint: 0 — доступно, 1 — не проверено, 2 — без пути.
    pub fn index(self) -> i32 {
        match self {
            ServiceState::Available => 0,
            ServiceState::Unchecked => 1,
            ServiceState::NoPath => 2,
        }
    }
}

/// Политика маршрутизации сервиса: автоматически, вручную, правило (ТЗ R42).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ServicePolicy {
    Auto,
    Manual,
    Rule,
}

/// Статус сервиса (ТЗ R42): состояние, политика, строгое правило VPN,
/// выбранный резервный путь.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct ServiceStatus {
    pub state: ServiceState,
    pub policy: ServicePolicy,
    pub strict_vpn: bool,
    pub via_reserve: bool,
}

/// Текст статуса сервиса: «Доступно · Авто», «Не проверено · Авто · резерв»,
/// «Доступно · Правило · только VPN» (ТЗ R42).
pub fn service_status_text(status: &ServiceStatus) -> String {
    let state = match status.state {
        ServiceState::Available => "Доступно",
        ServiceState::Unchecked => "Не проверено",
        ServiceState::NoPath => "Без пути",
    };
    let policy = match status.policy {
        ServicePolicy::Auto => "Авто",
        ServicePolicy::Manual => "Вручную",
        ServicePolicy::Rule => "Правило",
    };
    let mut text = format!("{state} · {policy}");
    if status.strict_vpn {
        text.push_str(" · только VPN");
    }
    if status.via_reserve {
        text.push_str(" · резерв");
    }
    text
}

/// Разбор статуса из строки фикстуры экрана 01/41 (без явных полей):
/// состояние — по префиксу, политика — по «Вручную»/«правило», строгий VPN —
/// по «только VPN», резерв — по «резерв».
pub fn service_status_from_text(text: &str) -> ServiceStatus {
    let state = if text.starts_with("Доступно") {
        ServiceState::Available
    } else if text.starts_with("Без пути") {
        ServiceState::NoPath
    } else {
        ServiceState::Unchecked
    };
    let policy = if text.contains("Вручную") {
        ServicePolicy::Manual
    } else if text.to_lowercase().contains("правило") {
        ServicePolicy::Rule
    } else {
        ServicePolicy::Auto
    };
    ServiceStatus {
        state,
        policy,
        strict_vpn: text.contains("только VPN"),
        via_reserve: text.contains("резерв"),
    }
}

/// Режим маршрутизации экрана 01 (сегментированный переключатель):
/// автоматически, по профилю, вручную (ТЗ R41).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ModeKind {
    Auto,
    ByProfile,
    Manual,
}

impl ModeKind {
    /// Индекс пилюли переключателя: 0 — автоматически, 1 — по профилю,
    /// 2 — вручную.
    pub fn from_idx(index: usize) -> ModeKind {
        match index {
            1 => ModeKind::ByProfile,
            2 => ModeKind::Manual,
            _ => ModeKind::Auto,
        }
    }

    /// Индекс пилюли переключателя для режима.
    pub fn index(self) -> usize {
        match self {
            ModeKind::Auto => 0,
            ModeKind::ByProfile => 1,
            ModeKind::Manual => 2,
        }
    }
}

/// Тумблер на карточке пути в ручном режиме: имя пути и состояние.
#[allow(dead_code)] // модельный API экрана 41 (ТЗ R41); используется тестами
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PathToggleItem {
    pub name: String,
    pub enabled: bool,
}

/// Данные экрана 01 «Схема подключения» (ТЗ R9). Счётчики — из списка
/// сервисов. Рабочий UI строит пути/сервисы из живых данных
/// ([`screen_01_with_routing`], ТЗ P0-c); фикстура — только каталог
/// подписей/иконок и захват эталонов ([`screen_01`], [`screen_42`]).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Screen01Data {
    pub mode: ModeKind,
    pub caption: String,
    pub profiles: Vec<Chip01>,
    pub info_text: String,
    pub available: u32,
    pub total: u32,
    pub unchecked: u32,
    pub no_path: u32,
    pub paths: Vec<Path01>,
    pub services: Vec<Service01>,
    /// Состояния тумблеров карточек путей в ручном режиме (Обход DPI, VPN,
    /// Мост Telegram); в остальных режимах тумблеры не показываются.
    pub routes_enabled: [bool; 3],
    /// Экран 42 (ТЗ R42): резервный путь выбран — схема с линией VPN →
    /// YouTube и подписью о недоступном основном пути.
    pub reserve: bool,
}

/// Тост и баннер ручного переключения маршрутов (ТЗ R41).
pub const ROUTES_UNSUPPORTED_TOAST: &str =
    "Изменение маршрута будет доступно после обновления ядра";
pub const ROUTES_STALE_BANNER: &str = "Маршруты изменены в другом окне";

/// Ядро подтверждает ручное переключение маршрутов: в `capabilities`
/// `core.hello` есть `routes` — capability, которую registry объявляет для
/// `routes.apply`.
pub fn routes_supported(hello: Option<&Value>) -> bool {
    hello
        .and_then(|value| value["capabilities"].as_array())
        .is_some_and(|caps| caps.iter().any(|cap| cap.as_str() == Some("routes")))
}

/// Ack `routes.apply` (ТЗ R41): Applied — тост; StaleRevision — баннер и
/// перечитывание без слепого повтора; остальное — общий тост.
pub fn routes_ack(shared: &mut crate::pipe::Shared, outcome: &Outcome) {
    match outcome {
        Outcome::Applied { .. } => shared.toast = "Маршрут переключён".to_string(),
        Outcome::StaleRevision { .. } => {
            shared.routes_banner = ROUTES_STALE_BANNER.to_string();
            shared
                .queue
                .push_back(crate::pipe::QueuedIntent::Query("state.get".to_string()));
        }
        other => shared.toast = ack_toast("RoutesApply", other),
    }
}

/// Индекс режима маршрутизации: automatic/profile/manual.
pub fn routing_mode_idx(mode: &Value) -> usize {
    match mode.as_str() {
        Some("profile") => 1,
        Some("manual") => 2,
        _ => 0,
    }
}

/// Сеанс работает (экран 01 показывается только при running).
pub fn session_is_running(session: &Value) -> bool {
    variant_key(session) == "running"
}

/// Подпись заголовка экрана 01: «Новые соединения · профиль «имя»».
pub fn caption_01(profile_name: &str) -> String {
    format!("Новые соединения · профиль «{profile_name}»")
}

/// Имя активного профиля (P6-fix D1, R-D5): из снимка (`profile.name`), если
/// пусто — из кэша `profiles.list` по `profile.id` снимка, иначе по
/// top-level `active_profile` списка (реальный ответ ядра не содержит поля
/// `active` у профиля — активный задан top-level). `state.get` имя профиля
/// не отдаёт (`ProfileInfo.name = None`), поэтому живое имя берётся из
/// списка профилей. P0-a: без списка (`None`) имя — только из снимка,
/// иначе пустая строка (демо-имена не подставляются).
pub fn active_profile_name(snapshot: &Value, profiles_list: Option<&Value>) -> String {
    let name = snapshot["profile"]["name"].as_str().unwrap_or_default();
    if !name.is_empty() {
        return name.to_string();
    }
    let Some(profiles_list) = profiles_list else {
        return String::new();
    };
    let profiles = profiles_list["profiles"].as_array();
    let Some(profiles) = profiles else {
        return String::new();
    };
    let id = snapshot["profile"]["id"].as_str().unwrap_or_default();
    if !id.is_empty()
        && let Some(profile) = profiles
            .iter()
            .find(|profile| profile["id"].as_str() == Some(id))
    {
        return profile["name"].as_str().unwrap_or_default().to_string();
    }
    let active_id = profiles_list["active_profile"].as_str().unwrap_or_default();
    if !active_id.is_empty()
        && let Some(profile) = profiles
            .iter()
            .find(|profile| profile["id"].as_str() == Some(active_id))
    {
        return profile["name"].as_str().unwrap_or_default().to_string();
    }
    profiles
        .iter()
        .find(|profile| profile["active"].as_bool() == Some(true))
        .and_then(|profile| profile["name"].as_str())
        .unwrap_or_default()
        .to_string()
}

/// Область действия диалога «Отключить обходы»: включённые пути кроме VPN.
pub fn disable_scope_text(paths: &[Path01]) -> String {
    let names: Vec<&str> = paths
        .iter()
        .filter(|path| path.status == "Вкл." && path.name != "VPN")
        .map(|path| path.name.as_str())
        .collect();
    format!(
        "Будут остановлены {}; строгий VPN останется.",
        names.join(" и ")
    )
}

/// Модель экрана 01 из снимка (сеанс running) и списка профилей;
/// `selected_idx`/`mode_idx` — локальный выбор пользователя (None — из
/// снимка). Не-running сеанс → None (экран 40). P0-a: `profiles_list = None`
/// или пустой список — экран строится, чипы пусты, подпись без демо-имён.
/// Демо-данные для захвата эталонов (`capture.rs`); рабочий UI идёт через
/// [`screen_01_with_routing`] (ТЗ P0-c).
pub fn screen_01(
    snapshot: &Value,
    profiles_list: Option<&Value>,
    selected_idx: Option<usize>,
    mode_idx: Option<usize>,
) -> Option<Screen01Data> {
    if !session_is_running(&snapshot["session"]) {
        return None;
    }
    let mode = ModeKind::from_idx(mode_idx.unwrap_or(routing_mode_idx(&snapshot["routing_mode"])));
    let manual = mode == ModeKind::Manual;
    let fixture = if manual {
        crate::fixtures::screen_41()
    } else {
        crate::fixtures::screen_01()
    };
    screen_01_build(snapshot, profiles_list, selected_idx, mode, fixture, false)
}

/// Экран 42 (ТЗ R42): состояние экрана 01 в режиме «Автоматически» с
/// выбранным резервным путём. В снимке ядра поля о резерве нет — данные
/// FIXTURE (`fixtures::screen_42`). Демо-данные для захвата эталонов
/// (`capture.rs`); рабочий UI идёт через [`screen_01_with_routing`]
/// (ТЗ P0-c).
pub fn screen_42(snapshot: &Value, profiles_list: Option<&Value>) -> Option<Screen01Data> {
    if !session_is_running(&snapshot["session"]) {
        return None;
    }
    screen_01_build(
        snapshot,
        profiles_list,
        None,
        ModeKind::Auto,
        crate::fixtures::screen_42(),
        true,
    )
}

/// Сборка данных экрана 01 из фикстуры и локального выбора; `reserve` —
/// состояние резерва экрана 42 (ТЗ R42). P0-a: без списка профилей (`None`)
/// или с пустым списком экран всё равно строится — чипы пусты, подпись —
/// `caption_01` по имени выбранного профиля, иначе по `profile.name`
/// снимка, иначе «Новые соединения»; инфополоса — из профиля, иначе пустая.
/// Используется [`screen_01`]/[`screen_42`] для захвата эталонов
/// (`capture.rs`); рабочий UI через эту сборку не идёт (ТЗ P0-c).
fn screen_01_build(
    snapshot: &Value,
    profiles_list: Option<&Value>,
    selected_idx: Option<usize>,
    mode: ModeKind,
    fixture: Value,
    reserve: bool,
) -> Option<Screen01Data> {
    let profiles: Vec<&Value> = profiles_list
        .and_then(|list| list["profiles"].as_array())
        .map(|profiles| profiles.iter().collect())
        .unwrap_or_default();
    let active_id = snapshot["profile"]["id"].as_str().unwrap_or_default();
    let selected = if profiles.is_empty() {
        None
    } else {
        Some(
            selected_idx
                .unwrap_or_else(|| {
                    profiles
                        .iter()
                        .position(|profile| profile["id"].as_str().unwrap_or_default() == active_id)
                        .unwrap_or(0)
                })
                .min(profiles.len() - 1),
        )
    };
    let selected_id = selected.map(|index| profiles[index]["id"].as_str().unwrap_or_default());
    let chips: Vec<Chip01> = match selected_id {
        Some(selected_id) => profiles
            .iter()
            .take(4)
            .map(|profile| Chip01 {
                name: profile["name"].as_str().unwrap_or_default().to_string(),
                selected: profile["id"].as_str().unwrap_or_default() == selected_id,
            })
            .collect(),
        None => Vec::new(),
    };
    let manual = mode == ModeKind::Manual;
    let from_fixture = manual || reserve;
    let caption = if from_fixture {
        fixture["caption"].as_str().unwrap_or_default().to_string()
    } else {
        let selected_name = selected
            .and_then(|index| profiles[index]["name"].as_str())
            .unwrap_or_default();
        if !selected_name.is_empty() {
            caption_01(selected_name)
        } else {
            let snapshot_name = snapshot["profile"]["name"].as_str().unwrap_or_default();
            if !snapshot_name.is_empty() {
                caption_01(snapshot_name)
            } else {
                "Новые соединения".to_string()
            }
        }
    };
    let info_text = if from_fixture {
        fixture["info"].as_str().unwrap_or_default().to_string()
    } else {
        selected
            .and_then(|index| profiles[index]["description"].as_str())
            .unwrap_or_default()
            .to_string()
    };
    let routes_enabled = if manual {
        [
            fixture["paths"][1]["on"].as_bool().unwrap_or(false),
            fixture["paths"][2]["on"].as_bool().unwrap_or(false),
            fixture["paths"][3]["on"].as_bool().unwrap_or(false),
        ]
    } else {
        [true; 3]
    };
    let paths: Vec<Path01> = fixture["paths"]
        .as_array()
        .map(|paths| {
            paths
                .iter()
                .enumerate()
                .map(|(index, path)| {
                    let status = if manual && index > 0 {
                        if routes_enabled[index - 1] {
                            "Вкл."
                        } else {
                            "Выкл."
                        }
                    } else {
                        path["status"].as_str().unwrap_or_default()
                    };
                    Path01 {
                        icon: path["icon"].as_str().unwrap_or_default().to_string(),
                        name: path["name"].as_str().unwrap_or_default().to_string(),
                        caption: path["caption"].as_str().unwrap_or_default().to_string(),
                        status: status.to_string(),
                    }
                })
                .collect()
        })
        .unwrap_or_default();
    let services: Vec<Service01> = fixture["services"]
        .as_array()
        .map(|services| {
            services
                .iter()
                .map(|service| {
                    // Экран 42 (ТЗ R42): явные поля статуса; фикстуры 01/41 —
                    // строка статуса, разбирается в ServiceStatus.
                    let status_info = if service["state"].is_string() {
                        ServiceStatus {
                            state: match service["state"].as_str() {
                                Some("available") => ServiceState::Available,
                                Some("nopath") => ServiceState::NoPath,
                                _ => ServiceState::Unchecked,
                            },
                            policy: match service["policy"].as_str() {
                                Some("manual") => ServicePolicy::Manual,
                                Some("rule") => ServicePolicy::Rule,
                                _ => ServicePolicy::Auto,
                            },
                            strict_vpn: service["strict_vpn"].as_bool().unwrap_or(false),
                            via_reserve: service["via_reserve"].as_bool().unwrap_or(false),
                        }
                    } else {
                        service_status_from_text(service["status"].as_str().unwrap_or_default())
                    };
                    let status = if service["state"].is_string() {
                        service_status_text(&status_info)
                    } else {
                        service["status"].as_str().unwrap_or_default().to_string()
                    };
                    Service01 {
                        icon: service["icon"].as_str().unwrap_or_default().to_string(),
                        name: service["name"].as_str().unwrap_or_default().to_string(),
                        dot: service["dot"]
                            .as_bool()
                            .unwrap_or(status_info.state == ServiceState::Available),
                        status,
                        status_info,
                    }
                })
                .collect()
        })
        .unwrap_or_default();
    let starts = |prefix: &str| {
        services
            .iter()
            .filter(|service| service.status.starts_with(prefix))
            .count() as u32
    };
    Some(Screen01Data {
        mode,
        caption,
        profiles: chips,
        info_text,
        available: starts("Доступно"),
        total: services.len() as u32,
        unchecked: starts("Не проверено"),
        no_path: starts("Без пути"),
        paths,
        services,
        routes_enabled,
        reserve,
    })
}

/// Инфополоса ручного режима (ТЗ P0-c): пути выбирает пользователь
/// переключателями на схеме.
const MANUAL_INFO: &str = "Пути выбираете вы. Измените их переключателями на схеме.";

/// Экран 01 из живых данных (ТЗ R-D3, P0-c): пути и сервисы строятся из
/// `routing.state` (desired/observed zapret/vpn/tgws, `effective.*_via_vpn`)
/// и кэша state.get (имя активного узла); чипы/подпись/инфополоса — из
/// профиля/снимка. Фикстура даёт только каталог подписей/иконок
/// (icon/name карточек); без `routing.state` статусы путей — «Неизвестно»,
/// сервисы — «Не проверено». Режим «Вручную» так же: фикстурные статусы не
/// берутся (инфополоса — [`MANUAL_INFO`]).
pub fn screen_01_with_routing(
    snapshot: &Value,
    profiles_list: Option<&Value>,
    selected_idx: Option<usize>,
    mode_idx: Option<usize>,
    routing_state: Option<&Value>,
    state_get: Option<&Value>,
) -> Option<Screen01Data> {
    if !session_is_running(&snapshot["session"]) {
        return None;
    }
    let mode = ModeKind::from_idx(mode_idx.unwrap_or(routing_mode_idx(&snapshot["routing_mode"])));
    let manual = mode == ModeKind::Manual;
    // Каталог подписей (ТЗ P0-c): только icon/name карточек путей и
    // сервисов; caption/status/dot/on из фикстуры не берутся (исключение —
    // карточка 0 «Напрямую»: её caption/status статичны).
    let labels = crate::fixtures::screen_01();
    let profiles: Vec<&Value> = profiles_list
        .and_then(|list| list["profiles"].as_array())
        .map(|profiles| profiles.iter().collect())
        .unwrap_or_default();
    let active_id = snapshot["profile"]["id"].as_str().unwrap_or_default();
    let selected = if profiles.is_empty() {
        None
    } else {
        Some(
            selected_idx
                .unwrap_or_else(|| {
                    profiles
                        .iter()
                        .position(|profile| profile["id"].as_str().unwrap_or_default() == active_id)
                        .unwrap_or(0)
                })
                .min(profiles.len() - 1),
        )
    };
    let selected_id = selected.map(|index| profiles[index]["id"].as_str().unwrap_or_default());
    let chips: Vec<Chip01> = match selected_id {
        Some(selected_id) => profiles
            .iter()
            .take(4)
            .map(|profile| Chip01 {
                name: profile["name"].as_str().unwrap_or_default().to_string(),
                selected: profile["id"].as_str().unwrap_or_default() == selected_id,
            })
            .collect(),
        None => Vec::new(),
    };
    let caption = {
        let selected_name = selected
            .and_then(|index| profiles[index]["name"].as_str())
            .unwrap_or_default();
        if !selected_name.is_empty() {
            caption_01(selected_name)
        } else {
            let snapshot_name = snapshot["profile"]["name"].as_str().unwrap_or_default();
            if !snapshot_name.is_empty() {
                caption_01(snapshot_name)
            } else {
                "Новые соединения".to_string()
            }
        }
    };
    let info_text = if manual {
        MANUAL_INFO.to_string()
    } else {
        selected
            .and_then(|index| profiles[index]["description"].as_str())
            .unwrap_or_default()
            .to_string()
    };
    // routing.state: без него — Null (desired false, observed пустые);
    // статусы путей 1–3 — «Неизвестно».
    let routing = routing_state.cloned().unwrap_or(Value::Null);
    let services = &routing["services"];
    let desired = |name: &str| services[name]["desired"].as_str() == Some("on");
    // [1] Обход DPI: подпись — «zapret2 · observed» (observed «unavailable»/
    // пустой не показывается); статус — desired zapret.
    let zapret_observed = services["zapret"]["observed"].as_str().unwrap_or_default();
    let dpi_caption = if zapret_observed.is_empty() || zapret_observed == "unavailable" {
        "zapret2".to_string()
    } else {
        format!("zapret2 · {zapret_observed}")
    };
    // [2] VPN: подпись — имя активного узла (endpoint не показывается);
    // статус — строго по vpn.observed: running → «Вкл.», stopped/off/
    // direct/прочее → «Выкл.», unavailable/пусто → «Неизвестно»; флаг
    // сеанса не используется (ТЗ R-D3-fix3). Узел и каталог берутся из
    // кэша state.get (data.active_node/catalog.nodes); если кэша нет —
    // из снимка.
    let state = state_get.and_then(|v| v.get("data").or(Some(v)));
    let source = state.unwrap_or(snapshot);
    let vpn_caption = active_node_label(source);
    let vpn_observed = services["vpn"]["observed"].as_str().unwrap_or_default();
    let vpn_status = match vpn_observed {
        "running" => "Вкл.",
        "" | "unavailable" => "Неизвестно",
        _ => "Выкл.",
    };
    // [3] Мост Telegram: подпись — «TGWS · endpoint» (или observed, если
    // endpoint пуст); статус — desired tgws.
    let tgws_endpoint = services["tgws"]["endpoint"].as_str().unwrap_or_default();
    let tgws_observed = services["tgws"]["observed"].as_str().unwrap_or_default();
    let tgws_caption = if !tgws_endpoint.is_empty() {
        format!("TGWS · {tgws_endpoint}")
    } else if !tgws_observed.is_empty() && tgws_observed != "unavailable" {
        format!("TGWS · {tgws_observed}")
    } else {
        "TGWS".to_string()
    };
    let path_labels = labels["paths"].as_array();
    let label = |index: usize, key: &str| {
        path_labels
            .and_then(|paths| paths.get(index))
            .and_then(|path| path[key].as_str())
            .unwrap_or_default()
            .to_string()
    };
    let unknown = routing_state.is_none();
    let paths: Vec<Path01> = (0..4)
        .map(|index| {
            let (caption, status) = match index {
                // [0] Напрямую: статичные caption/status из каталога.
                0 => (label(0, "caption"), label(0, "status")),
                1 => (
                    dpi_caption.clone(),
                    if unknown {
                        "Неизвестно"
                    } else if desired("zapret") {
                        "Вкл."
                    } else {
                        "Выкл."
                    }
                    .to_string(),
                ),
                2 => (vpn_caption.clone(), vpn_status.to_string()),
                _ => (
                    tgws_caption.clone(),
                    if unknown {
                        "Неизвестно"
                    } else if desired("tgws") {
                        "Вкл."
                    } else {
                        "Выкл."
                    }
                    .to_string(),
                ),
            };
            Path01 {
                icon: label(index, "icon"),
                name: label(index, "name"),
                caption,
                status,
            }
        })
        .collect();
    // Сервисы: 6 карточек — icon/name из каталога. Политика: Manual — из
    // статичной подписи фикстуры (сервис на правиле остаётся Rule +
    // strict_vpn, остальные — Manual), прочие режимы — Auto. Состояние:
    // Manual/нет routing.state — Unchecked, иначе — available(name):
    // YouTube/Discord — effective.*_via_vpn, Telegram — tgws
    // (desired/observed running); остальные — «Не проверено» (проверок
    // доступности в API нет). dot — только Available.
    let effective = &routing["effective"];
    let available = |name: &str| match name {
        "YouTube" => effective["youtube_via_vpn"].as_bool() == Some(true),
        "Discord" => effective["discord_via_vpn"].as_bool() == Some(true),
        "Telegram" => desired("tgws") || services["tgws"]["observed"].as_str() == Some("running"),
        _ => false,
    };
    let service_labels = labels["services"].as_array();
    let services: Vec<Service01> = service_labels
        .map(|services| {
            services
                .iter()
                .map(|service| {
                    let name = service["name"].as_str().unwrap_or_default();
                    let fixture_status =
                        service_status_from_text(service["status"].as_str().unwrap_or_default());
                    let (policy, strict_vpn, via_reserve) = if manual {
                        (
                            if fixture_status.policy == ServicePolicy::Rule {
                                ServicePolicy::Rule
                            } else {
                                ServicePolicy::Manual
                            },
                            fixture_status.strict_vpn,
                            fixture_status.via_reserve,
                        )
                    } else {
                        (ServicePolicy::Auto, false, false)
                    };
                    let state = if manual || unknown {
                        ServiceState::Unchecked
                    } else if available(name) {
                        ServiceState::Available
                    } else {
                        ServiceState::Unchecked
                    };
                    let status_info = ServiceStatus {
                        state,
                        policy,
                        strict_vpn,
                        via_reserve,
                    };
                    Service01 {
                        icon: service["icon"].as_str().unwrap_or_default().to_string(),
                        name: name.to_string(),
                        dot: state == ServiceState::Available,
                        status: service_status_text(&status_info),
                        status_info,
                    }
                })
                .collect()
        })
        .unwrap_or_default();
    let starts = |prefix: &str| {
        services
            .iter()
            .filter(|service| service.status.starts_with(prefix))
            .count() as u32
    };
    Some(Screen01Data {
        mode,
        caption,
        profiles: chips,
        info_text,
        available: starts("Доступно"),
        total: services.len() as u32,
        unchecked: starts("Не проверено"),
        no_path: starts("Без пути"),
        paths,
        services,
        routes_enabled: [true; 3],
        reserve: false,
    })
}

/// Переключить путь по индексу карточки (1 — Обход DPI, 2 — VPN, 3 — Мост
/// Telegram; индекс 0 — «Напрямую», без тумблера). Оптимистичное локальное
/// переключение (ТЗ R41).
#[allow(dead_code)] // модельный API экрана 41 (ТЗ R41); используется тестами
pub fn toggle_path(data: &mut Screen01Data, index: usize) {
    if (1..=3).contains(&index) {
        data.routes_enabled[index - 1] = !data.routes_enabled[index - 1];
        sync_routes(data);
    }
}

/// Применить локально сохранённое состояние путей (ручной режим, ТЗ R41).
pub fn set_routes(data: &mut Screen01Data, enabled: [bool; 3]) {
    data.routes_enabled = enabled;
    sync_routes(data);
}

/// Синхронизировать следствия ручного выбора путей: статусы карточек
/// путей, статусы сервисов и счётчики, инфополоса.
fn sync_routes(data: &mut Screen01Data) {
    if data.mode != ModeKind::Manual {
        return;
    }
    // Статусы карточек путей 1–3 — из `routes_enabled` («Вкл.»/«Выкл.»);
    // диалог «Отключить обходы» читает статусы, поэтому они синхронны.
    for (index, path) in data.paths.iter_mut().enumerate().skip(1) {
        if index > 3 {
            break;
        }
        path.status = if data.routes_enabled[index - 1] {
            "Вкл."
        } else {
            "Выкл."
        }
        .to_string();
    }
    // Снятие ВСЕХ путей разрешено (пути выбирает пользователь): источники
    // остаются, сервисы показывают «Без пути» с пояснением в инфополосе.
    let all_off = !data.routes_enabled.iter().any(|on| *on);
    let fixture = crate::fixtures::screen_41();
    let services = fixture["services"].as_array();
    for (index, service) in data.services.iter_mut().enumerate() {
        service.status = if all_off {
            if service.name == "Рабочий портал" {
                "Без пути · Правило · только VPN"
            } else {
                "Без пути · Вручную"
            }
            .to_string()
        } else {
            services
                .and_then(|list| list.get(index))
                .and_then(|service| service["status"].as_str())
                .unwrap_or_default()
                .to_string()
        };
    }
    data.info_text = if all_off {
        "Все пути выключены. Сервисы без пути — включите путь переключателем на схеме.".to_string()
    } else {
        fixture["info"].as_str().unwrap_or_default().to_string()
    };
    let starts = |prefix: &str| {
        data.services
            .iter()
            .filter(|service| service.status.starts_with(prefix))
            .count() as u32
    };
    data.available = starts("Доступно");
    data.total = data.services.len() as u32;
    data.unchecked = starts("Не проверено");
    data.no_path = starts("Без пути");
}

/// Тумблеры карточек путей в ручном режиме (Обход DPI, VPN, Мост Telegram);
/// в остальных режимах — пустой список.
#[allow(dead_code)] // модельный API экрана 41 (ТЗ R41); используется тестами
pub fn path_toggles(data: &Screen01Data) -> Vec<PathToggleItem> {
    if data.mode != ModeKind::Manual {
        return Vec::new();
    }
    data.paths
        .iter()
        .enumerate()
        .filter(|(index, _)| (1..=3).contains(index))
        .zip(data.routes_enabled)
        .map(|((_, path), enabled)| PathToggleItem {
            name: path.name.clone(),
            enabled,
        })
        .collect()
}

/// Изменение экрана 02 «Последние изменения»: строка «время · заголовок»,
/// подпись и правый слот (кнопка либо зелёный текст).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Change02 {
    pub title: String,
    pub caption: String,
    pub right: String,
    pub right_ok: bool,
}

/// Данные экрана 02 «Сеанс» (ТЗ R10, P0-b). Живые: состояние, профиль,
/// link — из снимка; действия — через intent; uptime — из снимка либо
/// локальный тик; захват — `settings.get`; режим — `routing_mode` снимка;
/// узел — `state.get`/снимок; задержка — `health.get`; события — всегда
/// пусто (потока событий в контракте ядра нет). Фикстуры нет.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Screen02Data {
    pub state_text: String,
    pub uptime_text: String,
    pub profile_name: String,
    pub core_ok: bool,
    pub mode_text: String,
    pub capture: String,
    pub vpn_node: String,
    pub vpn_latency: String,
    pub events: Vec<Change02>,
    pub stop_enabled: bool,
    pub restart_enabled: bool,
}

/// Формат времени работы: менее минуты — «< 1 мин»; менее часа — «NN мин»;
/// иначе «NN ч NN мин» (двузначные часы и минуты).
pub fn uptime_text(secs: u64) -> String {
    if secs < 60 {
        "< 1 мин".to_string()
    } else if secs < 3600 {
        format!("{:02} мин", secs / 60)
    } else {
        format!("{:02} ч {:02} мин", secs / 3600, (secs % 3600) / 60)
    }
}

/// Uptime из снимка: `session.uptime_sec` либо `session.started_at` (секунды
/// от начала). В снимке `state.get` таких полей нет — `None`, и модель берёт
/// фикстуру с локальным тиком (ТЗ R10).
pub fn uptime_seconds(snapshot: &Value) -> Option<u64> {
    let object = snapshot["session"].as_object()?;
    if let Some(secs) = object.get("uptime_sec").and_then(Value::as_u64) {
        return Some(secs);
    }
    let started = object.get("started_at").and_then(Value::as_u64)?;
    let now = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .ok()?
        .as_secs();
    Some(now.saturating_sub(started))
}

/// Подпись активного узла: поиск в `catalog.nodes` по `active_node` (id →
/// имя узла; при пустом имени — id); не найден — «узел не выбран».
fn active_node_label(source: &Value) -> String {
    let active_id = source["active_node"].as_str().unwrap_or_default();
    source["catalog"]["nodes"]
        .as_array()
        .and_then(|nodes| {
            nodes
                .iter()
                .find(|node| node["id"].as_str() == Some(active_id))
        })
        .map(|node| {
            let name = node["name"].as_str().unwrap_or_default();
            if name.is_empty() {
                active_id.to_string()
            } else {
                name.to_string()
            }
        })
        .unwrap_or_else(|| "узел не выбран".to_string())
}

/// Экран 02 из реальных данных (ТЗ P0-b): снимок (или `None` — данных нет),
/// кэш `state.get` (узел), `settings.get` (захват), текст ожидающей операции
/// (None — нет), resolved-uptime секунд (None — «—»), `profiles.list` и
/// задержка из `health.get` (None — «—»). Состояние: link lost →
/// «Связь потеряна»; иначе ожидание; иначе состояние сеанса. Кнопки
/// «Остановить» и «Перезапустить» активны только при running без ожидания.
/// События всегда пусты — потока событий в контракте ядра нет.
pub fn screen_02(
    snapshot: Option<&Value>,
    state_get: Option<&Value>,
    settings_get: Option<&Value>,
    pending: Option<&str>,
    uptime_secs: Option<u64>,
    profiles_list: Option<&Value>,
    latency_ms: Option<u64>,
) -> Screen02Data {
    let core_ok = snapshot
        .map(|value| variant_key(&value["link"]) == "connected")
        .unwrap_or(false);
    let running = snapshot
        .map(|value| session_is_running(&value["session"]))
        .unwrap_or(false);
    let state_text = if !core_ok {
        "Связь потеряна".to_string()
    } else if let Some(text) = pending {
        text.to_string()
    } else {
        match snapshot
            .map(|value| variant_key(&value["session"]))
            .as_deref()
        {
            Some("running") => "Подключено".to_string(),
            Some("stopped") => "Остановлено".to_string(),
            Some("degraded") => "Остановлено с ошибкой".to_string(),
            Some("starting") => "Запуск…".to_string(),
            Some("stopping") => "Остановка…".to_string(),
            _ => "Нет данных".to_string(),
        }
    };
    // Узел: источник — кэш state.get (обёртка data необязательна), иначе
    // снимок; нет источника — «узел не выбран».
    let state = state_get.and_then(|v| v.get("data").or(Some(v)));
    let vpn_node = match state.or(snapshot) {
        Some(source) => active_node_label(source),
        None => "узел не выбран".to_string(),
    };
    Screen02Data {
        state_text,
        uptime_text: uptime_secs
            .map(uptime_text)
            .unwrap_or_else(|| "—".to_string()),
        // P6-fix D1: имя активного профиля — из снимка либо из `profiles.list`.
        profile_name: match (snapshot, profiles_list) {
            (Some(value), Some(profiles_list)) => active_profile_name(value, Some(profiles_list)),
            (Some(value), None) => value["profile"]["name"]
                .as_str()
                .unwrap_or_default()
                .to_string(),
            (None, _) => String::new(),
        },
        core_ok,
        mode_text: snapshot
            .map(|value| routing_mode_text(&value["routing_mode"]))
            .unwrap_or_else(|| "—".to_string()),
        capture: settings_get
            .and_then(|settings| settings["capture"].as_str())
            .filter(|capture| !capture.is_empty())
            .map(str::to_string)
            .unwrap_or_else(|| "—".to_string()),
        vpn_node,
        vpn_latency: latency_ms
            .map(|ms| format!("{ms} мс"))
            .unwrap_or_else(|| "—".to_string()),
        events: Vec::new(),
        stop_enabled: running && pending.is_none(),
        restart_enabled: running && pending.is_none(),
    }
}

/// Шаблон экрана 03 «Профили»: запись каталога и признаки активного
/// (по `profile.id` снимка) и локально выбранного пользователя.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Template03 {
    pub id: String,
    pub name: String,
    pub icon: String,
    pub description: String,
    pub explain: String,
    pub active: bool,
    pub selected: bool,
}

/// Свой профиль в полосе «Мои профили» экрана 03: имя и пометка
/// («· На главной» у закреплённого).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct OwnProfile03 {
    pub name: String,
    pub note: String,
}

/// Данные экрана 03 «Профили» (ТЗ R11): шаблоны — каталог
/// (`fixtures::profiles03`), активный — по `profile.id` снимка; «Мои
/// профили» — из `profiles.list` (не-builtin), без списка — фикстура.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Screen03Data {
    pub templates: Vec<Template03>,
    pub own: Vec<OwnProfile03>,
}

/// Свой профиль из фикстуры экрана 03 («Игры с друзьями», закреплён).
fn own_from_fixture() -> Vec<OwnProfile03> {
    crate::fixtures::profiles03()["own"]
        .as_array()
        .map(|own| {
            own.iter()
                .map(|profile| OwnProfile03 {
                    name: profile["name"].as_str().unwrap_or_default().to_string(),
                    note: if profile["pinned"].as_bool().unwrap_or(false) {
                        "· На главной".to_string()
                    } else {
                        String::new()
                    },
                })
                .collect()
        })
        .unwrap_or_default()
}

/// Свой профиль экрана 03: из `profiles.list` только не-builtin
/// (`builtin == false` или `custom == true`); списка нет — фикстура.
pub fn own_profiles_03(profiles_list: Option<&Value>) -> Vec<OwnProfile03> {
    match profiles_list {
        None => own_from_fixture(),
        Some(list) => list["profiles"]
            .as_array()
            .map(|profiles| {
                profiles
                    .iter()
                    .filter(|profile| {
                        profile["builtin"].as_bool() == Some(false)
                            || profile["custom"].as_bool() == Some(true)
                    })
                    .map(|profile| OwnProfile03 {
                        name: profile["name"].as_str().unwrap_or_default().to_string(),
                        note: if profile["pinned"].as_bool().unwrap_or(false) {
                            "· На главной".to_string()
                        } else {
                            String::new()
                        },
                    })
                    .collect()
            })
            .unwrap_or_default(),
    }
}

/// Экран 03 из снимка (активный шаблон по `profile.id`) и своих профилей;
/// `selected` — локальный выбор карточки (None — без выделения).
pub fn screen_03(
    snapshot: Option<&Value>,
    profiles_list: Option<&Value>,
    selected: Option<usize>,
) -> Screen03Data {
    let active_id = snapshot
        .map(|value| {
            value["profile"]["id"]
                .as_str()
                .unwrap_or_default()
                .to_string()
        })
        .unwrap_or_default();
    let templates = crate::fixtures::profiles03()["templates"]
        .as_array()
        .map(|templates| {
            templates
                .iter()
                .enumerate()
                .map(|(idx, template)| Template03 {
                    id: template["id"].as_str().unwrap_or_default().to_string(),
                    name: template["name"].as_str().unwrap_or_default().to_string(),
                    icon: template["icon"].as_str().unwrap_or_default().to_string(),
                    description: template["description"]
                        .as_str()
                        .unwrap_or_default()
                        .to_string(),
                    explain: template["explain"].as_str().unwrap_or_default().to_string(),
                    active: template["id"].as_str() == Some(active_id.as_str()),
                    selected: selected == Some(idx),
                })
                .collect()
        })
        .unwrap_or_default();
    Screen03Data {
        templates,
        own: own_profiles_03(profiles_list),
    }
}

/// Строка шторки «Сравнение профилей» (ТЗ R33): имя шаблона и краткое
/// описание для сравнения (поле `compare` каталога экрана 03).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CompareItem {
    pub name: String,
    pub description: String,
}

/// Шторка «Сравнение профилей» (ТЗ R33): открыта/закрыта и список из
/// каталога шаблонов экрана 03 (шесть встроенных профилей).
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct CompareDrawer {
    pub open: bool,
    pub items: Vec<CompareItem>,
}

/// Строки шторки из каталога шаблонов экрана 03 (`compare` — описания);
/// порядок как в фикстуре.
pub fn compare_items() -> Vec<CompareItem> {
    crate::fixtures::profiles03()["templates"]
        .as_array()
        .map(|templates| {
            templates
                .iter()
                .map(|template| CompareItem {
                    name: template["name"].as_str().unwrap_or_default().to_string(),
                    description: template["compare"].as_str().unwrap_or_default().to_string(),
                })
                .collect()
        })
        .unwrap_or_default()
}

/// Открыть шторку: список — из каталога (описания не дублируются в UI).
pub fn compare_open(drawer: &mut CompareDrawer) {
    drawer.open = true;
    drawer.items = compare_items();
}

/// Закрыть шторку («Закрыть» / Esc / клик по затемнённому фону).
pub fn compare_close(drawer: &mut CompareDrawer) {
    drawer.open = false;
}

/// Шторка в открытом состоянии (capture 37): список из каталога.
pub fn compare_drawer() -> CompareDrawer {
    let mut drawer = CompareDrawer::default();
    compare_open(&mut drawer);
    drawer
}

// ---- Шторка 29 «YouTube · почему через VPN?» (ТЗ R38) ----
// Локальная форма: выбор способа подключения и место сохранения правила;
// «Применить» шлёт `settings.patch` (правило сервиса в `routing_profiles`)
// только при изменении и разрешённом способе; временные правила «до конца
// сеанса» не предлагаются без подтверждённой поддержки ядром (A3).

/// Способы подключения в шторке 29 (порядок как в ТЗ).
pub const WHY_CONNECTIONS: [&str; 5] = [
    "Автоматически",
    "Напрямую",
    "Без VPN",
    "Только VPN",
    "Мост Telegram",
];

/// Ключи способов в правиле `routing_profiles` (форма правила — как в ядре:
/// name/domains/method).
pub const WHY_METHOD_KEYS: [&str; 5] = ["auto", "direct", "no_vpn", "vpn", "tgws"];

/// Место сохранения правила: копия профиля (всегда) и сеанс (A3 — только
/// при подтверждённой поддержке ядром).
pub const WHY_SAVE_COPY: &str = "В копии профиля";
pub const WHY_SAVE_SESSION: &str = "Только до конца сеанса";

/// Баннер устаревшей ревизии и тосты шторки 29.
pub const WHY_STALE_BANNER: &str = "Профиль изменён в другом окне";
pub const WHY_SAVED_TOAST: &str = "Правило сохранено";
pub const WHY_CHECKED_TOAST: &str = "Проверено";
pub const WHY_DENIED_TOAST: &str = "Способ не разрешён профилем";

/// Шторка 29 (ТЗ R38): открыта/закрыта, сервис и тексты из фикстуры,
/// локальная форма (`connection`/`save_mode` и сохранённые значения для
/// `dirty`), время последней проверки, отправка в полёте, баннер и
/// устаревшая ревизия.
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct WhyDrawer {
    pub open: bool,
    pub service_id: String,
    pub title: String,
    pub note: String,
    pub connection: usize,
    pub saved_connection: usize,
    pub save_mode: usize,
    pub saved_save_mode: usize,
    pub last_check: String,
    pub submitting: bool,
    pub banner: String,
    pub stale: bool,
    /// Ядро/профиль подтверждает временные правила (A3): иначе режим
    /// «Только до конца сеанса» недоступен.
    pub temp_rules: bool,
}

/// Доступные места сохранения правила: сеанс — только при подтверждении.
pub fn why_save_modes(temp_rules: bool) -> Vec<&'static str> {
    if temp_rules {
        vec![WHY_SAVE_COPY, WHY_SAVE_SESSION]
    } else {
        vec![WHY_SAVE_COPY]
    }
}

/// Открыть шторку: тексты и время проверки — из фикстуры экрана 01 в
/// состоянии «Для YouTube недоступен путь через DPI»; `display` — имя
/// сервиса для заголовка.
pub fn why_open(drawer: &mut WhyDrawer, fixture: &Value, service_id: &str, display: &str) {
    *drawer = WhyDrawer {
        open: true,
        service_id: service_id.to_string(),
        title: format!("{display} · почему через VPN?"),
        note: fixture["note"].as_str().unwrap_or_default().to_string(),
        last_check: fixture["last_check"]
            .as_str()
            .unwrap_or_default()
            .to_string(),
        temp_rules: fixture["temp_rules"].as_bool().unwrap_or(false),
        ..Default::default()
    };
}

/// Изменения формы относительно сохранённых значений.
pub fn why_dirty(drawer: &WhyDrawer) -> bool {
    drawer.connection != drawer.saved_connection || drawer.save_mode != drawer.saved_save_mode
}

/// Способ разрешён профилем (A4): «Только VPN» запрещает прямой путь и
/// прямую пробу, «Без VPN» запрещает VPN; остальные — без ограничений.
pub fn why_method_allowed(profile_id: &str, connection: usize) -> bool {
    match profile_id {
        "tolko-vpn" => matches!(connection, 0 | 3 | 4),
        "bez-vpn" => connection != 3,
        _ => true,
    }
}

/// Итог «Применить» шторки 29: без изменений — закрытие без отправки;
/// способ не разрешён — тост; иначе одна команда `settings.patch` с
/// правилом сервиса (черновик формы правила — name/domains/method).
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum WhyApply {
    NoChange,
    Denied,
    Send(Value),
}

/// Тело `settings.patch` шторки 29: правило сервиса в `routing_profiles`
/// активного профиля (форма правила — как в ядре; экран не собирает
/// полный lossless-словарь профилей — граница FIXTURE-экрана).
pub fn why_patch(profile_id: &str, drawer: &WhyDrawer) -> Value {
    json!({
        "routing_profiles": {
            profile_id: {
                "rules": [{
                    "name": drawer.service_id,
                    "domains": [format!("{}.example.com", drawer.service_id)],
                    "method": WHY_METHOD_KEYS[drawer.connection.min(WHY_METHOD_KEYS.len() - 1)],
                }]
            }
        }
    })
}

pub fn why_apply(drawer: &WhyDrawer, profile_id: &str) -> WhyApply {
    if !why_dirty(drawer) {
        return WhyApply::NoChange;
    }
    if !why_method_allowed(profile_id, drawer.connection) {
        return WhyApply::Denied;
    }
    WhyApply::Send(why_patch(profile_id, drawer))
}

/// Закрыть шторку: изменённый выбор отбрасывается (форма — сохранённая).
pub fn why_close(drawer: &mut WhyDrawer) {
    drawer.open = false;
    drawer.connection = drawer.saved_connection;
    drawer.save_mode = drawer.saved_save_mode;
    drawer.submitting = false;
    drawer.banner.clear();
    drawer.stale = false;
}

/// Ack `settings.patch` шторки 29: `Applied` — закрытие с тостом;
/// `StaleRevision` — баннер и перечитывание без слепого повтора; `Busy` —
/// кнопки остаются заблокированными; `Failed`/`Denied` — баннер с ошибкой.
pub fn why_ack(shared: &mut crate::pipe::Shared, outcome: &Outcome) {
    if !shared.why.open {
        return;
    }
    match outcome {
        Outcome::Applied { .. } => {
            why_close(&mut shared.why);
            shared.toast = WHY_SAVED_TOAST.to_string();
        }
        Outcome::StaleRevision { .. } => {
            shared.why.submitting = false;
            shared.why.stale = true;
            shared.why.banner = WHY_STALE_BANNER.to_string();
            shared
                .queue
                .push_back(crate::pipe::QueuedIntent::Query("settings.get".to_string()));
            shared
                .queue
                .push_back(crate::pipe::QueuedIntent::Query("state.get".to_string()));
        }
        Outcome::Busy => {}
        Outcome::Failed { message, .. } => {
            shared.why.submitting = false;
            shared.why.banner = format!("Ошибка: {message}");
        }
        Outcome::Denied { reason } => {
            shared.why.submitting = false;
            shared.why.banner = format!("Отклонено: {reason}");
        }
        Outcome::OutcomeUnknown { reconciled } => {
            shared.why.submitting = false;
            shared.why.banner = format!("Исход неизвестен, сеанс: {reconciled}");
        }
    }
}

/// «Прочитать заново» после устаревшей ревизии: баннер снят, перечитывание
/// настроек и состояния в очереди (без повтора команды).
pub fn why_reread(shared: &mut crate::pipe::Shared) {
    shared.why.stale = false;
    shared.why.banner.clear();
    shared
        .queue
        .push_back(crate::pipe::QueuedIntent::Query("settings.get".to_string()));
    shared
        .queue
        .push_back(crate::pipe::QueuedIntent::Query("state.get".to_string()));
}

// ---- Диалог 43 «Новое правило · предпросмотр» (ТЗ R43) ----
// Подтверждение правила ПЕРЕД копией профиля: встроенный шаблон неизменяем,
// ядро не перезаписывается вслепую — правило применяется только созданием
// копии профиля. «Создать копию» шлёт одну команду (profiles.apply копии);
// «Назад»/Esc возвращают в шторку 29 без отправки.

/// Имя копии профиля и тексты предпросмотра (ТЗ R43, эталон 43.png).
pub const RULE_PREVIEW_COPY_NAME: &str = "Повседневный · мой";
pub const RULE_PREVIEW_CURRENT: &str = "YouTube → обход DPI";
pub const RULE_PREVIEW_DONE_TOAST: &str = "Создана копия профиля «Повседневный · мой»";
pub const RULE_PREVIEW_STALE_BANNER: &str = "Профиль изменён в другом окне";

/// Предпросмотр правила: «Сейчас»/«После применения»/последствие и имя копии.
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct RulePreviewDialog {
    pub open: bool,
    pub current: String,
    pub after: String,
    pub if_vpn_down: String,
    pub copy_name: String,
    pub submitting: bool,
    pub banner: String,
}

/// Текст «После применения» и последствия для выбранного способа
/// (порядок — [`WHY_CONNECTIONS`]): «Только VPN» блокирует, «Без VPN»
/// оставляет прямым, «Автоматически» выбирает путь ядро.
pub fn rule_preview_texts(connection: usize) -> (String, String) {
    // Первая буква строчная, остальное как в [`WHY_CONNECTIONS`] («только VPN»).
    let label = WHY_CONNECTIONS[connection.min(WHY_CONNECTIONS.len() - 1)];
    let mut chars = label.chars();
    let label = match chars.next() {
        Some(first) => first.to_lowercase().to_string() + chars.as_str(),
        None => String::new(),
    };
    let after = format!("YouTube → {label}");
    let if_vpn_down = match connection {
        2 => "Подключение останется прямым".to_string(),
        3 => "Подключение будет заблокировано".to_string(),
        _ => "Ядро выберет доступный путь".to_string(),
    };
    (after, if_vpn_down)
}

/// Профиль — встроенный шаблон (каталог экрана 03): правило такого профиля
/// применяется только копией (встроенный шаблон неизменяем).
pub fn rule_preview_builtin(profile_id: &str) -> bool {
    let catalog = fixtures::profiles03();
    catalog["templates"]
        .as_array()
        .map(|templates| {
            templates
                .iter()
                .any(|template| template["id"].as_str().unwrap_or_default() == profile_id)
        })
        .unwrap_or(false)
}

/// Открыть предпросмотр: тексты «Сейчас»/«После применения»/последствие из
/// [`rule_preview_texts`], имя копии — [`RULE_PREVIEW_COPY_NAME`].
pub fn rule_preview_open(dialog: &mut RulePreviewDialog, connection: usize) {
    let (after, if_vpn_down) = rule_preview_texts(connection);
    *dialog = RulePreviewDialog {
        open: true,
        current: RULE_PREVIEW_CURRENT.to_string(),
        after,
        if_vpn_down,
        copy_name: RULE_PREVIEW_COPY_NAME.to_string(),
        ..Default::default()
    };
}

/// Закрыть предпросмотр без отправки (блокировка и баннер сброшены).
pub fn rule_preview_close(dialog: &mut RulePreviewDialog) {
    *dialog = RulePreviewDialog::default();
}

/// «Создать копию»: одна команда `ProfileCopy` с ревизией текущего снимка;
/// пока отправка в полёте — блокировка (повторный клик не шлёт второй запрос).
pub fn rule_preview_submit(
    dialog: &mut RulePreviewDialog,
    queue: &mut std::collections::VecDeque<crate::pipe::QueuedIntent>,
    copy_id: String,
    source_id: String,
    config_rev: u64,
) {
    if !dialog.open || dialog.submitting {
        return;
    }
    dialog.submitting = true;
    queue.push_back(crate::pipe::QueuedIntent::ProfileCopy {
        copy_id,
        source_id,
        expected_config_rev: config_rev,
    });
}

/// «Назад»/Esc: закрыть предпросмотр, вернуть в шторку 29 (выбор сохраняется),
/// ничего не отправлять.
pub fn rule_preview_back(dialog: &mut RulePreviewDialog) {
    rule_preview_close(dialog);
}

/// Итог «Создать копию»: `Applied` — закрыть шторку 29 и 43, тост с именем
/// копии; `StaleRevision` — баннер и перечитывание без слепого повтора;
/// `Busy` — кнопки остаются заблокированными; `Failed`/`Denied`/
/// `OutcomeUnknown` — баннер с итогом.
pub fn rule_preview_ack(shared: &mut crate::pipe::Shared, outcome: &Outcome) {
    if !shared.rule_preview.open {
        return;
    }
    match outcome {
        Outcome::Applied { .. } => {
            rule_preview_close(&mut shared.rule_preview);
            why_close(&mut shared.why);
            shared.why_close_at = Some(std::time::Instant::now());
            shared.toast = RULE_PREVIEW_DONE_TOAST.to_string();
        }
        Outcome::StaleRevision { .. } => {
            shared.rule_preview.submitting = false;
            shared.rule_preview.banner = RULE_PREVIEW_STALE_BANNER.to_string();
            shared.queue.push_back(crate::pipe::QueuedIntent::Query(
                "profiles.list".to_string(),
            ));
            shared
                .queue
                .push_back(crate::pipe::QueuedIntent::Query("state.get".to_string()));
        }
        Outcome::Busy => {}
        Outcome::Failed { message, .. } => {
            shared.rule_preview.submitting = false;
            shared.rule_preview.banner = format!("Ошибка: {message}");
        }
        Outcome::Denied { reason } => {
            shared.rule_preview.submitting = false;
            shared.rule_preview.banner = format!("Отклонено: {reason}");
        }
        Outcome::OutcomeUnknown { reconciled } => {
            shared.rule_preview.submitting = false;
            shared.rule_preview.banner = format!("Исход неизвестен, сеанс: {reconciled}");
        }
    }
}

// ---- Диалог 45 «Проверка резервной копии» (ТЗ R45) ----
// Модалка поверх экрана 16 «Перенос»: сначала проверить содержимое файла
// переноса (`transfer.analyze`, query), показать что будет применено, что
// отсутствует (сервер) и что не будет применено (неразрешённые ссылки),
// прежде чем восстанавливать (`transfer.restore`, команда). Файл копии и
// секреты не логируются и не показываются в UI.

/// Тост и баннер восстановления из копии (ТЗ R45).
pub const BACKUP_DONE_TOAST: &str = "Настройки из копии применены";
pub const BACKUP_STALE_BANNER: &str = "Профиль изменён в другом окне";
/// Каталог серверов-замен (FIXTURE 45): используется, когда кэш
/// `connection.nodes` пуст (чтение не ответило или узлов нет); при пустом
/// ответе кэша — «Пропустить сервер».
pub const BACKUP_SERVERS: [&str; 4] = ["Франкфурт", "Хельсинки", "Варшава", "Амстердам"];
/// Пояснение недоступного восстановления (низ модалки).
pub const BACKUP_RESTORE_UNAVAILABLE: &str = "Восстановление недоступно.";

/// Результат `transfer.analyze` (ТЗ R45): сколько профилей добавить/оставить,
/// заметка оформления, отсутствующий сервер, неразрешённые ссылки и флаг
/// восстановления. Формат ответа в контракте не описан (docs/core-gaps):
/// при неизвестном ответе — значения фикстуры 45.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct TransferReport {
    pub profiles_add: u64,
    pub profiles_unchanged: u64,
    pub appearance_note: String,
    pub missing_server: Option<String>,
    pub blocked_links: Vec<String>,
    pub can_restore: bool,
}

/// Состояние диалога 45: отчёт, замена сервера, отправка (Busy), баннер,
/// `import_id` для restore, чтение в полёте и пикер серверов.
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct BackupCheckDialog {
    pub open: bool,
    pub report: Option<TransferReport>,
    pub server_override: Option<String>,
    pub submitting: bool,
    pub banner: String,
    pub import_id: String,
    pub analyzing: bool,
    pub picker_open: bool,
}

/// Разбор ответа `transfer.analyze`: известные поля мапятся, отсутствующие —
/// из фикстуры 45; ответ без ключей отчёта (неизвестный формат) — целиком
/// фикстура.
pub fn backup_report_from(value: &Value) -> TransferReport {
    let fixture = crate::fixtures::screen_45();
    let known = value.get("profiles_add").is_some()
        || value.get("profiles_unchanged").is_some()
        || value.get("can_restore").is_some();
    if !known {
        return backup_report_from(&fixture);
    }
    let pick = |key: &str, default: &Value| -> Value {
        value.get(key).cloned().unwrap_or_else(|| default.clone())
    };
    TransferReport {
        profiles_add: pick("profiles_add", &fixture["profiles_add"])
            .as_u64()
            .unwrap_or(0),
        profiles_unchanged: pick("profiles_unchanged", &fixture["profiles_unchanged"])
            .as_u64()
            .unwrap_or(0),
        appearance_note: pick("appearance_note", &fixture["appearance_note"])
            .as_str()
            .unwrap_or_default()
            .to_string(),
        // Ключа нет — значение фикстуры; `null` — сервера нет/ссылок нет.
        missing_server: match value.get("missing_server") {
            None => fixture["missing_server"].as_str().map(str::to_string),
            Some(other) => other.as_str().map(str::to_string),
        },
        blocked_links: match value.get("blocked_links") {
            None => fixture["blocked_links"]
                .as_array()
                .map(|links| {
                    links
                        .iter()
                        .filter_map(Value::as_str)
                        .map(str::to_string)
                        .collect()
                })
                .unwrap_or_default(),
            Some(Value::Null) => Vec::new(),
            Some(links) => links
                .as_array()
                .map(|links| {
                    links
                        .iter()
                        .filter_map(Value::as_str)
                        .map(str::to_string)
                        .collect()
                })
                .unwrap_or_default(),
        },
        can_restore: pick("can_restore", &fixture["can_restore"])
            .as_bool()
            .unwrap_or(false),
    }
}

/// Подпись строки «Отсутствующий сервер»: без замены — «Нужно выбрать
/// замену», с заменой — «Заменён: <имя>».
pub fn backup_missing_caption(dialog: &BackupCheckDialog) -> String {
    match &dialog.server_override {
        Some(name) => format!("Заменён: {name}"),
        None => "Нужно выбрать замену".to_string(),
    }
}

/// Восстановление доступно: ядро разрешает и замена сервера выбрана (если
/// сервер отсутствовал).
pub fn backup_ready(dialog: &BackupCheckDialog) -> bool {
    let Some(report) = &dialog.report else {
        return false;
    };
    report.can_restore && (report.missing_server.is_none() || dialog.server_override.is_some())
}

/// Пояснение недоступного восстановления: при готовности — пусто; при
/// отсутствующем сервере — пусто (эталон 45.png без пояснения внизу,
/// недоступность передаёт отсутствие кнопки «Восстановить»); иначе —
/// общий текст.
pub fn backup_block_note(dialog: &BackupCheckDialog) -> String {
    if backup_ready(dialog) {
        return String::new();
    }
    let Some(report) = &dialog.report else {
        return BACKUP_RESTORE_UNAVAILABLE.to_string();
    };
    if report.missing_server.is_some() {
        return String::new();
    }
    BACKUP_RESTORE_UNAVAILABLE.to_string()
}

/// Список серверов-замен: кэш `connection.nodes` (имена узлов), иначе
/// фикстура 45; пустой кэш — пустой список (пикер показывает «Пропустить
/// сервер»).
pub fn backup_servers(shared: &crate::pipe::Shared) -> Vec<String> {
    if let Some(value) = shared.data.get("connection.nodes")
        && let Some(nodes) = value["nodes"].as_array()
    {
        return nodes
            .iter()
            .filter_map(|node| node["name"].as_str())
            .map(str::to_string)
            .collect();
    }
    BACKUP_SERVERS.iter().map(|name| name.to_string()).collect()
}

/// «Выбрать файл...» экрана 16: открыть диалог и поставить чтение
/// `transfer.analyze` в очередь (путь — соглашение фикстуры 45).
pub fn backup_open(shared: &mut crate::pipe::Shared) {
    shared.backup_check = BackupCheckDialog {
        open: true,
        analyzing: true,
        ..Default::default()
    };
    shared
        .queue
        .push_back(crate::pipe::QueuedIntent::TransferAnalyze {
            path: crate::fixtures::screen_45()["path"]
                .as_str()
                .unwrap_or_default()
                .to_string(),
        });
}

/// Ответ `transfer.analyze`: успех — отчёт в диалоге, чтение снято;
/// отказ/сбой — баннер с текстом ошибки, диалог остаётся открытым.
pub fn backup_analyze_result(
    shared: &mut crate::pipe::Shared,
    outcome: &ipc_bridge::protocol::QueryOutcome,
) {
    if !shared.backup_check.open {
        return;
    }
    shared.backup_check.analyzing = false;
    match outcome {
        ipc_bridge::protocol::QueryOutcome::Ok { value } => {
            shared.backup_check.report = Some(backup_report_from(value));
            // `import_id` для restore — из ответа analyze (соглашение UI,
            // docs/core-gaps); без поля остаётся пустым.
            if let Some(id) = value["import_id"].as_str() {
                shared.backup_check.import_id = id.to_string();
            }
            shared.backup_check.banner.clear();
        }
        ipc_bridge::protocol::QueryOutcome::Denied { reason } => {
            shared.backup_check.banner = format!("Отклонено: {reason}");
        }
        ipc_bridge::protocol::QueryOutcome::Failed { message, .. } => {
            shared.backup_check.banner = format!("Ошибка: {message}");
        }
    }
}

/// «Проверить заново»: повторить чтение `transfer.analyze` (цифры обновятся
/// ответом); пока чтение или отправка в полёте — бездействие.
pub fn backup_recheck(shared: &mut crate::pipe::Shared) {
    let dialog = &mut shared.backup_check;
    if !dialog.open || dialog.analyzing || dialog.submitting {
        return;
    }
    dialog.analyzing = true;
    dialog.banner.clear();
    shared
        .queue
        .push_back(crate::pipe::QueuedIntent::TransferAnalyze {
            path: crate::fixtures::screen_45()["path"]
                .as_str()
                .unwrap_or_default()
                .to_string(),
        });
}

/// «Отмена»/Esc/клик по фону: закрыть без отправки.
pub fn backup_cancel(shared: &mut crate::pipe::Shared) {
    shared.backup_check = BackupCheckDialog::default();
}

/// «Выбрать» (отсутствующий сервер): пикер списка серверов-замен.
pub fn backup_pick_server(shared: &mut crate::pipe::Shared) {
    if shared.backup_check.open {
        shared.backup_check.picker_open = true;
    }
}

/// Выбор сервера-замены: подпись «Заменён: <имя>», «Нужно выбрать замену»
/// убирается, восстановление включается; пикер закрыт.
pub fn backup_server_picked(shared: &mut crate::pipe::Shared, name: &str) {
    if shared.backup_check.open {
        shared.backup_check.server_override = Some(name.to_string());
        shared.backup_check.picker_open = false;
    }
}

/// Закрытие пикера без выбора («Пропустить сервер», Esc, клик по фону).
pub fn backup_picker_close(shared: &mut crate::pipe::Shared) {
    shared.backup_check.picker_open = false;
}

/// «Восстановить»: одна команда `TransferRestore` с `import_id` и ревизией
/// снимка; пока отправка в полёте — блокировка (повторный клик не шлёт
/// второй запрос).
pub fn backup_restore(shared: &mut crate::pipe::Shared) {
    let dialog = &mut shared.backup_check;
    if !dialog.open || dialog.submitting || !backup_ready(dialog) {
        return;
    }
    dialog.submitting = true;
    shared
        .queue
        .push_back(crate::pipe::QueuedIntent::TransferRestore {
            import_id: dialog.import_id.clone(),
            expected_config_rev: shared
                .snapshot
                .as_ref()
                .and_then(|value| value["config_rev"].as_u64())
                .unwrap_or(0),
        });
}

/// Итог «Восстановить»: `Applied` — закрыть диалог, тост и перечитывание
/// состояния; `StaleRevision` — баннер без слепого повтора; `Busy` — кнопки
/// заблокированы; `Failed`/`Denied`/`OutcomeUnknown` — баннер с итогом.
pub fn backup_ack(shared: &mut crate::pipe::Shared, outcome: &Outcome) {
    if !shared.backup_check.open {
        return;
    }
    match outcome {
        Outcome::Applied { .. } => {
            backup_cancel(shared);
            shared.toast = BACKUP_DONE_TOAST.to_string();
            shared
                .queue
                .push_back(crate::pipe::QueuedIntent::Query("state.get".to_string()));
        }
        Outcome::StaleRevision { .. } => {
            shared.backup_check.submitting = false;
            shared.backup_check.banner = BACKUP_STALE_BANNER.to_string();
        }
        Outcome::Busy => {}
        Outcome::Failed { message, .. } => {
            shared.backup_check.submitting = false;
            shared.backup_check.banner = format!("Ошибка: {message}");
        }
        Outcome::Denied { reason } => {
            shared.backup_check.submitting = false;
            shared.backup_check.banner = format!("Отклонено: {reason}");
        }
        Outcome::OutcomeUnknown { reconciled } => {
            shared.backup_check.submitting = false;
            shared.backup_check.banner = format!("Исход неизвестен, сеанс: {reconciled}");
        }
    }
}

// ---- Диалог 46 «Обновление ядра» (ТЗ R46) ----
// Модалка хода обновления ядра поверх затемнённого экрана 17 «Обновления».
// Прогресс — только по подтверждённым ответам ядра (`updater.status` /
// `jobs.get`): этап и процент показываются лишь когда общее число этапов
// известно (P8/A2); без ответа связь замораживается. Контракт стадий
// `updater.*` неполон (docs/core-gaps) — разбор ответа и тексты стадий
// FIXTURE (`fixtures::screen_46`).

/// Тост завершения обновления и подпись потери связи с ядром (ТЗ R46).
pub const UPDATE_DONE_TOAST: &str = "Ядро обновлено";
pub const UPDATE_LOST_CAPTION: &str = "Нет связи с ядром. Ожидаем ответ…";
/// Стадии обновления ядра (FIXTURE, порядок — ТЗ R46).
pub const UPDATE_STAGES: [&str; 5] = [
    "Проверка пакета",
    "Подготовка",
    "Создание резервной копии",
    "Установка",
    "Проверка запуска",
];
/// Подпись по стадии (FIXTURE); стадия 3 — эталон 46.png.
pub const UPDATE_HEADLINES: [&str; 5] = [
    "Пакет проверен.",
    "Готовим файлы ядра.",
    "Пакет проверен. Сохраняем предыдущую версию.",
    "Устанавливаем новую версию…",
    "Проверяем запуск ядра",
];
/// Подпись строки «Сеанс» (ТЗ R46).
pub const UPDATE_SESSION_NOTE: &str = "Возобновить после обновления";

/// Ход обновления: стадия (1-based), общее число стадий (None — неизвестно),
/// название стадии, подпись по стадии, заметка сеанса и процент (None —
/// не показывается: общий объём неизвестен или ответа ещё нет).
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct UpdateProgress {
    pub stage_index: u32,
    pub stage_total: Option<u32>,
    pub stage_title: String,
    pub headline: String,
    pub session_note: String,
    pub percent: Option<u8>,
}

/// Состояние диалога 46: окно открыто, операция активна (опрос идёт),
/// свёрнута (операция продолжается в фоне), ход и ошибка (Some — состояние
/// ошибки: «Повторить»/«Закрыть», «Свернуть» недоступна).
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct UpdateDialog {
    pub open: bool,
    pub active: bool,
    pub collapsed: bool,
    pub progress: UpdateProgress,
    pub error: Option<String>,
}

/// Ход из фикстуры 46 (стадия 3 из 5, «Создание резервной копии», 45%).
pub fn update_progress_fixture() -> UpdateProgress {
    update_progress_from(&crate::fixtures::screen_46())
}

/// Разбор ответа `updater.status`/`jobs.get`: известные поля мапятся, при
/// неизвестном ответе — фикстура 46. Процент показывается только когда
/// общее число этапов известно (P8/A2): при `stage_total: null` — None.
pub fn update_progress_from(value: &Value) -> UpdateProgress {
    let fixture = crate::fixtures::screen_46();
    // Известный ответ без `stage_total` — объём неизвестен (P8/A2): фикстура
    // не подставляется; неизвестный формат целиком — фикстура 46.
    let known = value.get("stage").is_some() || value.get("percent").is_some();
    let (stage, stage_total, fixture_percent) = if known {
        (
            value["stage"].as_u64().unwrap_or(1).clamp(1, 5) as u32,
            value
                .get("stage_total")
                .and_then(|total| total.as_u64())
                .map(|t| t as u32),
            None,
        )
    } else {
        (
            fixture["stage"].as_u64().unwrap_or(3) as u32,
            fixture["stage_total"].as_u64().map(|total| total as u32),
            fixture["percent"].as_u64().map(|pct| pct as u8),
        )
    };
    let percent = if stage_total.is_none() {
        None
    } else {
        match value.get("percent") {
            None => fixture_percent,
            Some(other) => other.as_u64().map(|pct| (pct as u8).min(100)),
        }
    };
    let index = (stage - 1) as usize;
    UpdateProgress {
        stage_index: stage,
        stage_total,
        stage_title: UPDATE_STAGES[index].to_string(),
        headline: UPDATE_HEADLINES[index].to_string(),
        session_note: UPDATE_SESSION_NOTE.to_string(),
        percent,
    }
}

/// «Установить» на экране 17: открыть модалку 46 и поставить опрос статуса
/// (первый запрос — на следующем тике таймера).
pub fn update_open(shared: &mut crate::pipe::Shared) {
    let progress = match shared.data.get("updater.status") {
        Some(value) => update_progress_from(&value),
        None => update_progress_fixture(),
    };
    shared.update = UpdateDialog {
        open: true,
        active: true,
        collapsed: false,
        progress,
        error: None,
    };
    shared.update_lost = false;
    shared.update_poll_at = Some(std::time::Instant::now());
}

/// «Свернуть»: скрыть окно, операция продолжается в фоне; ничего не
/// отправляется (отмены у операции нет). Во время ошибки — бездействие.
pub fn update_collapse(shared: &mut crate::pipe::Shared) {
    if shared.update.error.is_some() {
        return;
    }
    shared.update.open = false;
    shared.update.collapsed = true;
}

/// «Показать» на экране 17: снова открыть модалку хода обновления.
pub fn update_show(shared: &mut crate::pipe::Shared) {
    shared.update.collapsed = false;
    shared.update.open = true;
}

/// Строка-баннер экрана 17: операция активна и модалка свёрнута —
/// «Обновление ядра идёт: этап 3 из 5» (при неизвестном объёме — название
/// стадии); иначе пусто.
pub fn update_banner(dialog: &UpdateDialog) -> String {
    if !dialog.active || dialog.open {
        return String::new();
    }
    match dialog.progress.stage_total {
        Some(total) => format!(
            "Обновление ядра идёт: этап {} из {total}",
            dialog.progress.stage_index
        ),
        None => format!("Обновление ядра идёт: {}", dialog.progress.stage_title),
    }
}

/// Ответ `updater.status`/`jobs.get`: `done` — закрыть модалку, тост и
/// перечитывание версии ядра; ошибка ядра — состояние ошибки; иначе —
/// новый ход. Отказ/сбой связи — заморозка подписи (`update_lost`).
pub fn update_status_result(
    shared: &mut crate::pipe::Shared,
    outcome: &ipc_bridge::protocol::QueryOutcome,
) {
    if !shared.update.active {
        return;
    }
    match outcome {
        ipc_bridge::protocol::QueryOutcome::Ok { value } => {
            shared.update_lost = false;
            match value["state"].as_str() {
                Some("done") => {
                    shared.update.active = false;
                    shared.update.open = false;
                    shared.update.collapsed = false;
                    shared.toast = UPDATE_DONE_TOAST.to_string();
                    shared
                        .queue
                        .push_back(crate::pipe::QueuedIntent::Query("core.hello".to_string()));
                }
                Some("failed") | Some("error") => {
                    shared.update.active = false;
                    shared.update.error = Some(
                        value["error"]
                            .as_str()
                            .or_else(|| value["message"].as_str())
                            .unwrap_or("Ядро сообщило об ошибке обновления")
                            .to_string(),
                    );
                    shared.update.open = true;
                    shared.update.collapsed = false;
                }
                _ => shared.update.progress = update_progress_from(value),
            }
        }
        ipc_bridge::protocol::QueryOutcome::Denied { reason } => {
            shared.update.active = false;
            shared.update.error = Some(format!("Отклонено: {reason}"));
            shared.update.open = true;
            shared.update.collapsed = false;
        }
        // Сбой запроса — связь: полоса и подпись замораживаются, ход прежний.
        ipc_bridge::protocol::QueryOutcome::Failed { .. } => {
            shared.update_lost = true;
        }
    }
}

/// «Повторить» в состоянии ошибки: операция начинается заново, опрос
/// статуса — на следующем тике таймера.
pub fn update_retry(shared: &mut crate::pipe::Shared) {
    shared.update.error = None;
    shared.update.active = true;
    shared.update.open = true;
    shared.update.collapsed = false;
    shared.update.progress = update_progress_fixture();
    shared.update_lost = false;
    shared.update_poll_at = Some(std::time::Instant::now());
}

/// «Закрыть» в состоянии ошибки: операция завершена ошибкой, окно скрыто.
pub fn update_close_error(shared: &mut crate::pipe::Shared) {
    shared.update.open = false;
    shared.update.active = false;
    shared.update.collapsed = false;
}

// ---- Диалог 47 «Добавить сайт» (ТЗ R47) ----
// Модалка поверх затемнённого экрана 05 «Сервисы»: поля «Название»/«Домен»/
// «Путь», тумблер «Закрепить на схеме». Валидация до записи (A4/A6): домен
// нормализуется (нижний регистр, схема/путь/порт/www срезаны), формат —
// метка+точка; конфликт — домен уже в правилах экрана 05 с другим способом
// (прецедент R34): primary становится «Перейти к правилу», дубль не
// создаётся. «Проверить правило» открывает вложенный предпросмотр
// («Сейчас»/«После» + «Применить»); «Применить» шлёт одну команду
// `settings.patch` с правилом (форма R38).

/// Тост добавления правила и баннер устаревшей ревизии (ТЗ R47).
pub const ADD_SITE_DONE_TOAST: &str = "Правило добавлено";
pub const ADD_SITE_STALE_BANNER: &str = "Профиль изменён в другом окне";
/// Максимальная длина названия (ТЗ R47).
pub const ADD_SITE_NAME_MAX: usize = 60;
pub const ADD_SITE_NAME_ERROR: &str = "Укажите название";
pub const ADD_SITE_DOMAIN_ERROR: &str = "Проверьте домен: например, example.org";

/// Состояние диалога 47: форма (название/домен/путь/закрепить), вложенный
/// предпросмотр, отправка (Busy) и баннер итога.
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct AddSiteDialog {
    pub open: bool,
    pub name: String,
    pub domain: String,
    /// Индекс способа в [`WHY_CONNECTIONS`].
    pub path: usize,
    pub pin: bool,
    /// Вложенный предпросмотр после «Проверить правило».
    pub preview: bool,
    pub submitting: bool,
    pub banner: String,
}

/// Нормализация домена: [`normalize_domain`] (trim, регистр, схема, путь,
/// точки по краям) плюс порт (`:443`) и ведущее `www.`.
pub fn add_site_normalize(raw: &str) -> String {
    let base = normalize_domain(raw);
    let host = base.split(':').next().unwrap_or_default();
    host.strip_prefix("www.").unwrap_or(host).to_string()
}

/// Ошибка названия: пустое после trim или длиннее [`ADD_SITE_NAME_MAX`].
pub fn add_site_name_error(dialog: &AddSiteDialog) -> Option<String> {
    let name = dialog.name.trim();
    if name.is_empty() || name.chars().count() > ADD_SITE_NAME_MAX {
        Some(ADD_SITE_NAME_ERROR.to_string())
    } else {
        None
    }
}

/// Ошибка домена: формат метки+точка ([`domain_valid`]); кириллица и
/// пробелы не проходят, punycode (`xn--`) — проходит.
pub fn add_site_domain_error(dialog: &AddSiteDialog) -> Option<String> {
    if domain_valid(&add_site_normalize(&dialog.domain)) {
        None
    } else {
        Some(ADD_SITE_DOMAIN_ERROR.to_string())
    }
}

/// Конфликт: домен (или поддомен, [`domain_match`]) уже в правилах экрана
/// 05 с способом, отличным от выбранного; возвращает название и способ
/// существующего правила. Тот же способ — не конфликт (эталон 47.png:
/// «Проверить правило»).
pub fn add_site_conflict(
    rows: &[ServiceRow],
    domain: &str,
    path: usize,
) -> Option<(String, String)> {
    let method = WHY_CONNECTIONS.get(path).copied().unwrap_or_default();
    rows.iter().enumerate().find_map(|(index, row)| {
        let address = screen_05_address(rows, index);
        (!address.is_empty() && domain_match(&address, domain) && row.action() != method)
            .then(|| (row.title.clone(), row.action().to_string()))
    })
}

/// Текст предупреждения конфликта: имя и способ существующего правила.
pub fn add_site_conflict_text(title: &str, method: &str) -> String {
    format!("Для этого сайта уже есть правило «{title}» со способом «{method}».")
}

/// Форма валидна: название и домен проходят проверку.
pub fn add_site_valid(dialog: &AddSiteDialog) -> bool {
    add_site_name_error(dialog).is_none() && add_site_domain_error(dialog).is_none()
}

/// «Проверить правило» доступно: форма валидна и конфликта нет.
pub fn add_site_can_check(dialog: &AddSiteDialog, rows: &[ServiceRow]) -> bool {
    add_site_valid(dialog)
        && add_site_conflict(rows, &add_site_normalize(&dialog.domain), dialog.path).is_none()
}

/// «+ Добавить сайт» на экране 05: открыть модалку значениями эталона
/// (47.png): название «Рабочий портал», домен portal.example.org, путь
/// «Только VPN», закрепление ВКЛ.
pub fn add_site_open(dialog: &mut AddSiteDialog) {
    let fixture = crate::fixtures::screen_47();
    *dialog = AddSiteDialog {
        open: true,
        name: fixture["name"].as_str().unwrap_or_default().to_string(),
        domain: fixture["domain"].as_str().unwrap_or_default().to_string(),
        path: fixture["path"].as_u64().unwrap_or(3) as usize,
        pin: fixture["pin"].as_bool().unwrap_or(true),
        ..Default::default()
    };
}

/// Строки вложенного предпросмотра: «Сейчас» — домен без правила (путь
/// выбирает ядро), «После» — название и выбранный способ.
pub fn add_site_preview_lines(dialog: &AddSiteDialog) -> (String, String) {
    let domain = add_site_normalize(&dialog.domain);
    let path = WHY_CONNECTIONS
        .get(dialog.path)
        .copied()
        .unwrap_or_default();
    (
        format!("{domain} → автоматически"),
        format!("{} → {path}", dialog.name.trim()),
    )
}

/// Тело `settings.patch`: правило сайта в `routing_profiles` активного
/// профиля (форма как в R38: name/domains/method).
pub fn add_site_patch(dialog: &AddSiteDialog, profile_id: &str) -> Value {
    json!({
        "routing_profiles": {
            profile_id: {
                "rules": [{
                    "name": dialog.name.trim(),
                    "domains": [add_site_normalize(&dialog.domain)],
                    "method": WHY_METHOD_KEYS[dialog.path.min(WHY_METHOD_KEYS.len() - 1)],
                }]
            }
        }
    })
}

/// «Применить» в предпросмотре: одна команда `AddSiteRule`; пока отправка
/// в полёте — блокировка (повторный клик не шлёт второй запрос).
pub fn add_site_submit(shared: &mut crate::pipe::Shared, patch: Value) {
    if !shared.add_site.open || shared.add_site.submitting || !shared.add_site.preview {
        return;
    }
    shared.add_site.submitting = true;
    shared
        .queue
        .push_back(crate::pipe::QueuedIntent::AddSiteRule { patch });
}

/// «Отмена»/Esc/фон: закрыть модалку без изменений (форма сбрасывается).
pub fn add_site_cancel(dialog: &mut AddSiteDialog) {
    *dialog = AddSiteDialog::default();
}

/// Esc в предпросмотре: назад к форме без отправки.
pub fn add_site_preview_back(dialog: &mut AddSiteDialog) {
    dialog.preview = false;
}

/// Итог `AddSiteRule`: `Applied` — закрыть модалку, выделить строку с
/// названием в списке экрана 05, тост; `StaleRevision` — баннер и
/// перечитывание без слепого повтора; `Busy` — кнопки остаются
/// заблокированными; `Failed`/`Denied`/`OutcomeUnknown` — баннер с итогом.
pub fn add_site_ack(shared: &mut crate::pipe::Shared, outcome: &Outcome) {
    if !shared.add_site.open {
        return;
    }
    match outcome {
        Outcome::Applied { .. } => {
            let name = shared.add_site.name.trim().to_string();
            shared.add_site = AddSiteDialog::default();
            if let Some(index) = shared
                .screen05_rows
                .iter()
                .position(|row| row.title == name)
            {
                shared.screen05_selected = index;
            }
            shared.toast = ADD_SITE_DONE_TOAST.to_string();
        }
        Outcome::StaleRevision { .. } => {
            shared.add_site.submitting = false;
            shared.add_site.banner = ADD_SITE_STALE_BANNER.to_string();
            shared
                .queue
                .push_back(crate::pipe::QueuedIntent::Query("settings.get".to_string()));
            shared
                .queue
                .push_back(crate::pipe::QueuedIntent::Query("state.get".to_string()));
        }
        Outcome::Busy => {}
        Outcome::Failed { message, .. } => {
            shared.add_site.submitting = false;
            shared.add_site.banner = format!("Ошибка: {message}");
        }
        Outcome::Denied { reason } => {
            shared.add_site.submitting = false;
            shared.add_site.banner = format!("Отклонено: {reason}");
        }
        Outcome::OutcomeUnknown { reconciled } => {
            shared.add_site.submitting = false;
            shared.add_site.banner = format!("Исход неизвестен, сеанс: {reconciled}");
        }
    }
}

// ---- Экран 32 «Добавить сервер» (ТЗ R49, P0-h) ----
// Модалка поверх экрана 06 «Серверы VPN»: источник, адрес (маскированный
// ввод), название; валидация по «Проверить». «Проверить» с валидным
// адресом шлёт `connection.import.preview` (предпросмотр ядро не меняет),
// «Добавить» — `connection.import.commit` по digest предпросмотра. Адрес
// и прочие секреты никогда не логируются и не попадают в тосты
// ([`mask_or_none`]).

/// Каталог поля «Источник» (ТЗ R49).
pub const SCREEN32_SOURCES: [&str; 3] = ["Ссылка или подписка", "Подписка", "Файл конфигурации"];

/// Схемы, допускаемые источником «Ссылка или подписка».
pub const SCREEN32_LINK_SCHEMES: [&str; 5] =
    ["vless://", "vmess://", "trojan://", "ss://", "https://"];

/// Ошибки валидации адреса (ТЗ R49).
pub const SCREEN32_ADDRESS_EMPTY: &str = "Укажите ссылку или подписку";
pub const SCREEN32_LINK_UNSUPPORTED: &str = "Неподдерживаемая ссылка";
pub const SCREEN32_SUBSCRIPTION_HTTPS: &str = "Ссылка подписки должна начинаться с https://";

/// Префикс сводки предпросмотра, когда источник — подписка (ТЗ §3.3).
pub const SCREEN32_SUBSCRIPTION_NOTE_PREFIX: &str = "Подписка: ";

/// Состояние модалки 32: источник, адрес (секрет — в журнал и тосты не
/// попадает), название, ошибка валидации, фокус (0 — нет, 1 — адрес,
/// 2 — название), раскрытый список «Источник», ход проверки/импорта
/// («Проверить»/«Добавить» блокируются) и предпросмотр из кэша чтений.
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct Screen32Data {
    pub open: bool,
    pub source: String,
    pub address: String,
    pub name: String,
    pub error: String,
    pub focus: usize,
    pub list_open: bool,
    /// Запрошен предпросмотр (`connection.import.preview` в полёте).
    pub checking: bool,
    /// Отправлен commit (`connection.import.commit` в полёте).
    pub committing: bool,
    /// Ответ предпросмотра (None — предпросмотра нет).
    pub preview: Option<ImportPreviewView>,
    /// Текст, для которого снят предпросмотр (сверка с полем адреса).
    pub preview_input: String,
    /// Хост и имя для переименования подписки после успешного commit
    /// (ТЗ §3.3): None — commit не подписки; Some — до закрытия диалога
    /// шлётся `subscriptions.list`, затем `subscriptions.patch {name}`.
    pub rename: Option<SubscriptionRename>,
}

/// Переименование подписки после commit (ТЗ §3.3): `host` — хост адреса
/// (по нему ищется запись `subscriptions.list`), `name` — значение поля
/// «Название» (пустое — переименование не нужно, диалог закрывается).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SubscriptionRename {
    pub host: String,
    pub name: String,
}

/// «+ Добавить» на экране 06: открыть модалку без демо-данных — поля
/// пустые, предпросмотра нет (эталонные значения для capture ставит сам
/// capture).
pub fn screen32_open(data: &mut Screen32Data) {
    *data = Screen32Data {
        open: true,
        source: SCREEN32_SOURCES[0].to_string(),
        ..Default::default()
    };
}

/// Закрыть без изменений (Esc/«Отмена»/клик по фону): форма сбрасывается.
pub fn screen32_close(data: &mut Screen32Data) {
    *data = Screen32Data::default();
}

/// Раскрыть/свернуть список «Источник» под полем (без вложенной модалки).
pub fn screen32_toggle_list(data: &mut Screen32Data) {
    data.list_open = !data.list_open;
}

/// Смена источника: ошибка сбрасывается (прошлая проверка не относится
/// к новому источнику), список закрывается; предпросмотр и ход проверки/
/// импорта сбрасываются (предыдущий относится к другому вводу).
pub fn screen32_set_source(data: &mut Screen32Data, source: &str) {
    if !SCREEN32_SOURCES.contains(&source) {
        return;
    }
    data.source = source.to_string();
    data.error = String::new();
    data.list_open = false;
    data.preview = None;
    data.preview_input = String::new();
    data.checking = false;
    data.committing = false;
    data.rename = None;
}

/// Правка адреса: фокус на адресе, ошибка сбрасывается (до следующего
/// «Проверить»); предпросмотр и ход проверки/импорта сбрасываются.
/// Название в импорт не передаётся — [`screen32_set_name`] предпросмотр
/// не сбрасывает.
pub fn screen32_set_address(data: &mut Screen32Data, value: &str) {
    data.address = value.to_string();
    data.focus = 1;
    data.error = String::new();
    data.preview = None;
    data.preview_input = String::new();
    data.checking = false;
    data.committing = false;
    data.rename = None;
}

/// Правка названия: фокус на названии.
pub fn screen32_set_name(data: &mut Screen32Data, value: &str) {
    data.name = value.to_string();
    data.focus = 2;
}

/// Ошибка адреса по источнику: пусто — пусто; пустой адрес —
/// [`SCREEN32_ADDRESS_EMPTY`]; «Подписка» — только https://; «Ссылка или
/// подписка» — схемы [`SCREEN32_LINK_SCHEMES`]; «Файл конфигурации» —
/// проверка схемы не предусмотрена ТЗ.
pub fn screen32_address_error(data: &Screen32Data) -> Option<String> {
    let address = data.address.trim();
    if address.is_empty() {
        return Some(SCREEN32_ADDRESS_EMPTY.to_string());
    }
    match data.source.as_str() {
        "Подписка" => {
            (!address.starts_with("https://")).then_some(SCREEN32_SUBSCRIPTION_HTTPS.to_string())
        }
        "Ссылка или подписка" => (!SCREEN32_LINK_SCHEMES
            .iter()
            .any(|scheme| address.starts_with(scheme)))
        .then_some(SCREEN32_LINK_UNSUPPORTED.to_string()),
        _ => None,
    }
}

/// «Проверить»: невалидный адрес — Err (текст под полем); иначе Ok —
/// текст для `connection.import.preview` (адрес без краёвых пробелов).
/// «Подписка» и «Ссылка или подписка» с http(s)-адресом уходят в
/// предпросмотр как есть — ядро само распознаёт подписку (ТЗ §3.3).
/// Пустой ввод ловит [`screen32_address_error`].
pub fn screen32_check_request(data: &Screen32Data) -> Result<String, String> {
    if let Some(error) = screen32_address_error(data) {
        return Err(error);
    }
    Ok(data.address.trim().to_string())
}

/// «Проверить» с валидным адресом: предпросмотр запрошен (кнопки
/// блокируются), прежний предпросмотр снят.
pub fn screen32_begin_check(data: &mut Screen32Data) {
    data.checking = true;
    data.committing = false;
    data.preview = None;
    data.preview_input = String::new();
}

/// Разбор ответа предпросмотра из кэша чтений: только пока идёт проверка
/// (`checking`); ошибка кэша важнее значения (кэш хранит одно из двух).
/// Ответ уходит в [`ImportPreviewView`], проверка снята.
pub fn screen32_sync(data: &mut Screen32Data, cache: &UiData) {
    if !data.checking {
        return;
    }
    let reply = match cache.error("connection.import.preview") {
        Some(error) => Some(serde_json::json!({ "error": error })),
        None => cache.get("connection.import.preview"),
    };
    let Some(reply) = reply else {
        return;
    };
    data.preview = Some(import_preview_view(&reply));
    data.preview_input = data.address.trim().to_string();
    data.checking = false;
}

/// «Добавить»: предпросмотр разрешает commit (нет конфликтов и
/// невалидных, есть новые) и commit не в полёте — иначе None. Пустой
/// digest (ядро не ответило) — тоже None.
pub fn screen32_commit_request(data: &Screen32Data) -> Option<(String, String)> {
    if data.committing {
        return None;
    }
    let view = data.preview.as_ref()?;
    if !import_commit_enabled(view) || view.digest.is_empty() {
        return None;
    }
    Some((data.preview_input.clone(), view.digest.clone()))
}

/// «Добавить» нажата: commit в полёте (кнопка блокируется до ответа).
pub fn screen32_begin_commit(data: &mut Screen32Data) {
    data.committing = true;
}

/// Успешный commit: модалка закрывается — состояние сбрасывается
/// полностью.
pub fn screen32_after_commit_ok() -> Screen32Data {
    Screen32Data::default()
}

/// Ошибка commit: диалог и предпросмотр остаются — снят только флаг
/// полёта (кнопку можно нажать снова).
pub fn screen32_after_commit_err(data: &mut Screen32Data) {
    data.committing = false;
}

/// Строки предпросмотра: «{name} · {protocol} · {action}» (пустые поля
/// пропускаются); пусто, если предпросмотра нет или он не успешен.
pub fn screen32_preview_entries(data: &Screen32Data) -> Vec<String> {
    let Some(view) = data.preview.as_ref().filter(|view| view.ok) else {
        return Vec::new();
    };
    view.entries
        .iter()
        .map(|entry| {
            [
                entry.name.as_str(),
                entry.protocol.as_str(),
                entry.action.as_str(),
            ]
            .iter()
            .filter(|field| !field.trim().is_empty())
            .copied()
            .collect::<Vec<_>>()
            .join(" · ")
        })
        .collect()
}

/// Сводка предпросмотра: пусто, если предпросмотра нет; иначе
/// [`import_preview_note`] (счётчики либо текст ошибки ядра); для
/// источника-подписки текст дополняется префиксом
/// [`SCREEN32_SUBSCRIPTION_NOTE_PREFIX`] (ТЗ §3.3).
pub fn screen32_preview_note(data: &Screen32Data) -> String {
    let note = data
        .preview
        .as_ref()
        .map(import_preview_note)
        .unwrap_or_default();
    if note.is_empty() || !screen32_is_subscription_source(data) {
        return note;
    }
    format!("{SCREEN32_SUBSCRIPTION_NOTE_PREFIX}{note}")
}

/// Источник — подписка (ТЗ §3.3): «Подписка» либо «Ссылка или подписка»
/// с адресом на `http://`/`https://` (ядро само распознаёт подписку по
/// схеме). Адрес берётся из [`Screen32Data::preview_input`] — текста,
/// для которого снят предпросмотр (пустой — не подписка).
pub fn screen32_is_subscription_source(data: &Screen32Data) -> bool {
    match data.source.as_str() {
        "Подписка" => true,
        "Ссылка или подписка" => {
            let address = data.preview_input.trim();
            address.starts_with("http://") || address.starts_with("https://")
        }
        _ => false,
    }
}

/// Хост из адреса подписки (ТЗ §3.3): простой парсер — после «://» до
/// первого «/», «:» или «?»; без схемы или пустой хост — None.
pub fn subscription_host(address: &str) -> Option<String> {
    let rest = address.trim().split_once("://")?.1;
    let host: String = rest
        .chars()
        .take_while(|ch| *ch != '/' && *ch != ':' && *ch != '?')
        .collect();
    if host.is_empty() { None } else { Some(host) }
}

/// «Добавить» для подписки (ТЗ §3.3): хост из адреса предпросмотра для
/// поиска записи `subscriptions.list` после commit и имя из поля
/// «Название» (имя может быть пустым — тогда переименование не шлётся).
/// Не подписка или хост не разобрался — None (диалог закрывается как
/// раньше).
pub fn screen32_rename_request(data: &Screen32Data) -> Option<SubscriptionRename> {
    if !screen32_is_subscription_source(data) {
        return None;
    }
    let host = subscription_host(&data.preview_input)?;
    Some(SubscriptionRename {
        host,
        name: data.name.trim().to_string(),
    })
}

/// Запись `subscriptions.list` с этим хостом и максимальным `added_at`
/// (ТЗ §3.3); нет записей/совпадений — None.
pub fn subscription_pick_by_host(reply: &Value, host: &str) -> Option<String> {
    reply["subscriptions"]
        .as_array()?
        .iter()
        .filter(|entry| entry["host"].as_str() == Some(host))
        .max_by_key(|entry| entry["added_at"].as_u64().unwrap_or(0))
        .and_then(|entry| entry["id"].as_str())
        .map(str::to_string)
}

/// Шаг переименования после commit (ТЗ §3.3): ответ
/// `subscriptions.list` — запись с хостом найдена и имя непустое —
/// Some(id) для `subscriptions.patch`; иначе None (диалог закрывается).
pub fn screen32_rename_step(reply: Option<&Value>, rename: &SubscriptionRename) -> Option<String> {
    if rename.name.is_empty() {
        return None;
    }
    let reply = reply?;
    subscription_pick_by_host(reply, &rename.host)
}

/// Предупреждения предпросмотра: пусто, если предпросмотра нет или он не
/// успешен.
pub fn screen32_preview_warnings(data: &Screen32Data) -> Vec<String> {
    data.preview
        .as_ref()
        .filter(|view| view.ok)
        .map(|view| view.warnings.clone())
        .unwrap_or_default()
}

/// Маскирование секрета для строк (журнал/тосты): пустое — пусто,
/// непустое — точки; само значение в результат не попадает никогда.
/// В живом коде не вызывается (адрес не логируется нигде) — защита и
/// источник тестов, как `SCREEN_IDS` в фикстурах.
#[allow(dead_code)]
pub fn mask_or_none(value: &str) -> String {
    if value.trim().is_empty() {
        String::new()
    } else {
        "••••".to_string()
    }
}

// ---- Импорт ссылок (ТЗ P0-g, P0-h) ----
// Предпросмотр и commit импорта ссылок (`connection.import.preview` /
// `connection.import.commit`): ядро отдаёт отчёт — записи, счётчики,
// предупреждения и digest; предпросмотр ядро не меняет. `input` содержит
// приватные ссылки: в журнал и тосты не попадает, текст ошибки берётся
// только из ответа ядра. Вид подключён к диалогу 32 (ТЗ P0-h).

/// Текст ошибки, когда ядро не ответило (нет `entries` и нет текста
/// ошибки в ответе).
pub const IMPORT_NO_REPLY: &str = "Ядро не ответило";

/// Одна запись предпросмотра импорта (контракт: `id`, `name`, `protocol`,
/// `action`).
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct ImportEntryView {
    pub id: String,
    pub name: String,
    pub protocol: String,
    pub action: String,
}

/// Предпросмотр импорта ссылок: `ok=false` — ошибка (`error` — текст из
/// ответа ядра); иначе записи, счётчики, предупреждения и `digest` — как
/// пришли в ответе.
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct ImportPreviewView {
    pub ok: bool,
    pub entries: Vec<ImportEntryView>,
    pub added: u32,
    pub unchanged: u32,
    pub conflict: u32,
    pub invalid: u32,
    pub warnings: Vec<String>,
    pub digest: String,
    pub error: Option<String>,
}

/// Разбор ответа `connection.import.preview`: поля лежат прямо в ответе
/// или в `reply["data"]` — учитываются оба варианта. `entries` нет или
/// это не массив — ошибка: текст из ответа (`error`/`message`) либо
/// [`IMPORT_NO_REPLY`]; `input` в текст ошибки не подставляется.
pub fn import_preview_view(reply: &Value) -> ImportPreviewView {
    let source = reply
        .get("data")
        .filter(|data| data.is_object())
        .unwrap_or(reply);
    let Some(entries) = source.get("entries").and_then(Value::as_array) else {
        return ImportPreviewView {
            ok: false,
            error: Some(import_error_text(reply)),
            ..Default::default()
        };
    };
    let count = |key: &str| source[key].as_u64().unwrap_or(0) as u32;
    ImportPreviewView {
        ok: true,
        entries: entries.iter().map(import_entry_view).collect(),
        added: count("added"),
        unchanged: count("unchanged"),
        conflict: count("conflict"),
        invalid: count("invalid"),
        warnings: source["warnings"]
            .as_array()
            .map(|warnings| {
                warnings
                    .iter()
                    .filter_map(Value::as_str)
                    .filter(|text| !text.trim().is_empty())
                    .map(str::to_string)
                    .collect()
            })
            .unwrap_or_default(),
        digest: source["digest"].as_str().unwrap_or_default().to_string(),
        error: None,
    }
}

/// Запись предпросмотра: строки как пришли (нет поля — пустая строка).
fn import_entry_view(entry: &Value) -> ImportEntryView {
    let pick = |key: &str| {
        entry
            .get(key)
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_string()
    };
    ImportEntryView {
        id: pick("id"),
        name: pick("name"),
        protocol: pick("protocol"),
        action: pick("action"),
    }
}

/// Текст ошибки предпросмотра: `error` или `message` ответа (в том числе
/// внутри `data`), иначе [`IMPORT_NO_REPLY`].
fn import_error_text(reply: &Value) -> String {
    let sources = [reply, reply.get("data").unwrap_or(reply)];
    for source in sources {
        for key in ["error", "message"] {
            if let Some(text) = source
                .get(key)
                .and_then(Value::as_str)
                .filter(|text| !text.trim().is_empty())
            {
                return text.to_string();
            }
        }
    }
    IMPORT_NO_REPLY.to_string()
}

/// Сводка предпросмотра для показа: при `ok=false` — текст ошибки, иначе
/// счётчики «Новых/уже есть/конфликтов/невалидных».
pub fn import_preview_note(view: &ImportPreviewView) -> String {
    if !view.ok {
        return view.error.clone().unwrap_or_default();
    }
    format!(
        "Новых: {}, уже есть: {}, конфликтов: {}, невалидных: {}",
        view.added, view.unchanged, view.conflict, view.invalid
    )
}

/// Кнопка «Добавить» доступна: предпросмотр успешен и есть новые ссылки
/// без конфликтов и невалидных (нечего добавлять или есть конфликт/ошибка
/// — кнопка недоступна).
pub fn import_commit_enabled(view: &ImportPreviewView) -> bool {
    view.ok && view.added > 0 && view.conflict == 0 && view.invalid == 0
}

// ---- Экран 48 «Уведомления» (ТЗ R48) ----
// Модалка поверх экрана 14 «Общие настройки»: четыре тумблера с подписями
// (эталон 48.png). В registry.json (79 методов) ключей notifications.* в
// settings.get/settings.patch нет — сохранение локальное:
// `%LOCALAPPDATA%\BypassTray\ui-settings.json` (схема
// `{notifications: {...}}`, запись атомарная `.tmp` → rename); сетевых
// команд нет (тест `notifications_is_zero_network`).

/// Тост успешного локального сохранения (ТЗ R48).
pub const NOTIFICATIONS_DONE_TOAST: &str = "Сохранено (локально)";

/// Какой тумблер переведён (порядок строк эталона 48.png).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum NotificationField {
    OnDisconnect,
    NeedDecision,
    SuccessChecks,
    DuringStream,
}

/// Настройки уведомлений (модель локального файла). Значения по
/// умолчанию — эталон 48.png: вкл, вкл, выкл, вкл.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct NotificationsSettings {
    pub on_disconnect: bool,
    pub need_decision: bool,
    pub success_checks: bool,
    pub during_stream: bool,
}

impl Default for NotificationsSettings {
    fn default() -> Self {
        Self {
            on_disconnect: true,
            need_decision: true,
            success_checks: false,
            during_stream: true,
        }
    }
}

/// Форма диалога: рабочая копия тумблеров относительно сохранённой.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub struct NotificationsForm {
    pub on_disconnect: bool,
    pub need_decision: bool,
    pub success_checks: bool,
    pub during_stream: bool,
}

impl From<&NotificationsSettings> for NotificationsForm {
    fn from(value: &NotificationsSettings) -> Self {
        Self {
            on_disconnect: value.on_disconnect,
            need_decision: value.need_decision,
            success_checks: value.success_checks,
            during_stream: value.during_stream,
        }
    }
}

impl From<NotificationsForm> for NotificationsSettings {
    fn from(value: NotificationsForm) -> Self {
        Self {
            on_disconnect: value.on_disconnect,
            need_decision: value.need_decision,
            success_checks: value.success_checks,
            during_stream: value.during_stream,
        }
    }
}

/// Состояние диалога 48: флаг открытия, форма, сохранённая форма, флаг
/// изменений и баннер (сетевых итогов нет — пуст).
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct NotificationsDialog {
    pub open: bool,
    pub form: NotificationsForm,
    pub saved: NotificationsForm,
    pub dirty: bool,
    pub banner: String,
}

/// Путь файла настроек UI: `%LOCALAPPDATA%\BypassTray\ui-settings.json`.
pub fn ui_settings_path() -> std::path::PathBuf {
    std::env::var_os("LOCALAPPDATA")
        .map(std::path::PathBuf::from)
        .unwrap_or_else(std::env::temp_dir)
        .join("BypassTray")
        .join("ui-settings.json")
}

/// Чтение: файла нет, повреждён или ключи не те — значения по умолчанию.
pub fn notifications_load(path: &std::path::Path) -> NotificationsSettings {
    let Ok(text) = std::fs::read_to_string(path) else {
        return NotificationsSettings::default();
    };
    let Ok(value) = serde_json::from_str::<Value>(&text) else {
        return NotificationsSettings::default();
    };
    let Some(node) = value.get("notifications") else {
        return NotificationsSettings::default();
    };
    NotificationsSettings {
        on_disconnect: node["on_disconnect"].as_bool().unwrap_or(true),
        need_decision: node["need_decision"].as_bool().unwrap_or(true),
        success_checks: node["success_checks"].as_bool().unwrap_or(false),
        during_stream: node["during_stream"].as_bool().unwrap_or(true),
    }
}

/// Атомарная запись: временный файл `.tmp` → rename поверх целевого; при
/// ошибке rename временный файл удаляется.
pub fn notifications_save_atomic(
    path: &std::path::Path,
    settings: &NotificationsSettings,
) -> std::io::Result<()> {
    if let Some(dir) = path.parent() {
        std::fs::create_dir_all(dir)?;
    }
    let mut tmp = path.as_os_str().to_os_string();
    tmp.push(".tmp");
    let tmp = std::path::PathBuf::from(tmp);
    let value = json!({
        "notifications": {
            "on_disconnect": settings.on_disconnect,
            "need_decision": settings.need_decision,
            "success_checks": settings.success_checks,
            "during_stream": settings.during_stream,
        }
    });
    std::fs::write(&tmp, value.to_string())?;
    match std::fs::rename(&tmp, path) {
        Ok(()) => Ok(()),
        Err(error) => {
            let _ = std::fs::remove_file(&tmp);
            Err(error)
        }
    }
}

/// Открыть: прочитать файл (или дефолт), форма = сохранённая, изменений нет.
pub fn notifications_open(dialog: &mut NotificationsDialog, path: &std::path::Path) {
    notifications_open_with(dialog, notifications_load(path));
}

/// Открыть заданными значениями (capture берёт значения фикстуры).
pub fn notifications_open_with(dialog: &mut NotificationsDialog, settings: NotificationsSettings) {
    let form = NotificationsForm::from(&settings);
    *dialog = NotificationsDialog {
        open: true,
        form,
        saved: form,
        dirty: false,
        banner: String::new(),
    };
}

/// Значения фикстуры (эталон 48.png) — для `--capture 48`.
pub fn notifications_fixture() -> NotificationsSettings {
    let fixture = crate::fixtures::screen_48();
    let rows = fixture["rows"].as_array().cloned().unwrap_or_default();
    let pick = |index: usize| {
        rows.get(index)
            .and_then(|row| row["on"].as_bool())
            .unwrap_or_default()
    };
    NotificationsSettings {
        on_disconnect: pick(0),
        need_decision: pick(1),
        success_checks: pick(2),
        during_stream: pick(3),
    }
}

/// Тумблер: переключить поле; флаг изменений — форма отличается от
/// сохранённой (кнопка «Сохранить» активна только при изменениях).
pub fn notifications_toggle(dialog: &mut NotificationsDialog, field: NotificationField) {
    match field {
        NotificationField::OnDisconnect => dialog.form.on_disconnect = !dialog.form.on_disconnect,
        NotificationField::NeedDecision => dialog.form.need_decision = !dialog.form.need_decision,
        NotificationField::SuccessChecks => {
            dialog.form.success_checks = !dialog.form.success_checks
        }
        NotificationField::DuringStream => dialog.form.during_stream = !dialog.form.during_stream,
    }
    dialog.dirty = dialog.form != dialog.saved;
}

/// «Отмена»/Esc/фон: закрыть без сохранения (форма отбрасывается при
/// следующем открытии).
pub fn notifications_cancel(dialog: &mut NotificationsDialog) {
    *dialog = NotificationsDialog::default();
}

/// «Сохранить»: запись файла атомарно; успех — сохранённая = форма,
/// изменений нет, окно закрыто; ошибка — окно открыто, баннер с ошибкой.
pub fn notifications_save(
    dialog: &mut NotificationsDialog,
    path: &std::path::Path,
) -> std::io::Result<()> {
    notifications_save_atomic(path, &NotificationsSettings::from(dialog.form))?;
    dialog.saved = dialog.form;
    dialog.dirty = false;
    dialog.open = false;
    Ok(())
}

/// «Сохранить» из диалога (поток): запись файла, тост «Сохранено
/// (локально)», закрытие. Сетевых команд нет: ключей notifications.* в
/// registry.json нет (пробел контракта — docs/migration/status.md).
pub fn notifications_save_flow(shared: &mut crate::pipe::Shared, path: &std::path::Path) {
    match notifications_save(&mut shared.notifications, path) {
        Ok(()) => shared.toast = NOTIFICATIONS_DONE_TOAST.to_string(),
        Err(error) => shared.notifications.banner = format!("Не удалось сохранить: {error}"),
    }
}

/// Модалка «Подробнее» шаблона экрана 03: заголовок, описание и текст
/// «Что изменится» из каталога; индекс вне каталога — пустые строки.
pub fn template_modal_03(index: usize) -> (String, String, String) {
    let fixture = crate::fixtures::profiles03();
    let template = fixture["templates"].get(index);
    (
        template
            .and_then(|value| value["name"].as_str())
            .unwrap_or_default()
            .to_string(),
        template
            .and_then(|value| value["description"].as_str())
            .unwrap_or_default()
            .to_string(),
        template
            .and_then(|value| value["explain"].as_str())
            .unwrap_or_default()
            .to_string(),
    )
}

// ---- Диалог 30 «Переход на игровой профиль» (ТЗ R39) ----

/// Подтверждение перехода на шаблон, отличный от активного: цель, изменения
/// из фикстуры, блокировка отправки (`submitting` — двойной клик не шлёт
/// второй запрос), баннер устаревшей ревизии и «Прочитать заново».
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct ProfileSwitchDialog {
    pub open: bool,
    pub target_id: String,
    pub target_title: String,
    pub changes: Vec<(String, String)>,
    pub submitting: bool,
    pub banner: String,
    pub stale: bool,
}

/// Тост после Ack Applied диалога 30.
const PROFILE_SWITCH_DONE_TOAST: &str = "Профиль применён";

/// Баннер устаревшей ревизии: слепой повтор запрещён, предлагается
/// перечитывание (ТЗ R39).
const PROFILE_STALE_BANNER: &str =
    "Профиль изменён в другом месте. Перечитайте состояние и повторите.";

/// Открыть диалог для шаблона, отличного от активного; активный шаблон —
/// диалог не открывается (подтверждать нечего).
pub fn profile_switch_open(dialog: &mut ProfileSwitchDialog, target_id: &str, active_id: &str) {
    if target_id.is_empty() || target_id == active_id {
        return;
    }
    *dialog = ProfileSwitchDialog {
        open: true,
        target_id: target_id.to_string(),
        target_title: fixtures::profile_switch_title(target_id),
        changes: fixtures::profile_changes(target_id),
        ..Default::default()
    };
}

/// Закрыть без отправки: блокировка и баннер сброшены.
pub fn profile_switch_close(dialog: &mut ProfileSwitchDialog) {
    *dialog = ProfileSwitchDialog::default();
}

/// «Применить»: один `ApplyProfile` с ревизией текущего снимка; пока
/// отправка в полёте — блокировка (двойной клик не шлёт второй запрос).
pub fn profile_switch_submit(
    dialog: &mut ProfileSwitchDialog,
    queue: &mut std::collections::VecDeque<crate::pipe::QueuedIntent>,
    config_rev: u64,
) {
    if !dialog.open || dialog.submitting {
        return;
    }
    dialog.submitting = true;
    queue.push_back(crate::pipe::QueuedIntent::ApplyProfile {
        profile_id: dialog.target_id.clone(),
        expected_config_rev: config_rev,
    });
}

/// «Прочитать заново» после устаревшей ревизии: баннер снят, перечитывание
/// профилей и состояния в очереди (без повтора команды).
pub fn profile_switch_reread(shared: &mut crate::pipe::Shared) {
    shared.profile_switch.stale = false;
    shared.profile_switch.banner.clear();
    shared.queue.push_back(crate::pipe::QueuedIntent::Query(
        "profiles.list".to_string(),
    ));
    shared
        .queue
        .push_back(crate::pipe::QueuedIntent::Query("state.get".to_string()));
}

/// Итог «Применить» диалога 30: `Applied` — закрытие с тостом;
/// `StaleRevision` — баннер и «Прочитать заново» без слепого повтора;
/// `Busy` — кнопки остаются заблокированными; `Failed`/`Denied`/
/// `OutcomeUnknown` — баннер с итогом.
pub fn profile_switch_ack(shared: &mut crate::pipe::Shared, outcome: &Outcome) {
    if !shared.profile_switch.open {
        return;
    }
    match outcome {
        Outcome::Applied { .. } => {
            profile_switch_close(&mut shared.profile_switch);
            shared.toast = PROFILE_SWITCH_DONE_TOAST.to_string();
        }
        Outcome::StaleRevision { .. } => {
            shared.profile_switch.submitting = false;
            shared.profile_switch.stale = true;
            shared.profile_switch.banner = PROFILE_STALE_BANNER.to_string();
        }
        Outcome::Busy => {}
        Outcome::Failed { message, .. } => {
            shared.profile_switch.submitting = false;
            shared.profile_switch.banner = format!("Ошибка: {message}");
        }
        Outcome::Denied { reason } => {
            shared.profile_switch.submitting = false;
            shared.profile_switch.banner = format!("Отклонено: {reason}");
        }
        Outcome::OutcomeUnknown { reconciled } => {
            shared.profile_switch.submitting = false;
            shared.profile_switch.banner = format!("Исход неизвестен, сеанс: {reconciled}");
        }
    }
}

// ---- Диалог 31 «Профиль ожидает применения» (ТЗ R40) ----

/// Отложенное применение профиля: ядро ответило, что новый профиль
/// применится со следующей генерацией сеанса; до подтверждения новой
/// генерации схема показывает старый профиль (A6). `restarting` —
/// блокировка двойного клика; `banner` — итог Failed; `dismissed_gen` —
/// генерация на момент «Позже» (автооткрытие до следующей генерации).
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct PendingProfileDialog {
    pub open: bool,
    pub current_name: String,
    pub pending_name: String,
    pub restarting: bool,
    pub banner: String,
    pub dismissed_gen: Option<u64>,
}

/// Тост после Ack Applied диалога 31.
const PENDING_RESTART_TOAST: &str = "Сеанс перезапущен";

/// Баннер Failed: ядро не подтвердило перезапуск.
const PENDING_RESTART_BANNER: &str = "Ядро не подтвердило перезапуск";

/// Диалог 31 видим.
pub fn pending_visible(dialog: &PendingProfileDialog) -> bool {
    dialog.open
}

/// Отложенный профиль из снимка: `profile.pending` (объект с id и name
/// либо строка — имя). None — отложенного применения нет.
pub fn pending_profile(snapshot: &Value) -> Option<(String, String)> {
    let pending = &snapshot["profile"]["pending"];
    if pending.is_null() {
        return None;
    }
    if let Some(name) = pending.as_str() {
        return Some((pending.to_string(), name.to_string()));
    }
    let id = pending["id"].as_str().unwrap_or_default();
    let name = pending["name"].as_str()?;
    Some((id.to_string(), name.to_string()))
}

/// Заметка в шапке схемы под заголовком: «<pending> — при следующем
/// запуске» (до следующей генерации).
pub fn pending_note(snapshot: &Value) -> Option<String> {
    let (_, name) = pending_profile(snapshot)?;
    Some(format!("{name} — при следующем запуске"))
}

/// Открыть диалог 31 из снимка: имя активного и имя отложенного профиля.
pub fn pending_profile_open(dialog: &mut PendingProfileDialog, snapshot: &Value) {
    let Some((_, pending_name)) = pending_profile(snapshot) else {
        return;
    };
    let current_name = snapshot["profile"]["name"]
        .as_str()
        .unwrap_or_default()
        .to_string();
    *dialog = PendingProfileDialog {
        open: true,
        current_name,
        pending_name,
        ..Default::default()
    };
}

/// «Позже»/Esc: закрыть окно; профиль остаётся pending до следующей
/// генерации (заметка в шапке). Генерация запоминается, чтобы окно не
/// открывалось повторно на той же генерации.
pub fn pending_profile_later(shared: &mut crate::pipe::Shared) {
    shared.pending_profile.dismissed_gen = shared
        .snapshot
        .as_ref()
        .and_then(|value| value["session_generation"].as_u64());
    shared.pending_profile.open = false;
    shared.pending_profile.restarting = false;
    shared.pending_profile.banner.clear();
}

/// «Перезапустить сейчас»: один `RestartSession`; пока отправка в полёте
/// — блокировка (двойной клик не шлёт второй запрос).
pub fn pending_profile_restart(
    dialog: &mut PendingProfileDialog,
    queue: &mut std::collections::VecDeque<crate::pipe::QueuedIntent>,
) {
    if !dialog.open || dialog.restarting {
        return;
    }
    dialog.restarting = true;
    queue.push_back(crate::pipe::QueuedIntent::RestartSession);
}

/// Итог «Перезапустить сейчас» диалога 31: `Applied` — закрытие с тостом;
/// `Busy` — кнопка остаётся заблокированной; `Failed` — баннер, окно
/// остаётся; `Denied`/`OutcomeUnknown` — баннер с итогом.
pub fn pending_profile_ack(shared: &mut crate::pipe::Shared, outcome: &Outcome) {
    if !shared.pending_profile.open {
        return;
    }
    match outcome {
        Outcome::Applied { .. } => {
            shared.pending_profile = PendingProfileDialog::default();
            shared.toast = PENDING_RESTART_TOAST.to_string();
        }
        Outcome::Busy => {}
        Outcome::Failed { .. } => {
            shared.pending_profile.restarting = false;
            shared.pending_profile.banner = PENDING_RESTART_BANNER.to_string();
        }
        Outcome::Denied { reason } => {
            shared.pending_profile.restarting = false;
            shared.pending_profile.banner = format!("Отклонено: {reason}");
        }
        Outcome::OutcomeUnknown { reconciled } => {
            shared.pending_profile.restarting = false;
            shared.pending_profile.banner = format!("Исход неизвестен, сеанс: {reconciled}");
        }
        Outcome::StaleRevision { .. } => {}
    }
}

/// Синхронизация таймером: pending в снимке — открыть диалог (если не
/// снят «Позже» на этой генерации); pending снят — закрыть.
pub fn pending_profile_sync(shared: &mut crate::pipe::Shared, snapshot: Option<&Value>) {
    let Some(value) = snapshot else {
        shared.pending_profile.open = false;
        return;
    };
    if pending_profile(value).is_none() {
        shared.pending_profile.open = false;
        return;
    }
    let generation = value["session_generation"].as_u64();
    if !shared.pending_profile.open && shared.pending_profile.dismissed_gen != generation {
        pending_profile_open(&mut shared.pending_profile, value);
    }
}

/// Форма экрана 04 «Автоматика» (ТЗ R12): локальные значения полей.
/// `chose` — радио «Кто выбирает путь» (0/1/2); переключатели и чипы —
/// «Если связь прервётся» и «Нагрузка на сеть».
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Screen04Form {
    pub chose: usize,
    pub fallback_try: bool,
    pub ask_before: bool,
    pub checks: usize,
    pub unknown: usize,
}

impl Default for Screen04Form {
    fn default() -> Self {
        let fixture = crate::fixtures::screen_04();
        Self {
            chose: 0,
            fallback_try: fixture["fallback_default"].as_bool().unwrap_or(true),
            ask_before: fixture["ask_default"].as_bool().unwrap_or(false),
            checks: fixture["checks_default"].as_u64().unwrap_or(1) as usize,
            unknown: fixture["unknown_default"].as_u64().unwrap_or(0) as usize,
        }
    }
}

/// Данные экрана 04 для Slint: значения формы, подписи чипов, признаки
/// кнопок и баннер устаревшей ревизии.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Screen04Data {
    pub chose: usize,
    pub fallback_try: bool,
    pub ask_before: bool,
    pub checks_label: String,
    pub unknown_label: String,
    pub save_enabled: bool,
    pub reset_enabled: bool,
    pub stale: bool,
}

/// Имя пресета ядра по индексу радио: automatic/profile/manual.
pub fn preset_name(chose: usize) -> &'static str {
    ["automatic", "profile", "manual"]
        .get(chose)
        .copied()
        .unwrap_or("automatic")
}

/// Источник формы экрана 04: радио — из `routing_mode` снимка (automatic→0,
/// profile→1, manual→2; иначе 0), переключатели — из `settings.get`
/// (`automation.overrides.select_path` / `ask_before_switch`), при отсутствии
/// ключа — значения по умолчанию из фикстуры; чипы — фикстура (методов нет).
pub fn screen_04_source(snapshot: Option<&Value>, settings: Option<&Value>) -> Screen04Form {
    let fixture = crate::fixtures::screen_04();
    let chose = snapshot
        .map(|value| routing_mode_idx(&value["routing_mode"]))
        .unwrap_or(0);
    Screen04Form {
        chose,
        fallback_try: settings
            .and_then(|value| value["automation"]["overrides"]["select_path"].as_bool())
            .unwrap_or_else(|| fixture["fallback_default"].as_bool().unwrap_or(true)),
        ask_before: settings
            .and_then(|value| value["automation"]["overrides"]["ask_before_switch"].as_bool())
            .unwrap_or_else(|| fixture["ask_default"].as_bool().unwrap_or(false)),
        checks: fixture["checks_default"].as_u64().unwrap_or(1) as usize,
        unknown: fixture["unknown_default"].as_u64().unwrap_or(0) as usize,
    }
}

/// Данные экрана 04 из формы: подписи чипов из фикстуры, «Сохранить»
/// активна при изменениях и без ожидания ответа, «Отменить» — при изменениях.
pub fn screen_04_data(
    form: &Screen04Form,
    dirty: bool,
    save_pending: bool,
    stale: bool,
) -> Screen04Data {
    let fixture = crate::fixtures::screen_04();
    let pick = |key: &str, index: usize| {
        fixture[key]
            .as_array()
            .and_then(|values| values.get(index % values.len().max(1)))
            .and_then(|value| value.as_str())
            .unwrap_or_default()
            .to_string()
    };
    Screen04Data {
        chose: form.chose,
        fallback_try: form.fallback_try,
        ask_before: form.ask_before,
        checks_label: pick("checks", form.checks),
        unknown_label: pick("unknown", form.unknown),
        save_enabled: dirty && !save_pending,
        reset_enabled: dirty,
        stale,
    }
}

/// Сервис экрана 05 «Сервисы» (ТЗ R13): id, название, подпись, применимые
/// действия и индекс выбранного (в `actions`).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ServiceRow {
    pub id: String,
    pub title: String,
    pub subtitle: String,
    pub actions: Vec<String>,
    pub action_idx: usize,
}

impl ServiceRow {
    /// Название выбранного действия (для чипа и мини-меню).
    pub fn action(&self) -> &str {
        self.actions
            .get(self.action_idx)
            .map(String::as_str)
            .unwrap_or_default()
    }
}

/// Данные экрана 05 «Сервисы» для Slint: видимые строки (после фильтра),
/// выбранная строка и её карточка справа, переключатель «Показывать на схеме».
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Screen05Data {
    pub visible: Vec<ServiceRow>,
    pub selected: usize,
    pub selected_title: String,
    pub selected_address: String,
    pub show_on_scheme: bool,
}

/// Начальное состояние экрана 05: строки из фикстуры, фильтр пуст, выбран
/// «Рабочий портал» (как на эталоне), переключатель включён.
pub fn screen_05_rows() -> Vec<ServiceRow> {
    crate::fixtures::screen_05()["rules"]
        .as_array()
        .map(|rules| {
            rules
                .iter()
                .map(|rule| ServiceRow {
                    id: rule["id"].as_str().unwrap_or_default().to_string(),
                    title: rule["title"].as_str().unwrap_or_default().to_string(),
                    subtitle: rule["subtitle"].as_str().unwrap_or_default().to_string(),
                    actions: rule["actions"]
                        .as_array()
                        .map(|actions| {
                            actions
                                .iter()
                                .filter_map(Value::as_str)
                                .map(str::to_string)
                                .collect()
                        })
                        .unwrap_or_default(),
                    action_idx: rule["action_idx"].as_u64().unwrap_or(0) as usize,
                })
                .collect()
        })
        .unwrap_or_default()
}

/// Начальный выбор экрана 05: «Рабочий портал» (эталон 05.png).
pub const SCREEN05_DEFAULT_SELECTED: usize = 3;

/// Фильтр строк экрана 05: подстрока в названии или подписи без учёта
/// регистра (`to_lowercase` — кириллица корректна). Пустой фильтр — все строки.
pub fn screen_05_filter(rows: &[ServiceRow], filter: &str) -> Vec<ServiceRow> {
    if filter.is_empty() {
        return rows.to_vec();
    }
    let lower = filter.to_lowercase();
    rows.iter()
        .filter(|row| {
            row.title.to_lowercase().contains(&lower)
                || row.subtitle.to_lowercase().contains(&lower)
        })
        .cloned()
        .collect()
}

/// Смена действия строки экрана 05: индекс действия в списке применимых;
/// вне списка — без изменения. Возвращает признак изменения (для тоста).
pub fn screen_05_set_action(rows: &mut [ServiceRow], index: usize, action_idx: usize) -> bool {
    let Some(row) = rows.get_mut(index) else {
        return false;
    };
    if action_idx >= row.actions.len() || action_idx == row.action_idx {
        return false;
    }
    row.action_idx = action_idx;
    true
}

/// Адрес сервиса для правой панели: из фикстуры по id (пусто — нет адреса).
pub fn screen_05_address(rows: &[ServiceRow], index: usize) -> String {
    let Some(row) = rows.get(index) else {
        return String::new();
    };
    crate::fixtures::screen_05()["rules"]
        .as_array()
        .and_then(|rules| {
            rules.iter().find_map(|rule| {
                (rule["id"].as_str() == Some(row.id.as_str()))
                    .then(|| rule["address"].as_str().unwrap_or_default().to_string())
            })
        })
        .unwrap_or_default()
}

/// Данные экрана 05 для Slint из строк, фильтра и выбора.
pub fn screen_05_data(
    rows: &[ServiceRow],
    filter: &str,
    selected: usize,
    show_on_scheme: bool,
) -> Screen05Data {
    Screen05Data {
        visible: screen_05_filter(rows, filter),
        selected,
        selected_title: rows
            .get(selected)
            .map(|row| row.title.clone())
            .unwrap_or_default(),
        selected_address: screen_05_address(rows, selected),
        show_on_scheme,
    }
}

/// Статус VPN-узла (ТЗ R14): пинг в мс, не проверен, недоступен.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum NodeStatus {
    Ping(u64),
    Unchecked,
    Unavailable,
}

/// VPN-узел экрана 06 (ТЗ R14, §3.4): название, подпись и статус; для
/// живых данных — текст ошибки, подпись времени проверки и TCP-подпись.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct VpnNode {
    pub name: String,
    pub subtitle: String,
    pub status: NodeStatus,
    /// Русский текст причины ошибки проверки (пусто — ошибки нет).
    pub error: String,
    /// Подпись времени проверки («проверено только что» / «проверено
    /// N мин назад» / «проверено N ч назад»; пусто — нет свежей проверки).
    pub checked_label: String,
    /// Подпись TCP-доступности («TCP доступен · N мс» / «TCP: …»;
    /// пусто — свежей TCP-проверки нет).
    pub tcp_label: String,
    /// Задержка свежей успешной TCP-проверки (None — TCP не проверен
    /// или проверка не успешна).
    pub tcp_ok_ms: Option<u64>,
}

/// Вид подписки экрана 06 (ТЗ §3.3): заполняется из первой записи
/// `subscriptions.list`; URL ядро не отдаёт — только хост.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SubscriptionView {
    pub id: String,
    pub name: String,
    pub host: String,
    /// `last_status` записи: «ok», «error» или пусто (не обновлялась).
    pub status: String,
    /// Подпись последнего обновления: «Обновлена сегодня» / «Обновлена
    /// вчера» / «Обновлена ДД.ММ.ГГГГ»; при ошибке — «Ошибка: …»;
    /// пусто — нет данных.
    pub last_ok_label: String,
    /// «Следующая через N ч» / «Автообновление выключено» / пусто.
    pub next_label: String,
    /// `last_error` записи (без URL ядра); пусто — ошибки нет.
    pub error: String,
    pub enabled: bool,
    pub interval_hours: u32,
    /// `subscriptions.refresh` в полёте (кнопка неактивна, «Обновление…»).
    pub busy: bool,
}

/// Интервалы обновления экрана 06 (ТЗ §3.3): выбор −/+ по списку.
pub const SCREEN06_INTERVALS: [u32; 6] = [1, 3, 6, 12, 24, 48];

/// Данные экрана 06 «Серверы VPN» для Slint: узлы, переключатель
/// «Автоматически», счётчик готовых узлов и подписка (None — записей
/// нет, блок не показывается); проверка узлов (§3.4) и плашка
/// перезапуска.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Screen06Data {
    pub nodes: Vec<VpnNode>,
    pub auto_select: bool,
    pub ready_count: usize,
    pub total_count: usize,
    pub subscription: Option<SubscriptionView>,
    /// Идёт проверка узлов (`connection.node_test`).
    pub check_busy: bool,
    /// «Проверка: N из M» пока проверка идёт; иначе пусто.
    pub check_progress: String,
    /// Заметка/ошибка проверки или выбора (пусто — нет).
    pub check_note: String,
    /// Непусто — показать плашку перезапуска с «Сейчас»/«Позже».
    pub restart_reason: String,
}

/// Строки экрана 06 из фикстуры (порядок как в эталоне).
pub fn screen_06_rows() -> Vec<VpnNode> {
    crate::fixtures::screen_06()["nodes"]
        .as_array()
        .map(|nodes| {
            nodes
                .iter()
                .map(|node| VpnNode {
                    name: node["name"].as_str().unwrap_or_default().to_string(),
                    subtitle: node["subtitle"].as_str().unwrap_or_default().to_string(),
                    status: match node["status"].as_str() {
                        Some("ping") => NodeStatus::Ping(node["ping_ms"].as_u64().unwrap_or(0)),
                        Some("unavailable") => NodeStatus::Unavailable,
                        // "unchecked" и неизвестные виды — не проверен.
                        _ => NodeStatus::Unchecked,
                    },
                    error: String::new(),
                    checked_label: String::new(),
                    tcp_label: String::new(),
                    tcp_ok_ms: None,
                })
                .collect()
        })
        .unwrap_or_default()
}

/// Данные экрана 06: узлы из фикстуры, «Автоматически» — локальный
/// переключатель, счётчик и подписка (ТЗ §3.3) — из фикстуры.
pub fn screen_06_data(auto_select: bool) -> Screen06Data {
    let fixture = crate::fixtures::screen_06();
    let sub = &fixture["subscription"];
    Screen06Data {
        nodes: screen_06_rows(),
        auto_select,
        ready_count: fixture["ready_count"].as_u64().unwrap_or(0) as usize,
        total_count: fixture["total_count"].as_u64().unwrap_or(0) as usize,
        check_busy: false,
        check_progress: String::new(),
        check_note: String::new(),
        restart_reason: String::new(),
        subscription: Some(SubscriptionView {
            id: sub["id"].as_str().unwrap_or_default().to_string(),
            name: sub["name"].as_str().unwrap_or_default().to_string(),
            host: sub["host"].as_str().unwrap_or_default().to_string(),
            status: sub["status"].as_str().unwrap_or_default().to_string(),
            last_ok_label: sub["last_ok_label"]
                .as_str()
                .unwrap_or_default()
                .to_string(),
            next_label: sub["next_label"].as_str().unwrap_or_default().to_string(),
            error: sub["error"].as_str().unwrap_or_default().to_string(),
            enabled: sub["enabled"].as_bool().unwrap_or(false),
            interval_hours: sub["interval_hours"].as_u64().unwrap_or(0) as u32,
            busy: false,
        }),
    }
}

/// Свежесть результата проверки экрана 06 (§3.4): результат считается
/// свежим, если `now - checked_at <= SCREEN06_CHECK_FRESH_SECS` и
/// `checked_at <= now + 60` (допуск на рассинхронизацию часов).
pub const SCREEN06_CHECK_FRESH_SECS: u64 = 600;

/// Экран 06 из реальных данных (ТЗ R-D3, §3.4): узлы из `connection.nodes`,
/// при пустом ответе — каталог снимка (`endpoint` не показывается);
/// метки — по id выбранного/применённого/ожидающего/рекомендованного узла;
/// готовность — только по свежим успешным проверкам `request` (TCP-
/// доступность готовностью не считается); `checks` узла дают статус,
/// текст ошибки, время проверки и TCP-подпись. Ни списка узлов, ни
/// каталога — `None` (вызов оставляет фикстуру). Подписка (ТЗ §3.3) —
/// первая запись `subscriptions.list`; записей нет — `None`.
pub fn screen_06_live(
    auto_select: bool,
    nodes_reply: Option<&Value>,
    snapshot: Option<&Value>,
    subscriptions_reply: Option<&Value>,
    sub_busy: bool,
    now_secs: u64,
) -> Option<Screen06Data> {
    let nodes = nodes_reply
        .and_then(|reply| reply["nodes"].as_array())
        .filter(|nodes| !nodes.is_empty())
        .or_else(|| snapshot.and_then(|snap| snap["catalog"]["nodes"].as_array()))?;
    let active_id = nodes_reply
        .and_then(|reply| reply["active_node"].as_str())
        .or_else(|| snapshot.and_then(|snap| snap["active_node"].as_str()));
    let applied_id = snapshot.and_then(|snap| snap["applied_node"].as_str());
    let pending_id = snapshot.and_then(|snap| snap["pending_node"].as_str());
    let recommended_id = nodes_reply.and_then(|reply| reply["recommended_node"].as_str());
    let checks = nodes_reply.and_then(|reply| reply["checks"].as_object());
    let mut ready_count = 0;
    let nodes: Vec<VpnNode> = nodes
        .iter()
        .map(|node| {
            let id = node["id"].as_str().unwrap_or_default();
            let name = node["name"].as_str().unwrap_or_default();
            let view = node_check_view(checks.and_then(|checks| checks.get(id)), now_secs);
            if view.ready {
                ready_count += 1;
            }
            let mut labels: Vec<String> = Vec::new();
            if !id.is_empty() && active_id == Some(id) {
                labels.push("выбран".to_string());
            }
            if !id.is_empty() && applied_id == Some(id) {
                labels.push("применён".to_string());
            }
            if !id.is_empty() && pending_id == Some(id) {
                labels.push("ожидает применения".to_string());
            }
            if !id.is_empty() && recommended_id == Some(id) {
                labels.push("рекомендован".to_string());
            }
            if !view.checked_label.is_empty() {
                labels.push(view.checked_label.clone());
            }
            if !view.tcp_label.is_empty() {
                labels.push(view.tcp_label.clone());
            }
            if view.request_failed {
                labels.push(format!("запрос не прошёл: {}", view.error));
            } else if !view.error.is_empty() && view.tcp_label.is_empty() {
                // Отменённая проверка: причина в подписи без «запрос не прошёл».
                labels.push(view.error.clone());
            }
            VpnNode {
                name: if name.is_empty() {
                    id.to_string()
                } else {
                    name.to_string()
                },
                subtitle: if labels.is_empty() {
                    "узел каталога".to_string()
                } else {
                    labels.join(" · ")
                },
                status: view.status,
                error: view.error,
                checked_label: view.checked_label,
                tcp_label: view.tcp_label,
                tcp_ok_ms: view.tcp_ok_ms,
            }
        })
        .collect();
    let total_count = nodes.len();
    let subscription = subscriptions_reply
        .and_then(subscription_first)
        .map(|entry| subscription_view(entry, sub_busy, now_secs));
    Some(Screen06Data {
        nodes,
        auto_select,
        ready_count,
        total_count,
        check_busy: false,
        check_progress: String::new(),
        check_note: String::new(),
        restart_reason: String::new(),
        subscription,
    })
}

/// Вид проверки узла экрана 06 из `checks[node_id]` (§3.4): статус по
/// свежему `request` (готовность), текст ошибки, подпись времени и
/// TCP-подпись; устаревшие/отсутствующие проверки — неизвестное состояние.
pub struct NodeCheckView {
    /// Готов: свежий успешный `request`.
    pub ready: bool,
    /// Свежий `request` не прошёл (причина — в `error`).
    pub request_failed: bool,
    pub status: NodeStatus,
    pub error: String,
    pub checked_label: String,
    pub tcp_label: String,
    pub tcp_ok_ms: Option<u64>,
}

/// Разбор `checks[node_id]` (§3.4): `request` — готовность, `tcp` —
/// отдельная подпись доступности; не-свежие результаты игнорируются.
fn node_check_view(entry: Option<&Value>, now_secs: u64) -> NodeCheckView {
    let request = fresh_check(
        entry.and_then(|entry| entry["request"].as_object()),
        now_secs,
    );
    let tcp = fresh_check(entry.and_then(|entry| entry["tcp"].as_object()), now_secs);
    let mut view = NodeCheckView {
        ready: false,
        request_failed: false,
        status: NodeStatus::Unchecked,
        error: String::new(),
        checked_label: String::new(),
        tcp_label: String::new(),
        tcp_ok_ms: None,
    };
    match (&request, &tcp) {
        (Some(request), _) => {
            view.checked_label = checked_time_label(request.secs, now_secs);
            if request.ok {
                view.ready = true;
                view.status = NodeStatus::Ping(request.latency_ms);
            } else {
                view.error = node_error_label(request.error.as_deref());
                // Отменённая проверка — не вердикт: неизвестное состояние.
                if request.error.as_deref() == Some("cancelled") {
                    view.status = NodeStatus::Unchecked;
                } else {
                    view.request_failed = true;
                    view.status = NodeStatus::Unavailable;
                }
            }
        }
        (None, Some(tcp)) => {
            view.checked_label = checked_time_label(tcp.secs, now_secs);
            if tcp.ok {
                view.tcp_ok_ms = Some(tcp.latency_ms);
                view.tcp_label = format!("TCP доступен · {} мс", tcp.latency_ms);
            } else {
                view.error = node_error_label(tcp.error.as_deref());
                if tcp.error.as_deref() == Some("cancelled") {
                    view.status = NodeStatus::Unchecked;
                } else {
                    view.status = NodeStatus::Unavailable;
                    view.tcp_label = format!("TCP: {}", view.error);
                }
            }
        }
        (None, None) => {}
    }
    view
}

/// Свежий результат проверки (§3.4): `checked_at` разобран из RFC3339;
/// свеж, если `now - checked_at <= SCREEN06_CHECK_FRESH_SECS` и
/// `checked_at <= now + 60`. None — проверки нет или она устарела.
fn fresh_check(
    entry: Option<&serde_json::Map<String, Value>>,
    now_secs: u64,
) -> Option<FreshCheck> {
    let entry = entry?;
    let checked_at = entry.get("checked_at").and_then(Value::as_str)?;
    let secs = parse_rfc3339_secs(checked_at)?;
    if secs > now_secs + 60 || now_secs.saturating_sub(secs) > SCREEN06_CHECK_FRESH_SECS {
        return None;
    }
    Some(FreshCheck {
        ok: entry.get("ok").and_then(Value::as_bool).unwrap_or(false),
        latency_ms: entry.get("latency_ms").and_then(Value::as_u64).unwrap_or(0),
        secs,
        error: entry
            .get("error")
            .and_then(Value::as_str)
            .map(str::to_string),
    })
}

/// Свежий результат проверки узла (§3.4).
struct FreshCheck {
    ok: bool,
    latency_ms: u64,
    secs: u64,
    error: Option<String>,
}

/// Русский текст класса ошибки проверки (§3.4): девять классов контракта
/// плюс «неизвестная ошибка»; сырые адреса/порты/URL не показываются.
pub fn node_error_label(code: Option<&str>) -> String {
    match code.unwrap_or_default() {
        "timeout" => "таймаут".to_string(),
        "refused" => "отказ соединения".to_string(),
        "unreachable" => "узел недоступен".to_string(),
        "dns" => "имя не найдено".to_string(),
        "engine_start_failed" => "движок не запустился".to_string(),
        "probe_failed" => "запрос не прошёл".to_string(),
        "cancelled" => "проверка отменена".to_string(),
        "no_endpoint" => "нет адреса в профиле узла".to_string(),
        _ => "неизвестная ошибка".to_string(),
    }
}

/// Подпись времени проверки (§3.4): «проверено только что» (меньше минуты),
/// «проверено N мин назад», «проверено N ч назад».
pub fn checked_time_label(secs: u64, now_secs: u64) -> String {
    let diff = now_secs.saturating_sub(secs);
    if diff < 60 {
        "проверено только что".to_string()
    } else if diff < 3600 {
        format!("проверено {} мин назад", diff / 60)
    } else {
        format!("проверено {} ч назад", diff / 3600)
    }
}

/// Секунды UNIX из RFC3339 (`YYYY-MM-DDTHH:MM:SS[.frac](Z|±HH:MM)`);
/// None — строка не разобрана.
fn parse_rfc3339_secs(text: &str) -> Option<u64> {
    let bytes = text.as_bytes();
    fn digits(bytes: &[u8], from: usize, len: usize) -> Option<u64> {
        if from + len > bytes.len() {
            return None;
        }
        let mut value = 0u64;
        for &byte in &bytes[from..from + len] {
            if !byte.is_ascii_digit() {
                return None;
            }
            value = value * 10 + u64::from(byte - b'0');
        }
        Some(value)
    }
    if bytes.len() < 20
        || bytes[4] != b'-'
        || bytes[7] != b'-'
        || (bytes[10] != b'T' && bytes[10] != b't')
        || bytes[13] != b':'
        || bytes[16] != b':'
    {
        return None;
    }
    let year = digits(bytes, 0, 4)?;
    let month = digits(bytes, 5, 2)?;
    let day = digits(bytes, 8, 2)?;
    let hour = digits(bytes, 11, 2)?;
    let minute = digits(bytes, 14, 2)?;
    let second = digits(bytes, 17, 2)?;
    if month == 0 || month > 12 || day == 0 || day > 31 || hour > 23 || minute > 59 || second > 60 {
        return None;
    }
    let mut index = 19;
    if bytes.get(index) == Some(&b'.') {
        index += 1;
        let start = index;
        while bytes.get(index).is_some_and(u8::is_ascii_digit) {
            index += 1;
        }
        if index == start {
            return None;
        }
    }
    let days = days_from_civil(year as u32, month as u32, day as u32);
    let mut secs = days as u64 * 86_400 + hour * 3600 + minute * 60 + second;
    match bytes.get(index) {
        None | Some(b'Z') | Some(b'z') => {}
        Some(sign @ (b'+' | b'-')) => {
            let offset_hours = digits(bytes, index + 1, 2)?;
            let offset_minutes = if bytes.get(index + 4) == Some(&b':') {
                digits(bytes, index + 5, 2)?
            } else {
                0
            };
            let offset = offset_hours * 3600 + offset_minutes * 60;
            secs = if *sign == b'+' {
                secs.checked_sub(offset)?
            } else {
                secs.checked_add(offset)?
            };
        }
        _ => return None,
    }
    Some(secs)
}

/// Id узла строки экрана 06 из `connection.nodes` (§3.4): индекс строки —
/// как в списке модели; None — ответа нет или индекс вне списка.
pub fn screen06_node_id(nodes_reply: Option<&Value>, index: usize) -> Option<String> {
    nodes_reply?["nodes"].as_array()?.get(index)?["id"]
        .as_str()
        .map(str::to_string)
}

/// Имя узла по id из `connection.nodes` (§3.4): id каталога, если узла нет.
pub fn screen06_node_name(nodes_reply: Option<&Value>, node_id: &str) -> String {
    nodes_reply
        .and_then(|reply| reply["nodes"].as_array())
        .and_then(|nodes| {
            nodes.iter().find_map(|node| {
                (node["id"].as_str() == Some(node_id))
                    .then(|| node["name"].as_str().unwrap_or_default().to_string())
            })
        })
        .filter(|name| !name.is_empty())
        .unwrap_or_else(|| node_id.to_string())
}

/// Первая запись `subscriptions.list` (подписка экрана 06, ТЗ §3.3).
pub fn subscription_first(reply: &Value) -> Option<&Value> {
    reply["subscriptions"]
        .as_array()
        .and_then(|subs| subs.first())
}

/// Id первой записи `subscriptions.list` (для действий экрана 06).
pub fn subscription_first_id(reply: &Value) -> Option<String> {
    subscription_first(reply)
        .and_then(|entry| entry["id"].as_str())
        .map(str::to_string)
}

/// Интервал первой записи `subscriptions.list` (часы).
pub fn subscription_first_interval(reply: &Value) -> Option<u32> {
    subscription_first(reply)
        .and_then(|entry| entry["interval_hours"].as_u64())
        .map(|hours| hours as u32)
}

/// Включённость автообновления первой записи `subscriptions.list`.
pub fn subscription_first_enabled(reply: &Value) -> Option<bool> {
    subscription_first(reply).and_then(|entry| entry["enabled"].as_bool())
}

/// Вид подписки из записи `subscriptions.list` (ТЗ §3.3): `busy` —
/// `subscriptions.refresh` в полёте; подписи времени — от `now_secs`.
pub fn subscription_view(entry: &Value, busy: bool, now_secs: u64) -> SubscriptionView {
    SubscriptionView {
        id: entry["id"].as_str().unwrap_or_default().to_string(),
        name: entry["name"].as_str().unwrap_or_default().to_string(),
        host: entry["host"].as_str().unwrap_or_default().to_string(),
        status: entry["last_status"]
            .as_str()
            .unwrap_or_default()
            .to_string(),
        last_ok_label: subscription_fetch_label(entry, now_secs),
        next_label: subscription_next_label(entry, now_secs),
        error: entry["last_error"].as_str().unwrap_or_default().to_string(),
        enabled: entry["enabled"].as_bool().unwrap_or(false),
        interval_hours: entry["interval_hours"].as_u64().unwrap_or(0) as u32,
        busy,
    }
}

/// Подпись последнего обновления (ТЗ §3.3): `last_status == "error"` —
/// «Ошибка: …» (`last_error` без URL); `last_fetch_at > 0` — «Обновлена
/// сегодня» / «Обновлена вчера» / «Обновлена ДД.ММ.ГГГГ» (локальная
/// дата); иначе пусто.
pub fn subscription_fetch_label(entry: &Value, now_secs: u64) -> String {
    let status = entry["last_status"].as_str().unwrap_or_default();
    if status == "error" {
        let error = entry["last_error"].as_str().unwrap_or_default().trim();
        return if error.is_empty() {
            "Ошибка".to_string()
        } else {
            format!("Ошибка: {error}")
        };
    }
    let last_fetch_at = entry["last_fetch_at"].as_u64().unwrap_or(0);
    if last_fetch_at == 0 {
        return String::new();
    }
    let Some((last_year, last_month, last_day)) = local_date_secs(last_fetch_at) else {
        return String::new();
    };
    let Some((today_year, today_month, today_day)) = local_date_secs(now_secs) else {
        return String::new();
    };
    let last_days = days_from_civil(last_year, last_month, last_day);
    let today_days = days_from_civil(today_year, today_month, today_day);
    match today_days - last_days {
        0 => "Обновлена сегодня".to_string(),
        1 => "Обновлена вчера".to_string(),
        _ => format!(
            "Обновлена {:02}.{:02}.{:04}",
            last_day, last_month, last_year
        ),
    }
}

/// Подпись следующего обновления (ТЗ §3.3): выключено — «Автообновление
/// выключено»; `next_fetch_at > 0` — «Следующая через N ч» (round,
/// минимум 1); иначе пусто.
pub fn subscription_next_label(entry: &Value, now_secs: u64) -> String {
    if !entry["enabled"].as_bool().unwrap_or(false) {
        return "Автообновление выключено".to_string();
    }
    let next_fetch_at = entry["next_fetch_at"].as_u64().unwrap_or(0);
    if next_fetch_at == 0 {
        return String::new();
    }
    let hours = next_fetch_at.saturating_sub(now_secs);
    let hours = ((hours + 1800) / 3600).max(1);
    format!("Следующая через {hours} ч")
}

/// Следующий интервал экрана 06 (ТЗ §3.3): −/+ по списку
/// [`SCREEN06_INTERVALS`]; значение вне списка — ближайший по значению;
/// границы списка не выходят.
pub fn screen06_next_interval(current: u32, delta: i32) -> u32 {
    let intervals = SCREEN06_INTERVALS;
    let index = intervals
        .iter()
        .position(|value| *value == current)
        .unwrap_or_else(|| {
            intervals
                .iter()
                .enumerate()
                .min_by_key(|(_, value)| (*value).abs_diff(current))
                .map(|(index, _)| index)
                .unwrap_or(0)
        });
    let next = (index as i64 + i64::from(delta)).clamp(0, intervals.len() as i64 - 1);
    intervals[next as usize]
}

/// Локальная дата (год, месяц, день) из секунд UNIX; None — преобразование
/// не выполнено (вне Windows — подписи времени не строятся).
#[cfg(windows)]
fn local_date_secs(secs: u64) -> Option<(u32, u32, u32)> {
    use windows_sys::Win32::Foundation::{FILETIME, SYSTEMTIME};
    use windows_sys::Win32::System::Time::{FileTimeToSystemTime, SystemTimeToTzSpecificLocalTime};
    // FILETIME — 100-нс интервалы от 1601-01-01.
    const EPOCH_OFFSET: u64 = 116_444_736_000_000_000;
    let ticks = secs.saturating_mul(10_000_000) + EPOCH_OFFSET;
    let filetime = FILETIME {
        dwLowDateTime: ticks as u32,
        dwHighDateTime: (ticks >> 32) as u32,
    };
    let zero = SYSTEMTIME {
        wYear: 0,
        wMonth: 0,
        wDayOfWeek: 0,
        wDay: 0,
        wHour: 0,
        wMinute: 0,
        wSecond: 0,
        wMilliseconds: 0,
    };
    let mut utc = zero;
    let mut local = zero;
    // SAFETY: указатели на локальные структуры, API только читает/пишет их.
    unsafe {
        if FileTimeToSystemTime(&filetime, &mut utc) != 0
            && SystemTimeToTzSpecificLocalTime(std::ptr::null(), &utc, &mut local) != 0
        {
            return Some((
                u32::from(local.wYear),
                u32::from(local.wMonth),
                u32::from(local.wDay),
            ));
        }
    }
    None
}

#[cfg(not(windows))]
fn local_date_secs(_secs: u64) -> Option<(u32, u32, u32)> {
    None
}

/// Дни от 1970-01-01 (алгоритм Hinnant'а; отрицательные — до эпохи).
fn days_from_civil(year: u32, month: u32, day: u32) -> i64 {
    let year = i64::from(year) - if month <= 2 { 1 } else { 0 };
    let era = if year >= 0 { year } else { year - 399 } / 400;
    let year_of_era = year - era * 400;
    let month = i64::from(month);
    let day_of_year =
        (153 * (if month > 2 { month - 3 } else { month + 9 }) + 2) / 5 + i64::from(day) - 1;
    let day_of_era = year_of_era * 365 + year_of_era / 4 - year_of_era / 100 + day_of_year;
    era * 146_097 + day_of_era - 719_468
}

/// Статус модуля экрана 07 (ТЗ R15): работает, остановлен, не установлен.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ModuleStatus {
    Running,
    Stopped,
    NotInstalled,
}

/// Строка компонента экрана 07 (ТЗ R15): id, название, подпись, статус,
/// поля правой панели и признак выбора.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ModuleItem {
    pub id: String,
    pub name: String,
    pub subtitle: String,
    pub status: ModuleStatus,
    pub detail_state: String,
    pub detail_dependents: String,
    pub detail_control: String,
    pub selected: bool,
}

/// Данные экрана 07 для Slint: строки компонентов и индекс выбора.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Screen07Data {
    pub modules: Vec<ModuleItem>,
    pub selected: usize,
}

/// Статус → подпись справа в строке экрана 07.
pub fn module_status_text(status: ModuleStatus) -> &'static str {
    match status {
        ModuleStatus::Running => "Работает",
        ModuleStatus::Stopped => "Остановлен",
        ModuleStatus::NotInstalled => "Не установлен",
    }
}

/// Статус из записи живого `modules.list`: поле `status`
/// («running»/«stopped»/«not_installed») либо `enabled` (true — работает,
/// false — остановлен); нет полей — None (остаётся фикстура).
fn module_status_from_entry(entry: &Value) -> Option<ModuleStatus> {
    match entry["status"].as_str() {
        Some("running") => Some(ModuleStatus::Running),
        Some("stopped") => Some(ModuleStatus::Stopped),
        Some("not_installed") => Some(ModuleStatus::NotInstalled),
        _ => entry["enabled"].as_bool().map(|on| {
            if on {
                ModuleStatus::Running
            } else {
                ModuleStatus::Stopped
            }
        }),
    }
}

/// Строки экрана 07 из фикстуры (порядок как в эталоне); при наличии
/// `modules.list` статусы сопоставляются по id, остальное — фикстура.
pub fn screen_07_rows(modules_list: Option<&Value>) -> Vec<ModuleItem> {
    crate::fixtures::screen_07()["modules"]
        .as_array()
        .map(|modules| {
            modules
                .iter()
                .map(|module| {
                    let id = module["id"].as_str().unwrap_or_default().to_string();
                    let mut item = ModuleItem {
                        id: id.clone(),
                        name: module["name"].as_str().unwrap_or_default().to_string(),
                        subtitle: module["subtitle"].as_str().unwrap_or_default().to_string(),
                        status: match module["status"].as_str() {
                            Some("stopped") => ModuleStatus::Stopped,
                            Some("not_installed") => ModuleStatus::NotInstalled,
                            _ => ModuleStatus::Running,
                        },
                        detail_state: module["detail_state"]
                            .as_str()
                            .unwrap_or_default()
                            .to_string(),
                        detail_dependents: module["detail_dependents"]
                            .as_str()
                            .unwrap_or_default()
                            .to_string(),
                        detail_control: module["detail_control"]
                            .as_str()
                            .unwrap_or_default()
                            .to_string(),
                        selected: false,
                    };
                    if let Some(entry) = modules_list
                        .and_then(|list| list["modules"].as_array())
                        .and_then(|modules| {
                            modules
                                .iter()
                                .find(|module| module["id"].as_str() == Some(id.as_str()))
                        })
                        .and_then(module_status_from_entry)
                    {
                        item.status = entry;
                    }
                    item
                })
                .collect()
        })
        .unwrap_or_default()
}

/// Дефолтный выбор экрана 07: zapret2 (эталон 07.png); если его нет или он
/// не работает — первый работающий; если работающих нет — первый.
pub fn screen_07_default_selected(modules: &[ModuleItem]) -> usize {
    modules
        .iter()
        .position(|module| module.id == "zapret2" && module.status == ModuleStatus::Running)
        .or_else(|| {
            modules
                .iter()
                .position(|module| module.status == ModuleStatus::Running)
        })
        .unwrap_or(0)
}

/// Данные экрана 07 для Slint: строки с флагом выбора (индекс урезается
/// до размера списка).
pub fn screen_07_data(rows: &[ModuleItem], selected: usize) -> Screen07Data {
    let selected = selected.min(rows.len().saturating_sub(1));
    Screen07Data {
        modules: rows
            .iter()
            .enumerate()
            .map(|(idx, module)| ModuleItem {
                selected: idx == selected,
                ..module.clone()
            })
            .collect(),
        selected,
    }
}

/// Состояние пакета установки экрана 08 (ТЗ R16): актуален, установлен,
/// доступен к установке.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum InstallState {
    Current,
    Installed,
    Available,
}

/// Тип пакета экрана 08 (ТЗ R16): ядро, драйвер, модуль, компонент.
/// Драйвер и модуль — строки с переключателем, прочие — со статусом.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum PackageKind {
    Core,
    Driver,
    Module,
    Component,
}

/// Строка пакета экрана 08 (ТЗ R16): id, названия левой и правой панелей,
/// подпись, состояние, тип.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct InstallPackage {
    pub id: String,
    pub name: String,
    pub short: String,
    pub subtitle: String,
    pub state: InstallState,
    pub kind: PackageKind,
}

/// Данные экрана 08 для Slint: пакеты, флаги выбора и число к установке.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Screen08Data {
    pub packages: Vec<InstallPackage>,
    pub selected: Vec<bool>,
    pub target_count: usize,
}

/// Строка пакета — с переключателем (driver/module) или со статусом.
pub fn package_selectable(kind: PackageKind) -> bool {
    matches!(kind, PackageKind::Driver | PackageKind::Module)
}

/// Подпись типа пакета для подписи правой панели («Драйвер · Windows x64»).
pub fn package_kind_label(kind: PackageKind) -> &'static str {
    match kind {
        PackageKind::Core => "Ядро",
        PackageKind::Driver => "Драйвер",
        PackageKind::Module => "Модуль",
        PackageKind::Component => "Компонент",
    }
}

/// Подпись состояния справа в строке пакета.
pub fn install_state_text(state: InstallState) -> &'static str {
    match state {
        InstallState::Current => "Актуально",
        InstallState::Installed => "Установлено",
        InstallState::Available => "Доступно",
    }
}

/// Состояние пакета из записи живого `modules.list`: `installed` (bool) и
/// `current` (bool, опционально); нет `installed` — None (остаётся фикстура).
fn install_state_from_entry(entry: &Value) -> Option<InstallState> {
    let installed = entry["installed"].as_bool()?;
    Some(match (installed, entry["current"].as_bool()) {
        (true, Some(true)) => InstallState::Current,
        (true, _) => InstallState::Installed,
        (false, _) => InstallState::Available,
    })
}

/// Строки экрана 08 из фикстуры (порядок как в эталоне); при наличии
/// `modules.list` состояния сопоставляются по id, остальное — фикстура.
pub fn screen_08_rows(modules_list: Option<&Value>) -> Vec<InstallPackage> {
    crate::fixtures::screen_08()["packages"]
        .as_array()
        .map(|packages| {
            packages
                .iter()
                .map(|package| {
                    let id = package["id"].as_str().unwrap_or_default().to_string();
                    let mut item = InstallPackage {
                        id: id.clone(),
                        name: package["name"].as_str().unwrap_or_default().to_string(),
                        short: package["short"].as_str().unwrap_or_default().to_string(),
                        subtitle: package["subtitle"].as_str().unwrap_or_default().to_string(),
                        state: match (
                            package["installed"].as_bool().unwrap_or(false),
                            package["current"].as_bool().unwrap_or(false),
                        ) {
                            (true, true) => InstallState::Current,
                            (true, false) => InstallState::Installed,
                            (false, _) => InstallState::Available,
                        },
                        kind: match package["kind"].as_str() {
                            Some("core") => PackageKind::Core,
                            Some("driver") => PackageKind::Driver,
                            Some("module") => PackageKind::Module,
                            _ => PackageKind::Component,
                        },
                    };
                    if let Some(entry) = modules_list
                        .and_then(|list| list["modules"].as_array())
                        .and_then(|modules| {
                            modules
                                .iter()
                                .find(|module| module["id"].as_str() == Some(id.as_str()))
                        })
                        .and_then(install_state_from_entry)
                    {
                        item.state = entry;
                    }
                    item
                })
                .collect()
        })
        .unwrap_or_default()
}

/// Флаги выбора по умолчанию из фикстуры (wintun — ВКЛ, extra — ВЫКЛ).
pub fn screen_08_selected_default() -> Vec<bool> {
    let fixture = crate::fixtures::screen_08();
    let selected = fixture["selected"].as_object();
    fixture["packages"]
        .as_array()
        .map(|packages| {
            packages
                .iter()
                .map(|package| {
                    selected
                        .and_then(|selected| {
                            selected.get(package["id"].as_str().unwrap_or_default())
                        })
                        .and_then(Value::as_bool)
                        .unwrap_or(false)
                })
                .collect()
        })
        .unwrap_or_default()
}

/// Данные экрана 08 для Slint: флаги выбора урезаются до размера списка.
pub fn screen_08_data(rows: &[InstallPackage], selected: &[bool]) -> Screen08Data {
    let selected: Vec<bool> = rows
        .iter()
        .enumerate()
        .map(|(idx, _)| selected.get(idx).copied().unwrap_or(false))
        .collect();
    let target_count = selected.iter().filter(|on| **on).count();
    Screen08Data {
        packages: rows.to_vec(),
        selected,
        target_count,
    }
}

/// Пакеты, выбранные к установке (строки правой панели экрана 08).
pub fn screen_08_targets(rows: &[InstallPackage], selected: &[bool]) -> Vec<InstallPackage> {
    rows.iter()
        .enumerate()
        .filter(|(idx, _)| selected.get(*idx).copied().unwrap_or(false))
        .map(|(_, package)| package.clone())
        .collect()
}

/// «N пакет(ов)»: русская плюрализация (1/21/31 — пакет, 2–4 — пакета,
/// 5–20 и 0 — пакетов).
pub fn packages_count_label(count: usize) -> String {
    let tail10 = count % 10;
    let tail100 = count % 100;
    let word = if tail10 == 1 && tail100 != 11 {
        "пакет"
    } else if (2..=4).contains(&tail10) && !(10..=20).contains(&tail100) {
        "пакета"
    } else {
        "пакетов"
    };
    format!("{count} {word}")
}

/// Статус проверки строки экрана 09 (ТЗ R17): доступно, нужна проверка,
/// идёт проверка.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum CheckStatus {
    Available,
    NeedsCheck,
    Checking,
}

/// Строка экрана 09 (ТЗ R17): название, подпись, статус, признак скрытого
/// результата (за кнопкой «Показать»).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CheckRow09 {
    pub name: String,
    pub detail: String,
    pub status: CheckStatus,
    pub hidden: bool,
}

/// Данные экрана 09 для Slint (ТЗ R17): видимые строки (со скрытыми при
/// раскрытии), сводка по всем строкам и время последней проверки.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Screen09Data {
    pub rows: Vec<CheckRow09>,
    pub available: u32,
    pub total: u32,
    pub need_check: u32,
    pub last_at: String,
}

/// Строки экрана 09 из фикстуры (порядок как в эталоне).
pub fn screen_09_rows() -> Vec<CheckRow09> {
    crate::fixtures::screen_09()["rows"]
        .as_array()
        .map(|rows| {
            rows.iter()
                .map(|row| CheckRow09 {
                    name: row["name"].as_str().unwrap_or_default().to_string(),
                    detail: row["detail"].as_str().unwrap_or_default().to_string(),
                    status: match row["status"].as_str() {
                        Some("available") => CheckStatus::Available,
                        // "needs_check" и неизвестные виды — нужна проверка.
                        _ => CheckStatus::NeedsCheck,
                    },
                    hidden: row["hidden"].as_bool().unwrap_or(false),
                })
                .collect()
        })
        .unwrap_or_default()
}

/// Сводка экрана 09 по всем строкам: доступно, всего, нужна проверка.
pub fn screen_09_summary(rows: &[CheckRow09]) -> (u32, u32, u32) {
    let total = rows.len() as u32;
    let available = rows
        .iter()
        .filter(|row| row.status == CheckStatus::Available)
        .count() as u32;
    let need_check = rows
        .iter()
        .filter(|row| row.status == CheckStatus::NeedsCheck)
        .count() as u32;
    (available, total, need_check)
}

/// Данные экрана 09 для Slint: видимые строки (со скрытыми при раскрытии),
/// сводка по всем строкам, время из фикстуры.
pub fn screen_09_data(rows: &[CheckRow09], expanded: bool) -> Screen09Data {
    let (available, total, need_check) = screen_09_summary(rows);
    Screen09Data {
        rows: rows
            .iter()
            .filter(|row| expanded || !row.hidden)
            .cloned()
            .collect(),
        available,
        total,
        need_check,
        last_at: crate::fixtures::screen_09()["last_at"]
            .as_str()
            .unwrap_or_default()
            .to_string(),
    }
}

/// Сводка «Доступно»: «N из M».
pub fn available_label(available: u32, total: u32) -> String {
    format!("{available} из {total}")
}

/// «N сервис(ов)»: русская плюрализация (1/21 — сервис, 2–4 — сервиса,
/// 5–20 и 0 — сервисов).
pub fn services_count_label(count: usize) -> String {
    let tail10 = count % 10;
    let tail100 = count % 100;
    let word = if tail10 == 1 && tail100 != 11 {
        "сервис"
    } else if (2..=4).contains(&tail10) && !(10..=20).contains(&tail100) {
        "сервиса"
    } else {
        "сервисов"
    };
    format!("{count} {word}")
}

/// «Ещё N результат(ов)» для «Подробности»: 0 — пустая строка (подпись
/// скрыта), 2 — «два».
pub fn more_results_label(count: usize) -> String {
    if count == 0 {
        return String::new();
    }
    let tail10 = count % 10;
    let tail100 = count % 100;
    let word = if tail10 == 1 && tail100 != 11 {
        "результат"
    } else if (2..=4).contains(&tail10) && !(10..=20).contains(&tail100) {
        "результата"
    } else {
        "результатов"
    };
    let number = if count == 2 {
        "два".to_string()
    } else {
        count.to_string()
    };
    format!("Ещё {number} {word}")
}

/// Начать проверку строки: индекс в пределах строк и статус не Checking —
/// строка переходит в Checking; возвращает признак начала.
pub fn screen_09_start_check(rows: &mut [CheckRow09], index: usize) -> bool {
    let Some(row) = rows.get_mut(index) else {
        return false;
    };
    if row.status == CheckStatus::Checking {
        return false;
    }
    row.status = CheckStatus::Checking;
    true
}

/// Завершить проверку строки: статус Available; подпись без отметки
/// «нет свежих данных» (данные теперь свежие).
pub fn screen_09_finish_check(rows: &mut [CheckRow09], index: usize) {
    let Some(row) = rows.get_mut(index) else {
        return;
    };
    row.status = CheckStatus::Available;
    if let Some(stripped) = row.detail.strip_suffix(" · нет свежих данных") {
        row.detail = stripped.to_string();
    }
}

/// Начать проверку всех разрешённых: все NeedsCheck-строки переходят в
/// Checking; возвращает признак начала (была хотя бы одна строка).
pub fn screen_09_start_all(rows: &mut [CheckRow09]) -> bool {
    let mut started = false;
    for row in rows.iter_mut() {
        if row.status == CheckStatus::NeedsCheck {
            row.status = CheckStatus::Checking;
            started = true;
        }
    }
    started
}

/// Завершить проверку всех: все Checking-строки переходят в Available
/// (подпись без отметки «нет свежих данных»).
pub fn screen_09_finish_all(rows: &mut [CheckRow09]) {
    for row in rows.iter_mut() {
        if row.status == CheckStatus::Checking {
            row.status = CheckStatus::Available;
            if let Some(stripped) = row.detail.strip_suffix(" · нет свежих данных")
            {
                row.detail = stripped.to_string();
            }
        }
    }
}

/// Источник события экрана 10 (ТЗ R18): порядок совпадает с чип-выпадашкой
/// «Все источники» (0 — все).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum EventSource10 {
    Routing,
    Checks,
    Session,
    App,
    Core,
}

impl EventSource10 {
    /// Все источники в порядке чип-выпадашки.
    pub const ALL: [EventSource10; 5] = [
        EventSource10::Routing,
        EventSource10::Checks,
        EventSource10::Session,
        EventSource10::App,
        EventSource10::Core,
    ];

    pub fn label(self) -> &'static str {
        match self {
            EventSource10::Routing => "Маршрутизация",
            EventSource10::Checks => "Проверки",
            EventSource10::Session => "Сеанс",
            EventSource10::App => "Приложение",
            EventSource10::Core => "Ядро",
        }
    }

    pub fn parse(value: &str) -> Self {
        match value {
            "checks" => EventSource10::Checks,
            "session" => EventSource10::Session,
            "app" => EventSource10::App,
            "core" => EventSource10::Core,
            _ => EventSource10::Routing,
        }
    }
}

/// Уровень события экрана 10 (ТЗ R18): уровень не показывается колонкой,
/// по нему — цветовая точка строки (ошибка/предупреждение).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum EventLevel10 {
    Error,
    Warning,
    Info,
}

impl EventLevel10 {
    /// Все уровни в порядке чип-выпадашки (0 — все).
    pub const ALL: [EventLevel10; 3] = [
        EventLevel10::Error,
        EventLevel10::Warning,
        EventLevel10::Info,
    ];

    pub fn label(self) -> &'static str {
        match self {
            EventLevel10::Error => "Ошибки",
            EventLevel10::Warning => "Предупреждения",
            EventLevel10::Info => "Информация",
        }
    }

    pub fn parse(value: &str) -> Self {
        match value {
            "error" => EventLevel10::Error,
            "warning" => EventLevel10::Warning,
            _ => EventLevel10::Info,
        }
    }
}

/// Строка события экрана 10 (ТЗ R18).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct EventRow10 {
    pub time: String,
    pub source: EventSource10,
    pub level: EventLevel10,
    pub event: String,
    pub result: String,
}

/// Данные экрана 10 для Slint (ТЗ R18): видимые (отфильтрованные) строки,
/// длина буфера и признак заморозки.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Screen10Data {
    pub rows: Vec<EventRow10>,
    pub buffer_len: usize,
    pub paused: bool,
}

/// Ограничение буфера событий (ТЗ R18): старые строки вытесняются.
pub const SCREEN10_BUFFER_LIMIT: usize = 500;

/// Строки экрана 10 из фикстуры (порядок как в эталоне).
pub fn screen_10_rows() -> Vec<EventRow10> {
    parse_event_rows(&crate::fixtures::screen_10()["rows"])
}

/// Поток новых событий экрана 10 (фикстура): по строке раз в тик «паузы».
pub fn screen_10_stream() -> Vec<EventRow10> {
    parse_event_rows(&crate::fixtures::screen_10()["stream"])
}

fn parse_event_rows(value: &serde_json::Value) -> Vec<EventRow10> {
    value
        .as_array()
        .map(|rows| {
            rows.iter()
                .map(|row| EventRow10 {
                    time: row["time"].as_str().unwrap_or_default().to_string(),
                    source: EventSource10::parse(row["source"].as_str().unwrap_or_default()),
                    level: EventLevel10::parse(row["level"].as_str().unwrap_or_default()),
                    event: row["event"].as_str().unwrap_or_default().to_string(),
                    result: row["result"].as_str().unwrap_or_default().to_string(),
                })
                .collect()
        })
        .unwrap_or_default()
}

/// Фильтр экрана 10 (ТЗ R18): источник (0 — все, иначе индекс `ALL`),
/// уровень (0 — все, иначе индекс `ALL`) и поиск-подстрока по событию и
/// результату без учёта регистра.
pub fn screen_10_filter(
    rows: &[EventRow10],
    source: usize,
    level: usize,
    query: &str,
) -> Vec<EventRow10> {
    let query = query.to_lowercase();
    rows.iter()
        .filter(|row| {
            if source > 0 && EventSource10::ALL.get(source - 1) != Some(&row.source) {
                return false;
            }
            if level > 0 && EventLevel10::ALL.get(level - 1) != Some(&row.level) {
                return false;
            }
            if !query.is_empty()
                && !row.event.to_lowercase().contains(&query)
                && !row.result.to_lowercase().contains(&query)
            {
                return false;
            }
            true
        })
        .cloned()
        .collect()
}

/// Кладёт событие в буфер (или в накопленные на паузе); буфер ограничен
/// [`SCREEN10_BUFFER_LIMIT`] — старые строки вытесняются.
pub fn screen_10_receive(
    buffer: &mut Vec<EventRow10>,
    pending: &mut Vec<EventRow10>,
    row: EventRow10,
    paused: bool,
) {
    if paused {
        pending.push(row);
        return;
    }
    push_capped(buffer, row);
}

/// Возобновить просмотр: накопленные события переходят в буфер (с лимитом);
/// возвращает число показанных строк.
pub fn screen_10_resume(buffer: &mut Vec<EventRow10>, pending: &mut Vec<EventRow10>) -> usize {
    let count = pending.len();
    for row in pending.drain(..) {
        push_capped(buffer, row);
    }
    count
}

fn push_capped(buffer: &mut Vec<EventRow10>, row: EventRow10) {
    if buffer.len() >= SCREEN10_BUFFER_LIMIT {
        buffer.remove(0);
    }
    buffer.push(row);
}

/// Данные экрана 10 для Slint: видимые строки, длина буфера, заморозка.
pub fn screen_10_data(rows: &[EventRow10], buffer_len: usize, paused: bool) -> Screen10Data {
    Screen10Data {
        rows: rows.to_vec(),
        buffer_len,
        paused,
    }
}

/// Подпись чипа источника: 0 — «Все источники», иначе имя.
pub fn screen_10_source_label(idx: usize) -> &'static str {
    match EventSource10::ALL.get(idx.checked_sub(1).unwrap_or(usize::MAX)) {
        Some(source) => source.label(),
        None => "Все источники",
    }
}

/// Подпись чипа уровня: 0 — «Все уровни», иначе имя.
pub fn screen_10_level_label(idx: usize) -> &'static str {
    match EventLevel10::ALL.get(idx.checked_sub(1).unwrap_or(usize::MAX)) {
        Some(level) => level.label(),
        None => "Все уровни",
    }
}

/// Счётчик буфера: «в буфере N».
pub fn buffer_label(len: usize) -> String {
    format!("в буфере {len}")
}

/// Тост возобновления: «Показано N событий(ия/ий)» (плюрализация).
pub fn shown_events_label(count: usize) -> String {
    let tail10 = count % 10;
    let tail100 = count % 100;
    let word = if tail10 == 1 && tail100 != 11 {
        "событие"
    } else if (2..=4).contains(&tail10) && !(10..=20).contains(&tail100) {
        "события"
    } else {
        "событий"
    };
    format!("Показано {count} {word}")
}

/// Маркеры секретов для очистки экспорта (ТЗ R18): строка события с любым
/// из них заменяется на «[скрыто]».
pub const SECRET_MARKERS: [&str; 5] = ["token=", "password", "secret", "api_key", "authorization"];

/// Признак секрета в строке события: любое поле содержит маркер
/// (без учёта регистра).
pub fn row_has_secret(row: &EventRow10) -> bool {
    [
        row.time.as_str(),
        row.source.label(),
        row.level.label(),
        row.event.as_str(),
        row.result.as_str(),
    ]
    .iter()
    .any(|field| {
        let field = field.to_lowercase();
        SECRET_MARKERS.iter().any(|marker| field.contains(marker))
    })
}

/// CSV-предпросмотр экспорта (ТЗ R18): шапка и видимые строки; строки с
/// секретами заменяются на «[скрыто]».
pub fn export_csv(rows: &[EventRow10]) -> String {
    let mut out = String::from("time,source,level,event,result\n");
    for row in rows {
        if row_has_secret(row) {
            out.push_str("[скрыто]\n");
            continue;
        }
        out.push_str(&format!(
            "{},{},{},{},{}\n",
            row.time,
            row.source.label(),
            row.level.label(),
            row.event,
            row.result
        ));
    }
    out
}

/// Узел дерева состояния экрана 11 (ТЗ R19): путь (ключи через точку),
/// заголовок, подпись, глубина (отступ 16 DIP), вид (0 — примитив, 1 —
/// объект, 2 — массив), раскрытие и правый элемент (0 — текст, 1 — кнопка
/// «Открыть»; текст — акцентом или вторичным).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Node11 {
    pub path: String,
    pub title: String,
    pub subtitle: String,
    pub depth: usize,
    pub kind: u8,
    pub expanded: bool,
    pub right_kind: u8,
    pub right_accent: bool,
    pub right_text: String,
}

/// Выбранное значение экрана 11 для правой панели: путь, тип и значение.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Selected11 {
    pub path: String,
    pub type_label: String,
    pub value: String,
}

/// Узлы дерева по умолчанию (эталон 11.png): `routing.state` и `automation`
/// раскрыты, выбран примитив `preset`.
pub const SCREEN11_DEFAULT_EXPANDED: [&str; 2] = ["routing.state", "routing.state.automation"];
pub const SCREEN11_DEFAULT_SELECTED: &str = "routing.state.automation.preset";

/// Источник дерева экрана 11 (ТЗ R19): кэш `routing.state` (REAL); без
/// него — фикстура `fixtures::screen_11` (FIXTURE).
pub fn screen_11_tree(data: &UiData) -> Value {
    match data.get("routing.state") {
        Some(value) => json!({"routing.state": value}),
        None => crate::fixtures::screen_11()["tree"].clone(),
    }
}

/// Подпись узла по ключу (ТЗ R19): неизвестный ключ — без подписи.
fn description_11(key: &str) -> &'static str {
    match key {
        "routing.state" => "Состояние маршрутизации",
        "automation" => "Настройки автоматизации",
        "preset" => "Выбранный режим",
        "custom" => "Есть свои изменения",
        "pool" => "Узлы",
        "nodes" => "Узлы пула",
        "state" => "Состояние сеанса",
        "session" => "Состояние",
        "profile" => "Профиль",
        "id" => "Идентификатор",
        "name" => "Имя",
        "mode" => "Режим",
        "active_profile" => "Активный профиль",
        "config_rev" => "Ревизия конфигурации",
        "rules_applied" => "Применённых правил",
        _ => "",
    }
}

/// Тип значения (ТЗ R19): Строка / Логическое / Число / Объект / Массив / Null.
pub fn value_type_11(value: &Value) -> &'static str {
    match value {
        Value::String(_) => "Строка",
        Value::Bool(_) => "Логическое",
        Value::Number(_) => "Число",
        Value::Object(_) => "Объект",
        Value::Array(_) => "Массив",
        Value::Null => "Null",
    }
}

/// Значение для дерева и правой панели: примитив — как есть (bool/число —
/// текстом), объект — «Объект», массив — «Массив N», null — «Null».
pub fn value_text_11(value: &Value) -> String {
    match value {
        Value::String(text) => text.clone(),
        Value::Bool(flag) => flag.to_string(),
        Value::Number(number) => number.to_string(),
        Value::Object(_) => "Объект".to_string(),
        Value::Array(items) => format!("Массив {}", items.len()),
        Value::Null => "Null".to_string(),
    }
}

fn walk_11(json: &Value, path: &str, depth: usize, expanded: &[String], out: &mut Vec<Node11>) {
    let Some(object) = json.as_object() else {
        return;
    };
    for (key, value) in object {
        let child_path = if path.is_empty() {
            key.clone()
        } else {
            format!("{path}.{key}")
        };
        let expandable = value.is_object() || value.is_array();
        let is_expanded = expandable && expanded.iter().any(|path| path == &child_path);
        let (right_kind, right_accent, right_text) = if !expandable {
            (0, value.is_string(), value_text_11(value))
        } else if !is_expanded {
            (1, false, String::new())
        } else if depth == 0 {
            (0, true, "Открыто".to_string())
        } else {
            (0, false, value_text_11(value))
        };
        out.push(Node11 {
            path: child_path.clone(),
            title: key.clone(),
            subtitle: description_11(key).to_string(),
            depth,
            kind: if !expandable {
                0
            } else if value.is_object() {
                1
            } else {
                2
            },
            expanded: is_expanded,
            right_kind,
            right_accent,
            right_text,
        });
        if expandable && is_expanded {
            walk_11(value, &child_path, depth + 1, expanded, out);
        }
    }
}

/// Видимые строки дерева (ТЗ R19): ключи JSON-объекта с отступом по глубине;
/// дочерние узлы видны только при раскрытых родителях.
pub fn screen_11_rows(tree: &Value, expanded: &[String]) -> Vec<Node11> {
    let mut out = Vec::new();
    walk_11(tree, "", 0, expanded, &mut out);
    out
}

/// Раскрыть/свернуть узел дерева по клику на строку-узел.
pub fn screen_11_toggle(expanded: &mut Vec<String>, path: &str) {
    match expanded.iter().position(|node| node == path) {
        Some(index) => {
            expanded.remove(index);
        }
        None => expanded.push(path.to_string()),
    }
}

/// Кнопка «Открыть» (ТЗ R19): раскрыть узел и выбрать его.
pub fn screen_11_open(expanded: &mut Vec<String>, selected: &mut Option<String>, path: &str) {
    if !expanded.iter().any(|node| node == path) {
        expanded.push(path.to_string());
    }
    *selected = Some(path.to_string());
}

/// Узел по пути (ключи через точку); `None` — пути нет в дереве. Ключ
/// может сам содержать точку («routing.state»), поэтому шаг — самое
/// длинное совпадение ключа с префиксом остатка пути.
fn node_at_11<'a>(tree: &'a Value, path: &str) -> Option<&'a Value> {
    let mut node = tree;
    let mut rest = path;
    while !rest.is_empty() {
        let object = node.as_object()?;
        let head = (0..rest.len()).rev().find(|len| {
            let tail = &rest[len + 1..];
            (tail.is_empty() || tail.starts_with('.')) && object.contains_key(&rest[..=*len])
        })?;
        node = object.get(&rest[..=head])?;
        let tail = &rest[head + 1..];
        rest = if tail.is_empty() { "" } else { &tail[1..] };
    }
    Some(node)
}

/// Правая панель экрана 11 (ТЗ R19): путь, тип и значение выбранного узла;
/// `None` — путь не выбран или отсутствует в дереве.
pub fn screen_11_selected(tree: &Value, path: &str) -> Option<Selected11> {
    let node = node_at_11(tree, path)?;
    Some(Selected11 {
        path: path.to_string(),
        type_label: value_type_11(node).to_string(),
        value: value_text_11(node),
    })
}

/// Статус испытания экрана 12 (ТЗ R20).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum TestState12 {
    /// «Пройдено» — акцентом.
    Passed,
    /// «Заблокировано» — предупреждением.
    Blocked,
    /// «Ожидает запуска» — кнопка «Выбрать».
    Pending,
    /// «Не выбрано»/«Ожидает запуска» — статус и кнопка «Выбрать».
    Idle,
}

/// Строка испытания экрана 12 (ТЗ R20): код, подпись, статус, выбор.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct TestRow12 {
    pub code: String,
    pub title: String,
    pub state: TestState12,
    pub selected: bool,
}

/// Начальный набор испытаний экрана 12 (ТЗ R20): T01–T04 со статусами
/// эталона, T05–T19 — «Не выбрано» (Idle). Источник — фикстура
/// `fixtures::screen_12` (FIXTURE; реальных методов испытаний в контракте нет).
pub fn screen_12_rows() -> Vec<TestRow12> {
    crate::fixtures::screen_12()["rows"]
        .as_array()
        .map(|rows| {
            rows.iter()
                .map(|row| TestRow12 {
                    code: row["code"].as_str().unwrap_or_default().to_string(),
                    title: row["title"].as_str().unwrap_or_default().to_string(),
                    state: match row["state"].as_str() {
                        Some("passed") => TestState12::Passed,
                        Some("blocked") => TestState12::Blocked,
                        Some("pending") => TestState12::Pending,
                        _ => TestState12::Idle,
                    },
                    selected: false,
                })
                .collect()
        })
        .unwrap_or_default()
}

/// Видимые строки экрана 12 (ТЗ R20): T01–T04 всегда, T05–T19 только при
/// развороте «Развернуть».
pub fn screen_12_visible(rows: &[TestRow12], expanded: bool) -> Vec<TestRow12> {
    let head = rows.len().min(4);
    let mut visible = rows[..head].to_vec();
    if expanded {
        visible.extend_from_slice(&rows[head..]);
    }
    visible
}

/// «Выбрать»/«✓ Выбран» (ТЗ R20): переключение выбора строки по индексу
/// видимого списка (с учётом разворота T05–T19).
pub fn screen_12_toggle_select(rows: &mut [TestRow12], index: usize, expanded: bool) {
    let visible = screen_12_visible(rows, expanded);
    let Some(code) = visible.get(index).map(|row| row.code.clone()) else {
        return;
    };
    if let Some(row) = rows.iter_mut().find(|row| row.code == code) {
        row.selected = !row.selected;
    }
}

/// Число выбранных испытаний (ТЗ R20): «Запустить выбранные» активна
/// только при ненулевом значении.
pub fn screen_12_selected_count(rows: &[TestRow12]) -> usize {
    rows.iter().filter(|row| row.selected).count()
}

/// «Запустить выбранные» (ТЗ R20, FIXTURE): выбранные испытания локально
/// помечаются «Ожидает запуска» (Pending); прогон к ядру не подключён.
pub fn screen_12_start(rows: &mut [TestRow12]) {
    for row in rows.iter_mut() {
        if row.selected {
            row.state = TestState12::Pending;
        }
    }
}

/// Строка таблицы контракта экрана 13 (ТЗ R21): метод, семейство (до первой
/// точки), действие и состояние доступа.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct MethodRow13 {
    pub method: String,
    pub family: String,
    pub action: String,
    pub state: String,
}

/// Методы таблицы экрана 13 (эталон 13.png): пять методов белого списка
/// шлюза; все разрешённые (78) не помещаются в панель эталона.
pub const SCREEN13_METHODS: [&str; 5] = [
    "routing.state",
    "profiles.apply",
    "connections.list",
    "settings.get",
    "settings.patch",
];

/// Строка таблицы по методу (ТЗ R21): действие — из классификатора
/// `state::gateway` (Read → «Чтение», Command → «Изменение»); «Доступен»,
/// если метод в белом списке, иначе «Недоступен» (действие «—»).
pub fn screen_13_row(method: &str) -> MethodRow13 {
    let family = method.split('.').next().unwrap_or(method).to_string();
    let (action, state) = match state::gateway::classify(method) {
        Some(state::gateway::Access::Read) => ("Чтение", "Доступен"),
        Some(state::gateway::Access::Command) => ("Изменение", "Доступен"),
        None => ("—", "Недоступен"),
    };
    MethodRow13 {
        method: method.to_string(),
        family,
        action: action.to_string(),
        state: state.to_string(),
    }
}

/// Строки таблицы экрана 13 (ТЗ R21): методы `SCREEN13_METHODS` через
/// классификатор шлюза.
pub fn screen_13_rows() -> Vec<MethodRow13> {
    SCREEN13_METHODS
        .iter()
        .map(|method| screen_13_row(method))
        .collect()
}

/// Данные экрана 13 (ТЗ R21): протокол из `core.hello` (нет данных или
/// версия 1 — «IPC v1»; иначе «IPC vN» и признак несовместимости) и таблица.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Screen13Data {
    pub protocol: String,
    pub incompatible: bool,
    pub rows: Vec<MethodRow13>,
}

/// Сборка экрана 13 из кэша чтений (ТЗ R21): «Сверить заново» перечитывает
/// `core.hello`, опрос пересобирает экран этим вызовом.
pub fn screen_13_data(data: &UiData) -> Screen13Data {
    let (protocol, incompatible) = match data
        .get("core.hello")
        .and_then(|hello| hello["api_version"].as_u64())
    {
        None => ("IPC v1".to_string(), false),
        Some(1) => ("IPC v1".to_string(), false),
        Some(version) => (format!("IPC v{version}"), true),
    };
    Screen13Data {
        protocol,
        incompatible,
        rows: screen_13_rows(),
    }
}

/// Форма экрана 15 «Сеть» (ТЗ R22): локальный выбор способа захвата
/// (0 — текущая конфигурация, 1 — системный прокси, 2 — туннель TUN) и
/// каталог данных ядра.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Screen15Form {
    pub capture: usize,
    pub core_dir: String,
}

impl Default for Screen15Form {
    fn default() -> Self {
        let fixture = crate::fixtures::screen_15();
        Self {
            capture: 1,
            core_dir: fixture["core_dir"].as_str().unwrap_or_default().to_string(),
        }
    }
}

/// Данные экрана 15 для Slint: способ захвата, каталог, признаки изменений,
/// кнопки и баннер устаревшей ревизии.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Screen15Data {
    pub capture: usize,
    pub core_dir: String,
    pub dirty: bool,
    pub apply_enabled: bool,
    pub reset_enabled: bool,
    pub stale: bool,
}

/// Значение ключа `capture_mode` контракта по индексу: 0 — existing_proxy,
/// 1 — system_proxy, 2 — tun.
pub fn capture_mode_name(index: usize) -> &'static str {
    ["existing_proxy", "system_proxy", "tun"]
        .get(index)
        .copied()
        .unwrap_or("system_proxy")
}

/// Индекс захвата из `settings.get` (`capture_mode`): existing_proxy→0,
/// system_proxy→1, значения с туннелем (`tun`/`tun_split`/`tun_full`)→2;
/// без ключа или неизвестное — 1 («Системный прокси», как в эталоне).
pub fn capture_idx(settings: Option<&Value>) -> usize {
    match settings.and_then(|value| value["capture_mode"].as_str()) {
        Some("existing_proxy") => 0,
        Some("system_proxy") => 1,
        Some(mode) if mode.starts_with("tun") => 2,
        _ => 1,
    }
}

/// Источник формы экрана 15: захват — `settings.get` (`capture_mode`), без
/// ключа — 1; каталог — фикстура (FIXTURE: ключа в контракте нет).
pub fn screen_15_source(settings: Option<&Value>) -> Screen15Form {
    let fixture = crate::fixtures::screen_15();
    Screen15Form {
        capture: capture_idx(settings),
        core_dir: fixture["core_dir"].as_str().unwrap_or_default().to_string(),
    }
}

/// Данные экрана 15 из формы: «Применить»/«Отменить» активны при изменениях
/// («Применить» — ещё и без ожидания ответа); баннер — устаревшая ревизия.
pub fn screen_15_data(
    form: &Screen15Form,
    saved: &Screen15Form,
    save_pending: bool,
    stale: bool,
) -> Screen15Data {
    let dirty = form != saved;
    Screen15Data {
        capture: form.capture,
        core_dir: form.core_dir.clone(),
        dirty,
        apply_enabled: dirty && !save_pending,
        reset_enabled: dirty,
        stale,
    }
}

/// Тело `settings.patch` экрана 15 (ТЗ R22): только изменённый ключ
/// `capture_mode` (ключ контракта для способа захвата); каталог ядра в
/// контракте не представлен — не шлётся. `None` — ядру изменять нечего
/// (изменён только каталог).
pub fn screen_15_patch(form: &Screen15Form, saved: &Screen15Form) -> Option<Value> {
    if form.capture == saved.capture {
        return None;
    }
    Some(json!({"capture_mode": capture_mode_name(form.capture)}))
}

/// Форма экрана 16 «Перенос» (ТЗ R23): локальные переключатели разделов,
/// включаемых в копию. Секреты всегда исключены и в форме не участвуют.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Screen16Form {
    pub appearance: bool,
    pub profiles: bool,
    pub scenarios: bool,
}

impl Default for Screen16Form {
    fn default() -> Self {
        Self {
            appearance: true,
            profiles: true,
            scenarios: false,
        }
    }
}

/// Данные экрана 16 для Slint: переключатели разделов и признак изменений
/// относительно начальной формы (сохранения на экране нет).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Screen16Data {
    pub appearance: bool,
    pub profiles: bool,
    pub scenarios: bool,
    pub dirty: bool,
}

pub fn screen_16_data(form: &Screen16Form) -> Screen16Data {
    Screen16Data {
        appearance: form.appearance,
        profiles: form.profiles,
        scenarios: form.scenarios,
        dirty: *form != Screen16Form::default(),
    }
}

/// Payload экспорта экрана 16 (ТЗ R23): выбранные разделы; секреты не
/// включаются никогда (`include_secrets` всегда false). Контрактный
/// `transfer.export` параметра разделов не имеет, а `path` обязателен при
/// отложенном файловом диалоге — payload не шлётся ядру (кнопка «Скоро»,
/// FIXTURE); вызов ядру — будущий этап (экран 45).
#[allow(dead_code)]
pub fn screen_16_payload(form: &Screen16Form) -> Value {
    json!({
        "sections": {
            "appearance": form.appearance,
            "profiles": form.profiles,
            "scenarios": form.scenarios,
        },
        "include_secrets": false,
    })
}

/// Подписи строк 2–3 панели «Доступные версии» экрана 17 (эталон 17.png):
/// FIXTURE-тексты, пока `updater.check` не вернул кандидата.
pub const SCREEN17_CORE_DEFAULT: &str = "Доступна новая версия ядра";
pub const SCREEN17_COMPONENTS_DEFAULT: &str = "Два доступных обновления";

/// Данные экрана 17 для Slint (ТЗ R24): версия приложения, подписи строк
/// 2–3 панели «Доступные версии» и тумблер «Проверять автоматически»
/// (локальный: ключа авто-проверки в настройках ядра нет).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Screen17Data {
    pub client_version: String,
    pub core_available: String,
    pub components_available: String,
    pub auto_check: bool,
}

/// Построение данных экрана 17: если `updater.check` вернул кандидата
/// (`checked: true` и `version`), подпись строки 2 — пара версий
/// «Версия {текущая} → {кандидат}»; иначе и всегда для строки 3 —
/// эталонные подписи (FIXTURE: контрактный ответ проверки не содержит
/// версий сетевых компонентов).
pub fn screen_17_data(check: Option<&Value>, core_version: &str, auto_check: bool) -> Screen17Data {
    let candidate = check
        .filter(|value| value["checked"].as_bool() == Some(true))
        .and_then(|value| value["version"].as_str());
    let core_available = match candidate {
        Some(version) if !core_version.is_empty() => {
            format!("Версия {core_version} → {version}")
        }
        _ => SCREEN17_CORE_DEFAULT.to_string(),
    };
    Screen17Data {
        client_version: env!("CARGO_PKG_VERSION").to_string(),
        core_available,
        components_available: SCREEN17_COMPONENTS_DEFAULT.to_string(),
        auto_check,
    }
}

/// Тело `settings.patch` (ТЗ R12/A6): только изменённые ключи относительно
/// последнего сохранённого состояния — `automation.preset` и изменённые
/// ключи `automation.overrides`; чипы в контракте не представлены — не шлются.
/// `None` — изменять ядру нечего (только локальные чипы).
pub fn screen_04_patch(form: &Screen04Form, saved: &Screen04Form) -> Option<Value> {
    let mut overrides = serde_json::Map::new();
    if form.fallback_try != saved.fallback_try {
        overrides.insert("select_path".into(), json!(form.fallback_try));
    }
    if form.ask_before != saved.ask_before {
        overrides.insert("ask_before_switch".into(), json!(form.ask_before));
    }
    let mut automation = serde_json::Map::new();
    if form.chose != saved.chose {
        automation.insert("preset".into(), json!(preset_name(form.chose)));
    }
    if !overrides.is_empty() {
        automation.insert("overrides".into(), Value::Object(overrides));
    }
    if automation.is_empty() {
        return None;
    }
    Some(json!({"automation": automation}))
}

/// Подпись режима маршрутизации на экране 40 (ТЗ R8): automatic/profile/manual.
pub fn routing_mode_text(mode: &Value) -> String {
    match mode.as_str() {
        Some("automatic") => "Автоматически".to_string(),
        Some("profile") => "По профилю".to_string(),
        Some("manual") => "Вручную".to_string(),
        // Неизвестное значение — как в эталоне: автоматический режим.
        _ => "Автоматически".to_string(),
    }
}

/// Экран 40 «Подключение остановлено»: ядро подключено и сеанс остановлен
/// или деградирован (ТЗ R8, R-D4: из degraded разрешён connection.start).
/// Сеанс работает — экран 40 не показывается.
pub fn screen_40(link: &Value, session: &Value) -> bool {
    variant_key(link) == "connected"
        && matches!(variant_key(session).as_str(), "stopped" | "degraded")
}

/// Версия ядра: из `core.hello` в кэше чтений, если есть; иначе пусто
/// (в снимке `state.get` версии нет — как и раньше).
fn core_version(data: &UiData) -> String {
    data.get("core.hello")
        .and_then(|hello| hello["core_version"].as_str().map(str::to_string))
        .unwrap_or_default()
}

/// Тост по итогу команды (`ack`): текст без секретов.
pub fn ack_toast(kind: &str, outcome: &Outcome) -> String {
    // Экраны 04 и 15 шлют `settings.patch` с разными видами намерения.
    let settings = kind == "SettingsPatch" || kind == "SettingsPatch15";
    match outcome {
        Outcome::Busy => "Команда уже выполняется".to_string(),
        Outcome::StaleRevision { .. } if settings => {
            "Настройки изменены в другом месте".to_string()
        }
        Outcome::StaleRevision { .. } => "STALE_REVISION — перечитано".to_string(),
        Outcome::Applied { .. } if kind == "ApplyProfile" => "Профиль применён".to_string(),
        Outcome::Applied { .. } if settings => "Сохранено".to_string(),
        Outcome::Applied { .. } if kind == "UpdaterCheck" => "Проверено".to_string(),
        // Подписка экрана 06 (ТЗ §3.3).
        Outcome::Applied { .. } if kind == "SubscriptionRefresh" => {
            "Подписка обновлена".to_string()
        }
        Outcome::Applied { .. } if kind == "SubscriptionRemove" => "Подписка удалена".to_string(),
        Outcome::Applied { .. } => "Команда выполнена".to_string(),
        Outcome::OutcomeUnknown { reconciled } => {
            format!("Исход неизвестен, сеанс: {reconciled}")
        }
        Outcome::Failed { message, .. } => format!("Ошибка: {message}"),
        Outcome::Denied { reason } => format!("Отклонено: {reason}"),
    }
}

/// Строка `UI SMOKE OK` (автотест запуска).
pub fn smoke_line(renderer: &str, theme: &str) -> String {
    format!("UI SMOKE OK renderer={renderer} theme={theme}")
}

// ---- Мастер «Создать профиль» (экраны 19–22, ТЗ R25) ----
// Один черновик на четыре шага; все данные — FIXTURE, сетевых вызовов нет:
// в registry нет `profiles.save` (есть `profiles.list`/`apply`), сохранение
// ждёт контракта ядра — тост «Сохранено (локально)».

/// Шаг мастера 19–22.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum WizardStep {
    #[default]
    Task,
    Exceptions,
    Fallback,
    Summary,
}

impl WizardStep {
    pub fn index(self) -> usize {
        match self {
            Self::Task => 0,
            Self::Exceptions => 1,
            Self::Fallback => 2,
            Self::Summary => 3,
        }
    }

    pub fn from_index(index: usize) -> Self {
        match index {
            1 => Self::Exceptions,
            2 => Self::Fallback,
            3 => Self::Summary,
            _ => Self::Task,
        }
    }

    /// «Далее →»: на последнем шаге остаётся на месте.
    pub fn next(self) -> Self {
        Self::from_index((self.index() + 1).min(3))
    }

    /// «Назад»: на первом шаге остаётся на месте.
    pub fn back(self) -> Self {
        Self::from_index(self.index().saturating_sub(1))
    }
}

/// Карточка-шаблон шага 19 (id совпадает с каталогом экрана 03).
/// `default_name` — имя профиля по умолчанию (шаг 22), `icon_label` —
/// подпись «Значок и цвет» (шаг 22); P6-fix D6c: имя и значок шага 4
/// берутся от выбранного шаблона, а не от «Игрового» по умолчанию.
pub struct WizardTemplate {
    pub id: &'static str,
    pub name: &'static str,
    pub icon: &'static str,
    pub description: &'static str,
    pub default_name: &'static str,
    pub icon_label: &'static str,
}

/// Шесть шаблонов мастера (эталон 19.png); `icon` — глиф для плашки 40×40.
pub const WIZARD_TEMPLATES: [WizardTemplate; 6] = [
    WizardTemplate {
        id: "povsednevny",
        name: "Повседневный",
        icon: "home",
        description: "Подбирает доступный путь для сайтов и приложений.",
        default_name: "Повседневный",
        icon_label: "Дом · мятный",
    },
    WizardTemplate {
        id: "igrovoy",
        name: "Игровой",
        icon: "gamepad",
        description: "Предпочитает прямой путь к игре и сохраняет активный матч.",
        default_name: "Игры с друзьями",
        icon_label: "Геймпад · мятный",
    },
    WizardTemplate {
        id: "striming",
        name: "Стриминг",
        icon: "play",
        description: "Сохраняет путь эфира и откладывает лишние перезапуски.",
        default_name: "Стриминг",
        icon_label: "Воспроизведение · мятный",
    },
    WizardTemplate {
        id: "rabochiy",
        name: "Рабочий",
        icon: "work",
        description: "Сохраняет доступ к локальным ресурсам и рабочим сервисам.",
        default_name: "Рабочий",
        icon_label: "Работа · мятный",
    },
    WizardTemplate {
        id: "tolko-vpn",
        name: "Только VPN",
        icon: "lock",
        description: "Если VPN недоступен, охваченный трафик блокируется.",
        default_name: "Только VPN",
        icon_label: "Замок · мятный",
    },
    WizardTemplate {
        id: "bez-vpn",
        name: "Без VPN",
        icon: "bolt",
        description: "Использует прямой путь и доступные обходы без VPN.",
        default_name: "Без VPN",
        icon_label: "Молния · мятный",
    },
];

/// Шаблон по id (None — нет в каталоге).
pub fn wizard_template(id: &str) -> Option<&'static WizardTemplate> {
    WIZARD_TEMPLATES.iter().find(|template| template.id == id)
}

/// Подпись «Значок и цвет» шага 22 по шаблону (P6-fix D6c); нет шаблона —
/// пустая строка.
pub fn icon_label_for(template_id: &str) -> &'static str {
    wizard_template(template_id)
        .map(|template| template.icon_label)
        .unwrap_or("")
}

/// Шаблон по умолчанию (эталон 19.png: выбран «Игровой»).
pub const WIZARD_TEMPLATE_DEFAULT: &str = "igrovoy";

/// Строка «Сервисы и приложения» шага 20 (эталон 20.png).
pub struct WizardService {
    pub name: &'static str,
    pub subtitle: &'static str,
    pub action: &'static str,
}

pub const WIZARD_SERVICES: [WizardService; 4] = [
    WizardService {
        name: "Steam",
        subtitle: "Игровой сервер",
        action: "Напрямую",
    },
    WizardService {
        name: "Discord",
        subtitle: "Голосовой чат",
        action: "Автоматически",
    },
    WizardService {
        name: "YouTube",
        subtitle: "Видео",
        action: "Автоматически",
    },
    WizardService {
        name: "Telegram",
        subtitle: "Мессенджер",
        action: "Мост Telegram",
    },
];

/// Варианты действия сервиса — меню чипа шага 20.
pub const WIZARD_ACTIONS: [&str; 4] = ["Автоматически", "Напрямую", "Только VPN", "Мост Telegram"];

/// Черновик мастера: один на все 4 шага; «Назад» его сохраняет, «Отмена»
/// сбрасывает к [`WizardDraft::default`].
#[derive(Debug, Clone, PartialEq)]
pub struct WizardDraft {
    pub template: String,
    pub service_actions: BTreeMap<String, String>,
    /// Исключения из модалки 38 «Добавить исключение»: строки «Сервисы и
    /// приложения» шага 20 после четырёх каталожных (метка «Моё правило»).
    pub exceptions: Vec<ExceptionRule>,
    /// 0 — исправлять автоматически, 1 — сначала спросить, 2 — ничего не менять.
    pub fallback: u8,
    pub name: String,
    pub pin_home: bool,
    pub tray_menu: bool,
    pub use_at_start: bool,
    pub step: WizardStep,
}

impl Default for WizardDraft {
    fn default() -> Self {
        Self {
            template: WIZARD_TEMPLATE_DEFAULT.to_string(),
            service_actions: WIZARD_SERVICES
                .iter()
                .map(|service| (service.name.to_string(), service.action.to_string()))
                .collect(),
            exceptions: Vec::new(),
            fallback: 0,
            // P6-fix D6c: имя по умолчанию — от шаблона по умолчанию.
            name: wizard_template(WIZARD_TEMPLATE_DEFAULT)
                .map(|template| template.default_name.to_string())
                .unwrap_or_else(|| "Игры с друзьями".to_string()),
            pin_home: true,
            tray_menu: true,
            use_at_start: false,
            step: WizardStep::Task,
        }
    }
}

impl WizardDraft {
    /// P6-fix D6c: смена шаблона обновляет имя профиля по умолчанию, если
    /// пользователь ещё не задавал своё (имя совпадает с дефолтом старого
    /// шаблона); значок шага 4 берётся из выбранного шаблона в
    /// [`crate::icon_label_for`].
    pub fn pick_template(&mut self, id: &str) {
        let Some(template) = wizard_template(id) else {
            return;
        };
        if self.template == id {
            return;
        }
        let previous_default =
            wizard_template(&self.template).map(|template| template.default_name);
        if previous_default == Some(self.name.as_str()) {
            self.name = template.default_name.to_string();
        }
        self.template = id.to_string();
    }

    pub fn set_service_action(&mut self, name: &str, action: &str) {
        if WIZARD_ACTIONS.contains(&action) {
            self.service_actions
                .insert(name.to_string(), action.to_string());
        }
    }

    pub fn service_action(&self, name: &str) -> &str {
        self.service_actions
            .get(name)
            .map(String::as_str)
            .unwrap_or("Автоматически")
    }

    pub fn set_fallback(&mut self, value: u8) {
        self.fallback = value.min(2);
    }

    /// Смена способа подключения исключения из модалки 38 (индекс — позиция
    /// после [`WIZARD_SERVICES`]).
    pub fn set_exception_action(&mut self, index: usize, action: &str) {
        if !WIZARD_ACTIONS.contains(&action) {
            return;
        }
        if let Some(exception) = self.exceptions.get_mut(index) {
            exception.action = action.to_string();
        }
    }

    /// Абзац «Как будет работать» (шаг 22): зависит от шаблона шага 19.
    pub fn summary_text(&self) -> String {
        match self.template.as_str() {
            "povsednevny" => "Ядро подберёт доступный путь для сайтов и приложений.".to_string(),
            "striming" => "Путь эфира сохраняется, лишние перезапуски откладываются.".to_string(),
            "rabochiy" => "Сохраняется доступ к локальным ресурсам и рабочим сервисам.".to_string(),
            "tolko-vpn" => {
                "Только VPN: если VPN недоступен, охваченный трафик блокируется.".to_string()
            }
            "bez-vpn" => "Используется прямой путь и доступные обходы без VPN.".to_string(),
            _ => "Steam подключится напрямую. Для Discord и YouTube ядро выберет доступный путь."
                .to_string(),
        }
    }

    /// Примечание под абзацем (шаг 22): зависит от выбора шага 21.
    pub fn preview_text(&self) -> String {
        match self.fallback {
            1 => "При сбое появится вопрос.".to_string(),
            2 => "При сбое настройки не изменятся.".to_string(),
            _ => "При сбое возможен переход на разрешённый резерв.".to_string(),
        }
    }
}

// ---- Экран 38 «Добавить исключение» (ТЗ R34) ----
// Модалка мастера поверх шага 20: валидация до имени правила в черновике
// (A4/P4), конфликт с существующим правилом — подсказка и переход к правилу.
// Сетевых вызовов нет: черновик живёт в памяти процесса.

/// Типы исключения (поле «Тип» модалки 38).
pub const EXC_KINDS: [&str; 3] = ["Сайт", "Программа", "Игра"];

/// Способы подключения (поле «Способ подключения» модалки 38).
pub const EXC_CONNECTIONS: [&str; 5] = [
    "Автоматически",
    "Напрямую",
    "Без VPN",
    "Только VPN",
    "Мост Telegram",
];

/// Исключение в черновике мастера: строка «Сервисы и приложения» шага 20.
#[derive(Debug, Clone, PartialEq)]
pub struct ExceptionRule {
    pub kind: String,
    pub target: String,
    pub action: String,
}

/// Состояние модалки 38: `warn` — конфликт с существующим правилом,
/// `error` — проверка формата, `can_submit` — primary доступен.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct ExceptionDialog {
    pub open: bool,
    pub kind: usize,
    pub target: String,
    pub connection: usize,
    pub warn: Option<String>,
    pub error: Option<String>,
    pub can_submit: bool,
}

/// Нормализация ввода домена: trim, нижний регистр, отбрасывание схемы
/// (`https://`) и пути (`/x`), точек по краям.
pub fn normalize_domain(raw: &str) -> String {
    let trimmed = raw.trim().to_lowercase();
    let without_scheme = match trimmed.find("://") {
        Some(position) => &trimmed[position + 3..],
        None => &trimmed,
    };
    let host = without_scheme.split('/').next().unwrap_or_default();
    host.trim_matches('.').to_string()
}

/// Проверка формата домена: метки через точку, латиница/punycode, без
/// пробелов и пустых меток.
pub fn domain_valid(domain: &str) -> bool {
    if domain.is_empty() || !domain.contains('.') {
        return false;
    }
    domain.split('.').all(|label| {
        !label.is_empty()
            && label
                .chars()
                .all(|c| c.is_ascii_lowercase() || c.is_ascii_digit() || c == '-')
    })
}

/// Проверка имени программы/игры: непустое, без пробелов, с расширением
/// `.exe` (регистр не важен).
pub fn program_valid(target: &str) -> bool {
    !target.is_empty()
        && !target.chars().any(char::is_whitespace)
        && target.to_lowercase().ends_with(".exe")
}

/// Домены совпадают, если равны либо один — поддомен другого.
fn domain_match(existing: &str, domain: &str) -> bool {
    existing == domain
        || existing.ends_with(&format!(".{domain}"))
        || domain.ends_with(&format!(".{existing}"))
}

/// Конфликт: домен (или поддомен) уже есть в исключениях черновика или в
/// правилах экрана 23 с другим способом; возвращает способ существующего.
pub fn find_conflict(
    draft: &WizardDraft,
    rules: &[RuleItem],
    domain: &str,
    connection: &str,
) -> Option<String> {
    for exception in &draft.exceptions {
        if exception.action != connection && domain_match(&exception.target, domain) {
            return Some(exception.action.clone());
        }
    }
    for rule in rules {
        if rule.action == connection {
            continue;
        }
        let text = format!("{} {}", rule.name, rule.subtitle);
        if text.contains(domain) {
            return Some(rule.action.clone());
        }
    }
    None
}

/// Нормализованный target модалки: домен или имя программы/игры.
pub fn exception_target(dialog: &ExceptionDialog) -> String {
    if dialog.kind == 0 {
        normalize_domain(&dialog.target)
    } else {
        dialog.target.trim().to_lowercase()
    }
}

/// Пересчёт `error`/`warn`/`can_submit` после ввода или смены поля.
pub fn exc_refresh(dialog: &mut ExceptionDialog, draft: &WizardDraft, rules: &[RuleItem]) {
    let target = exception_target(dialog);
    dialog.error = if dialog.kind == 0 {
        if domain_valid(&target) {
            None
        } else {
            Some("Проверьте домен: например, example.org".to_string())
        }
    } else if program_valid(&target) {
        None
    } else {
        Some("Проверьте имя: например, game.exe".to_string())
    };
    let connection = EXC_CONNECTIONS
        .get(dialog.connection)
        .copied()
        .unwrap_or_default();
    let subject = match dialog.kind {
        1 => "Для этой программы",
        2 => "Для этой игры",
        _ => "Для этого сайта",
    };
    dialog.warn = find_conflict(draft, rules, &target, connection).map(|action| {
        format!("{subject} уже действует «{action}». Откройте правило и выберите один способ.")
    });
    dialog.can_submit = dialog.error.is_none();
}

/// «Добавить»: правило из модалки; при ошибке формата — None (запись нет).
pub fn exc_take(dialog: &ExceptionDialog) -> Option<ExceptionRule> {
    if !dialog.can_submit {
        return None;
    }
    Some(ExceptionRule {
        kind: EXC_KINDS
            .get(dialog.kind)
            .copied()
            .unwrap_or_default()
            .to_string(),
        target: exception_target(dialog),
        action: EXC_CONNECTIONS
            .get(dialog.connection)
            .copied()
            .unwrap_or_default()
            .to_string(),
    })
}

// ---- Экран 23 «Расширенные правила» (ТЗ R26) ----
// Редактор единой модели правил на том же черновике мастера; данные —
// FIXTURE, связь с ядром — будущий этап (в registry нет контракта правил).

/// Правило экрана 23: номер — позиция в списке (1-based), порядок строк —
/// приоритет; «Другие назначения» всегда последняя.
#[derive(Debug, Clone, PartialEq)]
pub struct RuleItem {
    pub num: usize,
    pub name: String,
    pub subtitle: String,
    pub action: String,
    pub paths: Vec<String>,
    pub fail_threshold: u8,
    pub retry_pause_sec: u32,
    pub return_on_recovery: bool,
}

/// Замечание проверки: метка правила (для перехода к правилу), сообщение и
/// подсказка «как исправить».
#[derive(Debug, Clone, PartialEq)]
pub struct RuleIssue {
    pub rule: String,
    pub message: String,
    pub how_to_fix: String,
}

/// Данные экрана 23: список правил и индекс выбранного (правая панель).
#[derive(Debug, Clone, PartialEq, Default)]
pub struct Screen23Data {
    pub rules: Vec<RuleItem>,
    pub selected: usize,
}

/// Варианты действия правила — кнопки меню чипа (как на экране 05).
pub const RULE_ACTIONS: [&str; 4] = ["Автоматически", "Напрямую", "Только VPN", "Авто"];

/// Варианты чипов «Порог ошибок» и «Пауза перед повтором».
pub const RULE_FAIL_THRESHOLDS: [u8; 4] = [1, 2, 3, 5];
pub const RULE_RETRY_PAUSES: [u32; 4] = [15, 30, 60, 120];

fn rule(num: usize, name: &str, subtitle: &str, action: &str, paths: &[&str]) -> RuleItem {
    RuleItem {
        num,
        name: name.to_string(),
        subtitle: subtitle.to_string(),
        action: action.to_string(),
        paths: paths.iter().map(|path| path.to_string()).collect(),
        fail_threshold: 3,
        retry_pause_sec: 60,
        return_on_recovery: true,
    }
}

/// Эталонное состояние 23.png: четыре правила, выбрано «Discord» (03).
pub fn screen_23_fixture() -> Screen23Data {
    Screen23Data {
        rules: vec![
            rule(
                1,
                "Рабочий портал",
                "Домен · portal.example.org",
                "Только VPN",
                &["VPN"],
            ),
            rule(2, "Steam", "Сервис · каталог", "Напрямую", &["Прямой путь"]),
            rule(
                3,
                "Discord",
                "Сервис · каталог",
                "Авто",
                &["Обход DPI", "VPN"],
            ),
            rule(
                4,
                "Другие назначения",
                "Общее правило",
                "Авто",
                &["Обход DPI", "VPN"],
            ),
        ],
        selected: 2,
    }
}

/// Список путей по умолчанию для действия правила.
pub fn rule_default_paths(action: &str) -> Vec<String> {
    match action {
        "Напрямую" => vec!["Прямой путь".to_string()],
        "Только VPN" => vec!["VPN".to_string()],
        _ => vec!["Обход DPI".to_string(), "VPN".to_string()],
    }
}

/// Смена действия правила по индексу меню чипа: пути — по умолчанию для
/// нового действия, порог/пауза/возврат сохраняются.
pub fn rule_cycle_action(rules: &mut [RuleItem], index: usize, action_index: usize) {
    let Some(action) = RULE_ACTIONS.get(action_index) else {
        return;
    };
    let Some(rule) = rules.get_mut(index) else {
        return;
    };
    rule.action = (*action).to_string();
    rule.paths = rule_default_paths(&rule.action);
}

/// Перемещение пути правила вверх/вниз; на границе — без изменений.
pub fn move_path(rules: &mut [RuleItem], index: usize, path: usize, up: bool) {
    let Some(rule) = rules.get_mut(index) else {
        return;
    };
    if up && path > 0 {
        rule.paths.swap(path, path - 1);
    } else if !up && path + 1 < rule.paths.len() {
        rule.paths.swap(path, path + 1);
    }
}

/// Циклическая смена чипа «Порог ошибок» (1 → 2 → 3 → 5 → 1).
pub fn cycle_fail_threshold(rule: &mut RuleItem) {
    let position = RULE_FAIL_THRESHOLDS
        .iter()
        .position(|value| *value == rule.fail_threshold)
        .unwrap_or(0);
    rule.fail_threshold = RULE_FAIL_THRESHOLDS[(position + 1) % RULE_FAIL_THRESHOLDS.len()];
}

/// Циклическая смена чипа «Пауза перед повтором» (15 → 30 → 60 → 120 → 15).
pub fn cycle_retry_pause_sec(rule: &mut RuleItem) {
    let position = RULE_RETRY_PAUSES
        .iter()
        .position(|value| *value == rule.retry_pause_sec)
        .unwrap_or(0);
    rule.retry_pause_sec = RULE_RETRY_PAUSES[(position + 1) % RULE_RETRY_PAUSES.len()];
}

/// Переключатель «Вернуться при восстановлении» выбранного правила.
pub fn toggle_return_on_recovery(rule: &mut RuleItem) {
    rule.return_on_recovery = !rule.return_on_recovery;
}

/// «+ Правило»: новое правило в конец; если «Другие назначения» последняя —
/// вставка перед ней. Номера пересчитываются.
pub fn add_rule(rules: &mut Vec<RuleItem>) {
    let fresh = RuleItem {
        num: 0,
        name: "Новое правило".to_string(),
        subtitle: "Общее правило".to_string(),
        action: "Авто".to_string(),
        paths: rule_default_paths("Авто"),
        fail_threshold: 3,
        retry_pause_sec: 60,
        return_on_recovery: true,
    };
    let position = if rules
        .last()
        .is_some_and(|last| last.name.trim() == "Другие назначения")
    {
        rules.len() - 1
    } else {
        rules.len()
    };
    rules.insert(position, fresh);
    renumber(rules);
}

/// Номера правил — позиции в списке (1-based).
pub fn renumber(rules: &mut [RuleItem]) {
    for (index, rule) in rules.iter_mut().enumerate() {
        rule.num = index + 1;
    }
}

/// Метка правила: имя либо «Правило NN» при пустом имени.
pub fn rule_label(rule: &RuleItem) -> String {
    if rule.name.trim().is_empty() {
        format!("Правило {:02}", rule.num)
    } else {
        rule.name.clone()
    }
}

/// Заголовок правой панели: «{Имя} · порядок путей».
pub fn rule_panel_title(rules: &[RuleItem], selected: usize) -> String {
    match rules.get(selected) {
        Some(rule) => format!("{} · порядок путей", rule_label(rule)),
        None => "Порядок путей".to_string(),
    }
}

/// Текст баннера проверки: сообщение + подсказка «как исправить».
pub fn rule_issue_banner(issue: &RuleIssue) -> String {
    format!("{}. {}", issue.message, issue.how_to_fix)
}

/// Домен правила из подписи («Домен · …»); у прочих подписей домена нет.
fn rule_domain(rule: &RuleItem) -> Option<&str> {
    rule.subtitle
        .strip_prefix("Домен · ")
        .map(str::trim)
        .filter(|domain| !domain.is_empty())
}

// ---- Экран 24 «Настроить главную» (ТЗ R27) ----
// Конструктор раскладки главной: пресеты, добавление/удаление/перемещение
// плиток, предпросмотр, сохранение локально (`home_layout`). Раскладка не
// шлёт сетевых команд: обработчики экрана не кладут намерения в очередь.

/// Плитка раскладки: kind (связь с каталогом типов), заголовок, подпись
/// («Верхняя строка»/«Внизу страницы») и признак выбранной.
#[derive(Debug, Clone, PartialEq)]
pub struct HomeTileItem {
    pub kind: String,
    pub title: String,
    pub caption: String,
    pub selected: bool,
}

/// Строка библиотеки плиток: kind, заголовок и признак «Добавлено»
/// (плитка уже в раскладке).
#[derive(Debug, Clone, PartialEq)]
pub struct HomeLibraryItem {
    pub kind: String,
    pub title: String,
    pub added: bool,
}

/// Пресет раскладки: id и заголовок для выпадающего списка.
#[derive(Debug, Clone, PartialEq)]
pub struct HomePresetItem {
    pub id: String,
    pub title: String,
}

/// Данные экрана 24: пресет и его список, раскладка, библиотека, флаг
/// изменений, баннер восстановления, тост (с временем показа — 3 с) и
/// предпросмотр.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct Screen24Data {
    pub preset: String,
    pub presets: Vec<HomePresetItem>,
    pub preset_open: bool,
    pub tiles: Vec<HomeTileItem>,
    pub library: Vec<HomeLibraryItem>,
    pub dirty: bool,
    pub banner: String,
    pub toast: String,
    pub toast_at: Option<std::time::Instant>,
    pub preview_open: bool,
    pub selected: usize,
}

/// Каталог типов плиток фикстуры: [(kind, title, caption)].
pub fn home24_types(fixture: &Value) -> Vec<(String, String, String)> {
    fixture["tile_types"]
        .as_array()
        .map(|types| {
            types
                .iter()
                .map(|type_| {
                    (
                        type_["kind"].as_str().unwrap_or_default().to_string(),
                        type_["title"].as_str().unwrap_or_default().to_string(),
                        type_["caption"].as_str().unwrap_or_default().to_string(),
                    )
                })
                .collect()
        })
        .unwrap_or_default()
}

/// Id пресетов фикстуры (для разбора файла раскладки).
pub fn home24_preset_ids(fixture: &Value) -> Vec<String> {
    fixture["presets"]
        .as_array()
        .map(|presets| {
            presets
                .iter()
                .map(|preset| preset["id"].as_str().unwrap_or_default().to_string())
                .collect()
        })
        .unwrap_or_default()
}

/// Kind-ы пресета фикстуры; неизвестный пресет — пустой список.
pub fn home24_preset_tiles(fixture: &Value, preset_id: &str) -> Vec<String> {
    fixture["presets"]
        .as_array()
        .and_then(|presets| {
            presets.iter().find_map(|preset| {
                (preset["id"].as_str() == Some(preset_id)).then(|| {
                    preset["tiles"]
                        .as_array()
                        .map(|tiles| {
                            tiles
                                .iter()
                                .filter_map(Value::as_str)
                                .map(str::to_string)
                                .collect()
                        })
                        .unwrap_or_default()
                })
            })
        })
        .unwrap_or_default()
}

/// Плитки из kind-ов по каталогу типов фикстуры.
fn home24_tiles_from_kinds(fixture: &Value, kinds: &[String]) -> Vec<HomeTileItem> {
    let types = home24_types(fixture);
    kinds
        .iter()
        .filter_map(|kind| {
            types
                .iter()
                .find(|(type_kind, _, _)| type_kind == kind)
                .map(|(type_kind, title, caption)| HomeTileItem {
                    kind: type_kind.clone(),
                    title: title.clone(),
                    caption: caption.clone(),
                    selected: false,
                })
        })
        .collect()
}

/// Признак «Добавлено» у строк библиотеки: kind есть в раскладке.
fn home24_refresh_library(data: &mut Screen24Data, fixture: &Value) {
    let titles: Vec<(String, String)> = fixture["library"]
        .as_array()
        .map(|library| {
            library
                .iter()
                .filter_map(Value::as_str)
                .filter_map(|kind| {
                    home24_types(fixture)
                        .into_iter()
                        .find(|(type_kind, _, _)| type_kind == kind)
                        .map(|(_, title, _)| (kind.to_string(), title))
                })
                .collect()
        })
        .unwrap_or_default();
    data.library = titles
        .into_iter()
        .map(|(kind, title)| {
            let added = data.tiles.iter().any(|tile| tile.kind == kind);
            HomeLibraryItem { kind, title, added }
        })
        .collect();
}

/// Эталонное состояние 24.png: пресет «Простой» (три плитки), выбрана
/// «Схема маршрутов» (вторая), изменений нет.
pub fn screen_24_fixture() -> Screen24Data {
    let fixture = fixtures::screen_24();
    let mut data = Screen24Data {
        preset: "simple".to_string(),
        presets: fixture["presets"]
            .as_array()
            .map(|presets| {
                presets
                    .iter()
                    .map(|preset| HomePresetItem {
                        id: preset["id"].as_str().unwrap_or_default().to_string(),
                        title: preset["title"].as_str().unwrap_or_default().to_string(),
                    })
                    .collect()
            })
            .unwrap_or_default(),
        preset_open: false,
        tiles: home24_tiles_from_kinds(&fixture, &home24_preset_tiles(&fixture, "simple")),
        library: Vec::new(),
        dirty: false,
        banner: String::new(),
        toast: String::new(),
        toast_at: None,
        preview_open: false,
        selected: 1,
    };
    home24_sync_selected(&mut data);
    home24_refresh_library(&mut data, &fixture);
    data
}

/// Флаг selected следует за `selected` (после смены пресета/удаления/отмены).
fn home24_sync_selected(data: &mut Screen24Data) {
    for (index, tile) in data.tiles.iter_mut().enumerate() {
        tile.selected = index == data.selected;
    }
}

/// Смена пресета: раскладка заменяется плитками пресета, изменений много.
pub fn home24_apply_preset(data: &mut Screen24Data, fixture: &Value, preset_id: &str) {
    let Some(preset) = data.presets.iter().find(|preset| preset.id == preset_id) else {
        return;
    };
    data.preset = preset.id.clone();
    data.preset_open = false;
    let kinds = home24_preset_tiles(fixture, preset_id);
    data.tiles = home24_tiles_from_kinds(fixture, &kinds);
    data.selected = data.selected.min(data.tiles.len().saturating_sub(1));
    home24_sync_selected(data);
    data.dirty = true;
    home24_refresh_library(data, fixture);
}

/// Клик по плитке: выбор (одна выбранная).
pub fn home24_select(data: &mut Screen24Data, index: usize) {
    if index >= data.tiles.len() {
        return;
    }
    for other in data.tiles.iter_mut() {
        other.selected = false;
    }
    data.tiles[index].selected = true;
    data.selected = index;
}

/// «+» библиотеки: плитка в конец раскладки; уже в раскладке — не дублируется.
pub fn home24_add(data: &mut Screen24Data, fixture: &Value, kind: &str) -> bool {
    if data.tiles.iter().any(|tile| tile.kind == kind) {
        return false;
    }
    let Some((_, title, caption)) = home24_types(fixture)
        .into_iter()
        .find(|(type_kind, _, _)| type_kind == kind)
    else {
        return false;
    };
    data.tiles.push(HomeTileItem {
        kind: kind.to_string(),
        title,
        caption,
        selected: false,
    });
    data.dirty = true;
    home24_refresh_library(data, fixture);
    true
}

/// «Выше»/«Ниже»: перемещение выбранной плитки; на границе — без изменений.
pub fn home24_move(data: &mut Screen24Data, up: bool) {
    let index = data.selected;
    if up && index > 0 {
        data.tiles.swap(index, index - 1);
        data.selected = index - 1;
    } else if !up && index + 1 < data.tiles.len() {
        data.tiles.swap(index, index + 1);
        data.selected = index + 1;
    } else {
        return;
    }
    data.dirty = true;
}

/// «Убрать»: удаление выбранной; у последней плитки — предупреждение
/// «Раскладка станет пустой».
pub fn home24_remove(data: &mut Screen24Data, fixture: &Value) {
    if data.tiles.is_empty() {
        return;
    }
    let index = data.selected.min(data.tiles.len() - 1);
    data.tiles.remove(index);
    data.selected = index.min(data.tiles.len().saturating_sub(1));
    if data.tiles.is_empty() {
        data.banner = "Раскладка станет пустой".to_string();
    }
    home24_sync_selected(data);
    data.dirty = true;
    home24_refresh_library(data, fixture);
}

/// «Сохранить»: атомарная запись файла; тост «Сохранено» на 3 с, изменений нет.
pub fn home24_save(data: &mut Screen24Data, path: &std::path::Path) -> std::io::Result<()> {
    let kinds: Vec<String> = data.tiles.iter().map(|tile| tile.kind.clone()).collect();
    let layout = crate::home_layout::HomeLayout {
        schema: crate::home_layout::SCHEMA,
        preset: data.preset.clone(),
        tiles: kinds,
    };
    crate::home_layout::save_atomic(path, &layout)?;
    data.toast = "Сохранено".to_string();
    data.toast_at = Some(std::time::Instant::now());
    data.dirty = false;
    Ok(())
}

/// «Отменить»: перечитать сохранённое состояние (или пресет по умолчанию);
/// при восстановлении — баннер.
pub fn home24_cancel(data: &mut Screen24Data, fixture: &Value, path: &std::path::Path) {
    let preset_ids = home24_preset_ids(fixture);
    let presets: Vec<&str> = preset_ids.iter().map(String::as_str).collect();
    let types = home24_types(fixture);
    let kinds: Vec<&str> = types.iter().map(|(kind, _, _)| kind.as_str()).collect();
    let fallback_kinds = home24_preset_tiles(fixture, "simple");
    let fallback = crate::home_layout::HomeLayout {
        schema: crate::home_layout::SCHEMA,
        preset: "simple".to_string(),
        tiles: fallback_kinds,
    };
    let (layout, restored) = crate::home_layout::load(path, &presets, &kinds, &fallback);
    data.preset = layout.preset.clone();
    data.tiles = home24_tiles_from_kinds(fixture, &layout.tiles);
    data.selected = data.selected.min(data.tiles.len().saturating_sub(1));
    home24_sync_selected(data);
    data.preset_open = false;
    data.dirty = false;
    data.banner = if restored {
        "Раскладка восстановлена по умолчанию".to_string()
    } else {
        String::new()
    };
    home24_refresh_library(data, fixture);
}

/// Начальное состояние экрана: сохранённая раскладка либо пресет «Простой»
/// (повреждённый файл — баннер восстановления).
pub fn home24_init(fixture: &Value) -> Screen24Data {
    let mut data = screen_24_fixture();
    home24_cancel(&mut data, fixture, &crate::home_layout::default_path());
    data
}

/// Заголовок пресета по id (для чипа «Простой ▼»).
pub fn home24_preset_title<'a>(data: &'a Screen24Data, preset_id: &str) -> &'a str {
    data.presets
        .iter()
        .find(|preset| preset.id == preset_id)
        .map_or("Простой", |preset| preset.title.as_str())
}

// ---- Экран 28 «Сценарии» (ТЗ R28) ----
// Предложение профиля при запуске программы или смене сети: список
// сценариев с тумблерами и редактор выбранного. В контракте ядра методов
// scenarios.* нет — поведение локальное (FIXTURE), хранение локальное
// (`scenarios`); сетевых команд нет.

/// Строка списка «Мои сценарии»: заголовок, подпись (пересчитывается из
/// полей), тумблер `enabled` и признак выбранной строки.
#[derive(Debug, Clone, PartialEq)]
pub struct ScenarioItem {
    pub id: String,
    pub title: String,
    pub caption: String,
    pub enabled: bool,
    pub trigger: String,
    pub action: String,
    pub profile: String,
    pub return_prev: bool,
    pub selected: bool,
}

/// Данные экрана 28: список, индекс выбранного, флаг изменений, баннер
/// восстановления и тост (со временем показа — 3 с).
#[derive(Debug, Clone, PartialEq, Default)]
pub struct Screen28Data {
    pub items: Vec<ScenarioItem>,
    pub selected: usize,
    pub dirty: bool,
    pub banner: String,
    pub toast: String,
    pub toast_at: Option<std::time::Instant>,
}

/// Каталоги фикстуры экрана 28: триггеры, действия, профили.
pub fn screen_28_catalogs(fixture: &Value) -> (Vec<String>, Vec<String>, Vec<String>) {
    let strings = |key: &str| {
        fixture[key]
            .as_array()
            .map(|values| {
                values
                    .iter()
                    .filter_map(Value::as_str)
                    .map(str::to_string)
                    .collect()
            })
            .unwrap_or_default()
    };
    (strings("triggers"), strings("actions"), strings("profiles"))
}

/// Строка списка из сохранённого сценария: заголовок — из каталога
/// фикстуры по id (сценарий, созданный на экране 44, — «Новый сценарий»),
/// подпись пересчитана.
fn screen_28_item(fixture: &Value, scenario: &crate::scenarios::StoredScenario) -> ScenarioItem {
    let title = fixture["scenarios"]
        .as_array()
        .and_then(|scenarios| {
            scenarios.iter().find_map(|item| {
                (item["id"].as_str() == Some(scenario.id.as_str()))
                    .then(|| item["title"].as_str().unwrap_or_default().to_string())
            })
        })
        .unwrap_or_else(|| "Новый сценарий".to_string());
    ScenarioItem {
        id: scenario.id.clone(),
        title,
        caption: crate::scenarios::caption(&scenario.trigger, &scenario.action, &scenario.profile),
        enabled: scenario.enabled,
        trigger: scenario.trigger.clone(),
        action: scenario.action.clone(),
        profile: scenario.profile.clone(),
        return_prev: scenario.return_prev,
        selected: false,
    }
}

/// Файл из строк списка: priority — позиция в списке.
fn screen_28_store(data: &Screen28Data) -> crate::scenarios::ScenarioStore {
    crate::scenarios::ScenarioStore {
        schema: crate::scenarios::SCHEMA,
        scenarios: data
            .items
            .iter()
            .enumerate()
            .map(|(index, item)| crate::scenarios::StoredScenario {
                id: item.id.clone(),
                enabled: item.enabled,
                trigger: item.trigger.clone(),
                action: item.action.clone(),
                profile: item.profile.clone(),
                return_prev: item.return_prev,
                priority: (index + 1) as u64,
            })
            .collect(),
    }
}

/// Эталонное состояние 28.png: три сценария (первый выбран; первый и второй
/// включены, третий выключен), изменений нет.
pub fn screen_28_fixture() -> Screen28Data {
    let fixture = fixtures::screen_28();
    let mut data = Screen28Data {
        items: fixture["scenarios"]
            .as_array()
            .map(|scenarios| {
                scenarios
                    .iter()
                    .map(|scenario| ScenarioItem {
                        id: scenario["id"].as_str().unwrap_or_default().to_string(),
                        title: scenario["title"].as_str().unwrap_or_default().to_string(),
                        caption: crate::scenarios::caption(
                            scenario["trigger"].as_str().unwrap_or_default(),
                            scenario["action"].as_str().unwrap_or_default(),
                            scenario["profile"].as_str().unwrap_or_default(),
                        ),
                        enabled: scenario["enabled"].as_bool().unwrap_or(false),
                        trigger: scenario["trigger"].as_str().unwrap_or_default().to_string(),
                        action: scenario["action"].as_str().unwrap_or_default().to_string(),
                        profile: scenario["profile"].as_str().unwrap_or_default().to_string(),
                        return_prev: scenario["return_prev"].as_bool().unwrap_or(false),
                        selected: false,
                    })
                    .collect()
            })
            .unwrap_or_default(),
        selected: 0,
        dirty: false,
        banner: String::new(),
        toast: String::new(),
        toast_at: None,
    };
    screen_28_sync_selected(&mut data);
    data
}

/// Флаг selected следует за `selected`.
fn screen_28_sync_selected(data: &mut Screen28Data) {
    for (index, item) in data.items.iter_mut().enumerate() {
        item.selected = index == data.selected;
    }
}

/// Начальное состояние: сохранённые сценарии либо дефолт фикстуры;
/// повреждённый файл — дефолт и баннер восстановления.
pub fn screen_28_init(fixture: &Value, path: &std::path::Path) -> Screen28Data {
    let (fixture_triggers, fixture_actions, profiles) = screen_28_catalogs(fixture);
    // Каталог формы 44 добавляется к известным: сценарии, сохранённые из
    // формы, не должны отбрасываться при чтении файла.
    let mut triggers = fixture_triggers;
    for event in NEW_SCENARIO_EVENTS {
        if !triggers.iter().any(|trigger| trigger == event) {
            triggers.push(event.to_string());
        }
    }
    let mut actions = fixture_actions;
    for action in NEW_SCENARIO_ACTIONS {
        if !actions.iter().any(|known| known == action) {
            actions.push(action.to_string());
        }
    }
    let triggers: Vec<&str> = triggers.iter().map(String::as_str).collect();
    let actions: Vec<&str> = actions.iter().map(String::as_str).collect();
    let profiles: Vec<&str> = profiles.iter().map(String::as_str).collect();
    let fallback = crate::scenarios::ScenarioStore {
        schema: crate::scenarios::SCHEMA,
        scenarios: fixtures::screen_28()["scenarios"]
            .as_array()
            .map(|scenarios| {
                scenarios
                    .iter()
                    .map(|scenario| crate::scenarios::StoredScenario {
                        id: scenario["id"].as_str().unwrap_or_default().to_string(),
                        enabled: scenario["enabled"].as_bool().unwrap_or(false),
                        trigger: scenario["trigger"].as_str().unwrap_or_default().to_string(),
                        action: scenario["action"].as_str().unwrap_or_default().to_string(),
                        profile: scenario["profile"].as_str().unwrap_or_default().to_string(),
                        return_prev: scenario["return_prev"].as_bool().unwrap_or(false),
                        priority: scenario["priority"].as_u64().unwrap_or(0),
                    })
                    .collect()
            })
            .unwrap_or_default(),
    };
    let (store, restored) = crate::scenarios::load(path, &triggers, &actions, &profiles, &fallback);
    let mut data = Screen28Data {
        items: store
            .scenarios
            .iter()
            .map(|scenario| screen_28_item(fixture, scenario))
            .collect(),
        selected: 0,
        dirty: false,
        banner: if restored {
            "Сценарии восстановлены по умолчанию".to_string()
        } else {
            String::new()
        },
        toast: String::new(),
        toast_at: None,
    };
    screen_28_sync_selected(&mut data);
    data
}

/// Клик по строке списка: выбор (одна выбранная).
pub fn screen_28_select(data: &mut Screen28Data, index: usize) {
    if index >= data.items.len() {
        return;
    }
    data.selected = index;
    screen_28_sync_selected(data);
}

/// Тумблер списка: сразу меняет `enabled`; изменения сохраняются кнопкой
/// «Сохранить» (флаг dirty).
pub fn screen_28_toggle(data: &mut Screen28Data, index: usize) {
    let Some(item) = data.items.get_mut(index) else {
        return;
    };
    item.enabled = !item.enabled;
    data.dirty = true;
}

/// Циклическая смена поля выбранного сценария (поле-выбор «▼»): значение
/// переходит в следующее каталога; изменений много.
fn screen_28_cycle(
    data: &mut Screen28Data,
    options: &[String],
    current: &str,
    set: impl Fn(&mut ScenarioItem, String),
) {
    let Some(item) = data.items.get_mut(data.selected) else {
        return;
    };
    if options.is_empty() {
        return;
    }
    let index = options
        .iter()
        .position(|option| option == current)
        .unwrap_or(0);
    set(item, options[(index + 1) % options.len()].clone());
    data.dirty = true;
}

/// Поле «Когда»: следующий триггер.
pub fn screen_28_cycle_trigger(data: &mut Screen28Data, options: &[String]) {
    let current = data
        .items
        .get(data.selected)
        .map(|item| item.trigger.clone())
        .unwrap_or_default();
    screen_28_cycle(data, options, &current, |item, value| item.trigger = value);
}

/// Поле «Действие»: следующее действие.
pub fn screen_28_cycle_action(data: &mut Screen28Data, options: &[String]) {
    let current = data
        .items
        .get(data.selected)
        .map(|item| item.action.clone())
        .unwrap_or_default();
    screen_28_cycle(data, options, &current, |item, value| item.action = value);
}

/// Поле «Профиль»: следующий профиль.
pub fn screen_28_cycle_profile(data: &mut Screen28Data, options: &[String]) {
    let current = data
        .items
        .get(data.selected)
        .map(|item| item.profile.clone())
        .unwrap_or_default();
    screen_28_cycle(data, options, &current, |item, value| item.profile = value);
}

/// Тумблер «Вернуть предыдущий» в редакторе.
pub fn screen_28_toggle_return(data: &mut Screen28Data) {
    let Some(item) = data.items.get_mut(data.selected) else {
        return;
    };
    item.return_prev = !item.return_prev;
    data.dirty = true;
}

/// «Сохранить»: атомарная запись файла, пересчёт подписей строк, тост
/// «Сохранено» на 3 с, изменений нет.
pub fn screen_28_save(data: &mut Screen28Data, path: &std::path::Path) -> std::io::Result<()> {
    crate::scenarios::save_atomic(path, &screen_28_store(data))?;
    for item in data.items.iter_mut() {
        item.caption = crate::scenarios::caption(&item.trigger, &item.action, &item.profile);
    }
    data.toast = "Сохранено".to_string();
    data.toast_at = Some(std::time::Instant::now());
    data.dirty = false;
    Ok(())
}

// ---- Экран 44 «Создать сценарий» (ТЗ R44) ----
// Модалка поверх экрана 28: событие → действие «предложить»; новые
// сценарии всегда выключены (A5); хранение локальное (scenarios.json R28);
// сетевых команд нет.

/// Каталог формы 44: события и действия (профили — каталог фикстуры 28).
pub const NEW_SCENARIO_EVENTS: [&str; 5] = [
    "Запуск программы",
    "Закрытие программы",
    "Подключение к сети",
    "Расписание",
    "Горячая клавиша",
];
pub const NEW_SCENARIO_ACTIONS: [&str; 2] = ["Предложить переключение", "Применить профиль"];
/// Программы-заглушки для «Обзор ...» (локальный мини-список).
pub const NEW_SCENARIO_PROGRAMS: [&str; 4] = ["OBS Studio", "Steam", "Discord", "Браузер"];

/// Форма «Создать сценарий»: событие, значение поля события, профиль,
/// действие, тумблер «вернуть предыдущий», ошибка валидации и пикер.
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct NewScenarioForm {
    pub open: bool,
    pub event_kind: String,
    pub program: String,
    pub network: String,
    pub time: String,
    pub hotkey: String,
    pub profile: String,
    pub action: String,
    pub return_prev: bool,
    pub error: String,
    pub picker_open: bool,
}

/// Открыть диалог с эталонными значениями (44.png): событие «Запуск
/// программы», программа «OBS Studio», профиль «Стриминг», действие
/// «Предложить переключение», тумблер включён.
pub fn new_scenario_form_open() -> NewScenarioForm {
    NewScenarioForm {
        open: true,
        event_kind: NEW_SCENARIO_EVENTS[0].to_string(),
        program: "OBS Studio".to_string(),
        profile: "Стриминг".to_string(),
        action: NEW_SCENARIO_ACTIONS[0].to_string(),
        return_prev: true,
        ..Default::default()
    }
}

/// Закрыть без изменений (отмена/Esc/клик по фону).
pub fn new_scenario_form_close(form: &mut NewScenarioForm) {
    *form = NewScenarioForm::default();
}

/// Подпись поля значения: у событий с программой — «Программа», у
/// остальных — «Сеть»/«Время»/«Клавиши».
pub fn new_scenario_value_label(event: &str) -> &'static str {
    match event {
        "Запуск программы" | "Закрытие программы" => "Программа",
        "Подключение к сети" => "Сеть",
        "Расписание" => "Время",
        _ => "Клавиши",
    }
}

/// Текущее значение поля события (программа/сеть/время/клавиши).
pub fn new_scenario_value(form: &NewScenarioForm) -> String {
    match form.event_kind.as_str() {
        "Запуск программы" | "Закрытие программы" => {
            form.program.clone()
        }
        "Подключение к сети" => form.network.clone(),
        "Расписание" => form.time.clone(),
        _ => form.hotkey.clone(),
    }
}

/// Записать значение поля события (LineEdit «edited»).
pub fn new_scenario_set_value(form: &mut NewScenarioForm, value: &str) {
    match form.event_kind.as_str() {
        "Запуск программы" | "Закрытие программы" => {
            form.program = value.to_string()
        }
        "Подключение к сети" => form.network = value.to_string(),
        "Расписание" => form.time = value.to_string(),
        _ => form.hotkey = value.to_string(),
    }
    form.error = new_scenario_validate(form);
}

/// Циклическая смена поля-выбора формы (как [`screen_28_cycle`]).
fn new_scenario_cycle(
    form: &mut NewScenarioForm,
    options: &[&str],
    current: &str,
    set: impl Fn(&mut NewScenarioForm, String),
) {
    if options.is_empty() {
        return;
    }
    let index = options
        .iter()
        .position(|option| *option == current)
        .unwrap_or(0);
    set(form, options[(index + 1) % options.len()].to_string());
    form.error = new_scenario_validate(form);
}

/// Поле «Событие»: следующее событие каталога.
pub fn new_scenario_cycle_event(form: &mut NewScenarioForm) {
    let current = form.event_kind.clone();
    new_scenario_cycle(form, &NEW_SCENARIO_EVENTS, &current, |form, value| {
        form.event_kind = value
    });
}

/// Поле «Профиль»: следующий профиль каталога фикстуры 28.
pub fn new_scenario_cycle_profile(form: &mut NewScenarioForm) {
    let profiles = screen_28_catalogs(&crate::fixtures::screen_28()).2;
    let profiles: Vec<&str> = profiles.iter().map(String::as_str).collect();
    let current = form.profile.clone();
    new_scenario_cycle(form, &profiles, &current, |form, value| {
        form.profile = value
    });
}

/// Поле «Действие»: следующее действие каталога.
pub fn new_scenario_cycle_action(form: &mut NewScenarioForm) {
    let current = form.action.clone();
    new_scenario_cycle(form, &NEW_SCENARIO_ACTIONS, &current, |form, value| {
        form.action = value
    });
}

/// Валидация: пустое значение поля события — ошибка под полем (кнопка
/// «Сохранить» блокируется); иначе пусто.
pub fn new_scenario_validate(form: &NewScenarioForm) -> String {
    if new_scenario_value(form).trim().is_empty() {
        let label = match form.event_kind.as_str() {
            "Подключение к сети" => "сеть",
            "Расписание" => "время",
            "Горячая клавиша" => "клавиши",
            _ => "программу",
        };
        return format!("Укажите {label}");
    }
    String::new()
}

/// «Сохранить»: сценарий выключен (A5), подпись из полей, id — uuid v4,
/// priority по порядку; строка добавляется в список и выбирается, файл
/// пишется атомарно, тост 3 с. Ошибка валидации — без изменений.
pub fn new_scenario_save(
    form: &NewScenarioForm,
    data: &mut Screen28Data,
    path: &std::path::Path,
) -> std::io::Result<()> {
    let error = new_scenario_validate(form);
    if !error.is_empty() {
        return Ok(());
    }
    let id = uuid::Uuid::new_v4().to_string();
    let scenario = crate::scenarios::new_from_form(
        &id,
        (data.items.len() + 1) as u64,
        &form.event_kind,
        &form.action,
        &form.profile,
        form.return_prev,
    );
    let caption = crate::scenarios::build_caption(
        &form.event_kind,
        &new_scenario_value(form),
        &form.action,
        &form.profile,
    );
    data.items.push(ScenarioItem {
        id: scenario.id,
        title: "Новый сценарий".to_string(),
        caption,
        enabled: scenario.enabled,
        trigger: scenario.trigger,
        action: scenario.action,
        profile: scenario.profile,
        return_prev: scenario.return_prev,
        selected: false,
    });
    data.selected = data.items.len() - 1;
    screen_28_sync_selected(data);
    crate::scenarios::save_atomic(path, &screen_28_store(data))?;
    data.toast = "Сценарий создан. Включите его в списке.".to_string();
    data.toast_at = Some(std::time::Instant::now());
    Ok(())
}

/// Состояние экрана 33 «Добро пожаловать» (ТЗ R29): признак найденного
/// ядра, имя профиля, локальный тумблер автозапуска (FIXTURE), выбор
/// профиля и видимость модалки первого запуска.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct WelcomeState {
    pub core_found: bool,
    pub profile_name: String,
    pub autostart: bool,
    pub profile_picker_open: bool,
    pub visible: bool,
}

impl Default for WelcomeState {
    fn default() -> Self {
        welcome_init()
    }
}

/// Начальное состояние: профиль из фикстуры («Повседневный»), автозапуск
/// выключен, выбор закрыт; видимость ставит проверка первого запуска
/// (`first_run`).
pub fn welcome_init() -> WelcomeState {
    let fixture = crate::fixtures::screen_33();
    WelcomeState {
        core_found: true,
        profile_name: fixture["profiles"][0]
            .as_str()
            .unwrap_or_default()
            .to_string(),
        autostart: false,
        profile_picker_open: false,
        visible: false,
    }
}

/// Список профилей выбора: имена из фикстуры (ТЗ R29).
pub fn welcome_profiles() -> Vec<String> {
    crate::fixtures::screen_33()["profiles"]
        .as_array()
        .map(|profiles| {
            profiles
                .iter()
                .map(|profile| profile.as_str().unwrap_or_default().to_string())
                .collect()
        })
        .unwrap_or_default()
}

/// Выбор профиля в пикере: подпись меняется, пикер закрывается; индекс вне
/// списка — без изменения.
pub fn welcome_pick_profile(state: &mut WelcomeState, index: usize) {
    let names = welcome_profiles();
    let Some(name) = names.get(index) else {
        return;
    };
    state.profile_name = name.clone();
    state.profile_picker_open = false;
}

/// Фаза диалога выхода (ТЗ R30): ожидание, остановка в полёте, остановка
/// не подтверждена.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ExitPhase {
    Idle,
    Stopping,
    StopFailed,
}

impl ExitPhase {
    /// Индекс фазы для свойства Slint.
    pub fn index(self) -> i32 {
        match self {
            ExitPhase::Idle => 0,
            ExitPhase::Stopping => 1,
            ExitPhase::StopFailed => 2,
        }
    }
}

/// Баннер, когда ядро не подтвердило остановку (ТЗ R30).
pub const EXIT_STOP_NOT_CONFIRMED: &str = "Ядро не подтвердило остановку. Выход отложен.";

/// Состояние диалога «Выйти из Bypass Tray?» (ТЗ R30): видимость, фаза
/// запроса остановки, текст баннера. Опасное действие не по умолчанию:
/// все кнопки outlined, «Отмена» ничего не подтверждает.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ExitDialog {
    pub open: bool,
    pub phase: ExitPhase,
    pub message: String,
}

impl Default for ExitDialog {
    fn default() -> Self {
        Self {
            open: false,
            phase: ExitPhase::Idle,
            message: String::new(),
        }
    }
}

/// Открыть диалог (запрос закрытия окна / команда «Выход»).
pub fn exit_open() -> ExitDialog {
    ExitDialog {
        open: true,
        ..Default::default()
    }
}

/// «Отмена»/Esc: закрыть диалог; во время ожидания подтверждения остановки
/// — игнорировать (возврат false).
pub fn exit_cancel(state: &mut ExitDialog) -> bool {
    if state.phase == ExitPhase::Stopping {
        return false;
    }
    *state = ExitDialog::default();
    true
}

/// «Выйти»: оставить подключение — закрыть диалог и запросить выход
/// приложения без остановки сеанса (ядро продолжает работать).
pub fn exit_leave(state: &mut ExitDialog) -> bool {
    if !state.open || state.phase == ExitPhase::Stopping {
        return false;
    }
    state.open = false;
    true
}

/// «Остановить и выйти»: запросить остановку; во время ожидания повторный
/// клик игнорируется (кнопка заблокирована «Останавливаем…»); после
/// StopFailed повтор возможен.
pub fn exit_stop_and_exit(state: &mut ExitDialog) -> bool {
    if !state.open || state.phase == ExitPhase::Stopping {
        return false;
    }
    state.phase = ExitPhase::Stopping;
    state.message.clear();
    true
}

/// Ack `Applied` остановки: выход подтверждён — диалог закрыт (вызывающий
/// завершает приложение).
pub fn exit_ack_applied(state: &mut ExitDialog) {
    *state = ExitDialog::default();
}

/// Ack с ошибкой/OutcomeUnknown: диалог остаётся открытым, баннер
/// «Выход отложен».
pub fn exit_ack_failed(state: &mut ExitDialog) {
    state.phase = ExitPhase::StopFailed;
    state.message = EXIT_STOP_NOT_CONFIRMED.to_string();
}

/// Состояние модалки «Связь с ядром потеряна» (ТЗ R31, экран 35): видимость,
/// время последнего снимка (None — «время неизвестно»), попытка повтора
/// («Повторяем…»/«Повторить не удалось»).
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct LinkLostDialog {
    pub open: bool,
    pub last_time: Option<String>,
    pub retrying: bool,
    pub retry_failed: bool,
}

/// Эпоха-секунды → ЧЧ:ММ в локальной таймзоне (Windows API); при отказе —
/// пустая строка (текст не строится, время — «время неизвестно»).
#[cfg(windows)]
pub fn format_clock_local(secs: u64) -> String {
    use windows_sys::Win32::Foundation::{FILETIME, SYSTEMTIME};
    use windows_sys::Win32::System::Time::{FileTimeToSystemTime, SystemTimeToTzSpecificLocalTime};
    // FILETIME — 100-нс интервалы от 1601-01-01.
    const EPOCH_OFFSET: u64 = 116_444_736_000_000_000;
    let ticks = secs.saturating_mul(10_000_000) + EPOCH_OFFSET;
    let filetime = FILETIME {
        dwLowDateTime: ticks as u32,
        dwHighDateTime: (ticks >> 32) as u32,
    };
    let zero = SYSTEMTIME {
        wYear: 0,
        wMonth: 0,
        wDayOfWeek: 0,
        wDay: 0,
        wHour: 0,
        wMinute: 0,
        wSecond: 0,
        wMilliseconds: 0,
    };
    let mut utc = zero;
    let mut local = zero;
    // SAFETY: указатели на локальные структуры, API только читает/пишет их.
    unsafe {
        if FileTimeToSystemTime(&filetime, &mut utc) != 0
            && SystemTimeToTzSpecificLocalTime(std::ptr::null(), &utc, &mut local) != 0
        {
            return format!("{:02}:{:02}", local.wHour, local.wMinute);
        }
    }
    String::new()
}

#[cfg(not(windows))]
pub fn format_clock_local(_secs: u64) -> String {
    String::new()
}

/// Время последнего снимка: `last_success_at` — строка как есть, эпоха-секунды
/// — ЧЧ:ММ локально; нет ключа/неизвестный тип — None.
pub fn link_lost_last_time(snapshot: Option<&Value>) -> Option<String> {
    let value = &snapshot?["last_success_at"];
    if let Some(text) = value.as_str() {
        return Some(text.to_string());
    }
    let secs = value.as_u64()?;
    let clock = format_clock_local(secs);
    if clock.is_empty() { None } else { Some(clock) }
}

/// Открыть модалку: время — из снимка; попытка повтора не начата.
pub fn link_lost_open(snapshot: Option<&Value>) -> LinkLostDialog {
    LinkLostDialog {
        open: true,
        last_time: link_lost_last_time(snapshot),
        retrying: false,
        retry_failed: false,
    }
}

/// Текст модалки: префикс «Повторить не удалось.» после неудачного повтора;
/// без времени — «Время неизвестно. Текущее состояние сеанса неизвестно.».
pub fn link_lost_body(state: &LinkLostDialog) -> String {
    let base = match state.last_time.as_deref() {
        Some(time) => {
            format!("Последние данные получены в {time}. Текущее состояние сеанса неизвестно.")
        }
        None => "Время неизвестно. Текущее состояние сеанса неизвестно.".to_string(),
    };
    if state.retry_failed {
        format!("Повторить не удалось. {base}")
    } else {
        base
    }
}

/// «Повторить»: сброс backoff и запрос подключения — один раз, пока попытка
/// в полёте повторный клик игнорируется (кнопка заблокирована «Повторяем…»).
pub fn link_lost_retry(state: &mut LinkLostDialog) -> bool {
    if !state.open || state.retrying {
        return false;
    }
    state.retrying = true;
    state.retry_failed = false;
    true
}

/// 5 с без успеха: кнопка снова активна, в тексте «Повторить не удалось».
pub fn link_lost_retry_failed(state: &mut LinkLostDialog) {
    state.retrying = false;
    state.retry_failed = true;
}

/// Новый успешный снимок: модалка закрыта (связь восстановлена).
pub fn link_lost_success(state: &mut LinkLostDialog) {
    *state = LinkLostDialog::default();
}

/// Esc: закрыть модалку (не подтверждение опасного действия); баннер о
/// потере связи остаётся на экране — вызывающий не переоткрывает модалку.
pub fn link_lost_cancel(state: &mut LinkLostDialog) {
    state.open = false;
}

// ---- Экран 36 «Разрешить VPN один раз?» (ТЗ R32) ----
// Решение ядра `routing.action_required`: окно поверх затемнённой схемы
// Главная→Схема. Токен живёт только в состоянии и в намерении
// `routing.respond` — в журнал, тосты и баннеры не попадает.

/// Баннеры экрана 36 (ТЗ R32): истечение срока, смена ситуации, закрытие
/// без отправки.
pub const VPN_EXPIRED_BANNER: &str = "Срок действия решения истёк";
pub const VPN_CHANGED_BANNER: &str = "Ситуация изменилась. Решение больше не требуется.";
pub const VPN_SKIPPED_BANNER: &str = "Решение пропущено";
/// Тосты экрана 36: разрешение и пропуск решения.
pub const VPN_ALLOW_ONCE_TOAST: &str = "Разрешено один раз для этого назначения";
pub const VPN_SKIPPED_TOAST: &str = "Решение пропущено";

/// Действие подтверждения `routing.respond` (значения контракта).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum VpnAction {
    AllowOnce,
    ChangeProfile,
    Ignore,
}

impl VpnAction {
    /// Значение контракта: элемент `allowed_actions` и тело `routing.respond`.
    pub fn wire(self) -> &'static str {
        match self {
            Self::AllowOnce => "allow_once",
            Self::ChangeProfile => "change_profile",
            Self::Ignore => "ignore",
        }
    }
}

/// Состояние модалки «Разрешить VPN один раз?» (ТЗ R32): решение ядра
/// `routing.action_required`. `token` — только здесь и в намерении.
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct VpnPrompt {
    pub open: bool,
    pub token: String,
    pub network: String,
    pub config_rev: u64,
    pub generation: String,
    pub deadline_secs: u32,
    pub allowed: Vec<String>,
    /// Момент открытия: отсчёт срока действия (опрос раз в 100 мс).
    pub started_at: Option<std::time::Instant>,
    /// `routing.respond` в полёте: кнопки заблокированы «Отправляем…».
    pub sending: bool,
    /// Действие в полёте: `Applied` закрывает окно по его виду.
    pub pending_action: Option<VpnAction>,
}

/// Видимость кнопок и отсчёт для Slint: кнопки только из `allowed`;
/// пустой список — только «Пропустить» как безопасное закрытие.
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct VpnPromptView {
    pub open: bool,
    pub remaining: String,
    pub allow: bool,
    pub change: bool,
    pub skip: bool,
    pub sending: bool,
}

/// Вид модалки: отсчёт в секундах и признаки кнопок по `allowed`.
pub fn vpn_prompt_view(state: &VpnPrompt, remaining_secs: u32) -> VpnPromptView {
    VpnPromptView {
        open: state.open,
        remaining: vpn_prompt_remaining_text(remaining_secs),
        allow: vpn_prompt_allowed(state, VpnAction::AllowOnce),
        change: vpn_prompt_allowed(state, VpnAction::ChangeProfile),
        skip: vpn_prompt_allowed(state, VpnAction::Ignore),
        sending: state.sending,
    }
}

/// Действие разрешено ядром: есть в `allowed`; пустой список — только
/// «Пропустить» как безопасное закрытие.
pub fn vpn_prompt_allowed(state: &VpnPrompt, action: VpnAction) -> bool {
    if state.allowed.is_empty() {
        return action == VpnAction::Ignore;
    }
    state.allowed.iter().any(|item| item == action.wire())
}

/// Отсчёт срока действия: «Осталось M мин S с», менее минуты — «Осталось S с».
pub fn vpn_prompt_remaining_text(secs: u32) -> String {
    if secs < 60 {
        format!("Осталось {secs} с")
    } else {
        format!("Осталось {} мин {} с", secs / 60, secs % 60)
    }
}

/// Оставшиеся секунды: срок минус прошедшие с открытия.
pub fn vpn_prompt_remaining(state: &VpnPrompt, elapsed_secs: u32) -> u32 {
    state.deadline_secs.saturating_sub(elapsed_secs)
}

/// Событие `routing.action_required`: смена сети или поколения закрывает
/// окно без отправки; непустой токен — открывает решение заново; пустой —
/// окно закрыто (решения нет).
pub fn vpn_prompt_event(shared: &mut crate::pipe::Shared, event: &Value) {
    let network = event["network"].as_str().unwrap_or_default().to_string();
    let generation = match &event["generation"] {
        Value::String(text) => text.clone(),
        other => other.to_string(),
    };
    if shared.vpn_prompt.open
        && (network != shared.vpn_prompt.network || generation != shared.vpn_prompt.generation)
    {
        shared.vpn_prompt = VpnPrompt::default();
        shared.vpn_banner = VPN_CHANGED_BANNER.to_string();
        return;
    }
    let token = event["token"].as_str().unwrap_or_default();
    if token.is_empty() {
        shared.vpn_prompt = VpnPrompt::default();
        return;
    }
    let allowed = event["allowed_actions"]
        .as_array()
        .map(|actions| {
            actions
                .iter()
                .filter_map(|action| action.as_str().map(str::to_string))
                .collect()
        })
        .unwrap_or_default();
    shared.vpn_prompt = VpnPrompt {
        open: true,
        token: token.to_string(),
        network,
        config_rev: event["config_rev"].as_u64().unwrap_or(0),
        generation,
        deadline_secs: event["deadline_secs"].as_u64().unwrap_or(0) as u32,
        allowed,
        started_at: Some(std::time::Instant::now()),
        sending: false,
        pending_action: None,
    };
    shared.vpn_banner.clear();
}

/// Клик по кнопке: можно ли отправить `routing.respond`. Пустой `allowed`
/// — только «Пропустить» (закрытие без отправки, см. [`vpn_prompt_skip`]).
/// «Пропустить» закрывает окно сразу; остальные действия ждут ack
/// (`sending` — кнопки заблокированы).
pub fn vpn_prompt_respond(state: &mut VpnPrompt, action: VpnAction) -> bool {
    if !state.open || state.sending || !vpn_prompt_allowed(state, action) {
        return false;
    }
    if action == VpnAction::Ignore {
        state.open = false;
        return true;
    }
    state.sending = true;
    state.pending_action = Some(action);
    true
}

/// Итог «Пропустить»/Esc: `Send` — намерение Ignore и окно закрыто;
/// `Close` — пустой `allowed`, окно закрыто без отправки; `Banner` —
/// закрыто без отправки с баннером «Решение пропущено».
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum VpnSkip {
    Send,
    Close,
    Banner,
}

/// «Пропустить»/Esc: решение закрывается; Ignore отправляется только если
/// разрешён ядром.
pub fn vpn_prompt_skip(state: &mut VpnPrompt) -> VpnSkip {
    if !state.open {
        return VpnSkip::Close;
    }
    if !state.allowed.is_empty() && vpn_prompt_allowed(state, VpnAction::Ignore) {
        state.open = false;
        return VpnSkip::Send;
    }
    let empty = state.allowed.is_empty();
    *state = VpnPrompt::default();
    if empty {
        VpnSkip::Close
    } else {
        VpnSkip::Banner
    }
}

/// Срок истёк: окно закрыто, отправка невозможна; баннер ставит вызывающий.
pub fn vpn_prompt_expire(state: &mut VpnPrompt) {
    *state = VpnPrompt::default();
}

/// Ack `routing.respond` (ТЗ R32): `Applied` — окно закрыто (тост для
/// `allow_once`, переход Маршруты→Профили для `change_profile`); `Busy` —
/// кнопки остаются заблокированными; `StaleRevision`/`Failed` — окно
/// остаётся, баннер с текстом итога и refresh.
pub fn vpn_prompt_ack(shared: &mut crate::pipe::Shared, outcome: &Outcome) {
    if !shared.vpn_prompt.open {
        return;
    }
    match outcome {
        Outcome::Applied { .. } => {
            let action = shared.vpn_prompt.pending_action.take();
            shared.vpn_prompt = VpnPrompt::default();
            shared.toast = match action {
                Some(VpnAction::AllowOnce) => VPN_ALLOW_ONCE_TOAST.to_string(),
                Some(VpnAction::ChangeProfile) => {
                    shared.nav.set_section(1);
                    shared.nav.set_tab(0);
                    String::new()
                }
                _ => String::new(),
            };
        }
        Outcome::Busy => {}
        _ => {
            shared.vpn_prompt.sending = false;
            shared.vpn_prompt.pending_action = None;
            shared.vpn_banner = ack_toast("RespondAction", outcome);
            shared.queue.push_back(crate::pipe::QueuedIntent::Refresh);
        }
    }
}

/// Проверка черновика (START.md A4): пустое имя, дубликат имени/домена,
/// отсутствие путей (в том числе у «Авто»), «Другие назначения» не последняя.
pub fn validate_rules(rules: &[RuleItem]) -> Vec<RuleIssue> {
    let mut issues = Vec::new();
    let mut names: Vec<String> = Vec::new();
    let mut domains: Vec<String> = Vec::new();
    for rule in rules {
        let name = rule.name.trim();
        let label = rule_label(rule);
        if name.is_empty() {
            issues.push(RuleIssue {
                rule: label.clone(),
                message: format!("Правило {:02}: пустое имя", rule.num),
                how_to_fix: "Задайте имя правила.".to_string(),
            });
        } else if names.iter().any(|seen| seen == name) {
            issues.push(RuleIssue {
                rule: label.clone(),
                message: format!("Правило «{name}»: дубликат имени"),
                how_to_fix: "Переименуйте правило.".to_string(),
            });
        } else {
            names.push(name.to_string());
        }
        if let Some(domain) = rule_domain(rule) {
            if domains.iter().any(|seen| seen == domain) {
                issues.push(RuleIssue {
                    rule: label.clone(),
                    message: format!("Правило «{label}»: дубликат домена {domain}"),
                    how_to_fix: "Укажите другой домен.".to_string(),
                });
            } else {
                domains.push(domain.to_string());
            }
        }
        if rule.paths.is_empty() {
            issues.push(RuleIssue {
                rule: label.clone(),
                message: format!("Правило «{label}»: нет доступных путей"),
                how_to_fix: "Добавьте путь или выберите «Напрямую».".to_string(),
            });
        }
    }
    if rules
        .iter()
        .position(|rule| rule.name.trim() == "Другие назначения")
        .is_some_and(|position| position != rules.len() - 1)
    {
        issues.push(RuleIssue {
            rule: "Другие назначения".to_string(),
            message: "Правило «Другие назначения»: не последнее в списке".to_string(),
            how_to_fix: "Переместите правило в конец.".to_string(),
        });
    }
    issues
}

/// Вид экрана «Главная → Схема» (ТЗ R35/R36/R37): переключатель из четырёх
/// сегментов; «Таблица» — экран 26, «Разбор» — экран 27.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ViewKind {
    Schema,
    Traffic,
    Table,
    Explain,
}

/// Подписи сегментов переключателя вида.
pub const VIEW_TITLES: [&str; 4] = ["Схема", "Трафик", "Таблица", "Разбор"];

/// Вид по индексу сегмента.
pub fn view_kind(index: usize) -> ViewKind {
    match index {
        1 => ViewKind::Traffic,
        2 => ViewKind::Table,
        3 => ViewKind::Explain,
        _ => ViewKind::Schema,
    }
}

/// Оси панели «Скорость · Мбит/с» (ТЗ R35): система координат `Path`
/// (viewBox) и пределы осей — 0…60 с и 0…20 Мбит/с.
pub const TRAFFIC_VB_W: f64 = 1000.0;
pub const TRAFFIC_VB_H: f64 = 300.0;
pub const TRAFFIC_MAX_MBPS: f64 = 20.0;
pub const TRAFFIC_SPAN: f64 = 60.0;

/// Строка панели «По маршрутам» (ТЗ R35): имя пути, число потоков и
/// суммарная скорость Мбит/с.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PathRow25 {
    pub name: String,
    pub count: String,
    pub mbps: String,
}

/// Данные экрана 25 «Трафик» (ТЗ R35): сводки, команды ломаных графика,
/// сводка по маршрутам, заметка и признак отсутствия данных («—», не 0).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct TrafficViewData {
    pub summary_rx: String,
    pub summary_tx: String,
    pub flows_count: String,
    pub rx_commands: String,
    pub tx_commands: String,
    pub by_path: Vec<PathRow25>,
    pub note: String,
    pub no_data: bool,
}

/// Поток фикстуры экрана 25: ключи `domain`/`path`/`rx_bps`/`tx_bps`.
pub fn traffic_flows_from(fixture: &Value) -> Vec<crate::traffic::FlowSample> {
    fixture["flows"]
        .as_array()
        .map(|flows| {
            flows
                .iter()
                .map(|flow| crate::traffic::FlowSample {
                    domain: flow["domain"].as_str().unwrap_or_default().to_string(),
                    path: crate::traffic::PathKind::parse(
                        flow["path"].as_str().unwrap_or_default(),
                    ),
                    rx_bps: flow["rx_bps"].as_f64().unwrap_or(0.0),
                    tx_bps: flow["tx_bps"].as_f64().unwrap_or(0.0),
                })
                .collect()
        })
        .unwrap_or_default()
}

/// История фикстуры экрана 25: точки `t`/`rx`/`tx`.
pub fn traffic_history_from(fixture: &Value) -> crate::traffic::SpeedHistory {
    let points = fixture["history"]
        .as_array()
        .map(|history| {
            history
                .iter()
                .map(|point| crate::traffic::SpeedPoint {
                    t_secs: point["t"].as_f64().unwrap_or(0.0),
                    rx_mbps: point["rx"].as_f64().unwrap_or(0.0),
                    tx_mbps: point["tx"].as_f64().unwrap_or(0.0),
                })
                .collect()
        })
        .unwrap_or_default();
    crate::traffic::SpeedHistory::from_points(points)
}

/// Поток из живого ответа `connections.list`: `mode` → путь; `blocked` —
/// не поток (соединение заблокировано, в «Трафике» не показывается).
pub fn traffic_connections_flows(value: &Value) -> Vec<crate::traffic::FlowSample> {
    value["connections"]
        .as_array()
        .map(|connections| {
            connections
                .iter()
                .filter(|connection| connection["mode"].as_str().unwrap_or_default() != "blocked")
                .map(|connection| crate::traffic::FlowSample {
                    domain: connection["domain"]
                        .as_str()
                        .unwrap_or_default()
                        .to_string(),
                    path: crate::traffic::PathKind::parse(
                        connection["mode"].as_str().unwrap_or_default(),
                    ),
                    rx_bps: connection["rx_bps"].as_f64().unwrap_or(0.0),
                    tx_bps: connection["tx_bps"].as_f64().unwrap_or(0.0),
                })
                .collect()
        })
        .unwrap_or_default()
}

/// Данные экрана 25: сводки и ломаные из истории, «По маршрутам» из
/// потоков; пустой список или пустая история — «—» и «Нет данных».
pub fn traffic_view(
    flows: &[crate::traffic::FlowSample],
    history: &crate::traffic::SpeedHistory,
    note: &str,
) -> TrafficViewData {
    let no_data = flows.is_empty() || history.points.is_empty();
    let (rx, tx) = crate::traffic::sums(flows);
    TrafficViewData {
        summary_rx: if no_data {
            "—".to_string()
        } else {
            crate::traffic::format_mbps(rx)
        },
        summary_tx: if no_data {
            "—".to_string()
        } else {
            crate::traffic::format_mbps(tx)
        },
        flows_count: if no_data {
            "—".to_string()
        } else {
            flows.len().to_string()
        },
        rx_commands: crate::traffic::path_commands(
            &history.points,
            TRAFFIC_VB_W,
            TRAFFIC_VB_H,
            TRAFFIC_MAX_MBPS,
            TRAFFIC_SPAN,
        ),
        tx_commands: crate::traffic::path_commands_tx(
            &history.points,
            TRAFFIC_VB_W,
            TRAFFIC_VB_H,
            TRAFFIC_MAX_MBPS,
            TRAFFIC_SPAN,
        ),
        by_path: crate::traffic::by_path(flows)
            .iter()
            .map(|row| PathRow25 {
                name: row.kind.label().to_string(),
                count: crate::traffic::flows_count(row.count),
                mbps: crate::traffic::format_mbps(row.rx_mbps),
            })
            .collect(),
        note: note.to_string(),
        no_data,
    }
}

/// Данные экрана 26 «Активные потоки» (ТЗ R36): строки таблицы с
/// отформатированными скоростями, суммы «Итого», число потоков, время
/// снимка, заметка, индекс выбранной строки (-1 — выбор не задан) и
/// признак пустого списка.
#[derive(Debug, Clone, PartialEq)]
pub struct Screen26Data {
    pub rows: Vec<crate::traffic::FlowRow>,
    pub total_rx: String,
    pub total_tx: String,
    pub count: String,
    pub snapshot: String,
    pub note: String,
    pub selected: i32,
    pub empty: bool,
}

/// Данные экрана 26 из данных таблицы: суммы и число — форматированные,
/// `selected` — индекс строки или -1.
pub fn screen_26_data(table: &crate::traffic::TableData) -> Screen26Data {
    Screen26Data {
        rows: table.rows.clone(),
        total_rx: crate::traffic::format_mbps(table.total_rx),
        total_tx: crate::traffic::format_mbps(table.total_tx),
        count: crate::traffic::flows_count(table.count),
        snapshot: table.snapshot_time.clone(),
        note: table.note.clone(),
        selected: table.selected.map_or(-1, |idx| idx as i32),
        empty: table.rows.is_empty(),
    }
}

/// Статус шага разбора экрана 27 (ТЗ R37): разрешено — accent,
/// недоступно — warning, активен — accent.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ExplainStatus {
    Allowed,
    Unavailable,
    Active,
}

impl ExplainStatus {
    /// Статус из строки ответа; неизвестный — разрешено.
    pub fn parse(text: &str) -> ExplainStatus {
        match text {
            "unavailable" => ExplainStatus::Unavailable,
            "active" => ExplainStatus::Active,
            _ => ExplainStatus::Allowed,
        }
    }

    /// Правая подпись строки: «Разрешено»/«Недоступно»/«Активен».
    pub fn label(self) -> &'static str {
        match self {
            ExplainStatus::Allowed => "Разрешено",
            ExplainStatus::Unavailable => "Недоступно",
            ExplainStatus::Active => "Активен",
        }
    }

    /// 0 — accent-цвет, 1 — warning-цвет.
    pub fn tone(self) -> u8 {
        match self {
            ExplainStatus::Unavailable => 1,
            _ => 0,
        }
    }
}

/// Шаг разбора «Разбора маршрута» (ТЗ R37): номер, заголовок, подпись,
/// статус и пояснение (пустое — строка не раскрывается).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ExplainStep {
    pub index: usize,
    pub title: String,
    pub detail: String,
    pub status: ExplainStatus,
    pub explain: String,
}

/// Данные экрана 27 (ТЗ R37): цель, подпись, шаги, заметка, время
/// проверки, источник, признак пустого разбора и выбранный шаг
/// (-1 — выбор не задан) с его пояснением.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ExplainViewData {
    pub target: String,
    pub subtitle: String,
    pub steps: Vec<ExplainStep>,
    pub note: String,
    pub checked_at: String,
    pub source_label: String,
    pub empty: bool,
    pub selected: i32,
    pub selected_explain: String,
}

/// Подпись экрана 27 (A3): «Почему ядро выбрало этот путь».
pub const EXPLAIN_SUBTITLE: &str = "Почему ядро выбрало этот путь";

/// Шаги из ответа ядра: массив `explain` либо `steps`; полей нет —
/// пустой список (выдумывать поля контракта нельзя).
pub fn explain_steps_from(response: Option<&Value>) -> Vec<ExplainStep> {
    let array = response
        .and_then(|value| value["explain"].as_array())
        .or_else(|| response.and_then(|value| value["steps"].as_array()));
    array
        .map(|steps| {
            steps
                .iter()
                .enumerate()
                .map(|(position, step)| ExplainStep {
                    index: step["index"].as_u64().unwrap_or(position as u64 + 1) as usize,
                    title: step["title"].as_str().unwrap_or_default().to_string(),
                    detail: step["detail"].as_str().unwrap_or_default().to_string(),
                    status: ExplainStatus::parse(step["status"].as_str().unwrap_or_default()),
                    explain: step["explain"].as_str().unwrap_or_default().to_string(),
                })
                .collect()
        })
        .unwrap_or_default()
}

/// Данные экрана 27: шаги — из ответа ядра (`explain`/`steps`), без
/// ответа — фикстура; ответ без шагов — пустой разбор (подсказка);
/// `checked_at` — переопределение (повтор) либо фикстура; выбор шага
/// с его пояснением (вне списка — выбор не задан).
pub fn screen_27_data(
    response: Option<&Value>,
    selected: Option<usize>,
    checked_override: Option<&str>,
) -> ExplainViewData {
    let fixture = crate::fixtures::screen_27();
    let steps = match response {
        Some(_) => explain_steps_from(response),
        None => explain_steps_from(Some(&fixture)),
    };
    let selected_idx = selected.filter(|index| *index < steps.len());
    let selected_explain = selected_idx
        .and_then(|index| steps.get(index))
        .map(|step| step.explain.clone())
        .unwrap_or_default();
    ExplainViewData {
        target: fixture["target"].as_str().unwrap_or_default().to_string(),
        subtitle: EXPLAIN_SUBTITLE.to_string(),
        note: fixture["note"].as_str().unwrap_or_default().to_string(),
        checked_at: checked_override.map(str::to_string).unwrap_or_else(|| {
            fixture["checked_at"]
                .as_str()
                .unwrap_or_default()
                .to_string()
        }),
        source_label: fixture["source_label"]
            .as_str()
            .unwrap_or_default()
            .to_string(),
        empty: steps.is_empty(),
        steps,
        selected: selected_idx.map_or(-1, |index| index as i32),
        selected_explain,
    }
}

/// Переход «События» экрана 27 (ТЗ R37): раздел Диагностика (3), вкладка
/// «События» (1) и фильтр источника «Маршрутизация» (1 — индекс чипа
/// `EventSource10::Routing + 1`).
pub fn explain_events_nav() -> (usize, usize, usize) {
    (3, 1, 1)
}

/// Эпоха-секунды → ЧЧ:ММ:СС в локальной таймзоне (секунды для подписи
/// «Снимок в …» экрана 26); при отказе — пустая строка.
#[cfg(windows)]
pub fn format_clock_secs_local(secs: u64) -> String {
    use windows_sys::Win32::Foundation::{FILETIME, SYSTEMTIME};
    use windows_sys::Win32::System::Time::{FileTimeToSystemTime, SystemTimeToTzSpecificLocalTime};
    // FILETIME — 100-нс интервалы от 1601-01-01.
    const EPOCH_OFFSET: u64 = 116_444_736_000_000_000;
    let ticks = secs.saturating_mul(10_000_000) + EPOCH_OFFSET;
    let filetime = FILETIME {
        dwLowDateTime: ticks as u32,
        dwHighDateTime: (ticks >> 32) as u32,
    };
    let zero = SYSTEMTIME {
        wYear: 0,
        wMonth: 0,
        wDayOfWeek: 0,
        wDay: 0,
        wHour: 0,
        wMinute: 0,
        wSecond: 0,
        wMilliseconds: 0,
    };
    let mut utc = zero;
    let mut local = zero;
    // SAFETY: указатели на локальные структуры, API только читает/пишет их.
    unsafe {
        if FileTimeToSystemTime(&filetime, &mut utc) != 0
            && SystemTimeToTzSpecificLocalTime(std::ptr::null(), &utc, &mut local) != 0
        {
            return format!(
                "{:02}:{:02}:{:02}",
                local.wHour, local.wMinute, local.wSecond
            );
        }
    }
    String::new()
}

#[cfg(not(windows))]
pub fn format_clock_secs_local(_secs: u64) -> String {
    String::new()
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    fn snapshot(link: Value, session: Value, stale: bool) -> Value {
        json!({
            "seq": 1,
            "link": link,
            "session": session,
            "stale": stale,
            "last_success_at": null,
            "config_rev": 3,
            "generation": 1,
            "instance_id": null,
            "session_generation": null,
            "profile": {"id": "default", "name": "Повседневный", "active": true},
            "mode": null,
            "routing_mode": null,
            "last_error": null,
        })
    }

    /// Пара значений палитры из START.md A1: перепутать наборы нельзя.
    #[test]
    fn palette_constants_match_atlas() {
        let palette = include_str!("../ui/palette.slint");
        assert!(palette.contains("#0E161B"), "тёмный фон");
        assert!(palette.contains("#64EFCE"), "тёмный акцент");
        assert!(palette.contains("#F3F7F8"), "светлый фон");
        assert!(palette.contains("#006D5A"), "светлый акцент");
        assert!(palette.contains("header-height: 68px"));
        assert!(palette.contains("tabs-height: 56px"));
    }

    /// P6-fix D12: минимум окна задан (760×480 больше не получает
    /// «обрезанный» вид — Windows не даёт сжать меньше минимума).
    /// Константы в Rust: Slint не допускает width и min-width на одном Window.
    #[test]
    fn window_has_minimum_size() {
        assert_eq!(crate::MIN_WINDOW_WIDTH, 1100);
        assert_eq!(crate::MIN_WINDOW_HEIGHT, 700);
    }

    #[test]
    fn link_chips_for_all_link_states() {
        let connected = json!("connected");
        assert_eq!(link_chip(&connected), "Ядро доступно");
        assert_eq!(link_chip(&json!("connecting")), "Подключение…");
        assert_eq!(link_chip(&json!("disconnected")), "Ядро недоступно");
        let reconnecting = json!({"reconnecting": {"attempt": 2, "next_retry_ms": 1000}});
        assert_eq!(link_chip(&reconnecting), "Переподключение…");
        assert_eq!(link_chip(&json!("bogus")), "Ядро недоступно");
    }

    #[test]
    fn session_chips_for_all_session_states() {
        assert_eq!(session_chip(&json!("stopped")), "Сеанс остановлен");
        assert_eq!(session_chip(&json!("starting")), "Запуск…");
        assert_eq!(session_chip(&json!("running")), "Сеанс работает");
        assert_eq!(session_chip(&json!("stopping")), "Остановка…");
        // R-D4: degraded — сеанс не работает, «Подключить» доступна.
        assert_eq!(
            session_chip(&json!("degraded")),
            "Сеанс остановлен с ошибкой"
        );
        assert_eq!(session_chip(&json!("unknown")), "Нет данных");
        assert_eq!(
            session_chip(&json!({"error": {"message": "x"}})),
            "Нет данных"
        );
    }

    #[test]
    fn banner_texts_and_tones() {
        // Потеря pipe — ошибка, даже при живом снимке.
        assert_eq!(
            banner(
                false,
                Some(&snapshot(json!("connected"), json!("stopped"), false))
            ),
            ("Нет связи с треем".to_string(), 2)
        );
        // link != Connected при живом pipe — ошибка «Нет связи с ядром»
        // (P6-fix D9: трей жив, потеряна связь трея с ядром).
        assert_eq!(
            banner(
                true,
                Some(&snapshot(json!("disconnected"), json!("stopped"), false))
            ),
            ("Нет связи с ядром".to_string(), 2)
        );
        assert_eq!(
            banner(
                true,
                Some(&snapshot(
                    json!({"reconnecting": {"attempt": 1, "next_retry_ms": 100}}),
                    json!("stopped"),
                    false
                ))
            ),
            ("Нет связи с ядром".to_string(), 2)
        );
        // stale — предупреждение.
        assert_eq!(
            banner(
                true,
                Some(&snapshot(json!("connected"), json!("stopped"), true))
            ),
            ("Данные устарели".to_string(), 1)
        );
        // Всё в порядке — баннера нет.
        assert_eq!(
            banner(
                true,
                Some(&snapshot(json!("connected"), json!("running"), false))
            ),
            (String::new(), 0)
        );
    }

    /// P6-fix D9b: строка ошибки сбрасывается при восстановлении связи.
    #[test]
    fn reconnect_clears_error_toast() {
        // Переход в connected — ошибка сбрасывается.
        assert!(reconnect_clears_toast(
            "Ошибка: соединение с ядром закрыто",
            false,
            true
        ));
        // Связь уже была жива — тост не трогаем.
        assert!(!reconnect_clears_toast(
            "Ошибка: соединение с ядром закрыто",
            true,
            true
        ));
        // Связь не восстановилась — тост остаётся.
        assert!(!reconnect_clears_toast(
            "Ошибка: соединение с ядром закрыто",
            false,
            false
        ));
        // Не ошибка — не сбрасываем.
        assert!(!reconnect_clears_toast("Профиль применён", false, true));
    }

    /// P6-fix D10: «Почему?» у YouTube открывает шторку 29 — имя берётся из
    /// показанного списка карточек; порядок фикстур 01/41/42 различается,
    /// индекс YouTube в каждом закреплён.
    #[test]
    fn service_why_name_matches_graph_card() {
        // Из показанного списка — имя по индексу карточки.
        let names: Vec<String> = ["WWW", "Steam", "YouTube", "Discord"]
            .iter()
            .map(|name| name.to_string())
            .collect();
        assert_eq!(service_why_name(&names, 2), "YouTube");
        // Пустой список — фикстура экрана 01 (YouTube — индекс 2).
        assert_eq!(service_why_name(&[], 2), "YouTube");
        // Порядок YouTube в каждой фикстуры экрана 01/41/42.
        for fixture in [
            crate::fixtures::screen_01(),
            crate::fixtures::screen_41(),
            crate::fixtures::screen_42(),
        ] {
            let services = fixture["services"].as_array().unwrap();
            let youtube = services
                .iter()
                .position(|service| service["name"].as_str() == Some("YouTube"))
                .expect("YouTube есть в фикстурах 01/41/42");
            let names: Vec<String> = services
                .iter()
                .map(|service| service["name"].as_str().unwrap_or_default().to_string())
                .collect();
            assert_eq!(
                service_why_name(&names, youtube),
                "YouTube",
                "индекс карточки графа {youtube} должен открывать шторку"
            );
        }
    }

    #[test]
    fn map_snapshot_profiles_and_flags() {
        let value = snapshot(json!("connected"), json!("running"), true);
        let model = map_snapshot(Some(&value), true, &UiData::default());
        assert_eq!(model.session_chip, "Сеанс работает");
        assert!(model.session_running);
        assert!(model.snapshot_stale);
        assert!(!model.link_lost);
        assert_eq!(model.profiles.len(), 1);
        assert_eq!(model.profiles[0].name, "Повседневный");
        assert!(model.profiles[0].active);
        // Без снимка — пустая модель, «Нет данных».
        let empty = map_snapshot(None, true, &UiData::default());
        assert_eq!(empty.session_chip, "Нет данных");
        assert!(empty.profiles.is_empty());
    }

    /// Версия ядра: из `core.hello` в кэше, если есть; иначе пусто.
    #[test]
    fn core_version_from_data_or_empty() {
        let value = snapshot(json!("connected"), json!("stopped"), false);
        let empty = map_snapshot(Some(&value), true, &UiData::default());
        assert_eq!(empty.core_version, "");
        let mut data = UiData::default();
        data.set("core.hello", Ok(json!({"core_version": "1.0.0-fixture"})));
        let model = map_snapshot(Some(&value), true, &data);
        assert_eq!(model.core_version, "1.0.0-fixture");
        // Ошибка core.hello не даёт версии.
        data.set("core.hello", Err("timeout".into()));
        assert_eq!(map_snapshot(Some(&value), true, &data).core_version, "");
    }

    #[test]
    fn ack_toasts_busy_stale_applied() {
        assert_eq!(
            ack_toast("ApplyProfile", &Outcome::Busy),
            "Команда уже выполняется"
        );
        assert_eq!(
            ack_toast(
                "ApplyProfile",
                &Outcome::StaleRevision {
                    config_rev: Some(4)
                }
            ),
            "STALE_REVISION — перечитано"
        );
        assert_eq!(
            ack_toast("ApplyProfile", &Outcome::Applied { value: json!({}) }),
            "Профиль применён"
        );
        assert_eq!(
            ack_toast("StartSession", &Outcome::Applied { value: json!({}) }),
            "Команда выполнена"
        );
        assert_eq!(
            ack_toast(
                "StartSession",
                &Outcome::OutcomeUnknown {
                    reconciled: "running".into()
                }
            ),
            "Исход неизвестен, сеанс: running"
        );
        assert_eq!(
            ack_toast(
                "Refresh",
                &Outcome::Failed {
                    kind: "DISCONNECTED".into(),
                    message: "нет связи".into()
                }
            ),
            "Ошибка: нет связи"
        );
    }

    #[test]
    fn routing_mode_texts() {
        assert_eq!(routing_mode_text(&json!("automatic")), "Автоматически");
        assert_eq!(routing_mode_text(&json!("profile")), "По профилю");
        assert_eq!(routing_mode_text(&json!("manual")), "Вручную");
        assert_eq!(routing_mode_text(&json!(null)), "Автоматически");
    }

    #[test]
    fn screen_40_only_when_stopped_and_connected() {
        assert!(screen_40(&json!("connected"), &json!("stopped")));
        // R-D4: degraded — экран 40 с кнопкой «Подключить».
        assert!(screen_40(&json!("connected"), &json!("degraded")));
        assert!(!screen_40(&json!("connected"), &json!("running")));
        assert!(!screen_40(&json!("disconnected"), &json!("stopped")));
        assert!(!screen_40(&json!("disconnected"), &json!("degraded")));
    }

    fn profiles_list() -> Value {
        crate::fixtures::data()["profiles.list"].clone()
    }

    /// Экран 01 из снимка running: счётчики 4/2/0 из списка сервисов,
    /// подпись с активным профилем, режим automatic → пилюля 0.
    #[test]
    fn screen_01_counts_and_caption_from_snapshot() {
        let value = crate::fixtures::snapshot();
        let data = screen_01(&value, Some(&profiles_list()), None, None).expect("running");
        assert_eq!(data.mode, ModeKind::Auto);
        assert_eq!(data.caption, "Новые соединения · профиль «Повседневный»");
        assert_eq!(data.available, 4);
        assert_eq!(data.total, 6);
        assert_eq!(data.unchecked, 2);
        assert_eq!(data.no_path, 0);
        assert_eq!(data.profiles.len(), 4);
        assert!(data.profiles[0].selected);
        assert!(!data.profiles[1].selected);
        assert_eq!(
            data.info_text,
            "Ядро выбирает путь в рамках профиля. Рабочий портал всегда через VPN."
        );
        assert_eq!(data.paths.len(), 4);
        assert_eq!(data.services.len(), 6);
        // Не-running сеанс — экрана 01 нет (→ 40).
        let stopped = crate::fixtures::snapshot_stopped();
        assert!(screen_01(&stopped, Some(&profiles_list()), None, None).is_none());
    }

    /// Выбор профиля меняет подпись и выбранный чип; режим — локальный
    /// override (подпись профиля — в не-ручных режимах; ручной режим —
    /// подпись фикстуры экрана 41, см. screen_01_manual_mode_uses_screen_41_fixture).
    #[test]
    fn screen_01_profile_pick_and_mode_override() {
        let value = crate::fixtures::snapshot();
        let data = screen_01(&value, Some(&profiles_list()), Some(1), Some(1)).expect("running");
        assert_eq!(data.caption, "Новые соединения · профиль «Игровой»");
        assert!(!data.profiles[0].selected);
        assert!(data.profiles[1].selected);
        assert_eq!(data.mode, ModeKind::ByProfile);
        assert_eq!(routing_mode_idx(&json!("profile")), 1);
        assert!(session_is_running(&json!("running")));
        assert!(!session_is_running(&json!("stopped")));
    }

    /// Область действия диалога: включённые пути кроме VPN.
    #[test]
    fn disable_scope_text_lists_enabled_paths_except_vpn() {
        let value = crate::fixtures::snapshot();
        let data = screen_01(&value, Some(&profiles_list()), None, None).unwrap();
        assert_eq!(
            disable_scope_text(&data.paths),
            "Будут остановлены Обход DPI и Мост Telegram; строгий VPN останется."
        );
    }

    /// Экран 41 (ТЗ R41): режим «Вручную» — фикстура screen_41: подпись и
    /// инфополоса из фикстуры, счётчики 0/6/6/0, статусы сервисов
    /// «Не проверено · Вручную» (рабочий портал — правило), пути — статусы
    /// из тумблеров.
    #[test]
    fn screen_01_manual_mode_uses_screen_41_fixture() {
        let value = crate::fixtures::snapshot();
        let data = screen_01(&value, Some(&profiles_list()), None, Some(2)).expect("running");
        assert_eq!(data.mode, ModeKind::Manual);
        assert_eq!(data.mode.index(), 2);
        assert_eq!(
            data.caption,
            "Маршруты обновлены. Проверки можно запустить отдельно."
        );
        assert_eq!(
            data.info_text,
            "Пути выбираете вы. Измените их переключателями на схеме."
        );
        assert_eq!(data.available, 0);
        assert_eq!(data.total, 6);
        assert_eq!(data.unchecked, 6);
        assert_eq!(data.no_path, 0);
        assert_eq!(data.services[0].status, "Не проверено · Вручную");
        assert_eq!(
            data.services[4].status,
            "Не проверено · Правило · только VPN"
        );
        assert_eq!(data.paths[0].status, "");
        assert_eq!(data.paths[1].status, "Вкл.");
        assert_eq!(data.routes_enabled, [true, true, true]);
    }

    /// Текст статуса (ТЗ R42): Available/Auto, Unchecked с резервом,
    /// Rule со строгим VPN, NoPath.
    #[test]
    fn service_status_text_variants() {
        assert_eq!(
            service_status_text(&ServiceStatus {
                state: ServiceState::Available,
                policy: ServicePolicy::Auto,
                strict_vpn: false,
                via_reserve: false,
            }),
            "Доступно · Авто"
        );
        assert_eq!(
            service_status_text(&ServiceStatus {
                state: ServiceState::Unchecked,
                policy: ServicePolicy::Auto,
                strict_vpn: false,
                via_reserve: true,
            }),
            "Не проверено · Авто · резерв"
        );
        assert_eq!(
            service_status_text(&ServiceStatus {
                state: ServiceState::Available,
                policy: ServicePolicy::Rule,
                strict_vpn: true,
                via_reserve: false,
            }),
            "Доступно · Правило · только VPN"
        );
        assert_eq!(
            service_status_text(&ServiceStatus {
                state: ServiceState::NoPath,
                policy: ServicePolicy::Manual,
                strict_vpn: false,
                via_reserve: false,
            }),
            "Без пути · Вручную"
        );
    }

    /// Разбор статуса из строки фикстуры 01/41: «правило» в нижнем регистре —
    /// Rule, «Вручную» — Manual.
    #[test]
    fn service_status_from_text_parses_fixture() {
        let status = service_status_from_text("Доступно · правило · только VPN");
        assert_eq!(status.state, ServiceState::Available);
        assert_eq!(status.policy, ServicePolicy::Rule);
        assert!(status.strict_vpn);
        assert!(!status.via_reserve);
        let manual = service_status_from_text("Не проверено · Вручную");
        assert_eq!(manual.state, ServiceState::Unchecked);
        assert_eq!(manual.policy, ServicePolicy::Manual);
    }

    /// Экран 42 (ТЗ R42): счётчики 4/2/0, статусы из фикстуры, YouTube с
    /// резервом, портал — Правило · только VPN.
    #[test]
    fn screen_42_fixture_counts_and_statuses() {
        let data =
            screen_42(&crate::fixtures::snapshot(), Some(&profiles_list())).expect("running");
        assert!(data.reserve);
        assert_eq!(data.mode, ModeKind::Auto);
        assert_eq!(data.available, 4);
        assert_eq!(data.total, 6);
        assert_eq!(data.unchecked, 2);
        assert_eq!(data.no_path, 0);
        assert_eq!(data.caption, "Для YouTube недоступен путь через DPI.");
        assert_eq!(
            data.info_text,
            "YouTube → VPN · основной путь недоступен. Для новых соединений выбран резерв."
        );
        assert_eq!(data.services[0].status, "Доступно · Авто");
        assert_eq!(data.services[2].status, "Не проверено · Авто");
        assert_eq!(data.services[3].status, "Не проверено · Авто · резерв");
        assert_eq!(data.services[4].status, "Доступно · Правило · только VPN");
    }

    /// «Не проверено» не считается доступным (A3/P4): Discord и YouTube не
    /// попадают в «Доступно».
    #[test]
    fn screen_42_unchecked_not_available() {
        let data = screen_42(&crate::fixtures::snapshot(), Some(&profiles_list())).unwrap();
        for index in [2, 3] {
            assert_eq!(
                data.services[index].status_info.state,
                ServiceState::Unchecked
            );
            assert!(!data.services[index].status.starts_with("Доступно"));
        }
        assert_eq!(data.available, 4);
    }

    /// Экран 42: пути без тумблеров, «Вкл.» справа; не-running сеанс — None.
    #[test]
    fn screen_42_paths_without_toggles() {
        let data = screen_42(&crate::fixtures::snapshot(), Some(&profiles_list())).unwrap();
        let statuses: Vec<&str> = data.paths.iter().map(|path| path.status.as_str()).collect();
        assert_eq!(statuses, ["", "Вкл.", "Вкл.", "Вкл."]);
        assert_eq!(data.routes_enabled, [true, true, true]);
        let stopped = crate::fixtures::snapshot_stopped();
        assert!(screen_42(&stopped, Some(&profiles_list())).is_none());
    }

    /// «Почему?» на экране 42 открывает шторку 29: YouTube — индекс 3,
    /// заголовок и заметка — из фикстуры.
    #[test]
    fn screen_42_why_target_opens_drawer_29() {
        let data = screen_42(&crate::fixtures::snapshot(), Some(&profiles_list())).unwrap();
        let names: Vec<&str> = data
            .services
            .iter()
            .map(|service| service.name.as_str())
            .collect();
        assert_eq!(names[3], "YouTube");
        let mut drawer = WhyDrawer::default();
        why_open(
            &mut drawer,
            &crate::fixtures::screen_01_youtube_dpi_down(),
            "youtube",
            names[3],
        );
        assert!(drawer.open);
        assert_eq!(drawer.title, "YouTube · почему через VPN?");
        assert_eq!(
            drawer.note,
            "Основной путь через DPI недоступен. Для новых подключений выбран разрешённый резерв."
        );
    }

    /// Экран 01 в автоматическом режиме не изменился: reserve=false, статусы
    /// из фикстуры (включая «правило» в нижнем регистре).
    #[test]
    fn screen_01_auto_unchanged_by_reserve() {
        let data = screen_01(
            &crate::fixtures::snapshot(),
            Some(&profiles_list()),
            None,
            None,
        )
        .unwrap();
        assert!(!data.reserve);
        assert_eq!(data.services[0].status, "Доступно · Авто");
        assert_eq!(data.services[4].status, "Доступно · правило · только VPN");
        assert_eq!(data.services[0].status_info.policy, ServicePolicy::Auto);
        assert_eq!(data.services[4].status_info.policy, ServicePolicy::Rule);
    }

    /// Снимок с каталогом узлов для тестов экрана 01 (ТЗ R-D3).
    fn routing_snapshot() -> Value {
        let mut snapshot = crate::fixtures::snapshot();
        snapshot["active_node"] = json!("node-frankfurt");
        snapshot["catalog"] = json!({"rev": 1, "nodes": [
            {"id": "node-frankfurt", "name": "Франкфурт", "endpoint": "external:node-frankfurt"},
            {"id": "node-helsinki", "name": "Хельсинки", "endpoint": "external:node-helsinki"}
        ]});
        snapshot
    }

    /// Реалистичный `routing.state` (плоский ответ ядра, ТЗ R-D3).
    fn routing_state() -> Value {
        json!({
            "routing_active": "rabota",
            "profile_pending": false,
            "effective": {"youtube_via_vpn": true, "discord_via_vpn": true},
            "mode": "blocked",
            "tun": {"desired": "on", "observed": "on"},
            "system_proxy": {"desired": "on", "observed": "on", "reason": ""},
            "services": {
                "vpn": {"desired": "up", "observed": "direct"},
                "zapret": {"desired": "on", "observed": "running"},
                "tgws": {"desired": "on", "observed": "running", "endpoint": "порт 1443"},
                "droute": {"desired": "off", "observed": "off"}
            },
            "groups": {"youtube": "unknown"},
            "overrides": {"user": 0, "audit": 17},
            "automation": {"state": "idle", "preset": "automatic"},
            "event_seq": 123
        })
    }

    /// P0-a: сеанс running, списка профилей нет (`None`) или он пуст —
    /// экран 01 всё равно строится (не None), чипы пусты, подпись без
    /// демо-имён и без «профиль «»»; авто-режим с routing.state — тоже.
    #[test]
    fn screen_01_running_without_profiles_list() {
        let mut snapshot = crate::fixtures::snapshot();
        snapshot["profile"]["name"] = json!(null);
        for list in [None, Some(&json!({"profiles": []}))] {
            let data = screen_01_with_routing(&snapshot, list, None, None, None, None)
                .expect("running session — screen 01 built even without profiles");
            assert!(data.profiles.is_empty());
            assert_eq!(data.caption, "Новые соединения");
            assert!(!data.caption.contains("Повседневный"));
            assert!(!data.caption.contains("Игровой"));
            assert_eq!(data.info_text, "");
            let routing = routing_state();
            let data = screen_01_with_routing(&snapshot, list, None, None, Some(&routing), None)
                .expect("auto mode with routing.state — screen 01 built");
            assert!(data.profiles.is_empty());
        }
    }

    /// R-D3: экран 01 (авто) из routing.state — подпись VPN — имя активного
    /// узла, статусы путей из desired/observed, YouTube/Discord/Telegram —
    /// Available, остальные — Unchecked, счётчики сходятся.
    #[test]
    fn screen_01_with_routing_live_paths_and_services() {
        let snapshot = routing_snapshot();
        let routing = routing_state();
        let data = screen_01_with_routing(
            &snapshot,
            Some(&profiles_list()),
            None,
            None,
            Some(&routing),
            None,
        )
        .expect("running");
        assert_eq!(data.mode, ModeKind::Auto);
        // Пути: порядок и иконки — фикстура, подпись/статус — реальные.
        assert_eq!(data.paths[0].caption, "Без обхода");
        assert_eq!(data.paths[0].status, "");
        assert_eq!(data.paths[1].caption, "zapret2 · running");
        assert_eq!(data.paths[1].status, "Вкл.");
        assert_eq!(data.paths[2].caption, "Франкфурт");
        assert_eq!(data.paths[2].status, "Выкл.");
        assert_eq!(data.paths[3].caption, "TGWS · порт 1443");
        assert_eq!(data.paths[3].status, "Вкл.");
        // Сервисы: порядок фикстуры — WWW, Steam, YouTube, Discord,
        // Рабочий портал, Telegram.
        assert_eq!(data.services[0].status, "Не проверено · Авто");
        assert_eq!(data.services[1].status, "Не проверено · Авто");
        assert_eq!(data.services[2].status, "Доступно · Авто");
        assert_eq!(data.services[3].status, "Доступно · Авто");
        assert_eq!(data.services[4].status, "Не проверено · Авто");
        assert_eq!(data.services[5].status, "Доступно · Авто");
        assert!(!data.services[0].dot);
        assert!(data.services[2].dot);
        assert_eq!(data.available, 3);
        assert_eq!(data.unchecked, 3);
        assert_eq!(data.no_path, 0);
        assert_eq!(data.total, 6);
        assert_eq!(data.routes_enabled, [true, true, true]);
        assert!(!data.reserve);
    }

    /// P0-c: авто-режим без routing.state — статусы путей 1–3
    /// «Неизвестно» (ни одного «Вкл.»/«Выкл.»), сервисы
    /// «Не проверено · Авто», dot=false, available == 0; подпись — по
    /// профилю, не фикстура.
    #[test]
    fn screen_01_with_routing_without_routing_state() {
        let snapshot = crate::fixtures::snapshot();
        let data =
            screen_01_with_routing(&snapshot, Some(&profiles_list()), None, None, None, None)
                .expect("running");
        assert_eq!(data.caption, "Новые соединения · профиль «Повседневный»");
        for path in data.paths.iter().skip(1).take(3) {
            assert_eq!(path.status, "Неизвестно");
        }
        assert!(
            data.paths
                .iter()
                .all(|path| path.status != "Вкл." && path.status != "Выкл.")
        );
        for service in &data.services {
            assert_eq!(service.status, "Не проверено · Авто");
            assert!(!service.dot);
            assert_eq!(service.status_info.state, ServiceState::Unchecked);
        }
        assert_eq!(data.available, 0);
        assert_eq!(data.unchecked, 6);
        assert_eq!(data.total, 6);
    }

    /// P0-c: режим «Вручную» с routing.state — статусы путей живые
    /// (desired/observed), сервисы — «Не проверено · Вручную» (портал —
    /// правило), не Available.
    #[test]
    fn screen_01_with_routing_manual_with_routing_state() {
        let snapshot = crate::fixtures::snapshot();
        let routing = json!({
            "services": {
                "zapret": {"desired": "on", "observed": "running"},
                "vpn": {"desired": "on", "observed": "running"},
                "tgws": {"desired": "on", "observed": "running", "endpoint": "порт 1443"}
            }
        });
        let data = screen_01_with_routing(
            &snapshot,
            Some(&profiles_list()),
            None,
            Some(2),
            Some(&routing),
            None,
        )
        .expect("running");
        assert_eq!(data.mode, ModeKind::Manual);
        assert_eq!(data.info_text, MANUAL_INFO);
        assert_eq!(data.paths[1].caption, "zapret2 · running");
        assert_eq!(data.paths[1].status, "Вкл.");
        assert_eq!(data.paths[2].status, "Вкл.");
        assert_eq!(data.paths[3].caption, "TGWS · порт 1443");
        assert_eq!(data.paths[3].status, "Вкл.");
        for service in &data.services {
            assert_eq!(service.status_info.state, ServiceState::Unchecked);
            assert!(!service.dot);
        }
        assert_eq!(data.services[0].status, "Не проверено · Вручную");
        assert_eq!(
            data.services[4].status,
            "Не проверено · Правило · только VPN"
        );
        assert_eq!(data.available, 0);
        assert_eq!(data.unchecked, 6);
    }

    /// P0-c: режим «Вручную» без routing.state — никаких фикстурных
    /// статусов/подписей: caption/info живые, статусы путей 1–3
    /// «Неизвестно», сервисы «Не проверено · Вручную» (портал — правило).
    #[test]
    fn screen_01_with_routing_manual_has_no_fixture_statuses() {
        let snapshot = crate::fixtures::snapshot();
        let data =
            screen_01_with_routing(&snapshot, Some(&profiles_list()), None, Some(2), None, None)
                .expect("running");
        assert_eq!(data.mode, ModeKind::Manual);
        assert!(!data.caption.contains("Маршруты обновлены"));
        assert_eq!(data.info_text, MANUAL_INFO);
        assert_eq!(data.paths[0].status, "");
        assert_eq!(data.paths[1].caption, "zapret2");
        assert_eq!(data.paths[1].status, "Неизвестно");
        assert!(!data.paths[2].caption.contains("Франкфурт"));
        assert_eq!(data.paths[2].status, "Неизвестно");
        assert_eq!(data.paths[3].caption, "TGWS");
        assert_eq!(data.paths[3].status, "Неизвестно");
        for service in &data.services {
            assert_eq!(service.status_info.state, ServiceState::Unchecked);
            assert!(!service.dot);
        }
        assert_eq!(data.services[0].status, "Не проверено · Вручную");
        assert_eq!(data.services[1].status, "Не проверено · Вручную");
        assert_eq!(data.services[2].status, "Не проверено · Вручную");
        assert_eq!(data.services[3].status, "Не проверено · Вручную");
        assert_eq!(
            data.services[4].status,
            "Не проверено · Правило · только VPN"
        );
        assert_eq!(data.services[5].status, "Не проверено · Вручную");
        assert_eq!(data.available, 0);
        assert_eq!(data.unchecked, 6);
        assert_eq!(data.total, 6);
    }

    /// R-D3: подпись VPN — id активного узла при пустом имени; «узел не
    /// выбран», если узла нет в каталоге.
    #[test]
    fn screen_01_with_routing_vpn_caption_fallbacks() {
        let routing = json!({"services": {"vpn": {"observed": "direct"}}});
        let mut snapshot = routing_snapshot();
        snapshot["catalog"]["nodes"][0]["name"] = json!("");
        let data = screen_01_with_routing(
            &snapshot,
            Some(&profiles_list()),
            None,
            None,
            Some(&routing),
            None,
        )
        .unwrap();
        assert_eq!(data.paths[2].caption, "node-frankfurt");
        let snapshot = crate::fixtures::snapshot();
        let data = screen_01_with_routing(
            &snapshot,
            Some(&profiles_list()),
            None,
            None,
            Some(&routing),
            None,
        )
        .unwrap();
        assert_eq!(data.paths[2].caption, "узел не выбран");
    }

    /// R-D3-fix1: подпись VPN — имя узла из кэша state.get
    /// (data.active_node/catalog.nodes), а не из снимка; при пустом имени —
    /// id узла.
    #[test]
    fn screen_01_with_routing_vpn_caption_from_state_get() {
        let routing = json!({"services": {"vpn": {"observed": "direct"}}});
        let snapshot = crate::fixtures::snapshot();
        let state_get = json!({"data": {
            "active_node": "node-85fcce19a496dd31697c",
            "catalog": {"nodes": [
                {"id": "node-85fcce19a496dd31697c", "name": "Нидерланды"},
                {"id": "node-2", "name": ""}
            ]}
        }});
        let data = screen_01_with_routing(
            &snapshot,
            Some(&profiles_list()),
            None,
            None,
            Some(&routing),
            Some(&state_get),
        )
        .unwrap();
        assert_eq!(data.paths[2].caption, "Нидерланды");
        let state_get = json!({"data": {
            "active_node": "node-2",
            "catalog": {"nodes": [{"id": "node-2", "name": ""}]}
        }});
        let data = screen_01_with_routing(
            &snapshot,
            Some(&profiles_list()),
            None,
            None,
            Some(&routing),
            Some(&state_get),
        )
        .unwrap();
        assert_eq!(data.paths[2].caption, "node-2");
    }

    /// R-D3-fix3: при observed «unavailable» (ядро перезапущено,
    /// наблюдателя нет) статус VPN — «Неизвестно» независимо от сеанса;
    /// stopped-снимок даёт None.
    #[test]
    fn screen_01_with_routing_vpn_unavailable_is_unknown() {
        let routing = json!({"services": {"vpn": {"observed": "unavailable"}}});
        let snapshot = routing_snapshot();
        let data = screen_01_with_routing(
            &snapshot,
            Some(&profiles_list()),
            None,
            None,
            Some(&routing),
            None,
        )
        .expect("running");
        assert_eq!(data.paths[2].status, "Неизвестно");
        let mut stopped = snapshot;
        stopped["session"] = json!("stopped");
        assert!(
            screen_01_with_routing(
                &stopped,
                Some(&profiles_list()),
                None,
                None,
                Some(&routing),
                None,
            )
            .is_none()
        );
    }

    /// R-D3-fix3: статус VPN строго по vpn.observed: running → «Вкл.»,
    /// stopped/off/direct → «Выкл.», пустое/unavailable → «Неизвестно».
    #[test]
    fn screen_01_with_routing_vpn_status_from_observed() {
        let cases = [
            ("running", "Вкл."),
            ("stopped", "Выкл."),
            ("direct", "Выкл."),
            ("off", "Выкл."),
            ("", "Неизвестно"),
            ("unavailable", "Неизвестно"),
        ];
        for (observed, expected) in cases {
            let routing = json!({"services": {"vpn": {"observed": observed}}});
            let snapshot = routing_snapshot();
            let data = screen_01_with_routing(
                &snapshot,
                Some(&profiles_list()),
                None,
                None,
                Some(&routing),
                None,
            )
            .expect("running");
            assert_eq!(data.paths[2].status, expected, "observed = {observed:?}");
        }
    }

    /// Тумблер пути переключается локально; индекс 0 («Напрямую») — no-op.
    #[test]
    fn toggle_path_flips_locally_and_ignores_direct() {
        let value = crate::fixtures::snapshot();
        let mut data = screen_01(&value, Some(&profiles_list()), None, Some(2)).unwrap();
        toggle_path(&mut data, 2);
        assert_eq!(data.routes_enabled, [true, false, true]);
        assert_eq!(data.paths[2].status, "Выкл.");
        toggle_path(&mut data, 0);
        assert_eq!(data.routes_enabled, [true, false, true]);
        toggle_path(&mut data, 4);
        assert_eq!(data.routes_enabled, [true, false, true]);
    }

    /// Тумблеры путей: в ручном режиме три (имена из фикстуры, состояние —
    /// routes_enabled); в остальных режимах — пустой список.
    #[test]
    fn path_toggles_manual_only() {
        let value = crate::fixtures::snapshot();
        let mut data = screen_01(&value, Some(&profiles_list()), None, Some(2)).unwrap();
        toggle_path(&mut data, 1);
        let toggles = path_toggles(&data);
        assert_eq!(toggles.len(), 3);
        assert_eq!(toggles[0].name, "Обход DPI");
        assert!(!toggles[0].enabled);
        assert_eq!(toggles[2].name, "Мост Telegram");
        assert!(toggles[2].enabled);
        let auto = screen_01(&value, Some(&profiles_list()), None, None).unwrap();
        assert!(path_toggles(&auto).is_empty());
    }

    /// Поддержка ручного переключения: capability `routes` в `core.hello`;
    /// без capability и без снимка hello — не подтверждена.
    #[test]
    fn routes_supported_requires_routes_capability() {
        assert!(routes_supported(Some(
            &json!({"capabilities": ["tun", "routes"]})
        )));
        assert!(!routes_supported(Some(
            &json!({"capabilities": ["tun", "profiles"]})
        )));
        assert!(!routes_supported(Some(&json!({}))));
        assert!(!routes_supported(None));
    }

    /// Снятие всех путей (ТЗ R41): источники остаются, сервисы показывают
    /// «Без пути» с пояснением в инфополосе; счётчики пересчитаны; при
    /// возврате тумблера статусы — из фикстуры.
    #[test]
    fn all_routes_off_services_without_path() {
        let value = crate::fixtures::snapshot();
        let mut data = screen_01(&value, Some(&profiles_list()), None, Some(2)).unwrap();
        set_routes(&mut data, [false, false, false]);
        assert_eq!(data.services[0].status, "Без пути · Вручную");
        assert_eq!(data.services[4].status, "Без пути · Правило · только VPN");
        assert_eq!(data.no_path, 6);
        assert_eq!(data.available, 0);
        assert_eq!(data.unchecked, 0);
        assert!(data.info_text.starts_with("Все пути выключены"));
        set_routes(&mut data, [true, false, true]);
        assert_eq!(data.services[0].status, "Не проверено · Вручную");
        assert_eq!(data.unchecked, 6);
    }

    /// Ack `routes.apply`: Applied — тост «Маршрут переключён»;
    /// StaleRevision — баннер и перечитывание state.get без повтора;
    /// Failed — общий тост.
    #[test]
    fn routes_ack_applied_stale_and_failed() {
        let mut shared = crate::pipe::Shared::new();
        routes_ack(&mut shared, &Outcome::Applied { value: Value::Null });
        assert_eq!(shared.toast, "Маршрут переключён");
        assert!(shared.routes_banner.is_empty());
        routes_ack(
            &mut shared,
            &Outcome::StaleRevision {
                config_rev: Some(5),
            },
        );
        assert_eq!(shared.routes_banner, ROUTES_STALE_BANNER);
        assert!(matches!(
            shared.queue.pop_front(),
            Some(crate::pipe::QueuedIntent::Query(method)) if method == "state.get"
        ));
        routes_ack(
            &mut shared,
            &Outcome::Failed {
                kind: "timeout".to_string(),
                message: "ядро не ответило".to_string(),
            },
        );
        assert!(shared.toast.starts_with("Ошибка:"));
    }

    /// Экран 02 из снимка running: «Подключено», профиль, uptime, кнопки
    /// активны; без данных узла/задержки — «узел не выбран»/«—», события
    /// пусты; stopped — «Остановлено», «—», кнопки неактивны; ожидание
    /// «Перезапуск…» блокирует кнопки; link lost — «Связь потеряна».
    #[test]
    fn screen_02_running_stopped_pending_and_lost() {
        let running = crate::fixtures::snapshot();
        let data = screen_02(Some(&running), None, None, None, Some(5040), None, None);
        assert_eq!(data.state_text, "Подключено");
        assert_eq!(data.profile_name, "Повседневный");
        assert_eq!(data.uptime_text, "01 ч 24 мин");
        assert!(data.core_ok);
        assert!(data.stop_enabled);
        assert!(data.restart_enabled);
        assert_eq!(data.mode_text, "Автоматически");
        assert_eq!(data.vpn_node, "узел не выбран");
        assert_eq!(data.vpn_latency, "—");
        assert!(data.events.is_empty());
        let stopped = crate::fixtures::snapshot_stopped();
        let data = screen_02(Some(&stopped), None, None, None, None, None, None);
        assert_eq!(data.state_text, "Остановлено");
        assert_eq!(data.uptime_text, "—");
        assert!(!data.stop_enabled);
        assert!(!data.restart_enabled);
        // R-D4: degraded — «Остановлено с ошибкой», кнопки неактивны.
        let mut degraded = stopped.clone();
        degraded["session"] = json!("degraded");
        let data = screen_02(Some(&degraded), None, None, None, None, None, None);
        assert_eq!(data.state_text, "Остановлено с ошибкой");
        assert!(!data.stop_enabled);
        assert!(!data.restart_enabled);
        let data = screen_02(
            Some(&running),
            None,
            None,
            Some("Перезапуск…"),
            Some(5040),
            None,
            None,
        );
        assert_eq!(data.state_text, "Перезапуск…");
        assert!(!data.stop_enabled);
        assert!(!data.restart_enabled);
        let mut lost = running.clone();
        lost["link"] = json!("disconnected");
        let data = screen_02(Some(&lost), None, None, None, Some(5040), None, None);
        assert_eq!(data.state_text, "Связь потеряна");
        assert!(!data.core_ok);
    }

    /// P0-b: экран 02 без данных захвата/задержки/узла — «—»/«узел не
    /// выбран», события пусты, в строках нет демо-значений фикстуры;
    /// без снимка — режим «—», core_ok=false.
    #[test]
    fn screen_02_without_fixture_data() {
        let running = crate::fixtures::screen_02_connected();
        let data = screen_02(Some(&running), None, None, None, None, None, None);
        assert_eq!(data.vpn_node, "узел не выбран");
        assert_eq!(data.vpn_latency, "—");
        assert_eq!(data.capture, "—");
        assert!(data.events.is_empty());
        assert_eq!(data.mode_text, "Автоматически");
        assert_eq!(data.state_text, "Подключено");
        assert!(data.core_ok);
        for text in [
            data.state_text,
            data.uptime_text,
            data.profile_name,
            data.mode_text,
            data.capture,
            data.vpn_node,
            data.vpn_latency,
        ] {
            for demo in [
                "Франкфурт",
                "47 мс",
                "Смена пути",
                "Проверка",
                "Сеанс запущен",
            ] {
                assert!(
                    !text.contains(demo),
                    "в поле «{text}» осталось демо-значение «{demo}»"
                );
            }
        }
        let data = screen_02(None, None, None, None, None, None, None);
        assert_eq!(data.mode_text, "—");
        assert!(!data.core_ok);
    }

    /// P0-b: узел — из кэша state.get (обёртка data), иначе из снимка;
    /// имя узла по active_node, при пустом имени — id, не найден —
    /// «узел не выбран»; захват — settings.get, задержка — health.get.
    #[test]
    fn screen_02_live_node_and_settings() {
        let running = crate::fixtures::screen_02_connected();
        let state_get = json!({"data": {"active_node": "n1", "catalog": {"nodes": [
            {"id": "n1", "name": "Франкфурт"}
        ]}}});
        let data = screen_02(
            Some(&running),
            Some(&state_get),
            None,
            None,
            None,
            None,
            None,
        );
        assert_eq!(data.vpn_node, "Франкфурт");
        // Пустое имя узла — показывается id.
        let unnamed = json!({"data": {"active_node": "n2", "catalog": {"nodes": [
            {"id": "n2", "name": ""}
        ]}}});
        let data = screen_02(Some(&running), Some(&unnamed), None, None, None, None, None);
        assert_eq!(data.vpn_node, "n2");
        // Неизвестный active_node — «узел не выбран».
        let unknown = json!({"data": {"active_node": "net-takogo", "catalog": {"nodes": [
            {"id": "n1", "name": "Франкфурт"}
        ]}}});
        let data = screen_02(Some(&running), Some(&unknown), None, None, None, None, None);
        assert_eq!(data.vpn_node, "узел не выбран");
        // Пустой active_node — «узел не выбран».
        let empty = json!({"data": {"catalog": {"nodes": [
            {"id": "n1", "name": "Франкфурт"}
        ]}}});
        let data = screen_02(Some(&running), Some(&empty), None, None, None, None, None);
        assert_eq!(data.vpn_node, "узел не выбран");
        // Кэша state.get нет — узел из снимка.
        let snapshot = json!({"link": "connected", "session": "running",
            "routing_mode": "automatic", "active_node": "n1",
            "catalog": {"nodes": [{"id": "n1", "name": "Франкфурт"}]}});
        let data = screen_02(Some(&snapshot), None, None, None, None, None, None);
        assert_eq!(data.vpn_node, "Франкфурт");
        // Захват — settings.get, задержка — health.get.
        let settings_get = json!({"capture": "Системный прокси"});
        let data = screen_02(
            Some(&running),
            None,
            Some(&settings_get),
            None,
            None,
            None,
            Some(47),
        );
        assert_eq!(data.capture, "Системный прокси");
        assert_eq!(data.vpn_latency, "47 мс");
    }

    /// P6-fix D1: имя активного профиля — из снимка, иначе из `profiles.list`
    /// (по id снимка либо по полю active); живой снимок без name.
    #[test]
    fn active_profile_name_from_snapshot_or_list() {
        let list = json!({"profiles": [
            {"id": "default", "name": "Повседневный", "active": true},
            {"id": "igrovoy", "name": "Игровой", "active": false}
        ]});
        // Имя есть в снимке — оно и берётся.
        let with_name = json!({"profile": {"id": "default", "name": "Из снимка"}});
        assert_eq!(active_profile_name(&with_name, Some(&list)), "Из снимка");
        // Живой снимок без name: имя по id из profiles.list.
        let live = json!({"profile": {"id": "igrovoy", "name": null}});
        assert_eq!(active_profile_name(&live, Some(&list)), "Игровой");
        // id не найден в списке — имя по полю active.
        let unknown = json!({"profile": {"id": "net-takogo", "name": null}});
        assert_eq!(active_profile_name(&unknown, Some(&list)), "Повседневный");
        // Нет ни id, ни active — пусто.
        let empty = json!({"profile": {}});
        assert_eq!(
            active_profile_name(&empty, Some(&json!({"profiles": []}))),
            ""
        );
        // Нет снимка-имени и списка — пусто.
        assert_eq!(active_profile_name(&live, Some(&json!({}))), "");
    }

    /// P0-a: без списка профилей (`None`) имя — только из снимка; без
    /// имени в снимке — пусто (демо-имена не подставляются).
    #[test]
    fn active_profile_name_none_list() {
        let without_name = json!({"profile": {"id": "rabota"}});
        assert_eq!(active_profile_name(&without_name, None), "");
        let with_name = json!({"profile": {"id": "rabota", "name": "Работа"}});
        assert_eq!(active_profile_name(&with_name, None), "Работа");
        // Список есть — существующее поведение: имя по top-level active_profile.
        let list = json!({"active_profile": "rabota", "profiles": [
            {"id": "rabota", "name": "Работа"}
        ]});
        assert_eq!(active_profile_name(&without_name, Some(&list)), "Работа");
    }

    /// R-D5: реальная форма profiles.list ядра — активный задан top-level
    /// `active_profile` (поля `active` у профиля нет): имя «Работа».
    #[test]
    fn active_profile_name_real_core_shape() {
        let list = json!({"active_profile": "rabota", "config_rev": 85, "profiles": [
            {"id": "rabota", "name": "Работа"}
        ]});
        // По id снимка.
        let live = json!({"profile": {"id": "rabota", "name": null}});
        assert_eq!(active_profile_name(&live, Some(&list)), "Работа");
        // id не найден в списке — по top-level active_profile.
        let unknown = json!({"profile": {"id": "net-takogo", "name": null}});
        assert_eq!(active_profile_name(&unknown, Some(&list)), "Работа");
    }

    /// Экран 03: активный шаблон по `profile.id` снимка, остальные не активны;
    /// без списка профилей «Мои профили» — фикстура; из `profiles.list` —
    /// только не-builtin, пустой список — пустая полоса; выбор локальный.
    #[test]
    fn screen_03_active_and_own() {
        let snapshot = crate::fixtures::snapshot();
        let data = screen_03(Some(&snapshot), None, None);
        assert_eq!(data.templates.len(), 6);
        assert!(data.templates[0].active);
        assert!(!data.templates[1].active);
        assert!(!data.templates[5].active);
        assert_eq!(data.own.len(), 1);
        assert_eq!(data.own[0].name, "Игры с друзьями");
        assert_eq!(data.own[0].note, "· На главной");
        // Из profiles.list — только не-builtin (builtin == false / custom == true).
        let list = json!({"profiles": [
            {"id": "povsednevny", "name": "Повседневный", "builtin": true},
            {"id": "own-1", "name": "Свой", "custom": true, "pinned": false}
        ]});
        let data = screen_03(Some(&snapshot), Some(&list), None);
        assert_eq!(data.own.len(), 1);
        assert_eq!(data.own[0].name, "Свой");
        assert_eq!(data.own[0].note, "");
        assert!(
            screen_03(Some(&snapshot), Some(&json!({"profiles": []})), None)
                .own
                .is_empty()
        );
        // Локальный выбор карточки (не активная).
        let data = screen_03(Some(&snapshot), None, Some(2));
        assert!(data.templates[2].selected);
        assert!(!data.templates[0].selected);
        // Без снимка активных нет.
        assert!(
            screen_03(None, None, None)
                .templates
                .iter()
                .all(|t| !t.active)
        );
    }

    /// Модалка «Подробнее»: заголовок, описание и «Что изменится» из каталога;
    /// индекс вне каталога — пустые строки.
    #[test]
    fn screen_03_modal_texts() {
        let (title, description, explain) = template_modal_03(1);
        assert_eq!(title, "Игровой");
        assert_eq!(
            description,
            "Предпочитает прямой путь к игре и сохраняет активный матч."
        );
        assert_eq!(
            explain,
            "Игровой трафик идёт напрямую, активный матч не перезапускается при изменениях; резерв — только при потере прямого пути."
        );
        let (title, description, explain) = template_modal_03(99);
        assert_eq!(title, "");
        assert_eq!(description, "");
        assert_eq!(explain, "");
    }

    /// Диалог 30 (ТЗ R39): «Игровой» относительно «Повседневного» — строки
    /// эталона 30.png; активный шаблон — диалог не открывается.
    #[test]
    fn profile_switch_open_igrovoy_rows() {
        let mut dialog = ProfileSwitchDialog::default();
        profile_switch_open(&mut dialog, "igrovoy", "povsednevny");
        assert!(dialog.open);
        assert_eq!(dialog.target_id, "igrovoy");
        assert_eq!(dialog.target_title, "Переход на игровой профиль");
        assert_eq!(
            dialog.changes,
            vec![
                (
                    "Игровые серверы".to_string(),
                    "Автоматически → предпочтительно напрямую".to_string()
                ),
                (
                    "Фоновые проверки".to_string(),
                    "Обычные → экономичные".to_string()
                ),
                (
                    "Активный сеанс".to_string(),
                    "Может потребоваться перезапуск".to_string()
                ),
            ]
        );
        let mut same = ProfileSwitchDialog::default();
        profile_switch_open(&mut same, "povsednevny", "povsednevny");
        assert!(!same.open, "активный шаблон — диалог не открывается");
    }

    /// Диалог 30: другой шаблон даёт свои изменения и заголовок.
    #[test]
    fn profile_switch_open_other_template() {
        let mut dialog = ProfileSwitchDialog::default();
        profile_switch_open(&mut dialog, "striming", "povsednevny");
        assert_eq!(dialog.target_title, "Переход на профиль «Стриминг»");
        assert_eq!(dialog.changes, fixtures::profile_changes("striming"));
        assert!(!dialog.changes.is_empty());
    }

    /// «Применить»: один `ApplyProfile` с profile_id и ревизией снимка;
    /// повторный клик не шлёт второй запрос.
    #[test]
    fn profile_switch_submit_single_intent() {
        let mut shared = crate::pipe::Shared::new();
        profile_switch_open(&mut shared.profile_switch, "igrovoy", "povsednevny");
        profile_switch_submit(&mut shared.profile_switch, &mut shared.queue, 12);
        profile_switch_submit(&mut shared.profile_switch, &mut shared.queue, 12);
        assert_eq!(shared.queue.len(), 1, "двойной клик не шлёт второй запрос");
        assert_eq!(
            shared.queue[0],
            crate::pipe::QueuedIntent::ApplyProfile {
                profile_id: "igrovoy".to_string(),
                expected_config_rev: 12,
            }
        );
        assert!(shared.profile_switch.submitting);
    }

    /// Ack Busy держит блокировку; Applied закрывает диалог с тостом
    /// «Профиль применён».
    #[test]
    fn profile_switch_ack_applied_and_busy() {
        let mut shared = crate::pipe::Shared::new();
        profile_switch_open(&mut shared.profile_switch, "igrovoy", "povsednevny");
        profile_switch_submit(&mut shared.profile_switch, &mut shared.queue, 12);
        profile_switch_ack(&mut shared, &Outcome::Busy);
        assert!(shared.profile_switch.submitting, "Busy держит блокировку");
        assert!(shared.profile_switch.open);
        profile_switch_ack(&mut shared, &Outcome::Applied { value: json!({}) });
        assert!(!shared.profile_switch.open);
        assert_eq!(shared.toast, "Профиль применён");
    }

    /// StaleRevision — баннер и «Прочитать заново» без слепого повтора;
    /// перечитывание ставит profiles.list и state.get.
    #[test]
    fn profile_switch_ack_stale_reread() {
        let mut shared = crate::pipe::Shared::new();
        profile_switch_open(&mut shared.profile_switch, "igrovoy", "povsednevny");
        profile_switch_submit(&mut shared.profile_switch, &mut shared.queue, 12);
        profile_switch_ack(
            &mut shared,
            &Outcome::StaleRevision {
                config_rev: Some(13),
            },
        );
        assert!(!shared.profile_switch.submitting);
        assert!(shared.profile_switch.stale);
        assert!(!shared.profile_switch.banner.is_empty());
        assert_eq!(shared.queue.len(), 1, "слепой повтор запрещён");
        profile_switch_reread(&mut shared);
        assert!(!shared.profile_switch.stale);
        assert_eq!(shared.profile_switch.banner, "");
        assert_eq!(shared.queue.len(), 3);
    }

    /// Закрытие (Отмена/Esc/фон): ничего не отправляется — очередь пуста,
    /// диалог и блокировка сброшены.
    #[test]
    fn profile_switch_close_resets() {
        let mut shared = crate::pipe::Shared::new();
        profile_switch_open(&mut shared.profile_switch, "igrovoy", "povsednevny");
        profile_switch_close(&mut shared.profile_switch);
        assert!(!shared.profile_switch.open);
        assert!(!shared.profile_switch.submitting);
        assert!(shared.profile_switch.changes.is_empty());
        assert!(shared.queue.is_empty(), "Отмена не шлёт");
    }

    /// Диалог 31 (ТЗ R40): снимок с pending открывает окно с именами
    /// активного и отложенного профиля; заметка шапки — «Игровой — при
    /// следующем запуске».
    #[test]
    fn pending_profile_opens_from_snapshot() {
        let snapshot = crate::fixtures::screen_31();
        let mut shared = crate::pipe::Shared::new();
        shared.snapshot = Some(snapshot.clone());
        pending_profile_sync(&mut shared, Some(&snapshot));
        assert!(pending_visible(&shared.pending_profile));
        assert_eq!(shared.pending_profile.current_name, "Повседневный");
        assert_eq!(shared.pending_profile.pending_name, "Игровой");
        assert_eq!(
            pending_note(&snapshot).as_deref(),
            Some("Игровой — при следующем запуске")
        );
    }

    /// A6: пока pending не снят, схема показывает старый профиль —
    /// подпись экрана 01 остаётся «Повседневный».
    #[test]
    fn pending_profile_scheme_keeps_old_profile() {
        let snapshot = crate::fixtures::screen_31();
        let profiles = crate::fixtures::data()["profiles.list"].clone();
        let data = screen_01(&snapshot, Some(&profiles), None, None).expect("running");
        assert!(data.caption.contains("Повседневный"));
        assert!(!data.caption.contains("Игровой"));
    }

    /// «Перезапустить сейчас»: один `RestartSession`; повторный клик пока
    /// отправка в полёте не шлёт второй запрос.
    #[test]
    fn pending_profile_restart_single_intent() {
        let mut shared = crate::pipe::Shared::new();
        let snapshot = crate::fixtures::screen_31();
        shared.snapshot = Some(snapshot.clone());
        pending_profile_sync(&mut shared, Some(&snapshot));
        pending_profile_restart(&mut shared.pending_profile, &mut shared.queue);
        pending_profile_restart(&mut shared.pending_profile, &mut shared.queue);
        assert_eq!(shared.queue.len(), 1);
        assert!(shared.pending_profile.restarting);
    }

    /// Ack Applied диалога 31: окно закрыто, тост «Сеанс перезапущен».
    #[test]
    fn pending_profile_ack_applied_closes() {
        let mut shared = crate::pipe::Shared::new();
        let snapshot = crate::fixtures::screen_31();
        shared.snapshot = Some(snapshot.clone());
        pending_profile_sync(&mut shared, Some(&snapshot));
        pending_profile_restart(&mut shared.pending_profile, &mut shared.queue);
        pending_profile_ack(&mut shared, &Outcome::Applied { value: json!({}) });
        assert!(!pending_visible(&shared.pending_profile));
        assert_eq!(shared.toast, "Сеанс перезапущен");
    }

    /// Ack Busy: окно остаётся, кнопка заблокирована.
    #[test]
    fn pending_profile_ack_busy_keeps_block() {
        let mut shared = crate::pipe::Shared::new();
        let snapshot = crate::fixtures::screen_31();
        shared.snapshot = Some(snapshot.clone());
        pending_profile_sync(&mut shared, Some(&snapshot));
        pending_profile_restart(&mut shared.pending_profile, &mut shared.queue);
        pending_profile_ack(&mut shared, &Outcome::Busy);
        assert!(pending_visible(&shared.pending_profile));
        assert!(shared.pending_profile.restarting);
    }

    /// Ack Failed: баннер «Ядро не подтвердило перезапуск», окно остаётся.
    #[test]
    fn pending_profile_ack_failed_banner() {
        let mut shared = crate::pipe::Shared::new();
        let snapshot = crate::fixtures::screen_31();
        shared.snapshot = Some(snapshot.clone());
        pending_profile_sync(&mut shared, Some(&snapshot));
        pending_profile_restart(&mut shared.pending_profile, &mut shared.queue);
        pending_profile_ack(
            &mut shared,
            &Outcome::Failed {
                kind: "timeout".to_string(),
                message: "timeout".to_string(),
            },
        );
        assert!(pending_visible(&shared.pending_profile));
        assert_eq!(
            shared.pending_profile.banner,
            "Ядро не подтвердило перезапуск"
        );
        assert!(!shared.pending_profile.restarting);
    }

    /// «Позже»: окно закрыто, pending остаётся в снимке, заметка шапки на
    /// месте; на той же генерации окно не открывается повторно, на новой —
    /// открывается.
    #[test]
    fn pending_profile_later_keeps_pending_and_note() {
        let mut shared = crate::pipe::Shared::new();
        let snapshot = crate::fixtures::screen_31();
        shared.snapshot = Some(snapshot.clone());
        pending_profile_sync(&mut shared, Some(&snapshot));
        pending_profile_later(&mut shared);
        assert!(!pending_visible(&shared.pending_profile));
        assert!(pending_profile(&snapshot).is_some());
        assert!(pending_note(&snapshot).is_some());
        pending_profile_sync(&mut shared, Some(&snapshot));
        assert!(!pending_visible(&shared.pending_profile), "та же генерация");
        let mut next = snapshot;
        next["session_generation"] = json!(2);
        shared.snapshot = Some(next.clone());
        pending_profile_sync(&mut shared, Some(&next));
        assert!(pending_visible(&shared.pending_profile), "новая генерация");
    }

    /// Шторка 37 (ТЗ R33): шесть строк из каталога шаблонов экрана 03,
    /// порядок и описания (`compare`) как в фикстуре.
    #[test]
    fn compare_items_from_catalog() {
        let items = compare_items();
        assert_eq!(items.len(), 6);
        let names: Vec<&str> = items.iter().map(|item| item.name.as_str()).collect();
        assert_eq!(
            names,
            [
                "Повседневный",
                "Игровой",
                "Стриминг",
                "Рабочий",
                "Только VPN",
                "Без VPN"
            ]
        );
        assert_eq!(
            items[0].description,
            "Выбор доступного маршрута для обычных задач"
        );
        assert_eq!(items[4].description, "При сбое закрыть охваченный трафик");
        assert_eq!(
            items[5].description,
            "Некоторые ресурсы могут быть недоступны"
        );
    }

    /// Открытие/закрытие через модель: по умолчанию закрыта, open — шесть
    /// строк, close — снова закрыта; повторный open не дублирует строки.
    #[test]
    fn compare_open_close() {
        let mut drawer = CompareDrawer::default();
        assert!(!drawer.open);
        assert!(drawer.items.is_empty());
        compare_open(&mut drawer);
        assert!(drawer.open);
        assert_eq!(drawer.items.len(), 6);
        compare_open(&mut drawer);
        assert_eq!(drawer.items.len(), 6);
        compare_close(&mut drawer);
        assert!(!drawer.open);
    }

    /// Esc закрывает шторку так же, как «Закрыть» (обработчик шторки зовёт
    /// `compare_close`): после закрытия список остаётся для повторного
    /// открытия без дублей.
    #[test]
    fn compare_escape_closes() {
        let mut drawer = CompareDrawer::default();
        compare_open(&mut drawer);
        // Esc → compare_close (тот же путь, что и кнопка «Закрыть»).
        compare_close(&mut drawer);
        assert!(!drawer.open);
        compare_open(&mut drawer);
        assert!(drawer.open);
        assert_eq!(drawer.items.len(), 6);
    }

    /// Описания шторки не дублируют описания карточек экрана 03: это поле
    /// `compare` каталога, а не `description`.
    #[test]
    fn compare_descriptions_not_card_descriptions() {
        let cards = screen_03(None, None, None);
        let items = compare_items();
        for (card, item) in cards.templates.iter().zip(items.iter()) {
            assert_eq!(card.name, item.name);
            assert_ne!(card.description, item.description);
            assert!(!item.description.is_empty());
        }
    }

    /// capture 37: шторка открыта поверх экрана 03, список — шесть строк.
    #[test]
    fn compare_drawer_capture_state() {
        let drawer = compare_drawer();
        assert!(drawer.open);
        assert_eq!(drawer.items.len(), 6);
    }

    /// Формат uptime: 0 с → «< 1 мин», 84 мин → «01 ч 24 мин»,
    /// 5 ч → «05 ч 00 мин»; менее часа — двузначные минуты.
    #[test]
    fn uptime_text_format() {
        assert_eq!(uptime_text(0), "< 1 мин");
        assert_eq!(uptime_text(59), "< 1 мин");
        assert_eq!(uptime_text(60), "01 мин");
        assert_eq!(uptime_text(30 * 60), "30 мин");
        assert_eq!(uptime_text(5040), "01 ч 24 мин");
        assert_eq!(uptime_text(5 * 3600), "05 ч 00 мин");
    }

    /// Uptime из снимка: фикстура `state.get` без полей — None; объект
    /// сеанса с `uptime_sec`/`started_at` — Some.
    #[test]
    fn uptime_seconds_from_snapshot_or_none() {
        assert!(uptime_seconds(&crate::fixtures::snapshot()).is_none());
        let mut value = crate::fixtures::snapshot();
        value["session"] = json!({"uptime_sec": 120});
        assert_eq!(uptime_seconds(&value), Some(120));
        value["session"] = json!({"started_at": 100});
        assert!(uptime_seconds(&value).is_some());
    }

    /// Экран 04: начальный выбор радио по `routing_mode` снимка
    /// (automatic→0, profile→1, manual→2; неизвестное — 0), переключатели —
    /// из `settings.get` (automation.overrides) или по умолчанию из фикстуры.
    #[test]
    fn screen_04_source_by_routing_mode_and_settings() {
        let mut value = crate::fixtures::snapshot();
        value["routing_mode"] = json!("automatic");
        assert_eq!(screen_04_source(Some(&value), None).chose, 0);
        value["routing_mode"] = json!("profile");
        assert_eq!(screen_04_source(Some(&value), None).chose, 1);
        value["routing_mode"] = json!("manual");
        assert_eq!(screen_04_source(Some(&value), None).chose, 2);
        value["routing_mode"] = json!("bogus");
        assert_eq!(screen_04_source(Some(&value), None).chose, 0);
        // Без снимка — первая строка.
        assert_eq!(screen_04_source(None, None).chose, 0);
        // Ключей automation нет — значения по умолчанию фикстуры.
        let source = screen_04_source(Some(&value), Some(&json!({"config_rev": 12})));
        assert!(source.fallback_try);
        assert!(!source.ask_before);
        // Ключи есть — значения из settings.get.
        let settings = json!({"automation": {"overrides": {
            "select_path": false, "ask_before_switch": true
        }}});
        let source = screen_04_source(Some(&value), Some(&settings));
        assert!(!source.fallback_try);
        assert!(source.ask_before);
    }

    /// Кнопки экрана 04: «Сохранить» активна при изменениях и без ожидания
    /// ответа; «Отменить» активна при изменениях; баннер устаревшей ревизии.
    #[test]
    fn screen_04_buttons_and_stale() {
        let form = Screen04Form::default();
        let data = screen_04_data(&form, true, false, false);
        assert!(data.save_enabled);
        assert!(data.reset_enabled);
        assert!(!data.stale);
        let data = screen_04_data(&form, true, true, true);
        assert!(!data.save_enabled, "Busy — кнопка недоступна");
        assert!(data.reset_enabled);
        assert!(data.stale);
        let data = screen_04_data(&form, false, false, false);
        assert!(!data.save_enabled);
        assert!(!data.reset_enabled);
        // Подписи чипов из фикстуры: обычный — индекс 1, неизвестные — 0.
        let data = screen_04_data(&form, false, false, false);
        assert_eq!(data.checks_label, "Обычные");
        assert_eq!(data.unknown_label, "Авто");
    }

    /// Патч экрана 04: только изменённые ключи (`automation.preset`,
    /// изменённые overrides); чипы не шлются; без изменений — None.
    #[test]
    fn screen_04_patch_only_changed_keys() {
        let saved = Screen04Form::default();
        // Только радио.
        let mut form = saved;
        form.chose = 1;
        assert_eq!(
            screen_04_patch(&form, &saved),
            Some(json!({"automation": {"preset": "profile"}}))
        );
        // Только переключатель «попробовать другой путь».
        let mut form = saved;
        form.fallback_try = false;
        assert_eq!(
            screen_04_patch(&form, &saved),
            Some(json!({"automation": {"overrides": {"select_path": false}}}))
        );
        // Радио и оба переключателя.
        let mut form = saved;
        form.chose = 2;
        form.fallback_try = false;
        form.ask_before = true;
        assert_eq!(
            screen_04_patch(&form, &saved),
            Some(json!({"automation": {
                "preset": "manual",
                "overrides": {"select_path": false, "ask_before_switch": true}
            }}))
        );
        // Только чипы — ядру шить нечего.
        let mut form = saved;
        form.checks = 2;
        form.unknown = 3;
        assert_eq!(screen_04_patch(&form, &saved), None);
        assert_eq!(preset_name(0), "automatic");
        assert_eq!(preset_name(1), "profile");
        assert_eq!(preset_name(2), "manual");
    }

    /// «Отменить» возвращает форму к сохранённому состоянию: после
    /// присвоения saved патч пуст, кнопки неактивны.
    #[test]
    fn screen_04_reset_clears_dirty() {
        let saved = Screen04Form::default();
        let mut form = saved;
        form.chose = 1;
        form.ask_before = true;
        assert!(form != saved);
        assert!(screen_04_patch(&form, &saved).is_some());
        let form = saved;
        assert_eq!(screen_04_patch(&form, &saved), None);
        let data = screen_04_data(&form, false, false, false);
        assert!(!data.save_enabled);
        assert!(!data.reset_enabled);
    }

    #[test]
    fn ack_toasts_settings_patch() {
        assert_eq!(
            ack_toast("SettingsPatch", &Outcome::Applied { value: json!({}) }),
            "Сохранено"
        );
        assert_eq!(
            ack_toast(
                "SettingsPatch",
                &Outcome::StaleRevision {
                    config_rev: Some(4)
                }
            ),
            "Настройки изменены в другом месте"
        );
        // Экран 15 (ТЗ R22): тот же текст тоста для своего вида намерения.
        assert_eq!(
            ack_toast("SettingsPatch15", &Outcome::Applied { value: json!({}) }),
            "Сохранено"
        );
        assert_eq!(
            ack_toast(
                "SettingsPatch15",
                &Outcome::StaleRevision {
                    config_rev: Some(4)
                }
            ),
            "Настройки изменены в другом месте"
        );
    }

    /// Экран 05: фильтр по «youtube»/«чат»/пусто; «Ничего не найдено» при
    /// пустом результате; выбор строки меняет правую панель; смена действия.
    #[test]
    fn screen_05_filter_and_selection() {
        let rows = screen_05_rows();
        assert_eq!(rows.len(), 5);
        // Пустой фильтр — все строки.
        assert_eq!(screen_05_filter(&rows, "").len(), 5);
        // По «youtube» — только YouTube.
        let filtered = screen_05_filter(&rows, "youtube");
        assert_eq!(filtered.len(), 1);
        assert_eq!(filtered[0].title, "YouTube");
        // По «чат» — Discord (подпись «Голос и чат»).
        let filtered = screen_05_filter(&rows, "чат");
        assert_eq!(filtered.len(), 1);
        assert_eq!(filtered[0].title, "Discord");
        // Ничего не найдено.
        assert!(screen_05_filter(&rows, "xyz").is_empty());
        // Выбор строки: «Рабочий портал» (индекс 3) — правая панель с адресом.
        let data = screen_05_data(&rows, "", 3, true);
        assert_eq!(data.selected_title, "Рабочий портал");
        assert_eq!(data.selected_address, "portal.example.org");
        assert!(data.show_on_scheme);
        // Выбор другой строки.
        let data = screen_05_data(&rows, "", 0, false);
        assert_eq!(data.selected_title, "YouTube");
        assert_eq!(data.selected_address, "");
        assert!(!data.show_on_scheme);
    }

    /// Смена действия: индекс в списке применимых; вне списка — без изменения;
    /// повторный выбор текущего — без изменения.
    #[test]
    fn screen_05_action_change() {
        let mut rows = screen_05_rows();
        // YouTube: действия [Автоматически, Напрямую, Только VPN].
        assert!(screen_05_set_action(&mut rows, 0, 1)); // → Напрямую
        assert_eq!(rows[0].action(), "Напрямую");
        // Повторный выбор текущего — без изменения.
        assert!(!screen_05_set_action(&mut rows, 0, 1));
        // Вне списка — без изменения.
        assert!(!screen_05_set_action(&mut rows, 0, 99));
        // Telegram: первое действие — «Мост Telegram».
        assert_eq!(rows[2].action(), "Мост Telegram");
        assert!(screen_05_set_action(&mut rows, 2, 1)); // → Автоматически
        assert_eq!(rows[2].action(), "Автоматически");
        // Индекс вне строк — без изменения.
        assert!(!screen_05_set_action(&mut rows, 99, 0));
    }

    /// Экран 06: четыре узла в порядке эталона, статусы пинг/пинг/
    /// не проверен/недоступен.
    #[test]
    fn screen_06_nodes_and_statuses() {
        let nodes = screen_06_rows();
        assert_eq!(nodes.len(), 4);
        assert_eq!(nodes[0].status, NodeStatus::Ping(47));
        assert_eq!(nodes[1].status, NodeStatus::Ping(62));
        assert_eq!(nodes[2].status, NodeStatus::Unchecked);
        assert_eq!(nodes[3].status, NodeStatus::Unavailable);
        assert_eq!(nodes[0].name, "Франкфурт");
        assert_eq!(nodes[3].subtitle, "Недоступен · тайм-аут");
    }

    /// Экран 06: переключение «Автоматически» проходит в данные, счётчик
    /// «1 / 3» и подписка из фикстуры (ТЗ §3.3).
    #[test]
    fn screen_06_auto_and_counter() {
        let data = screen_06_data(true);
        assert!(data.auto_select);
        let data = screen_06_data(false);
        assert!(!data.auto_select);
        assert_eq!(data.ready_count, 1);
        assert_eq!(data.total_count, 3);
        let sub = data.subscription.as_ref().expect("подписка фикстуры");
        assert_eq!(sub.name, "Подписка");
        assert_eq!(sub.host, "example.org");
        assert_eq!(sub.last_ok_label, "Обновлена сегодня");
        assert_eq!(sub.next_label, "Следующая через 24 ч");
        assert!(sub.enabled);
        assert_eq!(sub.interval_hours, 24);
        assert!(!sub.busy);
    }

    /// R-D3/§3.4: экран 06 из connection.nodes — метки ролей в порядке
    /// «выбран · применён · ожидает применения · рекомендован», пустое имя
    /// — id; без проверок все статусы Unchecked, ready_count 0 (готовность
    /// только по свежему request); endpoint из каталога снимка в подпись
    /// не попадает. Подписки нет — блок скрыт.
    #[test]
    fn screen_06_live_from_nodes_reply() {
        let nodes_reply = json!({
            "nodes": [
                {"id": "n1", "name": "Франкфурт"},
                {"id": "n2", "name": "Хельсинки"},
                {"id": "n3", "name": ""}
            ],
            "catalog_rev": 1,
            "config_rev": 12,
            "active_node": "n1",
            "recommended_node": "n3"
        });
        let snapshot = json!({
            "active_node": "n1",
            "applied_node": "n2",
            "pending_node": "n3",
            "catalog": {"rev": 1, "nodes": [
                {"id": "n1", "name": "Франкфурт", "endpoint": "external:n1"},
                {"id": "n2", "name": "Хельсинки", "endpoint": "external:n2"},
                {"id": "n3", "name": "Варшава", "endpoint": "external:n3"}
            ]}
        });
        let data = screen_06_live(true, Some(&nodes_reply), Some(&snapshot), None, false, 1000)
            .expect("nodes");
        assert!(data.auto_select);
        assert_eq!(data.total_count, 3);
        // §3.4: готовность не считается по applied_node — проверок нет.
        assert_eq!(data.ready_count, 0);
        // Подписки нет в ответе — блок не показывается (ТЗ §3.3).
        assert!(data.subscription.is_none());
        assert_eq!(data.nodes[0].name, "Франкфурт");
        assert_eq!(data.nodes[0].subtitle, "выбран");
        assert_eq!(data.nodes[1].subtitle, "применён");
        // Пустое имя — id; метки через « · » в заданном порядке.
        assert_eq!(data.nodes[2].name, "n3");
        assert_eq!(data.nodes[2].subtitle, "ожидает применения · рекомендован");
        assert!(
            data.nodes
                .iter()
                .all(|node| node.status == NodeStatus::Unchecked)
        );
        // endpoint из каталога снимка в подпись не попадает.
        assert!(
            data.nodes
                .iter()
                .all(|node| !node.subtitle.contains("external"))
        );
    }

    /// R-D3/§3.4: connection.nodes нет — узлы из каталога снимка (endpoint
    /// не показывается); «рекомендован» без ответа connection.nodes не
    /// появляется; готовность без проверок — 0.
    #[test]
    fn screen_06_live_falls_back_to_catalog() {
        let snapshot = json!({
            "active_node": "n1",
            "applied_node": "n1",
            "pending_node": null,
            "catalog": {"rev": 1, "nodes": [
                {"id": "n1", "name": "Франкфурт", "endpoint": "external:n1"},
                {"id": "n2", "name": "Хельсинки", "endpoint": "external:n2"}
            ]}
        });
        let data =
            screen_06_live(false, None, Some(&snapshot), None, false, 1000).expect("catalog");
        assert!(!data.auto_select);
        assert_eq!(data.total_count, 2);
        assert_eq!(data.ready_count, 0);
        assert_eq!(data.nodes[0].subtitle, "выбран · применён");
        assert_eq!(data.nodes[1].subtitle, "узел каталога");
        assert!(
            data.nodes
                .iter()
                .all(|node| !node.subtitle.contains("external"))
        );
    }

    /// R-D3: ни списка узлов, ни каталога — None (вызов оставляет
    /// фикстуру); пустой ответ connection.nodes — фолбэк на снимок.
    #[test]
    fn screen_06_live_none_without_nodes() {
        assert!(screen_06_live(true, None, None, None, false, 1000).is_none());
        assert!(
            screen_06_live(true, Some(&json!({})), Some(&json!({})), None, false, 1000).is_none()
        );
        assert!(
            screen_06_live(true, Some(&json!({"nodes": []})), None, None, false, 1000).is_none()
        );
    }

    /// ТЗ §3.3: экран 06 из `subscriptions.list` — первая запись даёт вид
    /// подписки (id, имя, хост, статус, подписи времени, интервал,
    /// включённость); `busy` проходит из вызова.
    #[test]
    fn screen_06_live_subscription_from_list() {
        let nodes_reply = json!({"nodes": [{"id": "n1", "name": "Франкфурт"}]});
        let subs = json!({
            "subscriptions": [
                {"id": "sub-1", "name": "Моя подписка", "host": "example.org",
                 "last_status": "ok", "last_fetch_at": 1000, "next_fetch_at": 0,
                 "last_error": "", "node_count": 3, "missing_count": 0,
                 "interval_hours": 24, "enabled": true, "added_at": 500},
            ]
        });
        let data =
            screen_06_live(true, Some(&nodes_reply), None, Some(&subs), true, 1000).expect("nodes");
        let sub = data.subscription.as_ref().expect("подписка");
        assert_eq!(sub.id, "sub-1");
        assert_eq!(sub.name, "Моя подписка");
        assert_eq!(sub.host, "example.org");
        assert_eq!(sub.status, "ok");
        assert_eq!(sub.interval_hours, 24);
        assert!(sub.enabled);
        assert!(sub.busy);
    }

    /// §3.4: готовность — только по свежему успешному request: свежий ok
    /// даёт Ping и ready_count; applied_node без проверок готовности не
    /// добавляет.
    #[test]
    fn screen_06_live_ready_by_fresh_request_only() {
        let now = 1_767_225_600;
        let fresh = "2026-01-01T00:00:00Z";
        let nodes_reply = json!({
            "nodes": [
                {"id": "n1", "name": "Франкфурт"},
                {"id": "n2", "name": "Хельсинки"}
            ],
            "active_node": "n2",
            "checks": {
                "n1": {"request": {"node_id": "n1", "kind": "request", "ok": true,
                                    "latency_ms": 42, "checked_at": fresh}},
                "n2": {"request": {"node_id": "n2", "kind": "request", "ok": false,
                                    "latency_ms": 0, "checked_at": fresh,
                                    "error": "timeout"}}
            }
        });
        let snapshot = json!({"active_node": "n2", "applied_node": "n2", "pending_node": null});
        let data = screen_06_live(true, Some(&nodes_reply), Some(&snapshot), None, false, now)
            .expect("nodes");
        // n1 готов (свежий request ok); n2 — applied, но запрос не прошёл.
        assert_eq!(data.ready_count, 1);
        assert_eq!(data.nodes[0].status, NodeStatus::Ping(42));
        assert_eq!(data.nodes[0].checked_label, "проверено только что");
        assert_eq!(data.nodes[1].status, NodeStatus::Unavailable);
        assert_eq!(data.nodes[1].error, "таймаут");
        assert!(data.nodes[1].subtitle.contains("запрос не прошёл: таймаут"));
    }

    /// §3.4: TCP-доступность не даёт готовности: свежий tcp ok — узел
    /// Unchecked, ready_count 0, чип «TCP N мс» (tcp_ok_ms/tcp_label).
    #[test]
    fn screen_06_live_tcp_ok_is_not_ready() {
        let now = 1_767_225_600;
        let fresh = "2026-01-01T00:00:00Z";
        let nodes_reply = json!({
            "nodes": [{"id": "n1", "name": "Франкфурт"}],
            "checks": {
                "n1": {"tcp": {"node_id": "n1", "kind": "tcp", "ok": true,
                                "latency_ms": 12, "checked_at": fresh}}
            }
        });
        let data = screen_06_live(true, Some(&nodes_reply), None, None, false, now).expect("nodes");
        assert_eq!(data.ready_count, 0);
        let node = &data.nodes[0];
        assert_eq!(node.status, NodeStatus::Unchecked);
        assert_eq!(node.tcp_ok_ms, Some(12));
        assert_eq!(node.tcp_label, "TCP доступен · 12 мс");
        assert!(node.subtitle.contains("TCP доступен · 12 мс"));
    }

    /// §3.4: устаревший checked_at (старше 600 с) — неизвестное состояние:
    /// Unchecked, без подписей, ready_count 0.
    #[test]
    fn screen_06_live_stale_check_is_unchecked() {
        let now = 1_767_225_600;
        let stale = "2025-12-31T23:49:59Z"; // now - 601 с
        let nodes_reply = json!({
            "nodes": [{"id": "n1", "name": "Франкфурт"}],
            "checks": {
                "n1": {"request": {"node_id": "n1", "kind": "request", "ok": true,
                                    "latency_ms": 42, "checked_at": stale}}
            }
        });
        let data = screen_06_live(true, Some(&nodes_reply), None, None, false, now).expect("nodes");
        assert_eq!(data.ready_count, 0);
        let node = &data.nodes[0];
        assert_eq!(node.status, NodeStatus::Unchecked);
        assert_eq!(node.checked_label, "");
        assert_eq!(node.error, "");
    }

    /// §3.4: свежий request не ok — Unavailable и русский текст ошибки
    /// (маппер классов); не готов.
    #[test]
    fn screen_06_live_failed_request_unavailable() {
        let now = 1_767_225_600;
        let fresh = "2026-01-01T00:00:00Z";
        let nodes_reply = json!({
            "nodes": [{"id": "n1", "name": "Франкфурт"}],
            "checks": {
                "n1": {"request": {"node_id": "n1", "kind": "request", "ok": false,
                                    "latency_ms": 0, "checked_at": fresh,
                                    "error": "refused"}}
            }
        });
        let data = screen_06_live(true, Some(&nodes_reply), None, None, false, now).expect("nodes");
        assert_eq!(data.ready_count, 0);
        let node = &data.nodes[0];
        assert_eq!(node.status, NodeStatus::Unavailable);
        assert_eq!(node.error, "отказ соединения");
    }

    /// §3.4: TCP не ok без запроса — Unavailable с причиной из TCP.
    #[test]
    fn screen_06_live_tcp_failed_without_request() {
        let now = 1_767_225_600;
        let fresh = "2026-01-01T00:00:00Z";
        let nodes_reply = json!({
            "nodes": [{"id": "n1", "name": "Франкфурт"}],
            "checks": {
                "n1": {"tcp": {"node_id": "n1", "kind": "tcp", "ok": false,
                                "latency_ms": 0, "checked_at": fresh,
                                "error": "unreachable"}}
            }
        });
        let data = screen_06_live(true, Some(&nodes_reply), None, None, false, now).expect("nodes");
        assert_eq!(data.ready_count, 0);
        let node = &data.nodes[0];
        assert_eq!(node.status, NodeStatus::Unavailable);
        assert_eq!(node.error, "узел недоступен");
        assert_eq!(node.tcp_label, "TCP: узел недоступен");
    }

    /// §3.4: отменённая проверка — неизвестное состояние (Unchecked),
    /// не «запрос не прошёл»; причина — «проверка отменена».
    #[test]
    fn screen_06_live_cancelled_check_is_unchecked() {
        let now = 1_767_225_600;
        let fresh = "2026-01-01T00:00:00Z";
        let nodes_reply = json!({
            "nodes": [{"id": "n1", "name": "Франкфурт"}],
            "checks": {
                "n1": {"request": {"node_id": "n1", "kind": "request", "ok": false,
                                    "latency_ms": 0, "checked_at": fresh,
                                    "error": "cancelled"}}
            }
        });
        let data = screen_06_live(true, Some(&nodes_reply), None, None, false, now).expect("nodes");
        assert_eq!(data.ready_count, 0);
        let node = &data.nodes[0];
        assert_eq!(node.status, NodeStatus::Unchecked);
        assert_eq!(node.error, "проверка отменена");
        assert!(!node.subtitle.contains("запрос не прошёл"));
        assert!(node.subtitle.contains("проверка отменена"));
    }

    /// §3.4: маппер классов ошибок — все девять и неизвестный код.
    #[test]
    fn node_error_label_classes() {
        assert_eq!(node_error_label(Some("timeout")), "таймаут");
        assert_eq!(node_error_label(Some("refused")), "отказ соединения");
        assert_eq!(node_error_label(Some("unreachable")), "узел недоступен");
        assert_eq!(node_error_label(Some("dns")), "имя не найдено");
        assert_eq!(
            node_error_label(Some("engine_start_failed")),
            "движок не запустился"
        );
        assert_eq!(node_error_label(Some("probe_failed")), "запрос не прошёл");
        assert_eq!(node_error_label(Some("cancelled")), "проверка отменена");
        assert_eq!(
            node_error_label(Some("no_endpoint")),
            "нет адреса в профиле узла"
        );
        assert_eq!(node_error_label(Some("bogus")), "неизвестная ошибка");
        assert_eq!(node_error_label(None), "неизвестная ошибка");
    }

    /// §3.4: подпись времени проверки — «только что», минуты, часы.
    #[test]
    fn checked_time_label_granularity() {
        let now = 1_767_225_600;
        assert_eq!(checked_time_label(now, now), "проверено только что");
        assert_eq!(checked_time_label(now - 59, now), "проверено только что");
        assert_eq!(checked_time_label(now - 300, now), "проверено 5 мин назад");
        assert_eq!(checked_time_label(now - 7200, now), "проверено 2 ч назад");
    }

    /// §3.4: разбор RFC3339 UTC и смещений; мусор — None.
    #[test]
    fn parse_rfc3339_secs_parses_utc() {
        assert_eq!(parse_rfc3339_secs("1970-01-01T00:00:00Z"), Some(0));
        assert_eq!(
            parse_rfc3339_secs("2026-01-01T00:00:00Z"),
            Some(1_767_225_600)
        );
        assert_eq!(
            parse_rfc3339_secs("2026-01-01T00:00:00.123Z"),
            Some(1_767_225_600)
        );
        assert_eq!(
            parse_rfc3339_secs("2026-01-01T03:00:00+03:00"),
            Some(1_767_225_600)
        );
        assert_eq!(parse_rfc3339_secs("2026-01-01T00:00:00"), None);
        assert_eq!(parse_rfc3339_secs("2026-01-01 00:00:00Z"), None);
        assert_eq!(parse_rfc3339_secs("мусор"), None);
    }

    /// §3.4: id узла строки из connection.nodes по индексу; вне списка —
    /// None. Имя узла по id — из каталога, иначе id.
    #[test]
    fn screen06_node_helpers() {
        let nodes_reply = json!({
            "nodes": [{"id": "n1", "name": "Франкфурт"}, {"id": "n2", "name": ""}]
        });
        assert_eq!(
            screen06_node_id(Some(&nodes_reply), 0).as_deref(),
            Some("n1")
        );
        assert_eq!(
            screen06_node_id(Some(&nodes_reply), 1).as_deref(),
            Some("n2")
        );
        assert_eq!(screen06_node_id(Some(&nodes_reply), 5), None);
        assert_eq!(screen06_node_id(None, 0), None);
        assert_eq!(screen06_node_name(Some(&nodes_reply), "n1"), "Франкфурт");
        assert_eq!(screen06_node_name(Some(&nodes_reply), "n2"), "n2");
        assert_eq!(screen06_node_name(None, "n3"), "n3");
    }

    /// ТЗ §3.3: подпись последнего обновления — ошибка, сегодня/вчера/
    /// дата (локальная дата через ту же конвертацию) и пусто.
    #[test]
    fn subscription_fetch_labels() {
        // Ошибка — «Ошибка: …» (last_error уже без URL); пустой текст — «Ошибка».
        let entry = json!({"last_status": "error", "last_error": "тайм-аут сети"});
        assert_eq!(subscription_fetch_label(&entry, 0), "Ошибка: тайм-аут сети");
        let entry = json!({"last_status": "error", "last_error": ""});
        assert_eq!(subscription_fetch_label(&entry, 0), "Ошибка");
        // Не обновлялась — пусто.
        let entry = json!({"last_status": "", "last_fetch_at": 0});
        assert_eq!(subscription_fetch_label(&entry, 0), "");
        // Сегодня: last_fetch_at == now — та же локальная дата.
        let now = 1_767_225_600;
        let entry = json!({"last_status": "ok", "last_fetch_at": now});
        assert_eq!(subscription_fetch_label(&entry, now), "Обновлена сегодня");
        // Вчера: сутки назад.
        let entry = json!({"last_status": "ok", "last_fetch_at": now - 86_400});
        assert_eq!(subscription_fetch_label(&entry, now), "Обновлена вчера");
        // Давным давно — ДД.ММ.ГГГГ (ожидаемое — та же конвертация).
        let last = now - 86_400 * 400;
        let entry = json!({"last_status": "ok", "last_fetch_at": last});
        let (year, month, day) = local_date_secs(last).expect("локальная дата");
        assert_eq!(
            subscription_fetch_label(&entry, now),
            format!("Обновлена {day:02}.{month:02}.{year:04}")
        );
    }

    /// ТЗ §3.3: подпись следующего обновления — выключено, N ч (round,
    /// минимум 1) и пусто.
    #[test]
    fn subscription_next_labels() {
        let now = 1_767_225_600;
        let off = json!({"enabled": false, "next_fetch_at": now + 3600});
        assert_eq!(
            subscription_next_label(&off, now),
            "Автообновление выключено"
        );
        let on = |next: u64| json!({"enabled": true, "next_fetch_at": next});
        assert_eq!(
            subscription_next_label(&on(now + 3600), now),
            "Следующая через 1 ч"
        );
        // 1.5 ч — round до 2 ч.
        assert_eq!(
            subscription_next_label(&on(now + 5400), now),
            "Следующая через 2 ч"
        );
        // Меньше получаса — минимум 1 ч.
        assert_eq!(
            subscription_next_label(&on(now + 60), now),
            "Следующая через 1 ч"
        );
        // next_fetch_at = 0 — пусто.
        assert_eq!(subscription_next_label(&on(0), now), "");
    }

    /// ТЗ §3.3: интервал −/+ по списку, границы и значение вне списка.
    #[test]
    fn screen06_interval_steps() {
        assert_eq!(screen06_next_interval(24, -1), 12);
        assert_eq!(screen06_next_interval(24, 1), 48);
        // Границы списка не выходят.
        assert_eq!(screen06_next_interval(1, -1), 1);
        assert_eq!(screen06_next_interval(48, 1), 48);
        // Вне списка — ближайший по значению (5 → 6, шаг −1 → 3).
        assert_eq!(screen06_next_interval(5, -1), 3);
        assert_eq!(screen06_next_interval(5, 1), 12);
    }

    /// Дни от эпохи (алгоритм Hinnant'а) — опорные даты.
    #[test]
    fn days_from_civil_reference_dates() {
        assert_eq!(days_from_civil(1970, 1, 1), 0);
        assert_eq!(days_from_civil(1970, 1, 2), 1);
        assert_eq!(days_from_civil(2000, 3, 1), 11_017);
    }

    /// Экран 07: статусы → подписи, дефолтный выбор — zapret2; живой
    /// `modules.list` меняет статус по id, остальные — фикстура; без
    /// работающих дефолт — первый.
    #[test]
    fn screen_07_rows_and_default() {
        let rows = screen_07_rows(None);
        assert_eq!(rows.len(), 5);
        assert_eq!(module_status_text(rows[0].status), "Работает");
        assert_eq!(module_status_text(rows[3].status), "Остановлен");
        assert_eq!(module_status_text(rows[4].status), "Не установлен");
        assert_eq!(screen_07_default_selected(&rows), 1);
        // Живой список: id совпал — статус из записи; остальные — фикстура.
        let list = json!({"modules": [
            {"id": "zapret2", "enabled": false},
            {"id": "wintun", "status": "running"}
        ]});
        let rows = screen_07_rows(Some(&list));
        assert_eq!(rows[1].status, ModuleStatus::Stopped);
        assert_eq!(rows[4].status, ModuleStatus::Running);
        assert_eq!(rows[0].status, ModuleStatus::Running);
        // Нет работающих — дефолт первый.
        let rows = screen_07_rows(Some(&json!({"modules": [
            {"id": "xray", "status": "stopped"},
            {"id": "zapret2", "status": "stopped"},
            {"id": "tgws", "status": "not_installed"}
        ]})));
        assert_eq!(screen_07_default_selected(&rows), 0);
    }

    /// Данные экрана 07: выбор ставит флаг строке; индекс вне списка
    /// урезается до последнего.
    #[test]
    fn screen_07_data_selection() {
        let rows = screen_07_rows(None);
        let data = screen_07_data(&rows, 3);
        assert_eq!(data.selected, 3);
        assert!(data.modules[3].selected);
        assert!(!data.modules[1].selected);
        assert_eq!(data.modules[3].name, "sing-box");
        let data = screen_07_data(&rows, 99);
        assert_eq!(data.selected, 4);
        assert!(data.modules[4].selected);
    }

    /// Строки экрана 08: порядок и состояния фикстуры; живой `modules.list`
    /// меняет состояние по id; переключатель — у driver/module.
    #[test]
    fn screen_08_rows_and_live() {
        let rows = screen_08_rows(None);
        assert_eq!(rows.len(), 5);
        let names: Vec<&str> = rows.iter().map(|row| row.name.as_str()).collect();
        assert_eq!(
            names,
            [
                "Ядро Bypass Manager",
                "Xray",
                "Запрет DPI · zapret2",
                "Драйвер Wintun",
                "Дополнительные модули"
            ]
        );
        assert_eq!(rows[0].state, InstallState::Current);
        assert_eq!(rows[3].state, InstallState::Available);
        assert_eq!(rows[4].kind, PackageKind::Module);
        assert!(package_selectable(rows[3].kind));
        assert!(!package_selectable(rows[0].kind));
        // Живой modules.list: wintun установлен и не актуален.
        let rows = screen_08_rows(Some(&json!({"modules": [
            {"id": "wintun", "installed": true, "current": false}
        ]})));
        assert_eq!(rows[3].state, InstallState::Installed);
        assert_eq!(rows[0].state, InstallState::Current);
        // Нет поля installed — состояние остаётся фикстурным.
        let rows = screen_08_rows(Some(&json!({"modules": [{"id": "wintun"}]})));
        assert_eq!(rows[3].state, InstallState::Available);
    }

    /// «N пакет(ов)»: 1/21 — пакет, 2/4 — пакета, 5/11/0 — пакетов.
    #[test]
    fn packages_count_label_plural() {
        assert_eq!(packages_count_label(1), "1 пакет");
        assert_eq!(packages_count_label(2), "2 пакета");
        assert_eq!(packages_count_label(5), "5 пакетов");
        assert_eq!(packages_count_label(0), "0 пакетов");
        assert_eq!(packages_count_label(11), "11 пакетов");
        assert_eq!(packages_count_label(21), "21 пакет");
    }

    /// Данные экрана 08: пересчёт выбранных («1 пакет», «2 пакета»),
    /// «Дополнительные модули» добавляет пакет, при 0 — список пуст,
    /// выбор Wintun меняет строки правой панели.
    #[test]
    fn screen_08_data_selection() {
        let rows = screen_08_rows(None);
        let selected = screen_08_selected_default();
        assert_eq!(selected, vec![false, false, false, true, false]);
        let data = screen_08_data(&rows, &selected);
        assert_eq!(data.target_count, 1);
        assert_eq!(packages_count_label(data.target_count), "1 пакет");
        let mut both = selected.clone();
        both[4] = true;
        let data = screen_08_data(&rows, &both);
        assert_eq!(data.target_count, 2);
        assert_eq!(packages_count_label(data.target_count), "2 пакета");
        let none = vec![false; 5];
        let data = screen_08_data(&rows, &none);
        assert_eq!(data.target_count, 0);
        assert!(screen_08_targets(&rows, &data.selected).is_empty());
        // Выбор Wintun меняет список справа.
        let targets = screen_08_targets(&rows, &selected);
        assert_eq!(targets.len(), 1);
        assert_eq!(targets[0].short, "Wintun");
        assert_eq!(
            format!("{} · Windows x64", package_kind_label(targets[0].kind)),
            "Драйвер · Windows x64"
        );
        // Флаги длиннее списка урезаются, короче — дополняются false.
        let data = screen_08_data(&rows, &[true, true, true, true, true, true]);
        assert_eq!(data.selected.len(), 5);
        assert_eq!(data.target_count, 5);
        let data = screen_08_data(&rows, &[]);
        assert_eq!(data.selected, vec![false; 5]);
    }

    /// Экран 09: сводка фикстуры — «4 из 6», нужно 2, время 14:32;
    /// «Показать» добавляет два скрытых результата; подписи «Ещё …».
    #[test]
    fn screen_09_summary_and_hidden() {
        let rows = screen_09_rows();
        assert_eq!(rows.len(), 6);
        let data = screen_09_data(&rows, false);
        assert_eq!(data.rows.len(), 4);
        assert_eq!(data.available, 4);
        assert_eq!(data.total, 6);
        assert_eq!(data.need_check, 2);
        assert_eq!(data.last_at, "14:32");
        assert_eq!(available_label(data.available, data.total), "4 из 6");
        assert_eq!(services_count_label(data.need_check as usize), "2 сервиса");
        let expanded = screen_09_data(&rows, true);
        assert_eq!(expanded.rows.len(), 6);
        assert_eq!(more_results_label(2), "Ещё два результата");
        assert_eq!(more_results_label(0), "");
        assert_eq!(more_results_label(1), "Ещё 1 результат");
        assert_eq!(more_results_label(5), "Ещё 5 результатов");
    }

    /// «N сервис(ов)»: 1/21 — сервис, 2/4 — сервиса, 5/11/0 — сервисов.
    #[test]
    fn services_count_label_plural() {
        assert_eq!(services_count_label(1), "1 сервис");
        assert_eq!(services_count_label(2), "2 сервиса");
        assert_eq!(services_count_label(5), "5 сервисов");
        assert_eq!(services_count_label(11), "11 сервисов");
        assert_eq!(services_count_label(21), "21 сервис");
    }

    /// Клик «Проверить»: строка в Checking, затем Available без отметки
    /// «нет свежих данных»; «Проверить всё» проверяет все нужные строки.
    #[test]
    fn screen_09_check_flow() {
        let mut rows = screen_09_rows();
        assert!(screen_09_start_check(&mut rows, 0));
        assert_eq!(rows[0].status, CheckStatus::Checking);
        assert!(!screen_09_start_check(&mut rows, 0), "повтор — нет");
        screen_09_finish_check(&mut rows, 0);
        assert_eq!(rows[0].status, CheckStatus::Available);
        assert_eq!(rows[0].detail, "Через обход DPI");
        let (available, _, need_check) = screen_09_summary(&rows);
        assert_eq!((available, need_check), (5, 1));
        // «Проверить всё»: оставшиеся нужные — Checking, затем Available.
        assert!(screen_09_start_all(&mut rows));
        assert_eq!(rows[1].status, CheckStatus::Checking);
        assert!(!screen_09_start_all(&mut rows), "все проверены — нет");
        screen_09_finish_all(&mut rows);
        assert!(rows.iter().all(|row| row.status == CheckStatus::Available));
        let (available, total, need_check) = screen_09_summary(&rows);
        assert_eq!((available, total, need_check), (6, 6, 0));
    }

    /// Экран 10: фикстура — 19 строк; фильтр по источнику/уровню/поиску
    /// заметно меняет список; чипы «Все …» — индексы 0.
    #[test]
    fn screen_10_filter_by_source_level_query() {
        let rows = screen_10_rows();
        assert_eq!(rows.len(), 19);
        assert_eq!(screen_10_source_label(0), "Все источники");
        assert_eq!(screen_10_source_label(1), "Маршрутизация");
        assert_eq!(screen_10_level_label(0), "Все уровни");
        assert_eq!(screen_10_level_label(3), "Информация");
        let checks = screen_10_filter(&rows, 2, 0, "");
        assert_eq!(checks.len(), 4, "Проверки: 4 строки");
        assert!(checks.iter().all(|row| row.source == EventSource10::Checks));
        let errors = screen_10_filter(&rows, 0, 1, "");
        assert_eq!(errors.len(), 4, "Ошибки: 4 строки");
        assert!(errors.iter().all(|row| row.level == EventLevel10::Error));
        let youtube = screen_10_filter(&rows, 0, 0, "youtube");
        assert_eq!(youtube.len(), 2, "поиск без учёта регистра");
        let combined = screen_10_filter(&rows, 2, 2, "задержка");
        assert_eq!(combined.len(), 1, "источник + уровень + поиск");
        assert_eq!(screen_10_filter(&rows, 5, 3, "нет-такого").len(), 0);
    }

    /// Экран 10: «Пауза» не теряет события — накопленные переходят в буфер
    /// при возобновлении; буфер ограничен 500 (старые вытесняются).
    #[test]
    fn screen_10_pause_and_buffer_limit() {
        let mut buffer = screen_10_rows();
        let mut pending = Vec::new();
        let stream = screen_10_stream();
        for row in stream.iter().take(4) {
            screen_10_receive(&mut buffer, &mut pending, row.clone(), true);
        }
        assert_eq!(buffer.len(), 19, "на паузе буфер не меняется");
        assert_eq!(pending.len(), 4);
        assert_eq!(screen_10_resume(&mut buffer, &mut pending), 4);
        assert!(pending.is_empty());
        assert_eq!(buffer.len(), 23);
        // Лимит: 500 строк, самая старая вытесняется.
        let mut buffer = screen_10_rows();
        let mut pending = Vec::new();
        for i in 0..SCREEN10_BUFFER_LIMIT {
            screen_10_receive(
                &mut buffer,
                &mut pending,
                EventRow10 {
                    time: format!("15:{i:02}:00"),
                    source: EventSource10::Core,
                    level: EventLevel10::Info,
                    event: format!("e{i}"),
                    result: String::new(),
                },
                false,
            );
        }
        assert_eq!(buffer.len(), SCREEN10_BUFFER_LIMIT);
        assert_eq!(buffer[0].event, "e0", "старые строки вытесняются");
        assert_eq!(buffer_label(SCREEN10_BUFFER_LIMIT), "в буфере 500");
        assert_eq!(shown_events_label(1), "Показано 1 событие");
        assert_eq!(shown_events_label(2), "Показано 2 события");
        assert_eq!(shown_events_label(5), "Показано 5 событий");
        assert_eq!(shown_events_label(11), "Показано 11 событий");
    }

    /// Экран 10: экспорт вырезает секреты — строка с маркером заменяется
    /// на «[скрыто]», остальные поля остаются.
    #[test]
    fn screen_10_export_sanitizes_secrets() {
        let rows = screen_10_rows();
        let csv = export_csv(&rows);
        assert!(csv.starts_with("time,source,level,event,result\n"));
        assert!(
            !csv.contains("Authorization"),
            "секрет не попадает в экспорт"
        );
        assert!(!csv.contains("fixture-token"));
        assert_eq!(csv.matches("[скрыто]").count(), 1);
        assert!(csv.contains("14:32:18,Маршрутизация,Информация,YouTube,Резерв через VPN"));
        let secret = EventRow10 {
            time: "10:00:00".into(),
            source: EventSource10::Core,
            level: EventLevel10::Info,
            event: "Вход".into(),
            result: "token=abc".into(),
        };
        assert!(row_has_secret(&secret));
        assert_eq!(
            export_csv(&[secret]),
            "time,source,level,event,result\n[скрыто]\n"
        );
    }

    /// Экран 11: дерево из JSON — пути, глубины, виды и правые элементы
    /// (эталон 11.png: routing.state раскрыт, automation раскрыт, pool свёрнут).
    #[test]
    fn screen_11_rows_build_tree_from_json() {
        let tree = crate::fixtures::screen_11()["tree"].clone();
        let expanded: Vec<String> = SCREEN11_DEFAULT_EXPANDED
            .iter()
            .map(|path| path.to_string())
            .collect();
        let rows = screen_11_rows(&tree, &expanded);
        let paths: Vec<&str> = rows.iter().map(|row| row.path.as_str()).collect();
        assert_eq!(
            paths,
            [
                "routing.state",
                "routing.state.automation",
                "routing.state.automation.preset",
                "routing.state.automation.custom",
                "routing.state.pool",
                "state",
                "profile"
            ]
        );
        assert_eq!(rows[0].depth, 0);
        assert_eq!(rows[1].depth, 1);
        assert_eq!(rows[2].depth, 2);
        assert_eq!(rows[0].kind, 1);
        assert_eq!(rows[2].kind, 0);
        // Правый элемент: корень раскрыт — «Открыто» акцентом; automation —
        // «Объект» вторичным; preset — значение акцентом; custom — вторичным;
        // pool свёрнут — кнопка «Открыть».
        assert_eq!(rows[0].right_text, "Открыто");
        assert!(rows[0].right_accent);
        assert_eq!(rows[0].right_kind, 0);
        assert_eq!(rows[1].right_text, "Объект");
        assert!(!rows[1].right_accent);
        assert_eq!(rows[2].right_text, "automatic");
        assert!(rows[2].right_accent);
        assert_eq!(rows[3].right_text, "false");
        assert!(!rows[3].right_accent);
        assert_eq!(rows[4].right_kind, 1);
        // Подписи узлов — как в эталоне.
        assert_eq!(rows[0].subtitle, "Состояние маршрутизации");
        assert_eq!(rows[1].subtitle, "Настройки автоматизации");
        assert_eq!(rows[2].subtitle, "Выбранный режим");
        assert_eq!(rows[3].subtitle, "Есть свои изменения");
        assert_eq!(rows[4].subtitle, "Узлы");
    }

    /// Экран 11: раскрытие — свёрнутый корень скрывает детей; toggle и open.
    #[test]
    fn screen_11_toggle_and_open() {
        let tree = crate::fixtures::screen_11()["tree"].clone();
        let mut expanded: Vec<String> = SCREEN11_DEFAULT_EXPANDED
            .iter()
            .map(|path| path.to_string())
            .collect();
        let rows = screen_11_rows(&tree, &expanded);
        assert_eq!(rows.len(), 7);
        screen_11_toggle(&mut expanded, "routing.state");
        let rows = screen_11_rows(&tree, &expanded);
        let paths: Vec<&str> = rows.iter().map(|row| row.path.as_str()).collect();
        assert_eq!(paths, ["routing.state", "state", "profile"]);
        screen_11_toggle(&mut expanded, "routing.state");
        assert_eq!(screen_11_rows(&tree, &expanded).len(), 7);
        // «Открыть» раскрывает узел и выбирает его.
        let mut selected = Some(SCREEN11_DEFAULT_SELECTED.to_string());
        screen_11_open(&mut expanded, &mut selected, "routing.state.pool");
        assert!(expanded.iter().any(|path| path == "routing.state.pool"));
        assert_eq!(selected.as_deref(), Some("routing.state.pool"));
        let rows = screen_11_rows(&tree, &expanded);
        assert!(
            rows.iter()
                .any(|row| row.path == "routing.state.pool.nodes")
        );
    }

    /// Экран 11: тип и значение по узлу — строка/логическое/число/объект/
    /// массив/null; путь выбранного узла совпадает с JSON.
    #[test]
    fn screen_11_selected_path_and_types() {
        let tree = crate::fixtures::screen_11()["tree"].clone();
        let preset = screen_11_selected(&tree, SCREEN11_DEFAULT_SELECTED).unwrap();
        assert_eq!(preset.path, "routing.state.automation.preset");
        assert_eq!(preset.type_label, "Строка");
        assert_eq!(preset.value, "automatic");
        let custom = screen_11_selected(&tree, "routing.state.automation.custom").unwrap();
        assert_eq!(custom.type_label, "Логическое");
        assert_eq!(custom.value, "false");
        assert_eq!(
            screen_11_selected(&tree, "routing.state.pool")
                .unwrap()
                .type_label,
            "Объект"
        );
        assert_eq!(
            screen_11_selected(&tree, "routing.state.pool.nodes")
                .unwrap()
                .type_label,
            "Массив"
        );
        assert_eq!(
            screen_11_selected(&tree, "routing.state.pool.nodes")
                .unwrap()
                .value,
            "Массив 3"
        );
        let number = json!({"count": 12});
        assert_eq!(value_type_11(&number["count"]), "Число");
        assert_eq!(value_text_11(&number["count"]), "12");
        assert_eq!(value_type_11(&json!(null)), "Null");
        assert_eq!(value_text_11(&json!(null)), "Null");
        assert!(screen_11_selected(&tree, "routing.state.missing").is_none());
    }

    /// Экран 11: выбор строки-примитива заполняет правую панель (путь, тип,
    /// значение); выбор свёрнутого узла «Открыть» — путь узла и его тип.
    #[test]
    fn screen_11_row_select_fills_right_panel() {
        let tree = crate::fixtures::screen_11()["tree"].clone();
        let expanded: Vec<String> = SCREEN11_DEFAULT_EXPANDED
            .iter()
            .map(|path| path.to_string())
            .collect();
        let rows = screen_11_rows(&tree, &expanded);
        let preset_row = rows
            .iter()
            .find(|row| row.path == SCREEN11_DEFAULT_SELECTED)
            .unwrap();
        assert_eq!(preset_row.kind, 0);
        let selected = screen_11_selected(&tree, &preset_row.path).unwrap();
        assert_eq!(selected.path, "routing.state.automation.preset");
        assert_eq!(selected.type_label, "Строка");
        assert_eq!(selected.value, "automatic");
        // Источник без кэша routing.state — фикстура (FIXTURE).
        let data = UiData::default();
        assert_eq!(screen_11_tree(&data), tree);
    }

    /// Экран 12: начальные статусы T01–T04 как в эталоне, T05–T19 — Idle,
    /// ничего не выбрано; подписи T05 и T19 — короткие из ТЗ.
    #[test]
    fn screen_12_initial_states() {
        let rows = screen_12_rows();
        assert_eq!(rows.len(), 19);
        assert_eq!(rows[0].code, "T01");
        assert_eq!(rows[0].title, "Базовая проверка");
        assert_eq!(rows[0].state, TestState12::Passed);
        assert_eq!(rows[1].state, TestState12::Passed);
        assert_eq!(rows[2].state, TestState12::Blocked);
        assert_eq!(rows[3].state, TestState12::Pending);
        assert_eq!(rows[3].title, "Ожидает запуска");
        assert!(
            rows[4..]
                .iter()
                .all(|row| row.state == TestState12::Idle && !row.selected)
        );
        assert_eq!(rows[4].title, "Смена профиля");
        assert_eq!(rows[18].title, "Длинные имена");
        assert_eq!(screen_12_selected_count(&rows), 0);
    }

    /// Экран 12: видимый список (4 свёрнуто, 19 развёрнуто), выбор по
    /// индексу видимого списка, повторный клик снимает выбор.
    #[test]
    fn screen_12_visible_and_toggle_select() {
        let mut rows = screen_12_rows();
        assert_eq!(screen_12_visible(&rows, false).len(), 4);
        assert_eq!(screen_12_visible(&rows, true).len(), 19);
        screen_12_toggle_select(&mut rows, 3, false); // T04
        screen_12_toggle_select(&mut rows, 5, true); // T06
        assert!(rows[3].selected);
        assert!(rows[5].selected);
        assert_eq!(screen_12_selected_count(&rows), 2);
        screen_12_toggle_select(&mut rows, 3, false);
        assert!(!rows[3].selected);
        assert_eq!(screen_12_selected_count(&rows), 1);
    }

    /// Экран 12: «Запустить выбранные» помечает выбранные Pending;
    /// непрошедшие статусы не меняются.
    #[test]
    fn screen_12_start_marks_selected_pending() {
        let mut rows = screen_12_rows();
        screen_12_toggle_select(&mut rows, 3, false); // T04
        screen_12_toggle_select(&mut rows, 4, true); // T05
        screen_12_start(&mut rows);
        assert_eq!(rows[3].state, TestState12::Pending);
        assert_eq!(rows[4].state, TestState12::Pending);
        assert_eq!(rows[0].state, TestState12::Passed);
        assert_eq!(rows[2].state, TestState12::Blocked);
        assert_eq!(screen_12_selected_count(&rows), 2);
    }

    /// Экран 13: действие и состояние — из классификатора `state::gateway`.
    #[test]
    fn screen_13_rows_use_gateway_classifier() {
        let rows = screen_13_rows();
        assert_eq!(rows.len(), SCREEN13_METHODS.len());
        let by_method: Vec<(&str, &MethodRow13)> =
            rows.iter().map(|row| (row.method.as_str(), row)).collect();
        let routing = dict_get(&by_method, "routing.state");
        assert_eq!(routing.action, "Чтение");
        assert_eq!(routing.state, "Доступен");
        assert_eq!(routing.family, "routing");
        let apply = dict_get(&by_method, "profiles.apply");
        assert_eq!(apply.action, "Изменение");
        assert_eq!(apply.family, "profiles");
        let list = dict_get(&by_method, "connections.list");
        assert_eq!(list.action, "Чтение");
        assert_eq!(list.family, "connections");
        let get = dict_get(&by_method, "settings.get");
        assert_eq!(get.action, "Чтение");
        assert_eq!(get.family, "settings");
        let patch = dict_get(&by_method, "settings.patch");
        assert_eq!(patch.action, "Изменение");
        assert_eq!(patch.family, "settings");
    }

    /// Экран 13: метод вне белого списка — «Недоступен», действие «—».
    #[test]
    fn screen_13_row_denied_when_not_whitelisted() {
        for method in [
            "events.subscribe",
            "modules.credentials.get",
            "bogus.method",
        ] {
            let row = screen_13_row(method);
            assert_eq!(row.state, "Недоступен", "{method}");
            assert_eq!(row.action, "—", "{method}");
        }
    }

    /// Экран 13: протокол из `core.hello`; версия ≠ 1 — несовместимость.
    #[test]
    fn screen_13_protocol_from_hello() {
        let data = UiData::default();
        let default = screen_13_data(&data);
        assert_eq!(default.protocol, "IPC v1");
        assert!(!default.incompatible);
        let mut data = data;
        data.set("core.hello", Ok(json!({"api_version": 1})));
        let first = screen_13_data(&data);
        assert_eq!(first.protocol, "IPC v1");
        assert!(!first.incompatible);
        data.set("core.hello", Ok(json!({"api_version": 2})));
        let second = screen_13_data(&data);
        assert_eq!(second.protocol, "IPC v2");
        assert!(second.incompatible);
    }

    /// Экран 13: «Сверить заново» — перечитанный `core.hello` пересобирает
    /// экран; таблица остаётся из классификатора шлюза.
    #[test]
    fn screen_13_recheck_rebuilds_from_cache() {
        let mut data = UiData::default();
        data.set("core.hello", Ok(json!({"api_version": 1})));
        let before = screen_13_data(&data);
        data.set("core.hello", Ok(json!({"api_version": 3})));
        let after = screen_13_data(&data);
        assert_eq!(after.protocol, "IPC v3");
        assert!(after.incompatible);
        assert_eq!(after.rows, before.rows);
    }

    /// Экран 15: индекс захвата из `settings.get` (`capture_mode`) и дефолт
    /// фикстуры; источник — каталог из фикстуры.
    #[test]
    fn screen_15_source_capture_mapping() {
        assert_eq!(capture_idx(None), 1);
        assert_eq!(
            capture_idx(Some(&json!({"capture_mode": "existing_proxy"}))),
            0
        );
        assert_eq!(
            capture_idx(Some(&json!({"capture_mode": "system_proxy"}))),
            1
        );
        assert_eq!(capture_idx(Some(&json!({"capture_mode": "tun"}))), 2);
        assert_eq!(capture_idx(Some(&json!({"capture_mode": "tun_split"}))), 2);
        assert_eq!(capture_idx(Some(&json!({"capture_mode": "bogus"}))), 1);
        let source = screen_15_source(None);
        assert_eq!(source.capture, 1);
        assert_eq!(source.core_dir, "D:/BypassLab/core");
        let with_key = screen_15_source(Some(&json!({"capture_mode": "tun_full"})));
        assert_eq!(with_key.capture, 2);
        assert_eq!(with_key.core_dir, source.core_dir);
    }

    /// Экран 15: тело `settings.patch` — только изменённый `capture_mode`;
    /// каталог ядра в контракте нет — не шлётся.
    #[test]
    fn screen_15_patch_only_changed_key() {
        let saved = screen_15_source(None);
        let mut form = saved.clone();
        form.core_dir = "D:/other".to_string();
        assert!(screen_15_patch(&form, &saved).is_none());
        form.capture = 2;
        assert_eq!(
            screen_15_patch(&form, &saved),
            Some(json!({"capture_mode": "tun"}))
        );
        form.capture = 0;
        assert_eq!(
            screen_15_patch(&form, &saved),
            Some(json!({"capture_mode": "existing_proxy"}))
        );
        assert!(screen_15_patch(&saved, &saved).is_none());
    }

    /// Экран 15: «Применить»/«Отменить» активны при изменениях («Применить»
    /// — ещё и без ожидания ответа); баннер — устаревшая ревизия.
    #[test]
    fn screen_15_data_flags() {
        let saved = screen_15_source(None);
        let clean = screen_15_data(&saved, &saved, false, false);
        assert!(!clean.dirty);
        assert!(!clean.apply_enabled);
        assert!(!clean.reset_enabled);
        let mut form = saved.clone();
        form.capture = 0;
        let data = screen_15_data(&form, &saved, false, false);
        assert!(data.dirty && data.apply_enabled && data.reset_enabled);
        assert_eq!(data.capture, 0);
        let pending = screen_15_data(&form, &saved, true, false);
        assert!(pending.dirty && !pending.apply_enabled);
        assert!(screen_15_data(&form, &saved, false, true).stale);
    }

    /// Экран 16: начальная форма (эталон 16.png) и переключатели меняют
    /// признак изменений относительно неё.
    #[test]
    fn screen_16_toggles_and_dirty() {
        let form = Screen16Form::default();
        let data = screen_16_data(&form);
        assert!(data.appearance && data.profiles && !data.scenarios);
        assert!(!data.dirty);
        let mut form = form;
        form.scenarios = true;
        let data = screen_16_data(&form);
        assert!(data.scenarios && data.dirty);
        form.scenarios = false;
        form.appearance = false;
        assert!(screen_16_data(&form).dirty);
        assert!(!screen_16_data(&Screen16Form::default()).dirty);
    }

    /// Экран 16: payload экспорта содержит только выбранные разделы;
    /// секреты не входят (`include_secrets` false, ключа `secrets` нет).
    #[test]
    fn screen_16_payload_never_includes_secrets() {
        let payload = screen_16_payload(&Screen16Form::default());
        assert_eq!(payload["include_secrets"], false);
        assert!(payload.get("secrets").is_none());
        assert_eq!(payload["sections"]["appearance"], true);
        assert_eq!(payload["sections"]["profiles"], true);
        assert_eq!(payload["sections"]["scenarios"], false);
        let all = Screen16Form {
            appearance: true,
            profiles: true,
            scenarios: true,
        };
        let payload = screen_16_payload(&all);
        assert_eq!(payload["include_secrets"], false);
        assert_eq!(payload["sections"]["scenarios"], true);
    }

    /// Экран 17: без ответа проверки подписи строк 2–3 — эталонные
    /// (FIXTURE), тумблер проходит насквозь, версия приложения не пуста.
    #[test]
    fn screen_17_defaults_match_atlas() {
        let data = screen_17_data(None, "2.4.1", true);
        assert_eq!(data.core_available, SCREEN17_CORE_DEFAULT);
        assert_eq!(data.components_available, SCREEN17_COMPONENTS_DEFAULT);
        assert!(data.auto_check);
        assert!(!data.client_version.is_empty());
        assert!(!screen_17_data(None, "2.4.1", false).auto_check);
    }

    /// Экран 17: кандидат из `updater.check` (`checked: true`, `version`) —
    /// пара версий в подписи строки 2; строка 3 остаётся эталонной.
    #[test]
    fn screen_17_check_candidate_replaces_core_caption() {
        let check = json!({"checked": true, "version": "2.5.0", "release_id": "r-1"});
        let data = screen_17_data(Some(&check), "2.4.1", true);
        assert_eq!(data.core_available, "Версия 2.4.1 → 2.5.0");
        assert_eq!(data.components_available, SCREEN17_COMPONENTS_DEFAULT);
        // Отказ источника (`checked: false`) — подписи эталона.
        let failed = json!({"checked": false, "reason": "нет метаданных"});
        assert_eq!(
            screen_17_data(Some(&failed), "2.4.1", true).core_available,
            SCREEN17_CORE_DEFAULT
        );
        // Кандидат без текущей версии ядра — подпись эталона.
        let no_current = screen_17_data(Some(&check), "", true);
        assert_eq!(no_current.core_available, SCREEN17_CORE_DEFAULT);
    }

    /// Тост экрана 17: Applied проверки — «Проверено», ошибка — текст ядра.
    #[test]
    fn screen_17_ack_toast() {
        let applied = Outcome::Applied {
            value: json!({"checked": true}),
        };
        assert_eq!(ack_toast("UpdaterCheck", &applied), "Проверено");
        let failed = Outcome::Failed {
            kind: "timeout".into(),
            message: "нет ответа".into(),
        };
        assert_eq!(ack_toast("UpdaterCheck", &failed), "Ошибка: нет ответа");
    }

    fn dict_get<'a>(pairs: &[(&str, &'a MethodRow13)], method: &str) -> &'a MethodRow13 {
        pairs
            .iter()
            .find(|(name, _)| *name == method)
            .map(|(_, row)| *row)
            .unwrap_or_else(|| panic!("{method} нет в строках"))
    }

    #[test]
    fn smoke_line_format() {
        assert_eq!(
            smoke_line("software", "dark"),
            "UI SMOKE OK renderer=software theme=dark"
        );
    }

    /// Черновик по умолчанию — состояние эталона: «Игровой», авто,
    /// «Игры с друзьями», тумблеры ВКЛ/ВКЛ/ВЫКЛ, шаг 19.
    #[test]
    fn wizard_default_draft_matches_reference() {
        let draft = WizardDraft::default();
        assert_eq!(draft.template, "igrovoy");
        assert_eq!(draft.step, WizardStep::Task);
        assert_eq!(draft.fallback, 0);
        assert_eq!(draft.name, "Игры с друзьями");
        assert!(draft.pin_home && draft.tray_menu && !draft.use_at_start);
        assert_eq!(draft.service_action("Steam"), "Напрямую");
        assert_eq!(draft.service_action("Discord"), "Автоматически");
        assert_eq!(draft.service_action("YouTube"), "Автоматически");
        assert_eq!(draft.service_action("Telegram"), "Мост Telegram");
        assert_eq!(
            draft.summary_text(),
            "Steam подключится напрямую. Для Discord и YouTube ядро выберет доступный путь."
        );
        assert_eq!(
            draft.preview_text(),
            "При сбое возможен переход на разрешённый резерв."
        );
    }

    /// «Далее»/«Назад» меняют шаг, черновик сохраняется; границы — 0 и 3.
    #[test]
    fn wizard_step_navigation_preserves_draft() {
        let mut draft = WizardDraft::default();
        draft.pick_template("tolko-vpn");
        draft.set_fallback(1);
        draft.name = "Свой профиль".to_string();
        draft.step = draft.step.next();
        assert_eq!(draft.step, WizardStep::Exceptions);
        draft.step = draft.step.next();
        assert_eq!(draft.step, WizardStep::Fallback);
        draft.step = draft.step.next();
        assert_eq!(draft.step, WizardStep::Summary);
        draft.step = draft.step.next();
        assert_eq!(
            draft.step,
            WizardStep::Summary,
            "на последнем шаге — остаётся"
        );
        draft.step = draft.step.back();
        assert_eq!(draft.step, WizardStep::Fallback);
        draft.step = WizardStep::Task;
        draft.step = draft.step.back();
        assert_eq!(draft.step, WizardStep::Task, "на первом шаге — остаётся");
        // Черновик пережил навигацию.
        assert_eq!(draft.template, "tolko-vpn");
        assert_eq!(draft.fallback, 1);
        assert_eq!(draft.name, "Свой профиль");
    }

    /// Выбор шаблона меняет template и сводку шага 22.
    #[test]
    fn wizard_pick_template_changes_summary() {
        let mut draft = WizardDraft::default();
        draft.pick_template("povsednevny");
        assert_eq!(draft.template, "povsednevny");
        assert_eq!(
            draft.summary_text(),
            "Ядро подберёт доступный путь для сайтов и приложений."
        );
        // Неизвестный id игнорируется.
        draft.pick_template("bogus");
        assert_eq!(draft.template, "povsednevny");
    }

    /// P6-fix D6c: смена шаблона обновляет имя по умолчанию шага 4
    /// («Рабочий» — не «Игры с друзьями»); своё имя пользователя сохраняется;
    /// подпись значка берётся от шаблона.
    #[test]
    fn wizard_pick_template_updates_default_name_and_icon() {
        let mut draft = WizardDraft::default();
        assert_eq!(draft.name, "Игры с друзьями");
        draft.pick_template("rabochiy");
        assert_eq!(draft.template, "rabochiy");
        assert_eq!(draft.name, "Рабочий", "имя по умолчанию — от шаблона");
        // Своё имя при смене шаблона не затирается.
        draft.name = "Мой профиль".to_string();
        draft.pick_template("povsednevny");
        assert_eq!(draft.name, "Мой профиль");
        // Подпись значка — от выбранного шаблона.
        assert_eq!(icon_label_for("rabochiy"), "Работа · мятный");
        assert_eq!(icon_label_for("igrovoy"), "Геймпад · мятный");
        assert_eq!(icon_label_for("bogus"), "");
    }

    /// «Только VPN» — текст сводки из ТЗ.
    #[test]
    fn wizard_vpn_only_summary_text() {
        let mut draft = WizardDraft::default();
        draft.pick_template("tolko-vpn");
        assert_eq!(
            draft.summary_text(),
            "Только VPN: если VPN недоступен, охваченный трафик блокируется."
        );
    }

    /// Смена действия сервиса обновляет черновик; неизвестное действие — нет.
    #[test]
    fn wizard_service_action_change() {
        let mut draft = WizardDraft::default();
        draft.set_service_action("Steam", "Только VPN");
        assert_eq!(draft.service_action("Steam"), "Только VPN");
        draft.set_service_action("Steam", "Бог знает что");
        assert_eq!(draft.service_action("Steam"), "Только VPN");
    }

    /// Выбор шага 21 меняет примечание шага 22.
    #[test]
    fn wizard_fallback_changes_preview() {
        let mut draft = WizardDraft::default();
        draft.set_fallback(1);
        assert_eq!(draft.preview_text(), "При сбое появится вопрос.");
        draft.set_fallback(2);
        assert_eq!(draft.preview_text(), "При сбое настройки не изменятся.");
        draft.set_fallback(9);
        assert_eq!(draft.fallback, 2, "значение вне диапазона — на последнем");
    }

    /// «Отмена» сбрасывает черновик к дефолту (сравнение полей).
    #[test]
    fn wizard_cancel_resets() {
        let mut draft = WizardDraft {
            step: WizardStep::Summary,
            ..Default::default()
        };
        draft.pick_template("bez-vpn");
        draft.set_fallback(2);
        draft.name = "x".to_string();
        draft.pin_home = false;
        let reset = WizardDraft::default();
        assert_ne!(draft.template, reset.template);
        assert_ne!(draft.step, reset.step);
        assert_ne!(draft.fallback, reset.fallback);
        assert_ne!(draft.name, reset.name);
        assert_ne!(draft.pin_home, reset.pin_home);
    }

    // ---- Экран 38 «Добавить исключение» (ТЗ R34) ----

    /// Нормализация URL: схема и путь отбрасываются, регистр и пробелы — нет.
    #[test]
    fn exception_domain_normalization() {
        assert_eq!(
            normalize_domain("https://portal.example.org/x"),
            "portal.example.org"
        );
        assert_eq!(
            normalize_domain("  PORTAL.Example.ORG "),
            "portal.example.org"
        );
        assert_eq!(normalize_domain("example.org/path"), "example.org");
        assert_eq!(
            normalize_domain("portal.example.org."),
            "portal.example.org"
        );
    }

    /// Формат домена: метки через точку, латиница/punycode; пробелы, точка
    /// без меток и кириллица отклоняются.
    #[test]
    fn exception_domain_validation() {
        assert!(domain_valid("example.org"));
        assert!(domain_valid("xn--80ak6aa92e.com"));
        assert!(!domain_valid(""));
        assert!(!domain_valid("portal"));
        assert!(!domain_valid("bad domain"));
        assert!(!domain_valid("a..b"));
        assert!(!domain_valid("сайт.рф"));
    }

    /// Пустой домен: ошибка под полем, primary заблокирована, запись нет.
    #[test]
    fn exception_empty_target_blocks_submit() {
        let mut dialog = ExceptionDialog::default();
        let draft = WizardDraft::default();
        exc_refresh(&mut dialog, &draft, &[]);
        assert_eq!(
            dialog.error.as_deref(),
            Some("Проверьте домен: например, example.org")
        );
        assert!(!dialog.can_submit);
        assert!(exc_take(&dialog).is_none());
    }

    /// Конфликт с правилом экрана 23 («Только VPN») — warn-подсказка как в
    /// эталоне 38.png; primary доступен («Открыть правило»).
    #[test]
    fn exception_conflict_with_rule_opens_rule() {
        let rules = screen_23_fixture().rules;
        let mut dialog = ExceptionDialog {
            open: true,
            target: "portal.example.org".to_string(),
            connection: 1,
            ..Default::default()
        };
        exc_refresh(&mut dialog, &WizardDraft::default(), &rules);
        assert!(
            dialog
                .warn
                .as_deref()
                .unwrap()
                .starts_with("Для этого сайта уже действует «Только VPN»")
        );
        assert!(dialog.can_submit);
    }

    /// Поддомен существующего правила — конфликт; тот же способ — нет.
    #[test]
    fn exception_conflict_subdomain_and_same_method() {
        let mut draft = WizardDraft::default();
        draft.exceptions.push(ExceptionRule {
            kind: "Сайт".to_string(),
            target: "example.org".to_string(),
            action: "Только VPN".to_string(),
        });
        let rules: Vec<RuleItem> = Vec::new();
        assert_eq!(
            find_conflict(&draft, &rules, "portal.example.org", "Напрямую"),
            Some("Только VPN".to_string())
        );
        assert_eq!(
            find_conflict(&draft, &rules, "portal.example.org", "Только VPN"),
            None
        );
        assert_eq!(find_conflict(&draft, &rules, "other.org", "Напрямую"), None);
    }

    /// Без конфликта «Добавить» пишет правило в черновик и закрывает модалку.
    #[test]
    fn exception_submit_adds_to_draft() {
        let mut dialog = ExceptionDialog {
            open: true,
            target: "https://portal.example.org/x".to_string(),
            connection: 1,
            ..Default::default()
        };
        let mut draft = WizardDraft::default();
        exc_refresh(&mut dialog, &draft, &[]);
        let rule = exc_take(&dialog).expect("валидный домен — правило есть");
        draft.exceptions.push(rule);
        dialog.open = false;
        assert!(!dialog.open);
        assert_eq!(draft.exceptions.len(), 1);
        assert_eq!(draft.exceptions[0].target, "portal.example.org");
        assert_eq!(draft.exceptions[0].action, "Напрямую");
    }

    /// Тип «Программа»: поле проверяется как имя .exe.
    #[test]
    fn exception_program_kind_validation() {
        let mut dialog = ExceptionDialog {
            open: true,
            kind: 1,
            target: "game".to_string(),
            ..Default::default()
        };
        let draft = WizardDraft::default();
        exc_refresh(&mut dialog, &draft, &[]);
        assert_eq!(
            dialog.error.as_deref(),
            Some("Проверьте имя: например, game.exe")
        );
        dialog.target = "game.exe".to_string();
        exc_refresh(&mut dialog, &draft, &[]);
        assert!(dialog.error.is_none());
        assert!(dialog.can_submit);
    }

    /// Смена способа добавленного исключения чипом шага 20; чужое значение
    /// отклоняется.
    #[test]
    fn exception_action_change_on_step20() {
        let mut draft = WizardDraft::default();
        draft.exceptions.push(ExceptionRule {
            kind: "Сайт".to_string(),
            target: "portal.example.org".to_string(),
            action: "Напрямую".to_string(),
        });
        draft.set_exception_action(0, "Мост Telegram");
        assert_eq!(draft.exceptions[0].action, "Мост Telegram");
        draft.set_exception_action(0, "Запрещено");
        assert_eq!(draft.exceptions[0].action, "Мост Telegram");
    }

    /// Эталон 23.png: четыре правила, выбран «Discord» (03), параметров
    /// нет — порог 3, пауза 60 с, возврат ВКЛ; проверка пуста.
    #[test]
    fn screen_23_fixture_matches_atlas() {
        let data = screen_23_fixture();
        assert_eq!(data.selected, 2);
        let nums: Vec<usize> = data.rules.iter().map(|rule| rule.num).collect();
        assert_eq!(nums, vec![1, 2, 3, 4]);
        let names: Vec<&str> = data.rules.iter().map(|rule| rule.name.as_str()).collect();
        assert_eq!(
            names,
            ["Рабочий портал", "Steam", "Discord", "Другие назначения"]
        );
        let actions: Vec<&str> = data.rules.iter().map(|rule| rule.action.as_str()).collect();
        assert_eq!(actions, ["Только VPN", "Напрямую", "Авто", "Авто"]);
        assert_eq!(data.rules[2].paths, ["Обход DPI", "VPN"]);
        for rule in &data.rules {
            assert_eq!(rule.fail_threshold, 3);
            assert_eq!(rule.retry_pause_sec, 60);
            assert!(rule.return_on_recovery);
        }
        assert!(validate_rules(&data.rules).is_empty(), "эталон без ошибок");
        assert_eq!(
            rule_panel_title(&data.rules, data.selected),
            "Discord · порядок путей"
        );
    }

    /// Выбор правила меняет заголовок правой панели.
    #[test]
    fn screen_23_select_rule() {
        let mut data = screen_23_fixture();
        data.selected = 0;
        assert_eq!(
            rule_panel_title(&data.rules, data.selected),
            "Рабочий портал · порядок путей"
        );
        data.selected = 3;
        assert_eq!(
            rule_panel_title(&data.rules, data.selected),
            "Другие назначения · порядок путей"
        );
        assert_eq!(
            rule_panel_title(&data.rules, 9),
            "Порядок путей",
            "выход за границы"
        );
    }

    /// Смена действия заменяет пути по умолчанию и сохраняет параметры.
    #[test]
    fn screen_23_action_change_replaces_paths() {
        let mut data = screen_23_fixture();
        rule_cycle_action(&mut data.rules, 2, 1); // «Напрямую»
        assert_eq!(data.rules[2].action, "Напрямую");
        assert_eq!(data.rules[2].paths, ["Прямой путь"]);
        assert_eq!(data.rules[2].fail_threshold, 3, "параметры сохранены");
        rule_cycle_action(&mut data.rules, 2, 2); // «Только VPN»
        assert_eq!(data.rules[2].paths, ["VPN"]);
        rule_cycle_action(&mut data.rules, 2, 3); // «Авто»
        assert_eq!(data.rules[2].paths, ["Обход DPI", "VPN"]);
        rule_cycle_action(&mut data.rules, 9, 0);
        rule_cycle_action(&mut data.rules, 0, 9);
        assert_eq!(
            data.rules[0].action, "Только VPN",
            "неверные индексы — без изменений"
        );
    }

    /// Перемещение пути вверх/вниз; на границе список не меняется.
    #[test]
    fn screen_23_move_path_bounds() {
        let mut data = screen_23_fixture();
        move_path(&mut data.rules, 2, 1, true);
        assert_eq!(data.rules[2].paths, ["VPN", "Обход DPI"]);
        move_path(&mut data.rules, 2, 0, true);
        assert_eq!(data.rules[2].paths, ["VPN", "Обход DPI"], "верхняя граница");
        move_path(&mut data.rules, 2, 0, false);
        assert_eq!(data.rules[2].paths, ["Обход DPI", "VPN"]);
        move_path(&mut data.rules, 2, 1, false);
        assert_eq!(data.rules[2].paths, ["Обход DPI", "VPN"], "нижняя граница");
        move_path(&mut data.rules, 9, 0, true);
    }

    /// Чипы порога и паузы цикличны по вариантам.
    #[test]
    fn screen_23_chip_cycles() {
        let mut data = screen_23_fixture();
        cycle_fail_threshold(&mut data.rules[0]);
        assert_eq!(data.rules[0].fail_threshold, 5);
        cycle_fail_threshold(&mut data.rules[0]);
        assert_eq!(data.rules[0].fail_threshold, 1);
        cycle_retry_pause_sec(&mut data.rules[0]);
        assert_eq!(data.rules[0].retry_pause_sec, 120);
        cycle_retry_pause_sec(&mut data.rules[0]);
        assert_eq!(data.rules[0].retry_pause_sec, 15);
        toggle_return_on_recovery(&mut data.rules[0]);
        assert!(!data.rules[0].return_on_recovery);
    }

    /// Проверка ловит дубликат имени и дубликат домена.
    #[test]
    fn screen_23_validate_duplicates() {
        let mut data = screen_23_fixture();
        data.rules
            .push(rule(5, "Steam", "Сервис · каталог", "Авто", &["VPN"]));
        renumber(&mut data.rules);
        data.rules.push(rule(
            6,
            "Копия",
            "Домен · portal.example.org",
            "Авто",
            &["VPN"],
        ));
        renumber(&mut data.rules);
        let issues = validate_rules(&data.rules);
        assert!(
            issues.iter().any(|issue| issue.rule == "Steam"),
            "{issues:?}"
        );
        assert!(
            issues.iter().any(|issue| issue.rule == "Копия"),
            "{issues:?}"
        );
        assert!(validate_rules(&screen_23_fixture().rules).is_empty());
    }

    /// Проверка ловит пустой список путей (в том числе у «Авто») и пустое имя.
    #[test]
    fn screen_23_validate_empty_paths_and_name() {
        let mut data = screen_23_fixture();
        data.rules[2].paths.clear();
        let issues = validate_rules(&data.rules);
        let issue = issues
            .iter()
            .find(|issue| issue.rule == "Discord")
            .expect("issue");
        assert_eq!(issue.message, "Правило «Discord»: нет доступных путей");
        assert_eq!(issue.how_to_fix, "Добавьте путь или выберите «Напрямую».");
        assert_eq!(
            rule_issue_banner(issue),
            "Правило «Discord»: нет доступных путей. Добавьте путь или выберите «Напрямую»."
        );
        data.rules[1].name = "  ".to_string();
        let issues = validate_rules(&data.rules);
        assert!(
            issues
                .iter()
                .any(|issue| issue.message.contains("пустое имя")),
            "{issues:?}"
        );
    }

    /// «Другие назначения» обязана быть последней.
    #[test]
    fn screen_23_validate_other_destinations_last() {
        let mut data = screen_23_fixture();
        data.rules.swap(2, 3);
        renumber(&mut data.rules);
        let issues = validate_rules(&data.rules);
        assert_eq!(issues.len(), 1, "{issues:?}");
        assert_eq!(issues[0].rule, "Другие назначения");
    }

    /// «+ Правило» вставляется перед «Другие назначения», номера пересчитаны.
    #[test]
    fn screen_23_add_rule_before_other_destinations() {
        let mut data = screen_23_fixture();
        add_rule(&mut data.rules);
        assert_eq!(data.rules.len(), 5);
        let names: Vec<&str> = data.rules.iter().map(|rule| rule.name.as_str()).collect();
        assert_eq!(
            names,
            [
                "Рабочий портал",
                "Steam",
                "Discord",
                "Новое правило",
                "Другие назначения"
            ]
        );
        let nums: Vec<usize> = data.rules.iter().map(|rule| rule.num).collect();
        assert_eq!(nums, vec![1, 2, 3, 4, 5]);
        assert_eq!(data.rules[3].action, "Авто");
        assert_eq!(data.rules[3].paths, ["Обход DPI", "VPN"]);
    }

    /// Фикстура экрана 24: пресет «Простой» — три плитки как в эталоне,
    /// выбрана «Схема маршрутов», библиотека из четырёх строк без «Добавлено».
    #[test]
    fn screen_24_fixture_matches_atlas() {
        let data = screen_24_fixture();
        let titles: Vec<&str> = data.tiles.iter().map(|tile| tile.title.as_str()).collect();
        assert_eq!(
            titles,
            [
                "Состояние и профиль",
                "Схема маршрутов",
                "Скорость и задержка"
            ]
        );
        assert_eq!(data.tiles[1].kind, "scheme");
        assert!(data.tiles[1].selected);
        assert_eq!(data.selected, 1);
        assert_eq!(data.preset, "simple");
        assert_eq!(home24_preset_title(&data, "simple"), "Простой");
        assert!(!data.dirty);
        assert_eq!(data.library.len(), 4);
        assert!(data.library.iter().all(|row| !row.added));
        assert!(!data.preview_open);
    }

    /// Смена пресета заменяет раскладку и помечает изменения.
    #[test]
    fn screen_24_apply_preset_replaces_tiles() {
        let mut data = screen_24_fixture();
        let fixture = fixtures::screen_24();
        home24_apply_preset(&mut data, &fixture, "minimum");
        assert_eq!(data.tiles.len(), 2);
        assert!(data.dirty);
        assert!(!data.preset_open);
        home24_apply_preset(&mut data, &fixture, "diagnostics");
        assert_eq!(data.tiles.len(), 4);
        home24_apply_preset(&mut data, &fixture, "unknown");
        assert_eq!(data.tiles.len(), 4, "неизвестный пресет игнорируется");
    }

    /// «+» добавляет в конец; повторный клик не дублирует; библиотека помечает.
    #[test]
    fn screen_24_add_from_library() {
        let mut data = screen_24_fixture();
        let fixture = fixtures::screen_24();
        assert!(home24_add(&mut data, &fixture, "my-profiles"));
        assert_eq!(data.tiles.len(), 4);
        assert_eq!(data.tiles[3].kind, "my-profiles");
        assert!(!home24_add(&mut data, &fixture, "my-profiles"));
        assert_eq!(data.tiles.len(), 4);
        assert!(data.library[0].added);
        assert!(!data.library[1].added);
        assert!(!home24_add(&mut data, &fixture, "bogus"));
    }

    /// «Выше»/«Ниже» на границах не двигают; «Убрать» последней плитки —
    /// предупреждение «Раскладка станет пустой».
    #[test]
    fn screen_24_move_bounds_and_remove_last() {
        let mut data = screen_24_fixture();
        let fixture = fixtures::screen_24();
        home24_select(&mut data, 0);
        home24_move(&mut data, true);
        assert_eq!(data.selected, 0, "верхняя граница");
        home24_move(&mut data, true);
        assert_eq!(data.tiles[0].kind, "status");
        home24_move(&mut data, false);
        assert_eq!(data.selected, 1);
        home24_move(&mut data, false);
        assert_eq!(data.selected, 2, "нижняя граница");
        assert!(data.dirty);
        while data.tiles.len() > 1 {
            home24_remove(&mut data, &fixture);
        }
        home24_remove(&mut data, &fixture);
        assert_eq!(data.banner, "Раскладка станет пустой");
        assert!(data.tiles.is_empty());
    }

    /// Save/cancel: roundtrip через файл; повреждённый файл — баннер
    /// восстановления и пресет «Простой».
    #[test]
    fn screen_24_save_cancel_roundtrip() {
        let dir = std::env::temp_dir().join(format!(
            "bypasstray-model-24-{}-{:?}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap_or_default()
                .as_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("home-layout.json");
        let fixture = fixtures::screen_24();
        let mut data = screen_24_fixture();
        home24_apply_preset(&mut data, &fixture, "minimum");
        home24_save(&mut data, &path).unwrap();
        assert_eq!(data.toast, "Сохранено");
        assert!(data.toast_at.is_some());
        assert!(!data.dirty);
        home24_apply_preset(&mut data, &fixture, "diagnostics");
        home24_cancel(&mut data, &fixture, &path);
        assert_eq!(data.preset, "minimum");
        assert_eq!(data.tiles.len(), 2);
        assert!(!data.dirty);
        assert!(data.banner.is_empty());
        std::fs::write(&path, "битый файл").unwrap();
        home24_cancel(&mut data, &fixture, &path);
        assert_eq!(data.preset, "simple");
        assert_eq!(data.tiles.len(), 3);
        assert_eq!(data.banner, "Раскладка восстановлена по умолчанию");
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// Фикстура экрана 28: три сценария как в эталоне 28.png (первый и
    /// второй включены, третий выключен), выбран первый, подписи — как в
    /// эталоне, изменений нет.
    #[test]
    fn screen_28_fixture_matches_atlas() {
        let data = screen_28_fixture();
        let titles: Vec<&str> = data.items.iter().map(|item| item.title.as_str()).collect();
        assert_eq!(
            titles,
            ["Начало трансляции", "Игра запущена", "В рабочей сети"]
        );
        let captions: Vec<&str> = data
            .items
            .iter()
            .map(|item| item.caption.as_str())
            .collect();
        assert_eq!(
            captions,
            [
                "OBS запущен → предложить Стриминг",
                "Избранная игра → предложить Игровой",
                "При подключении → предложить Рабочий"
            ]
        );
        assert_eq!(
            data.items
                .iter()
                .map(|item| item.enabled)
                .collect::<Vec<bool>>(),
            [true, true, false]
        );
        assert!(data.items[0].selected);
        assert_eq!(data.selected, 0);
        assert!(!data.dirty);
        assert!(data.banner.is_empty());
    }

    /// Правка редактора помечает изменения; «Сохранить» пересчитывает
    /// подпись строки из полей и пишет файл.
    #[test]
    fn screen_28_edit_dirty_and_save_recalculates_caption() {
        let dir = std::env::temp_dir().join(format!(
            "bypasstray-model-28-{}-{:?}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap_or_default()
                .as_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("scenarios.json");
        let fixture = fixtures::screen_28();
        let (_triggers, _actions, profiles) = screen_28_catalogs(&fixture);
        let mut data = screen_28_fixture();
        screen_28_select(&mut data, 0);
        screen_28_cycle_profile(&mut data, &profiles);
        assert!(data.dirty);
        assert_eq!(data.items[0].profile, "Игровой");
        screen_28_toggle(&mut data, 2);
        assert!(data.items[2].enabled);
        screen_28_save(&mut data, &path).unwrap();
        assert_eq!(data.toast, "Сохранено");
        assert!(data.toast_at.is_some());
        assert!(!data.dirty);
        assert_eq!(data.items[0].caption, "OBS запущен → предложить Игровой");
        let text = std::fs::read_to_string(&path).unwrap();
        assert!(text.contains("\"schema\":1"));
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// Экран 28 (ТЗ R28): ни одна операция не отправляет намерений —
    /// очередь и полёт остаются пустыми (zero network commands).
    #[test]
    fn screen_28_is_zero_network() {
        let dir = std::env::temp_dir().join(format!(
            "bypasstray-main-28-{}-{:?}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap_or_default()
                .as_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("scenarios.json");
        let fixture = fixtures::screen_28();
        let (triggers, actions, profiles) = screen_28_catalogs(&fixture);
        let mut shared = crate::pipe::Shared {
            screen28: screen_28_fixture(),
            ..Default::default()
        };
        screen_28_select(&mut shared.screen28, 1);
        screen_28_toggle(&mut shared.screen28, 1);
        screen_28_cycle_trigger(&mut shared.screen28, &triggers);
        screen_28_cycle_action(&mut shared.screen28, &actions);
        screen_28_cycle_profile(&mut shared.screen28, &profiles);
        screen_28_toggle_return(&mut shared.screen28);
        screen_28_save(&mut shared.screen28, &path).unwrap();
        assert_eq!(shared.screen28.toast, "Сохранено");
        assert!(shared.queue.is_empty(), "экран 28 не шлёт намерений");
        assert!(shared.pending.is_empty());
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// Форма 44 при открытии — эталонные значения 44.png: событие «Запуск
    /// программы», «OBS Studio», «Стриминг», «Предложить переключение»,
    /// тумблер включён, ошибки нет.
    #[test]
    fn new_scenario_form_open_defaults() {
        let form = new_scenario_form_open();
        assert!(form.open);
        assert_eq!(form.event_kind, "Запуск программы");
        assert_eq!(form.program, "OBS Studio");
        assert_eq!(form.profile, "Стриминг");
        assert_eq!(form.action, "Предложить переключение");
        assert!(form.return_prev);
        assert!(form.error.is_empty());
        assert!(!form.picker_open);
    }

    /// Смена события переключает поле значения: «Подключение к сети» —
    /// строка «Сеть», значение пишется в `network`; программа сохраняется.
    #[test]
    fn new_scenario_event_switches_value_field() {
        let mut form = new_scenario_form_open();
        new_scenario_cycle_event(&mut form);
        new_scenario_cycle_event(&mut form);
        assert_eq!(form.event_kind, "Подключение к сети");
        assert_eq!(new_scenario_value_label(&form.event_kind), "Сеть");
        new_scenario_set_value(&mut form, "Рабочая сеть");
        assert_eq!(form.network, "Рабочая сеть");
        assert_eq!(form.program, "OBS Studio");
        assert!(form.error.is_empty());
    }

    /// Валидация: пустое значение поля события — ошибка, заполненное — нет.
    #[test]
    fn new_scenario_validate() {
        let mut form = new_scenario_form_open();
        assert!(form.error.is_empty());
        new_scenario_set_value(&mut form, "");
        assert_eq!(form.error, "Укажите программу");
        new_scenario_set_value(&mut form, "Steam");
        assert!(form.error.is_empty());
        new_scenario_cycle_event(&mut form);
        new_scenario_cycle_event(&mut form);
        assert_eq!(form.error, "Укажите сеть");
    }

    /// Циклические поля-выборы замыкаются на каталогах.
    #[test]
    fn new_scenario_cycles_wrap() {
        let mut form = new_scenario_form_open();
        for _ in 0..5 {
            new_scenario_cycle_event(&mut form);
        }
        assert_eq!(form.event_kind, NEW_SCENARIO_EVENTS[0]);
        new_scenario_cycle_action(&mut form);
        assert_eq!(form.action, "Применить профиль");
        new_scenario_cycle_action(&mut form);
        assert_eq!(form.action, "Предложить переключение");
        new_scenario_cycle_profile(&mut form);
        assert_eq!(form.profile, "Игровой");
        new_scenario_set_value(&mut form, "OBS Studio");
    }

    /// «Сохранить» добавляет выключенный сценарий, выбирает его, пишет
    /// файл и ставит тост; подпись — из полей формы.
    #[test]
    fn new_scenario_save_appends_disabled() {
        let dir = std::env::temp_dir().join(format!(
            "bypasstray-model-44-{}-{:?}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap_or_default()
                .as_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("scenarios.json");
        let mut data = screen_28_fixture();
        let form = new_scenario_form_open();
        new_scenario_save(&form, &mut data, &path).unwrap();
        assert_eq!(data.items.len(), 4);
        let last = data.items.last().unwrap();
        assert!(!last.enabled);
        assert_eq!(last.title, "Новый сценарий");
        assert_eq!(last.caption, "OBS Studio → предложить Стриминг");
        assert_eq!(data.selected, 3);
        assert!(last.selected);
        assert_eq!(data.toast, "Сценарий создан. Включите его в списке.");
        assert!(data.toast_at.is_some());
        let text = std::fs::read_to_string(&path).unwrap();
        assert!(text.contains("Запуск программы"));
        assert!(text.contains("\"enabled\":false"));
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// Чтение файла после сохранения формы 44 не отбрасывает новый
    /// сценарий (каталог формы в известном списке), заголовок — «Новый
    /// сценарий».
    #[test]
    fn screen_28_init_keeps_r44_scenario() {
        let dir = std::env::temp_dir().join(format!(
            "bypasstray-model-44r-{}-{:?}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap_or_default()
                .as_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("scenarios.json");
        let mut data = screen_28_fixture();
        let form = new_scenario_form_open();
        new_scenario_save(&form, &mut data, &path).unwrap();
        let fixture = fixtures::screen_28();
        let reloaded = screen_28_init(&fixture, &path);
        assert_eq!(reloaded.items.len(), 4);
        assert_eq!(reloaded.items[3].title, "Новый сценарий");
        assert!(!reloaded.items[3].enabled);
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// Экран 33 (ТЗ R29): начальное состояние — профиль из фикстуры,
    /// автозапуск выключен, модалка скрыта; выбор пикера меняет подпись
    /// и закрывает пикер, индекс вне списка игнорируется.
    #[test]
    fn welcome_init_and_pick() {
        let mut state = welcome_init();
        assert_eq!(state.profile_name, "Повседневный");
        assert!(state.core_found);
        assert!(!state.autostart);
        assert!(!state.visible);
        assert!(!state.profile_picker_open);
        assert_eq!(welcome_profiles().len(), 4);
        welcome_pick_profile(&mut state, 1);
        assert_eq!(state.profile_name, "Игровой");
        assert!(!state.profile_picker_open);
        welcome_pick_profile(&mut state, 99);
        assert_eq!(state.profile_name, "Игровой");
    }

    /// Диалог выхода (ТЗ R30): «Отмена» закрывает, «Выйти» закрывает без
    /// остановки; закрытый диалог действия игнорирует.
    #[test]
    fn exit_dialog_cancel_and_leave() {
        let mut state = exit_open();
        assert!(state.open);
        assert_eq!(state.phase, ExitPhase::Idle);
        assert!(exit_leave(&mut state));
        assert!(!state.open);
        let mut state = exit_open();
        assert!(exit_cancel(&mut state));
        assert!(!state.open);
        let mut closed = ExitDialog::default();
        assert!(!exit_leave(&mut closed));
        assert!(!exit_stop_and_exit(&mut closed));
    }

    /// «Остановить и выйти»: фаза Stopping блокирует повторный клик и
    /// отмену; Ack Applied закрывает диалог.
    #[test]
    fn exit_stop_blocks_repeat_until_ack() {
        let mut state = exit_open();
        assert!(exit_stop_and_exit(&mut state));
        assert_eq!(state.phase, ExitPhase::Stopping);
        assert!(
            !exit_stop_and_exit(&mut state),
            "повторный клик игнорируется"
        );
        assert!(
            !exit_cancel(&mut state),
            "отмена во время ожидания игнорируется"
        );
        exit_ack_applied(&mut state);
        assert!(!state.open);
        assert_eq!(state.phase, ExitPhase::Idle);
    }

    /// Ошибка Ack: диалог остаётся открытым с баннером «Выход отложен»;
    /// после ошибки повторный запрос остановки возможен.
    #[test]
    fn exit_ack_failed_keeps_dialog_open() {
        let mut state = exit_open();
        exit_stop_and_exit(&mut state);
        exit_ack_failed(&mut state);
        assert!(state.open);
        assert_eq!(state.phase, ExitPhase::StopFailed);
        assert_eq!(state.message, EXIT_STOP_NOT_CONFIRMED);
        assert!(exit_stop_and_exit(&mut state));
        assert_eq!(state.phase, ExitPhase::Stopping);
        assert!(state.message.is_empty());
    }

    /// Индекс фазы для Slint: Idle/Stopping/StopFailed → 0/1/2.
    #[test]
    fn exit_phase_index() {
        assert_eq!(ExitPhase::Idle.index(), 0);
        assert_eq!(ExitPhase::Stopping.index(), 1);
        assert_eq!(ExitPhase::StopFailed.index(), 2);
    }

    /// Экран 35 (ТЗ R31): время из снимка (строка ЧЧ:ММ как есть); без
    /// `last_success_at` — «Время неизвестно».
    #[test]
    fn link_lost_time_from_snapshot() {
        let snapshot = json!({"last_success_at": "14:32"});
        let state = link_lost_open(Some(&snapshot));
        assert!(state.open);
        assert_eq!(state.last_time.as_deref(), Some("14:32"));
        assert_eq!(
            link_lost_body(&state),
            "Последние данные получены в 14:32. Текущее состояние сеанса неизвестно."
        );
        let empty = json!({"last_success_at": null});
        let state = link_lost_open(Some(&empty));
        assert_eq!(state.last_time, None);
        assert_eq!(
            link_lost_body(&state),
            "Время неизвестно. Текущее состояние сеанса неизвестно."
        );
        assert_eq!(link_lost_last_time(None), None);
    }

    /// Экран 35: эпоха-секунды в снимке → ЧЧ:ММ (формат, не «время неизвестно»).
    #[test]
    fn link_lost_epoch_formats_clock() {
        let snapshot = json!({"last_success_at": 1767139200u64});
        let state = link_lost_open(Some(&snapshot));
        let body = link_lost_body(&state);
        assert!(
            body.contains("Текущее состояние сеанса неизвестно."),
            "{body}"
        );
        if let Some(time) = state.last_time.as_deref() {
            let parts: Vec<&str> = time.split(':').collect();
            assert_eq!(parts.len(), 2, "формат ЧЧ:ММ: {time}");
            assert_eq!(parts[0].len(), 2);
            assert_eq!(parts[1].len(), 2);
        }
    }

    /// «Повторить»: один клик в полёте, повтор игнорируется; 5 с без успеха —
    /// «Повторить не удалось» в тексте и кнопка снова активна.
    #[test]
    fn link_lost_retry_flow() {
        let mut state = link_lost_open(None);
        assert!(link_lost_retry(&mut state));
        assert!(state.retrying);
        assert!(!link_lost_retry(&mut state), "повторный клик игнорируется");
        link_lost_retry_failed(&mut state);
        assert!(!state.retrying);
        assert!(state.retry_failed);
        assert!(link_lost_body(&state).starts_with("Повторить не удалось."));
        assert!(link_lost_retry(&mut state), "после ошибки повтор возможен");
    }

    /// Новый успешный снимок закрывает модалку; Esc закрывает, поля сброса
    /// времени не делает; закрытая модалка retry игнорирует.
    #[test]
    fn link_lost_close_paths() {
        let mut state = link_lost_open(Some(&json!({"last_success_at": "14:32"})));
        link_lost_success(&mut state);
        assert!(!state.open);
        assert_eq!(state, LinkLostDialog::default());
        let mut state = link_lost_open(None);
        link_lost_cancel(&mut state);
        assert!(!state.open);
        assert!(!link_lost_retry(&mut state));
    }

    /// Экран 36 (ТЗ R32): окно открывается событием `routing.action_required`
    /// только с непустым токеном; поля решения берутся из события.
    #[test]
    fn vpn_prompt_opens_only_with_token() {
        let mut shared = crate::pipe::Shared::new();
        let event = json!({
            "token": "", "network": "portal.example.org", "config_rev": 12,
            "generation": "gen-1", "deadline_secs": 102,
            "allowed_actions": ["ignore", "change_profile", "allow_once"],
        });
        vpn_prompt_event(&mut shared, &event);
        assert!(!shared.vpn_prompt.open, "пустой токен — окна нет");
        let event = json!({
            "token": "fixture-token", "network": "portal.example.org", "config_rev": 12,
            "generation": "gen-1", "deadline_secs": 102,
            "allowed_actions": ["ignore", "change_profile", "allow_once"],
        });
        vpn_prompt_event(&mut shared, &event);
        assert!(shared.vpn_prompt.open);
        assert_eq!(shared.vpn_prompt.network, "portal.example.org");
        assert_eq!(shared.vpn_prompt.config_rev, 12);
        assert_eq!(shared.vpn_prompt.generation, "gen-1");
        assert_eq!(shared.vpn_prompt.deadline_secs, 102);
        assert_eq!(shared.vpn_prompt.allowed.len(), 3);
    }

    /// Кнопки фильтруются по `allowed`: полный список — три кнопки;
    /// один `allow_once` — только он; пустой список — только «Пропустить».
    #[test]
    fn vpn_prompt_buttons_filtered_by_allowed() {
        let mut shared = crate::pipe::Shared::new();
        let mut open = |allowed: Vec<&str>| {
            let actions: Vec<Value> = allowed.into_iter().map(|action| json!(action)).collect();
            vpn_prompt_event(
                &mut shared,
                &json!({"token": "fixture-token", "network": "n", "config_rev": 1,
                        "generation": "g", "deadline_secs": 60, "allowed_actions": actions}),
            );
            vpn_prompt_view(&shared.vpn_prompt, 60)
        };
        let view = open(vec!["ignore", "change_profile", "allow_once"]);
        assert!(view.allow && view.change && view.skip);
        let view = open(vec!["allow_once"]);
        assert!(view.allow && !view.change && !view.skip);
        let view = open(vec![]);
        assert!(
            !view.allow && !view.change && view.skip,
            "пустой список — только пропуск"
        );
    }

    /// Отсчёт: «Осталось M мин S с» и «Осталось S с» для менее минуты.
    #[test]
    fn vpn_prompt_remaining_text_formats() {
        assert_eq!(vpn_prompt_remaining_text(102), "Осталось 1 мин 42 с");
        assert_eq!(vpn_prompt_remaining_text(42), "Осталось 42 с");
        assert_eq!(vpn_prompt_remaining_text(0), "Осталось 0 с");
        let mut shared = crate::pipe::Shared::new();
        vpn_prompt_event(
            &mut shared,
            &json!({"token": "t", "network": "n", "config_rev": 1, "generation": "g",
                    "deadline_secs": 102, "allowed_actions": ["ignore"]}),
        );
        assert_eq!(vpn_prompt_remaining(&shared.vpn_prompt, 0), 102);
        assert_eq!(vpn_prompt_remaining(&shared.vpn_prompt, 102), 0);
        assert_eq!(
            vpn_prompt_remaining(&shared.vpn_prompt, 500),
            0,
            "срок не уходит в минус"
        );
    }

    /// «Разрешить один раз»: одно намерение в полёте, повторный клик
    /// игнорируется; истечение срока закрывает окно и блокирует отправку.
    #[test]
    fn vpn_prompt_allow_once_blocks_until_ack_and_expiry() {
        let mut shared = crate::pipe::Shared::new();
        vpn_prompt_event(
            &mut shared,
            &json!({"token": "fixture-token", "network": "n", "config_rev": 12,
                    "generation": "g", "deadline_secs": 102,
                    "allowed_actions": ["ignore", "change_profile", "allow_once"]}),
        );
        assert!(vpn_prompt_respond(
            &mut shared.vpn_prompt,
            VpnAction::AllowOnce
        ));
        assert!(shared.vpn_prompt.sending);
        assert!(!vpn_prompt_respond(
            &mut shared.vpn_prompt,
            VpnAction::AllowOnce
        ));
        vpn_prompt_expire(&mut shared.vpn_prompt);
        assert!(!shared.vpn_prompt.open);
        assert!(!vpn_prompt_respond(
            &mut shared.vpn_prompt,
            VpnAction::AllowOnce
        ));
        assert!(!vpn_prompt_respond(
            &mut shared.vpn_prompt,
            VpnAction::Ignore
        ));
    }

    /// Смена сети или поколения закрывает окно без отправки и с баннером
    /// «Ситуация изменилась. Решение больше не требуется.»; очередь пуста.
    #[test]
    fn vpn_prompt_network_change_closes_without_send() {
        let mut shared = crate::pipe::Shared::new();
        let event = json!({"token": "fixture-token", "network": "portal.example.org",
                           "config_rev": 12, "generation": "gen-1", "deadline_secs": 102,
                           "allowed_actions": ["ignore", "allow_once"]});
        vpn_prompt_event(&mut shared, &event);
        assert!(shared.vpn_prompt.open);
        let changed = json!({"token": "fixture-token", "network": "other.example.org",
                             "config_rev": 12, "generation": "gen-1", "deadline_secs": 102,
                             "allowed_actions": ["ignore", "allow_once"]});
        vpn_prompt_event(&mut shared, &changed);
        assert!(!shared.vpn_prompt.open);
        assert!(shared.queue.is_empty(), "смена сети не шлёт намерений");
        assert_eq!(shared.vpn_banner, VPN_CHANGED_BANNER);
        let new_generation = json!({"token": "fixture-token", "network": "portal.example.org",
                                    "config_rev": 12, "generation": "gen-2", "deadline_secs": 102,
                                    "allowed_actions": ["ignore"]});
        vpn_prompt_event(&mut shared, &new_generation);
        assert!(shared.vpn_prompt.open, "новое поколение — новое решение");
        assert!(shared.vpn_banner.is_empty());
    }

    /// «Пропустить»/Esc: ignore разрешён — намерение и тост; пустой
    /// `allowed` — закрытие без отправки; иначе закрытие с баннером.
    #[test]
    fn vpn_prompt_skip_paths() {
        let mut shared = crate::pipe::Shared::new();
        let event = json!({"token": "fixture-token", "network": "n", "config_rev": 12,
                           "generation": "g", "deadline_secs": 102,
                           "allowed_actions": ["ignore", "allow_once"]});
        vpn_prompt_event(&mut shared, &event);
        assert_eq!(vpn_prompt_skip(&mut shared.vpn_prompt), VpnSkip::Send);
        assert!(!shared.vpn_prompt.open);
        let event = json!({"token": "fixture-token", "network": "n", "config_rev": 12,
                           "generation": "g", "deadline_secs": 102, "allowed_actions": []});
        vpn_prompt_event(&mut shared, &event);
        assert_eq!(vpn_prompt_skip(&mut shared.vpn_prompt), VpnSkip::Close);
        let event = json!({"token": "fixture-token", "network": "n", "config_rev": 12,
                           "generation": "g", "deadline_secs": 102, "allowed_actions": ["allow_once"]});
        vpn_prompt_event(&mut shared, &event);
        assert_eq!(vpn_prompt_skip(&mut shared.vpn_prompt), VpnSkip::Banner);
        assert!(!shared.vpn_prompt.open);
    }

    /// Ack `Applied`: `allow_once` закрывает окно с тостом; `change_profile`
    /// закрывает и переходит на Маршруты→Профили; `StaleRevision` оставляет
    /// окно с баннером и refresh в очереди.
    #[test]
    fn vpn_prompt_ack_applied_and_stale() {
        let mut shared = crate::pipe::Shared::new();
        let event = json!({"token": "fixture-token", "network": "n", "config_rev": 12,
                           "generation": "g", "deadline_secs": 102,
                           "allowed_actions": ["ignore", "change_profile", "allow_once"]});
        vpn_prompt_event(&mut shared, &event);
        assert!(vpn_prompt_respond(
            &mut shared.vpn_prompt,
            VpnAction::AllowOnce
        ));
        vpn_prompt_ack(&mut shared, &Outcome::Applied { value: Value::Null });
        assert!(!shared.vpn_prompt.open);
        assert_eq!(shared.toast, VPN_ALLOW_ONCE_TOAST);
        vpn_prompt_event(&mut shared, &event);
        assert!(vpn_prompt_respond(
            &mut shared.vpn_prompt,
            VpnAction::ChangeProfile
        ));
        vpn_prompt_ack(&mut shared, &Outcome::Applied { value: Value::Null });
        assert!(!shared.vpn_prompt.open);
        assert_eq!(shared.nav.section, 1);
        assert_eq!(shared.nav.current_tab(), 0, "Маршруты → Профили");
        vpn_prompt_event(&mut shared, &event);
        assert!(vpn_prompt_respond(
            &mut shared.vpn_prompt,
            VpnAction::AllowOnce
        ));
        vpn_prompt_ack(
            &mut shared,
            &Outcome::StaleRevision {
                config_rev: Some(13),
            },
        );
        assert!(shared.vpn_prompt.open, "устаревшая ревизия — окно остаётся");
        assert!(!shared.vpn_prompt.sending);
        assert!(!shared.vpn_banner.is_empty());
        assert!(
            shared
                .queue
                .iter()
                .any(|intent| matches!(intent, crate::pipe::QueuedIntent::Refresh))
        );
    }

    /// Токен не попадает в пользовательские строки (тосты, баннеры, вид),
    /// в журнал ui.log и в буфер событий экрана 10.
    #[test]
    fn vpn_prompt_token_never_logged() {
        let dir = std::env::temp_dir().join(format!(
            "bypasstray-ui-vpn-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .subsec_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        let log = crate::log::UiLog::open(&dir).unwrap();
        let mut shared = crate::pipe::Shared::new();
        let event = json!({"token": "fixture-token", "network": "n", "config_rev": 12,
                           "generation": "g", "deadline_secs": 102,
                           "allowed_actions": ["ignore", "allow_once"]});
        vpn_prompt_event(&mut shared, &event);
        assert!(vpn_prompt_respond(
            &mut shared.vpn_prompt,
            VpnAction::AllowOnce
        ));
        vpn_prompt_ack(&mut shared, &Outcome::Applied { value: Value::Null });
        let view = vpn_prompt_view(&shared.vpn_prompt, 102);
        assert!(!view.remaining.contains("fixture-token"));
        assert!(!shared.toast.contains("fixture-token"));
        assert!(!shared.vpn_banner.contains("fixture-token"));
        // Буфер экрана 10 не меняется решением (строка фикстуры с
        // `Authorization` — для теста очистки экспорта, не событие решения).
        let initial = crate::pipe::Shared::new().screen10_buffer;
        assert_eq!(
            shared.screen10_buffer, initial,
            "события экрана 10 не тронуты решением"
        );
        // Журнал: строки потока не содержат токен (модель ничего не пишет).
        log.info(&format!("тост: {}", shared.toast));
        drop(log);
        let text = std::fs::read_to_string(dir.join("ui.log")).unwrap();
        assert!(!text.contains("fixture-token"));
        std::fs::remove_dir_all(&dir).unwrap();
    }

    /// Экран 25 (ТЗ R35): сводки 16 / 2 из фикстуры, маршруты 12 / 4,
    /// ломаные непустые.
    #[test]
    fn traffic_view_fixture_sums() {
        let fixture = crate::fixtures::screen_25();
        let flows = traffic_flows_from(&fixture);
        let history = traffic_history_from(&fixture);
        let data = traffic_view(
            &flows,
            &history,
            "Показаны только потоки, которые видит ядро.",
        );
        assert!(!data.no_data);
        assert_eq!(data.summary_rx, "16,0");
        assert_eq!(data.summary_tx, "2,0");
        assert_eq!(data.flows_count, "3");
        assert_eq!(data.by_path.len(), 2);
        assert_eq!(data.by_path[0].name, "VPN");
        assert_eq!(data.by_path[0].count, "2 потока");
        assert_eq!(data.by_path[0].mbps, "12,0");
        assert_eq!(data.by_path[1].name, "Напрямую");
        assert_eq!(data.by_path[1].mbps, "4,0");
        assert!(data.rx_commands.starts_with("M 0.0 "));
        assert!(data.tx_commands.starts_with("M 0.0 "));
    }

    /// Пустой список потоков — «—» и «Нет данных» (не 0).
    #[test]
    fn traffic_view_no_data() {
        let history = crate::traffic::SpeedHistory::new();
        let data = traffic_view(&[], &history, "");
        assert!(data.no_data);
        assert_eq!(data.summary_rx, "—");
        assert_eq!(data.summary_tx, "—");
        assert_eq!(data.flows_count, "—");
        assert!(data.by_path.is_empty());
    }

    /// Экран 26 (ТЗ R36): данные таблицы — суммы 16,0 / 2,0, «3 потока»,
    /// выбор -1; пустой список — empty и «0 потоков»-склонение не важно.
    #[test]
    fn screen_26_data_maps_table() {
        let fixture = crate::fixtures::screen_26();
        let flows = traffic_flows_from(&fixture);
        let table = crate::traffic::table_data(
            &flows,
            "Показаны только потоки, которые видит ядро.",
            "14:32:18",
            crate::traffic::SortColumn::Rx,
            true,
            Some("multiplayer.game.example|Напрямую"),
        );
        let data = screen_26_data(&table);
        assert!(!data.empty);
        assert_eq!(data.total_rx, "16,0");
        assert_eq!(data.total_tx, "2,0");
        assert_eq!(data.count, "3 потока");
        assert_eq!(data.snapshot, "14:32:18");
        assert_eq!(data.selected, 2);
        assert_eq!(data.rows[0].target, "…video.example");
        let empty = screen_26_data(&crate::traffic::table_data(
            &[],
            "",
            "",
            crate::traffic::SortColumn::Rx,
            true,
            None,
        ));
        assert!(empty.empty);
        assert_eq!(empty.selected, -1);
        assert_eq!(empty.count, "0 потоков");
    }

    /// Вид по индексу сегмента переключателя.
    #[test]
    fn view_kind_indices() {
        assert_eq!(view_kind(0), ViewKind::Schema);
        assert_eq!(view_kind(1), ViewKind::Traffic);
        assert_eq!(view_kind(2), ViewKind::Table);
        assert_eq!(view_kind(3), ViewKind::Explain);
        assert_eq!(view_kind(9), ViewKind::Schema);
    }

    /// Экран 27 (ТЗ R37): статусы → подписи и тон (warning только у
    /// «Недоступно»).
    #[test]
    fn explain_status_labels_and_tones() {
        assert_eq!(ExplainStatus::parse("allowed"), ExplainStatus::Allowed);
        assert_eq!(
            ExplainStatus::parse("unavailable"),
            ExplainStatus::Unavailable
        );
        assert_eq!(ExplainStatus::parse("active"), ExplainStatus::Active);
        assert_eq!(ExplainStatus::parse("что-то"), ExplainStatus::Allowed);
        assert_eq!(ExplainStatus::Allowed.label(), "Разрешено");
        assert_eq!(ExplainStatus::Unavailable.label(), "Недоступно");
        assert_eq!(ExplainStatus::Active.label(), "Активен");
        assert_eq!(ExplainStatus::Allowed.tone(), 0);
        assert_eq!(ExplainStatus::Unavailable.tone(), 1);
        assert_eq!(ExplainStatus::Active.tone(), 0);
    }

    /// Экран 27: фикстура — три шага с подписями эталона, время 14:32:18.
    #[test]
    fn screen_27_fixture_maps() {
        let data = screen_27_data(None, None, None);
        assert!(!data.empty);
        assert_eq!(data.target, "YouTube · новые подключения");
        assert_eq!(data.subtitle, EXPLAIN_SUBTITLE);
        assert_eq!(data.checked_at, "14:32:18");
        assert_eq!(data.source_label, "Решение ядра");
        assert_eq!(
            data.note,
            "Уже открытые соединения могут остаться на прежнем пути."
        );
        assert_eq!(data.steps.len(), 3);
        assert_eq!(data.steps[0].index, 1);
        assert_eq!(data.steps[0].title, "Правило профиля");
        assert_eq!(data.steps[0].detail, "Автоматически");
        assert_eq!(data.steps[0].status, ExplainStatus::Allowed);
        assert_eq!(data.steps[1].status, ExplainStatus::Unavailable);
        assert_eq!(data.steps[2].status, ExplainStatus::Active);
        assert_eq!(data.steps[2].detail, "Выбран для новых соединений");
    }

    /// Экран 27: ответ ядра с `explain`/`steps` мапится; ответ без шагов —
    /// пустой разбор (подсказка, выдуманных шагов нет).
    #[test]
    fn screen_27_response_steps_mapped() {
        let response = json!({"explain": [
            {"index": 1, "title": "Правило", "detail": "Авто", "status": "allowed"},
            {"index": 2, "title": "VPN", "detail": "Резерв", "status": "active"}
        ]});
        let data = screen_27_data(Some(&response), None, None);
        assert!(!data.empty);
        assert_eq!(data.steps.len(), 2);
        assert_eq!(data.steps[1].status, ExplainStatus::Active);
        let empty_response = json!({});
        let data = screen_27_data(Some(&empty_response), None, None);
        assert!(data.empty);
        assert!(data.steps.is_empty());
        assert_eq!(data.selected, -1);
    }

    /// Экран 27: выбор шага — пояснение выбранного; вне списка — -1;
    /// шаг без пояснения — пустая строка.
    #[test]
    fn screen_27_selected_explain() {
        let data = screen_27_data(None, Some(1), None);
        assert_eq!(data.selected, 1);
        assert!(!data.selected_explain.is_empty());
        let data = screen_27_data(None, Some(2), None);
        assert_eq!(data.selected, 2);
        assert_eq!(data.selected_explain, "");
        let data = screen_27_data(None, Some(9), None);
        assert_eq!(data.selected, -1);
        assert_eq!(data.selected_explain, "");
    }

    /// Экран 27: «Повторить» — время проверки переопределяется.
    #[test]
    fn screen_27_retry_overrides_time() {
        let data = screen_27_data(None, None, Some("15:00:00"));
        assert_eq!(data.checked_at, "15:00:00");
        assert_ne!(data.checked_at, "14:32:18");
    }

    /// Экран 27: «События» — Диагностика (3), вкладка 1 и фильтр
    /// «Маршрутизация» (индекс чипа 1).
    #[test]
    fn explain_events_nav_target() {
        let (section, tab, source) = explain_events_nav();
        assert_eq!((section, tab), (3, 1));
        assert_eq!(EventSource10::ALL[source - 1].label(), "Маршрутизация");
    }

    /// Фикстура экрана 01 для шторки 29: подпись и инфополоса как в ТЗ.
    #[test]
    fn why_fixture_texts_match_task() {
        let fixture = crate::fixtures::screen_01_youtube_dpi_down();
        assert_eq!(
            fixture["caption"].as_str().unwrap(),
            "Для YouTube недоступен путь через DPI"
        );
        assert_eq!(
            fixture["info"].as_str().unwrap(),
            "YouTube → VPN · основной путь недоступен. Для новых соединений выбран резерв."
        );
        assert!(!fixture["temp_rules"].as_bool().unwrap());
    }

    /// Шторка 29 открывается с текстами фикстуры; без подтверждённой
    /// поддержки временных правил (A3) доступно только «В копии профиля».
    #[test]
    fn why_open_fixture_texts_and_save_modes() {
        let fixture = crate::fixtures::screen_01_youtube_dpi_down();
        let mut drawer = WhyDrawer::default();
        why_open(&mut drawer, &fixture, "youtube", "YouTube");
        assert!(drawer.open);
        assert_eq!(drawer.title, "YouTube · почему через VPN?");
        assert_eq!(
            drawer.note,
            "Основной путь через DPI недоступен. Для новых подключений выбран разрешённый резерв."
        );
        assert_eq!(drawer.last_check, "14:32:18");
        assert_eq!(why_save_modes(drawer.temp_rules), vec![WHY_SAVE_COPY]);
        assert!(!why_dirty(&drawer));
    }

    /// «Применить» без изменений не шлёт команду.
    #[test]
    fn why_apply_without_change_sends_nothing() {
        let mut shared = crate::pipe::Shared::new();
        why_open(
            &mut shared.why,
            &crate::fixtures::screen_01_youtube_dpi_down(),
            "youtube",
            "YouTube",
        );
        assert_eq!(why_apply(&shared.why, "povsednevny"), WhyApply::NoChange);
        assert!(shared.queue.is_empty());
    }

    /// С изменением — одна команда `settings.patch`: правило сервиса в
    /// `routing_profiles`; wire несёт operation_id и expected_config_rev.
    #[test]
    fn why_apply_with_change_sends_one_command_with_rev_and_op() {
        let mut shared = crate::pipe::Shared::new();
        why_open(
            &mut shared.why,
            &crate::fixtures::screen_01_youtube_dpi_down(),
            "youtube",
            "YouTube",
        );
        shared.why.connection = 3; // «Только VPN»
        let WhyApply::Send(patch) = why_apply(&shared.why, "povsednevny") else {
            panic!("изменённый способ шлёт команду");
        };
        assert_eq!(
            patch["routing_profiles"]["povsednevny"]["rules"][0]["method"],
            "vpn"
        );
        assert_eq!(
            patch["routing_profiles"]["povsednevny"]["rules"][0]["name"],
            "youtube"
        );
        let wire = crate::pipe::call_wire("settings.patch", patch, 12, "op-1".to_string());
        let value = serde_json::to_value(&wire).unwrap();
        assert_eq!(value["type"], "Call");
        assert_eq!(value["method"], "settings.patch");
        assert_eq!(value["operation_id"], "op-1");
        assert_eq!(value["expected_config_rev"], 12);
        assert_eq!(value["params"]["expected_config_rev"], 12);
        assert_eq!(value["params"]["operation_id"], "op-1");
    }

    /// StaleRevision: баннер «Профиль изменён в другом окне», перечитывание
    /// в очереди, без повторной отправки команды.
    #[test]
    fn why_stale_banner_without_resend() {
        let mut shared = crate::pipe::Shared::new();
        why_open(
            &mut shared.why,
            &crate::fixtures::screen_01_youtube_dpi_down(),
            "youtube",
            "YouTube",
        );
        shared.why.connection = 1;
        shared.why.submitting = true;
        why_ack(
            &mut shared,
            &Outcome::StaleRevision {
                config_rev: Some(13),
            },
        );
        assert!(shared.why.open);
        assert!(shared.why.stale);
        assert_eq!(shared.why.banner, WHY_STALE_BANNER);
        assert!(!shared.why.submitting);
        assert!(
            shared
                .queue
                .iter()
                .all(|intent| matches!(intent, crate::pipe::QueuedIntent::Query(_)))
        );
        assert_eq!(shared.queue.len(), 2);
        why_reread(&mut shared);
        assert!(!shared.why.stale);
        assert!(shared.why.banner.is_empty());
    }

    /// «Только до конца сеанса» появляется только при подтверждённой
    /// поддержке ядром; выбор цикличется внутри доступных режимов.
    #[test]
    fn why_session_mode_requires_confirmation() {
        assert_eq!(why_save_modes(false), vec![WHY_SAVE_COPY]);
        assert_eq!(why_save_modes(true), vec![WHY_SAVE_COPY, WHY_SAVE_SESSION]);
        let mut shared = crate::pipe::Shared::new();
        why_open(
            &mut shared.why,
            &crate::fixtures::screen_01_youtube_dpi_down(),
            "youtube",
            "YouTube",
        );
        shared.why.save_mode = 1; // вне списка без подтверждения
        shared.why.save_mode =
            (shared.why.save_mode + 1) % why_save_modes(shared.why.temp_rules).len();
        assert_eq!(shared.why.save_mode, 0);
    }

    /// «Отмена» закрывает шторку и отбрасывает изменённый выбор.
    #[test]
    fn why_cancel_discards_dirty_choice() {
        let mut shared = crate::pipe::Shared::new();
        why_open(
            &mut shared.why,
            &crate::fixtures::screen_01_youtube_dpi_down(),
            "youtube",
            "YouTube",
        );
        shared.why.connection = 4;
        assert!(why_dirty(&shared.why));
        why_close(&mut shared.why);
        assert!(!shared.why.open);
        assert_eq!(shared.why.connection, 0);
        assert!(!why_dirty(&shared.why));
    }

    /// Ack `Applied` закрывает шторку с тостом «Правило сохранено».
    #[test]
    fn why_ack_applied_closes_with_toast() {
        let mut shared = crate::pipe::Shared::new();
        why_open(
            &mut shared.why,
            &crate::fixtures::screen_01_youtube_dpi_down(),
            "youtube",
            "YouTube",
        );
        shared.why.connection = 2;
        shared.why.submitting = true;
        why_ack(&mut shared, &Outcome::Applied { value: Value::Null });
        assert!(!shared.why.open);
        assert!(!shared.why.submitting);
        assert_eq!(shared.toast, WHY_SAVED_TOAST);
    }

    /// Busy оставляет кнопки заблокированными; Failed — баннер с ошибкой.
    #[test]
    fn why_ack_busy_and_failed() {
        let mut shared = crate::pipe::Shared::new();
        why_open(
            &mut shared.why,
            &crate::fixtures::screen_01_youtube_dpi_down(),
            "youtube",
            "YouTube",
        );
        shared.why.submitting = true;
        why_ack(&mut shared, &Outcome::Busy);
        assert!(shared.why.submitting);
        why_ack(
            &mut shared,
            &Outcome::Failed {
                kind: "timeout".to_string(),
                message: "ядро не ответило".to_string(),
            },
        );
        assert!(!shared.why.submitting);
        assert_eq!(shared.why.banner, "Ошибка: ядро не ответило");
    }

    /// Способ не разрешён профилем (A4): «Только VPN» запрещает прямой путь
    /// и прямую пробу, «Без VPN» — VPN; «Применить» не шлёт команду.
    #[test]
    fn why_method_allowed_by_profile() {
        assert!(why_method_allowed("povsednevny", 1));
        assert!(why_method_allowed("povsednevny", 3));
        assert!(!why_method_allowed("tolko-vpn", 1));
        assert!(!why_method_allowed("tolko-vpn", 2));
        assert!(why_method_allowed("tolko-vpn", 3));
        assert!(!why_method_allowed("bez-vpn", 3));
        let mut shared = crate::pipe::Shared::new();
        why_open(
            &mut shared.why,
            &crate::fixtures::screen_01_youtube_dpi_down(),
            "youtube",
            "YouTube",
        );
        shared.why.connection = 1;
        assert_eq!(why_apply(&shared.why, "tolko-vpn"), WhyApply::Denied);
        assert!(shared.queue.is_empty());
    }

    /// Текст последствия для «Только VPN»/«Без VPN»/«Автоматически» (ТЗ R43).
    #[test]
    fn rule_preview_texts_by_method() {
        let (after, if_vpn_down) = rule_preview_texts(3); // Только VPN
        assert_eq!(after, "YouTube → только VPN");
        assert_eq!(if_vpn_down, "Подключение будет заблокировано");
        let (after, if_vpn_down) = rule_preview_texts(2); // Без VPN
        assert_eq!(after, "YouTube → без VPN");
        assert_eq!(if_vpn_down, "Подключение останется прямым");
        let (after, if_vpn_down) = rule_preview_texts(0); // Автоматически
        assert_eq!(after, "YouTube → автоматически");
        assert_eq!(if_vpn_down, "Ядро выберет доступный путь");
    }

    /// Открытие предпросмотра: тексты фикстуры и имя копии (ТЗ R43).
    #[test]
    fn rule_preview_open_fixture_texts() {
        let mut dialog = RulePreviewDialog::default();
        rule_preview_open(&mut dialog, 3);
        assert!(dialog.open);
        assert_eq!(dialog.current, RULE_PREVIEW_CURRENT);
        assert_eq!(dialog.after, "YouTube → только VPN");
        assert_eq!(dialog.if_vpn_down, "Подключение будет заблокировано");
        assert_eq!(dialog.copy_name, RULE_PREVIEW_COPY_NAME);
        assert!(!dialog.submitting);
        assert!(dialog.banner.is_empty());
    }

    /// «Создать копию» — одна команда с operation_id и expected_config_rev;
    /// повторный клик не дублирует (ТЗ R43).
    #[test]
    fn rule_preview_submit_one_command_and_no_duplicate() {
        let mut shared = crate::pipe::Shared::new();
        rule_preview_open(&mut shared.rule_preview, 3);
        rule_preview_submit(
            &mut shared.rule_preview,
            &mut shared.queue,
            "povsednevny-copy".to_string(),
            "povsednevny".to_string(),
            12,
        );
        assert_eq!(shared.queue.len(), 1);
        // Повторный клик при submitting — второй команды нет.
        rule_preview_submit(
            &mut shared.rule_preview,
            &mut shared.queue,
            "povsednevny-copy".to_string(),
            "povsednevny".to_string(),
            12,
        );
        assert_eq!(shared.queue.len(), 1);
        let wire = crate::pipe::profile_copy_wire(
            "povsednevny-copy",
            "povsednevny",
            12,
            "op-1".to_string(),
        );
        let value = serde_json::to_value(&wire).unwrap();
        assert_eq!(value["type"], "Call");
        assert_eq!(value["method"], "profiles.apply");
        assert_eq!(value["operation_id"], "op-1");
        assert_eq!(value["expected_config_rev"], 12);
        assert_eq!(value["params"]["profile_id"], "povsednevny-copy");
        assert_eq!(value["params"]["copy_of"], "povsednevny");
    }

    /// «Назад» не шлёт команду и закрывает предпросмотр (ТЗ R43).
    #[test]
    fn rule_preview_back_sends_nothing() {
        let mut shared = crate::pipe::Shared::new();
        rule_preview_open(&mut shared.rule_preview, 3);
        rule_preview_back(&mut shared.rule_preview);
        assert!(!shared.rule_preview.open);
        assert!(shared.queue.is_empty());
    }

    /// Ack Applied закрывает шторку 29 и 43, тост с именем копии (ТЗ R43).
    #[test]
    fn rule_preview_ack_applied_closes_both_with_toast() {
        let mut shared = crate::pipe::Shared::new();
        why_open(
            &mut shared.why,
            &crate::fixtures::screen_01_youtube_dpi_down(),
            "youtube",
            "YouTube",
        );
        rule_preview_open(&mut shared.rule_preview, 3);
        rule_preview_ack(&mut shared, &Outcome::Applied { value: Value::Null });
        assert!(!shared.rule_preview.open);
        assert!(!shared.why.open);
        assert_eq!(shared.toast, RULE_PREVIEW_DONE_TOAST);
    }

    /// StaleRevision: баннер «Профиль изменён в другом окне», перечитывание
    /// в очереди, без повторной отправки (ТЗ R43).
    #[test]
    fn rule_preview_ack_stale_without_resend() {
        let mut shared = crate::pipe::Shared::new();
        rule_preview_open(&mut shared.rule_preview, 3);
        shared.rule_preview.submitting = true;
        rule_preview_ack(
            &mut shared,
            &Outcome::StaleRevision {
                config_rev: Some(13),
            },
        );
        assert!(shared.rule_preview.open);
        assert!(!shared.rule_preview.submitting);
        assert_eq!(shared.rule_preview.banner, RULE_PREVIEW_STALE_BANNER);
        assert!(
            shared
                .queue
                .iter()
                .all(|intent| matches!(intent, crate::pipe::QueuedIntent::Query(_))),
            "только перечитывание"
        );
        assert_eq!(shared.queue.len(), 2);
    }

    /// Встроенный шаблон — копия; чужой профиль — не встроенный (ТЗ R43).
    #[test]
    fn rule_preview_builtin_by_catalog() {
        assert!(rule_preview_builtin("povsednevny"));
        assert!(rule_preview_builtin("tolko-vpn"));
        assert!(!rule_preview_builtin("own-igry"));
        assert!(!rule_preview_builtin(""));
    }

    /// Отчёт фикстуры 45: 2 добавить / 1 оставить, тема сохраняется,
    /// отсутствующий сервер, 1 неразрешённая ссылка, восстановление возможно
    /// (ТЗ R45, эталон 45.png).
    #[test]
    fn backup_report_from_fixture() {
        let report = backup_report_from(&crate::fixtures::screen_45());
        assert_eq!(report.profiles_add, 2);
        assert_eq!(report.profiles_unchanged, 1);
        assert_eq!(report.appearance_note, "Сохранить текущую тему");
        assert!(report.missing_server.is_some());
        assert_eq!(report.blocked_links.len(), 1);
        assert!(report.can_restore);
    }

    /// Неизвестный формат ответа — целиком фикстура (ТЗ R45, docs/core-gaps).
    #[test]
    fn backup_report_unknown_format_falls_back() {
        let report = backup_report_from(&serde_json::json!({"weird": true}));
        assert_eq!(report, backup_report_from(&crate::fixtures::screen_45()));
    }

    /// Частичный ответ: известные поля мапятся, отсутствующие — из фикстуры.
    #[test]
    fn backup_report_partial_maps_known_fields() {
        let report = backup_report_from(&serde_json::json!({"profiles_add": 5}));
        assert_eq!(report.profiles_add, 5);
        assert_eq!(report.profiles_unchanged, 1);
        assert!(report.missing_server.is_some());
        assert!(report.can_restore);
    }

    /// «Выбрать файл...»: диалог открыт, чтение в полёте, analyze в очереди;
    /// ответ — отчёт в диалоге (ТЗ R45).
    #[test]
    fn backup_open_queues_analyze_and_fills_report() {
        let mut shared = crate::pipe::Shared::new();
        backup_open(&mut shared);
        assert!(shared.backup_check.open);
        assert!(shared.backup_check.analyzing);
        assert!(shared.backup_check.report.is_none());
        assert_eq!(shared.queue.len(), 1);
        assert!(matches!(
            shared.queue[0],
            crate::pipe::QueuedIntent::TransferAnalyze { .. }
        ));
        let value = crate::fixtures::screen_45();
        backup_analyze_result(
            &mut shared,
            &ipc_bridge::protocol::QueryOutcome::Ok { value },
        );
        assert!(!shared.backup_check.analyzing);
        let report = shared.backup_check.report.as_ref().unwrap();
        assert_eq!(report.profiles_add, 2);
        assert_eq!(report.profiles_unchanged, 1);
        assert!(backup_missing_caption(&shared.backup_check).contains("Нужно выбрать замену"));
    }

    /// Замена сервера: подпись «Заменён: <имя>», пояснение снято,
    /// восстановление включено (ТЗ R45).
    #[test]
    fn backup_server_pick_enables_restore() {
        let mut shared = crate::pipe::Shared::new();
        backup_open(&mut shared);
        backup_analyze_result(
            &mut shared,
            &ipc_bridge::protocol::QueryOutcome::Ok {
                value: crate::fixtures::screen_45(),
            },
        );
        assert!(!backup_ready(&shared.backup_check));
        assert!(backup_block_note(&shared.backup_check).is_empty());
        backup_pick_server(&mut shared);
        assert!(shared.backup_check.picker_open);
        backup_server_picked(&mut shared, "Хельсинки");
        assert!(!shared.backup_check.picker_open);
        assert_eq!(
            backup_missing_caption(&shared.backup_check),
            "Заменён: Хельсинки"
        );
        assert!(backup_ready(&shared.backup_check));
        assert!(backup_block_note(&shared.backup_check).is_empty());
    }

    /// «Восстановить»: один Call с operation_id и expected_config_rev;
    /// повторный клик не дублирует (ТЗ R45).
    #[test]
    fn backup_restore_one_call_no_duplicate() {
        let mut shared = crate::pipe::Shared::new();
        shared.snapshot = Some(serde_json::json!({"config_rev": 12}));
        backup_open(&mut shared);
        backup_analyze_result(
            &mut shared,
            &ipc_bridge::protocol::QueryOutcome::Ok {
                value: crate::fixtures::screen_45(),
            },
        );
        backup_server_picked(&mut shared, "Варшава");
        backup_restore(&mut shared);
        assert_eq!(shared.queue.len(), 2); // analyze + restore
        assert!(matches!(
            shared.queue[1],
            crate::pipe::QueuedIntent::TransferRestore {
                expected_config_rev: 12,
                ..
            }
        ));
        assert!(shared.backup_check.submitting);
        backup_restore(&mut shared);
        assert_eq!(shared.queue.len(), 2, "повторный клик не дублирует");
        let wire = crate::pipe::transfer_restore_wire("op-import", 12, "op-9".to_string());
        let value = serde_json::to_value(&wire).unwrap();
        assert_eq!(value["method"], "transfer.restore");
        assert_eq!(value["operation_id"], "op-9");
        assert_eq!(value["expected_config_rev"], 12);
        assert_eq!(value["params"]["import_id"], "op-import");
    }

    /// Без замены сервера восстановление недоступно: команда не шлётся
    /// (ТЗ R45).
    #[test]
    fn backup_restore_blocked_without_replacement() {
        let mut shared = crate::pipe::Shared::new();
        backup_open(&mut shared);
        backup_analyze_result(
            &mut shared,
            &ipc_bridge::protocol::QueryOutcome::Ok {
                value: crate::fixtures::screen_45(),
            },
        );
        backup_restore(&mut shared);
        assert!(
            shared
                .queue
                .iter()
                .all(|intent| matches!(intent, crate::pipe::QueuedIntent::TransferAnalyze { .. }))
        );
        assert!(!shared.backup_check.submitting);
    }

    /// StaleRevision: баннер «Профиль изменён в другом окне», без повторной
    /// отправки (ТЗ R45).
    #[test]
    fn backup_ack_stale_banner_no_resend() {
        let mut shared = crate::pipe::Shared::new();
        backup_open(&mut shared);
        shared.backup_check.submitting = true;
        backup_ack(
            &mut shared,
            &Outcome::StaleRevision {
                config_rev: Some(13),
            },
        );
        assert!(shared.backup_check.open);
        assert!(!shared.backup_check.submitting);
        assert_eq!(shared.backup_check.banner, BACKUP_STALE_BANNER);
        assert!(
            shared.queue.is_empty()
                || shared.queue.iter().all(|intent| matches!(
                    intent,
                    crate::pipe::QueuedIntent::TransferAnalyze { .. }
                ))
        );
    }

    /// Applied: диалог закрыт, тост и перечитывание состояния (ТЗ R45).
    #[test]
    fn backup_ack_applied_closes_with_toast_and_reread() {
        let mut shared = crate::pipe::Shared::new();
        backup_open(&mut shared);
        backup_ack(&mut shared, &Outcome::Applied { value: Value::Null });
        assert!(!shared.backup_check.open);
        assert_eq!(shared.toast, BACKUP_DONE_TOAST);
        assert!(shared.queue.iter().any(
            |intent| matches!(intent, crate::pipe::QueuedIntent::Query(m) if m == "state.get")
        ));
    }

    /// «Отмена»/Esc: закрыть без отправки (ТЗ R45).
    #[test]
    fn backup_cancel_sends_nothing() {
        let mut shared = crate::pipe::Shared::new();
        backup_open(&mut shared);
        backup_cancel(&mut shared);
        assert!(!shared.backup_check.open);
        assert_eq!(shared.queue.len(), 1, "только analyze из открытия");
    }

    /// «Проверить заново»: повторное чтение в очереди, цифры обновятся
    /// ответом; в полёте — бездействие (ТЗ R45).
    #[test]
    fn backup_recheck_queues_analyze() {
        let mut shared = crate::pipe::Shared::new();
        backup_open(&mut shared);
        backup_analyze_result(
            &mut shared,
            &ipc_bridge::protocol::QueryOutcome::Ok {
                value: crate::fixtures::screen_45(),
            },
        );
        backup_recheck(&mut shared);
        assert!(shared.backup_check.analyzing);
        assert_eq!(shared.queue.len(), 2);
        assert!(matches!(
            shared.queue[1],
            crate::pipe::QueuedIntent::TransferAnalyze { .. }
        ));
        backup_recheck(&mut shared);
        assert_eq!(shared.queue.len(), 2, "в полёте — бездействие");
    }

    /// Список серверов-замен: фикстура 45; кэш `connection.nodes` с узлами —
    /// имена узлов (ТЗ R45).
    #[test]
    fn backup_servers_fixture_and_cache() {
        let shared = crate::pipe::Shared::new();
        assert_eq!(backup_servers(&shared), BACKUP_SERVERS.map(String::from));
        let mut shared = crate::pipe::Shared::new();
        shared.data.set(
            "connection.nodes",
            Ok(serde_json::json!({"nodes": [{"name": "Франкфурт-2"}]})),
        );
        assert_eq!(backup_servers(&shared), vec!["Франкфурт-2".to_string()]);
    }

    /// Фикстура 46: стадия 3 из 5, «Создание резервной копии», 45% и
    /// подпись эталона (ТЗ R46).
    #[test]
    fn update_fixture_stage_caption_and_percent() {
        let progress = update_progress_fixture();
        assert_eq!(progress.stage_index, 3);
        assert_eq!(progress.stage_total, Some(5));
        assert_eq!(progress.percent, Some(45));
        assert_eq!(progress.stage_title, UPDATE_STAGES[2]);
        assert_eq!(
            progress.headline,
            "Пакет проверен. Сохраняем предыдущую версию."
        );
        assert_eq!(progress.session_note, UPDATE_SESSION_NOTE);
    }

    /// Неизвестное общее число этапов (P8/A2): ни «N из M», ни процента —
    /// только название стадии; бегущая полоса включается отдельно.
    #[test]
    fn update_unknown_total_hides_counter_and_percent() {
        let progress = update_progress_from(&serde_json::json!({"stage": 2}));
        assert_eq!(progress.stage_total, None);
        assert_eq!(progress.percent, None);
        assert_eq!(progress.stage_title, UPDATE_STAGES[1]);
        // Баннер при неизвестном объёме — название стадии, без «этап N».
        let dialog = UpdateDialog {
            open: false,
            active: true,
            collapsed: true,
            progress,
            error: None,
        };
        assert_eq!(update_banner(&dialog), "Обновление ядра идёт: Подготовка");
    }

    /// Ответ ядра меняет стадию и процент (ТЗ R46).
    #[test]
    fn update_status_advances_stage() {
        let mut shared = crate::pipe::Shared::new();
        update_open(&mut shared);
        update_status_result(
            &mut shared,
            &ipc_bridge::protocol::QueryOutcome::Ok {
                value: serde_json::json!({"state": "running", "stage": 4, "stage_total": 5, "percent": 70}),
            },
        );
        assert!(shared.update.active);
        assert_eq!(shared.update.progress.stage_index, 4);
        assert_eq!(shared.update.progress.percent, Some(70));
        assert_eq!(shared.update.progress.stage_title, UPDATE_STAGES[3]);
    }

    /// `done`: модалка закрыта, тост «Ядро обновлено», перечитывание
    /// версии ядра в фоне (ТЗ R46).
    #[test]
    fn update_done_closes_with_toast_and_version_reread() {
        let mut shared = crate::pipe::Shared::new();
        update_open(&mut shared);
        update_status_result(
            &mut shared,
            &ipc_bridge::protocol::QueryOutcome::Ok {
                value: serde_json::json!({"state": "done"}),
            },
        );
        assert!(!shared.update.open);
        assert!(!shared.update.active);
        assert_eq!(shared.toast, UPDATE_DONE_TOAST);
        assert!(shared.queue.iter().any(
            |intent| matches!(intent, crate::pipe::QueuedIntent::Query(m) if m == "core.hello")
        ));
    }

    /// Ошибка ядра: состояние ошибки с текстом, «Свернуть» недоступна
    /// (ТЗ R46).
    #[test]
    fn update_error_state_blocks_collapse() {
        let mut shared = crate::pipe::Shared::new();
        update_open(&mut shared);
        update_status_result(
            &mut shared,
            &ipc_bridge::protocol::QueryOutcome::Ok {
                value: serde_json::json!({"state": "failed", "error": "Пакет не прошёл проверку"}),
            },
        );
        assert!(!shared.update.active);
        assert_eq!(
            shared.update.error.as_deref(),
            Some("Пакет не прошёл проверку")
        );
        assert!(shared.update.open);
        update_collapse(&mut shared);
        assert!(shared.update.open, "во время ошибки «Свернуть» недоступна");
    }

    /// «Свернуть» не шлёт отмену: окно скрыто, операция активна, в очереди
    /// только чтение статуса из открытия (ТЗ R46).
    #[test]
    fn update_collapse_sends_no_cancel() {
        let mut shared = crate::pipe::Shared::new();
        update_open(&mut shared);
        update_collapse(&mut shared);
        assert!(!shared.update.open);
        assert!(shared.update.collapsed);
        assert!(shared.update.active);
        assert!(shared.queue.is_empty(), "отмены и команд нет");
        assert_eq!(
            update_banner(&shared.update),
            "Обновление ядра идёт: этап 3 из 5"
        );
        update_show(&mut shared);
        assert!(shared.update.open);
        assert!(!shared.update.collapsed);
        assert!(update_banner(&shared.update).is_empty());
    }

    /// Сбой связи: подпись «Нет связи с ядром. Ожидаем ответ…», ход не
    /// меняется (заморозка); успешный ответ снимает заморозку (ТЗ R46).
    #[test]
    fn update_lost_link_freezes_progress() {
        let mut shared = crate::pipe::Shared::new();
        update_open(&mut shared);
        update_status_result(
            &mut shared,
            &ipc_bridge::protocol::QueryOutcome::Failed {
                kind: "timeout".to_string(),
                message: "timeout".to_string(),
            },
        );
        assert!(shared.update_lost);
        assert_eq!(shared.update.progress.stage_index, 3);
        update_status_result(
            &mut shared,
            &ipc_bridge::protocol::QueryOutcome::Ok {
                value: serde_json::json!({"state": "running", "stage": 3, "stage_total": 5, "percent": 45}),
            },
        );
        assert!(!shared.update_lost);
    }

    /// «Повторить» после ошибки запускает операцию заново; «Закрыть»
    /// скрывает окно ошибки (ТЗ R46).
    #[test]
    fn update_retry_and_close_error() {
        let mut shared = crate::pipe::Shared::new();
        update_open(&mut shared);
        update_status_result(
            &mut shared,
            &ipc_bridge::protocol::QueryOutcome::Ok {
                value: serde_json::json!({"state": "failed"}),
            },
        );
        assert!(shared.update.error.is_some());
        update_retry(&mut shared);
        assert!(shared.update.error.is_none());
        assert!(shared.update.active && shared.update.open);
        update_close_error(&mut shared);
        assert!(!shared.update.open && !shared.update.active);
    }

    /// Нормализация домена 47: схема/путь/порт/www и пробелы срезаны,
    /// регистр нижний; пустой ввод — пустая строка (ТЗ R47).
    #[test]
    fn add_site_normalize_strips_scheme_port_www() {
        assert_eq!(
            add_site_normalize("https://WWW.Portal.Example.org/path:443"),
            "portal.example.org"
        );
        assert_eq!(add_site_normalize("  Example.ORG "), "example.org");
        assert_eq!(
            add_site_normalize("www.shop.example.org"),
            "shop.example.org"
        );
        assert_eq!(add_site_normalize(""), "");
    }

    /// Название: пустое после trim и длиннее [`ADD_SITE_NAME_MAX`] —
    /// ошибка; ровно лимит — без ошибки (ТЗ R47).
    #[test]
    fn add_site_name_error_empty_and_long() {
        let dialog = AddSiteDialog {
            name: "   ".to_string(),
            ..Default::default()
        };
        assert_eq!(
            add_site_name_error(&dialog),
            Some(ADD_SITE_NAME_ERROR.to_string())
        );
        let dialog = AddSiteDialog {
            name: "п".repeat(ADD_SITE_NAME_MAX + 1),
            ..Default::default()
        };
        assert!(add_site_name_error(&dialog).is_some());
        let dialog = AddSiteDialog {
            name: "п".repeat(ADD_SITE_NAME_MAX),
            ..Default::default()
        };
        assert!(add_site_name_error(&dialog).is_none());
    }

    /// Домен: кириллица и отсутствие точки — ошибка; punycode и метка+точка
    /// — проходят (ТЗ R47).
    #[test]
    fn add_site_domain_error_cyrillic_and_no_dot() {
        let dialog = AddSiteDialog {
            domain: "ПОРТАЛ.ОРГ".to_string(),
            ..Default::default()
        };
        assert_eq!(
            add_site_domain_error(&dialog),
            Some(ADD_SITE_DOMAIN_ERROR.to_string())
        );
        let dialog = AddSiteDialog {
            domain: "example".to_string(),
            ..Default::default()
        };
        assert!(add_site_domain_error(&dialog).is_some());
        let dialog = AddSiteDialog {
            domain: "portal.xn--p1ai".to_string(),
            ..Default::default()
        };
        assert!(add_site_domain_error(&dialog).is_none());
    }

    /// Конфликт: домен уже в правилах экрана 05 с другим способом —
    /// название и способ существующего; тот же способ — не конфликт
    /// (эталон 47.png); поддомен тоже считается (ТЗ R47).
    #[test]
    fn add_site_conflict_other_method_only() {
        let rows = screen_05_rows();
        assert!(add_site_conflict(&rows, "portal.example.org", 3).is_none());
        assert_eq!(
            add_site_conflict(&rows, "portal.example.org", 1),
            Some(("Рабочий портал".to_string(), "Только VPN".to_string()))
        );
        assert!(add_site_conflict(&rows, "shop.portal.example.org", 1).is_some());
        assert!(add_site_conflict(&rows, "youtube.com", 1).is_none());
    }

    /// Открытие: значения эталона 47.png и «Проверить правило» доступно
    /// (тот же способ — конфликта нет) (ТЗ R47).
    #[test]
    fn add_site_open_prefills_reference() {
        let mut dialog = AddSiteDialog::default();
        add_site_open(&mut dialog);
        assert!(dialog.open);
        assert_eq!(dialog.name, "Рабочий портал");
        assert_eq!(dialog.domain, "portal.example.org");
        assert_eq!(dialog.path, 3);
        assert!(dialog.pin);
        assert!(!dialog.preview);
        assert!(add_site_can_check(&dialog, &screen_05_rows()));
    }

    /// «Применить»: один `AddSiteRule` в очереди; повторный клик в полёте
    /// не дублирует (ТЗ R47).
    #[test]
    fn add_site_submit_single_intent_no_duplicate() {
        let mut shared = crate::pipe::Shared::new();
        add_site_open(&mut shared.add_site);
        shared.add_site.preview = true;
        let patch = add_site_patch(&shared.add_site, "povsednevny");
        add_site_submit(&mut shared, patch.clone());
        add_site_submit(&mut shared, patch);
        assert!(shared.add_site.submitting);
        assert_eq!(shared.queue.len(), 1);
        assert!(matches!(
            shared.queue.front(),
            Some(crate::pipe::QueuedIntent::AddSiteRule { .. })
        ));
    }

    /// Applied: модалка закрыта, тост «Правило добавлено», строка
    /// «Рабочий портал» выделена в списке экрана 05 (ТЗ R47).
    #[test]
    fn add_site_ack_applied_closes_and_selects() {
        let mut shared = crate::pipe::Shared::new();
        add_site_open(&mut shared.add_site);
        shared.add_site.preview = true;
        add_site_ack(&mut shared, &Outcome::Applied { value: Value::Null });
        assert!(!shared.add_site.open);
        assert_eq!(shared.toast, ADD_SITE_DONE_TOAST);
        assert_eq!(shared.screen05_selected, SCREEN05_DEFAULT_SELECTED);
    }

    /// StaleRevision: баннер, без слепого повтора, перечитывание настроек
    /// и состояния (ТЗ R47).
    #[test]
    fn add_site_ack_stale_banner_no_retry() {
        let mut shared = crate::pipe::Shared::new();
        add_site_open(&mut shared.add_site);
        shared.add_site.preview = true;
        shared.add_site.submitting = true;
        add_site_ack(&mut shared, &Outcome::StaleRevision { config_rev: None });
        assert!(!shared.add_site.submitting);
        assert_eq!(shared.add_site.banner, ADD_SITE_STALE_BANNER);
        assert!(shared.queue.iter().any(
            |intent| matches!(intent, crate::pipe::QueuedIntent::Query(m) if m == "settings.get")
        ));
        assert!(shared.queue.iter().any(
            |intent| matches!(intent, crate::pipe::QueuedIntent::Query(m) if m == "state.get")
        ));
        assert!(
            !shared
                .queue
                .iter()
                .any(|intent| matches!(intent, crate::pipe::QueuedIntent::AddSiteRule { .. }))
        );
    }

    /// «Отмена» не шлёт команду и сбрасывает форму; Esc в предпросмотре —
    /// назад к форме (ТЗ R47).
    #[test]
    fn add_site_cancel_sends_nothing() {
        let mut shared = crate::pipe::Shared::new();
        add_site_open(&mut shared.add_site);
        shared.add_site.preview = true;
        add_site_preview_back(&mut shared.add_site);
        assert!(shared.add_site.open && !shared.add_site.preview);
        add_site_cancel(&mut shared.add_site);
        assert!(!shared.add_site.open);
        assert_eq!(shared.add_site, AddSiteDialog::default());
        assert!(shared.queue.is_empty());
    }

    /// Строки предпросмотра: «Сейчас» — домен автоматически, «После» —
    /// название и способ (ТЗ R47).
    #[test]
    fn add_site_preview_lines_text() {
        let mut dialog = AddSiteDialog::default();
        add_site_open(&mut dialog);
        let (now, after) = add_site_preview_lines(&dialog);
        assert_eq!(now, "portal.example.org → автоматически");
        assert_eq!(after, "Рабочий портал → Только VPN");
    }

    // ---- Экран 48 «Уведомления» (ТЗ R48) ----

    fn notif_dir() -> std::path::PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "bypasstray-notifications-{}-{:?}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap_or_default()
                .as_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    /// Дефолт — эталон 48.png: вкл, вкл, выкл, вкл; совпадает с фикстурой.
    #[test]
    fn notifications_defaults_match_fixture() {
        let default = NotificationsSettings::default();
        assert_eq!(default, notifications_fixture(), "дефолт = эталон 48.png");
        assert!(default.on_disconnect && default.need_decision && default.during_stream);
        assert!(!default.success_checks);
    }

    /// Сохранение → перечитывание: load отдаёт записанные значения.
    #[test]
    fn notifications_save_then_load() {
        let dir = notif_dir();
        let path = dir.join("ui-settings.json");
        let settings = NotificationsSettings {
            on_disconnect: false,
            need_decision: true,
            success_checks: true,
            during_stream: false,
        };
        notifications_save_atomic(&path, &settings).unwrap();
        assert_eq!(notifications_load(&path), settings);
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// Повреждённый файл, чужие ключи и отсутствие файла — дефолт.
    #[test]
    fn notifications_corrupt_file_defaults() {
        let dir = notif_dir();
        let path = dir.join("ui-settings.json");
        std::fs::write(&path, "{ не json").unwrap();
        assert_eq!(notifications_load(&path), NotificationsSettings::default());
        std::fs::write(&path, r#"{"notifications": "не объект"}"#).unwrap();
        assert_eq!(notifications_load(&path), NotificationsSettings::default());
        std::fs::write(&path, r#"{"other": 1}"#).unwrap();
        assert_eq!(notifications_load(&path), NotificationsSettings::default());
        assert_eq!(
            notifications_load(&dir.join("absent.json")),
            NotificationsSettings::default()
        );
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// Флаг изменений: тумблер → изменения есть; возврат → нет; «Сохранить»
    /// фиксирует сохранённую копию и закрывает окно.
    #[test]
    fn notifications_dirty_and_save_button() {
        let mut dialog = NotificationsDialog::default();
        notifications_open_with(&mut dialog, NotificationsSettings::default());
        assert!(!dialog.dirty);
        notifications_toggle(&mut dialog, NotificationField::SuccessChecks);
        assert!(dialog.dirty);
        notifications_toggle(&mut dialog, NotificationField::SuccessChecks);
        assert!(!dialog.dirty);
        let dir = notif_dir();
        let path = dir.join("ui-settings.json");
        notifications_toggle(&mut dialog, NotificationField::OnDisconnect);
        notifications_save(&mut dialog, &path).unwrap();
        assert!(!dialog.open && !dialog.dirty);
        assert_eq!(dialog.saved, dialog.form);
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// «Отмена» без сохранения: файл не пишется; повторное открытие —
    /// дефолтные значения.
    #[test]
    fn notifications_cancel_discards() {
        let dir = notif_dir();
        let path = dir.join("ui-settings.json");
        let mut dialog = NotificationsDialog::default();
        notifications_open_with(&mut dialog, NotificationsSettings::default());
        notifications_toggle(&mut dialog, NotificationField::NeedDecision);
        notifications_cancel(&mut dialog);
        assert!(!dialog.open);
        assert!(!path.exists());
        notifications_open(&mut dialog, &path);
        assert_eq!(
            dialog.form,
            NotificationsForm::from(&NotificationsSettings::default())
        );
        assert!(!dialog.dirty);
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// Повторное открытие показывает сохранённые значения (переживает
    /// перезапуск UI).
    #[test]
    fn notifications_reopen_shows_saved() {
        let dir = notif_dir();
        let path = dir.join("ui-settings.json");
        let mut dialog = NotificationsDialog::default();
        notifications_open_with(&mut dialog, NotificationsSettings::default());
        notifications_toggle(&mut dialog, NotificationField::DuringStream);
        notifications_save(&mut dialog, &path).unwrap();
        let mut reopened = NotificationsDialog::default();
        notifications_open(&mut reopened, &path);
        assert_eq!(reopened.form, reopened.saved);
        assert!(!reopened.form.during_stream);
        assert!(reopened.form.on_disconnect);
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// Zero network: открытие/тумблер/сохранение не кладут намерений —
    /// ключей notifications.* в registry.json нет, ядру ничего не шлётся.
    #[test]
    fn notifications_is_zero_network() {
        let dir = notif_dir();
        let path = dir.join("ui-settings.json");
        let mut shared = crate::pipe::Shared::new();
        notifications_open(&mut shared.notifications, &path);
        notifications_toggle(&mut shared.notifications, NotificationField::SuccessChecks);
        notifications_save_flow(&mut shared, &path);
        assert_eq!(shared.toast, NOTIFICATIONS_DONE_TOAST);
        assert!(shared.queue.is_empty(), "экран 48 не шлёт намерений");
        assert!(shared.pending.is_empty());
        let _ = std::fs::remove_dir_all(&dir);
    }

    /// Атомарность: остатка `.tmp` рядом с файлом нет.
    #[test]
    fn notifications_atomic_save_leaves_no_tmp() {
        let dir = notif_dir();
        let path = dir.join("ui-settings.json");
        notifications_save_atomic(&path, &NotificationsSettings::default()).unwrap();
        let leftovers: Vec<std::path::PathBuf> = std::fs::read_dir(&dir)
            .unwrap()
            .filter_map(|entry| entry.ok().map(|entry| entry.path()))
            .filter(|entry| entry.extension().is_some_and(|ext| ext == "tmp"))
            .collect();
        assert!(leftovers.is_empty(), "{leftovers:?}");
        assert!(path.exists());
        let _ = std::fs::remove_dir_all(&dir);
    }

    // ---- Экран 32 «Добавить сервер» (ТЗ R49) ----

    /// Валидация «Ссылка или подписка»: схемы [`SCREEN32_LINK_SCHEMES`]
    /// проходят, http — нет, пусто — «Укажите ссылку или подписку».
    #[test]
    fn screen32_link_source_validation() {
        let mut data = Screen32Data {
            source: SCREEN32_SOURCES[0].to_string(),
            ..Default::default()
        };
        for scheme in SCREEN32_LINK_SCHEMES {
            data.address = format!("{scheme}example.net:443");
            assert_eq!(screen32_address_error(&data), None, "{scheme}");
        }
        data.address = "http://example.net:443".to_string();
        assert_eq!(
            screen32_address_error(&data).as_deref(),
            Some(SCREEN32_LINK_UNSUPPORTED)
        );
        data.address = "   ".to_string();
        assert_eq!(
            screen32_address_error(&data).as_deref(),
            Some(SCREEN32_ADDRESS_EMPTY)
        );
    }

    /// Валидация «Подписка»: только https://; vless — ошибка про https://.
    #[test]
    fn screen32_subscription_source_validation() {
        let mut data = Screen32Data {
            source: SCREEN32_SOURCES[1].to_string(),
            address: "https://example.net/subscribe".to_string(),
            ..Default::default()
        };
        assert_eq!(screen32_address_error(&data), None);
        data.address = "vless://example.net:443".to_string();
        assert_eq!(
            screen32_address_error(&data).as_deref(),
            Some(SCREEN32_SUBSCRIPTION_HTTPS)
        );
        data.address = String::new();
        assert_eq!(
            screen32_address_error(&data).as_deref(),
            Some(SCREEN32_ADDRESS_EMPTY)
        );
    }

    /// «Файл конфигурации»: проверка схемы не предусмотрена — любой
    /// непустой адрес проходит, пустой — ошибка.
    #[test]
    fn screen32_file_source_no_scheme_check() {
        let mut data = Screen32Data {
            source: SCREEN32_SOURCES[2].to_string(),
            address: "server.conf".to_string(),
            ..Default::default()
        };
        assert_eq!(screen32_address_error(&data), None);
        data.address = String::new();
        assert_eq!(
            screen32_address_error(&data).as_deref(),
            Some(SCREEN32_ADDRESS_EMPTY)
        );
    }

    /// Смена источника сбрасывает ошибку и предпросмотр; правка адреса —
    /// тоже (вызов «Проверить» ошибки кладёт под поле сам).
    #[test]
    fn screen32_source_change_resets_error() {
        let mut data = Screen32Data::default();
        screen32_open(&mut data);
        data.address = "ftp://example.net".to_string();
        data.error = screen32_check_request(&data).unwrap_err();
        assert!(!data.error.is_empty());
        screen32_set_source(&mut data, SCREEN32_SOURCES[1]);
        assert!(data.error.is_empty());
        assert!(!data.list_open);
        // Новый источник валидируется так же: ftp — не https.
        assert!(screen32_check_request(&data).is_err());
        screen32_set_address(&mut data, "ftp://example.net/x");
        assert!(data.error.is_empty() && data.focus == 1);
    }

    /// Открытие/закрытие: сброс формы.
    #[test]
    fn screen32_open_close() {
        let mut data = Screen32Data::default();
        screen32_open(&mut data);
        assert!(data.open);
        assert_eq!(data.source, SCREEN32_SOURCES[0]);
        screen32_toggle_list(&mut data);
        assert!(data.list_open);
        screen32_close(&mut data);
        assert_eq!(data, Screen32Data::default());
    }

    /// Открытие не ставит демо-данных: поля пустые, предпросмотра нет.
    #[test]
    fn screen32_open_no_demo_data() {
        let mut data = Screen32Data::default();
        screen32_open(&mut data);
        assert!(data.open);
        assert_eq!(data.source, SCREEN32_SOURCES[0]);
        assert!(data.address.is_empty());
        assert!(data.name.is_empty());
        assert!(data.error.is_empty());
        assert_eq!(data.focus, 0);
        assert!(data.preview.is_none());
        assert!(data.preview_input.is_empty());
        assert!(!data.checking && !data.committing);
    }

    /// `check_request`: валидный адрес — Ok (без краёвых пробелов);
    /// пустой и неподдерживаемый — Err с текстом валидации.
    #[test]
    fn screen32_check_request_valid_and_invalid() {
        let mut data = Screen32Data::default();
        screen32_open(&mut data);
        assert_eq!(
            screen32_check_request(&data).unwrap_err(),
            SCREEN32_ADDRESS_EMPTY
        );
        data.address = "  vless://example.net:443  ".to_string();
        assert_eq!(
            screen32_check_request(&data).unwrap(),
            "vless://example.net:443"
        );
        data.address = "ftp://example.net".to_string();
        assert_eq!(
            screen32_check_request(&data).unwrap_err(),
            SCREEN32_LINK_UNSUPPORTED
        );
    }

    /// «Подписка» (ТЗ §3.3): валидный https-адрес — Ok (ядро само
    /// распознаёт подписку); не-https — Err про https://.
    #[test]
    fn screen32_check_request_accepts_subscription() {
        let mut data = Screen32Data::default();
        screen32_open(&mut data);
        screen32_set_source(&mut data, SCREEN32_SOURCES[1]);
        data.address = "https://example.net/subscribe".to_string();
        assert!(screen32_address_error(&data).is_none());
        assert_eq!(
            screen32_check_request(&data).unwrap(),
            "https://example.net/subscribe"
        );
        data.address = "http://example.net/subscribe".to_string();
        assert_eq!(
            screen32_check_request(&data).unwrap_err(),
            SCREEN32_SUBSCRIPTION_HTTPS
        );
    }

    /// Сводка предпросмотра для источника-подписки — с префиксом
    /// «Подписка: » (ТЗ §3.3): «Подписка» и «Ссылка или подписка» с
    /// http(s)-адресом; обычные ссылки — без префикса.
    #[test]
    fn screen32_preview_note_subscription_prefix() {
        let ok_preview = || ImportPreviewView {
            ok: true,
            added: 1,
            digest: "d".to_string(),
            ..Default::default()
        };
        // «Подписка» — префикс есть.
        let mut data = Screen32Data::default();
        screen32_open(&mut data);
        screen32_set_source(&mut data, SCREEN32_SOURCES[1]);
        data.address = "https://example.net/subscribe".to_string();
        data.preview = Some(ok_preview());
        data.preview_input = data.address.clone();
        assert!(screen32_preview_note(&data).starts_with(SCREEN32_SUBSCRIPTION_NOTE_PREFIX));
        assert!(screen32_preview_note(&data).contains("Новых: 1"));
        // «Ссылка или подписка» с https:// — префикс есть.
        screen32_set_source(&mut data, SCREEN32_SOURCES[0]);
        data.address = "https://example.net/subscribe".to_string();
        data.preview_input = data.address.clone();
        data.preview = Some(ok_preview());
        assert!(screen32_preview_note(&data).starts_with(SCREEN32_SUBSCRIPTION_NOTE_PREFIX));
        // «Ссылка или подписка» с vless:// — без префикса.
        screen32_set_source(&mut data, SCREEN32_SOURCES[0]);
        data.address = "vless://example.net:443".to_string();
        data.preview_input = data.address.clone();
        data.preview = Some(ok_preview());
        assert!(!screen32_preview_note(&data).starts_with(SCREEN32_SUBSCRIPTION_NOTE_PREFIX));
        // Ошибка ядра при источнике-подписке — тоже с префиксом.
        screen32_set_source(&mut data, SCREEN32_SOURCES[1]);
        data.preview = Some(ImportPreviewView {
            ok: false,
            error: Some("нет связи".to_string()),
            ..Default::default()
        });
        data.preview_input = "https://example.net/subscribe".to_string();
        assert_eq!(screen32_preview_note(&data), "Подписка: нет связи");
    }

    /// Хост из адреса (ТЗ §3.3): после «://» до «/», «:», «?» (схема не
    /// проверяется — выбор схемы делает валидация адреса); без «://» или
    /// пустой хост — None.
    #[test]
    fn subscription_host_parses_after_scheme() {
        assert_eq!(
            subscription_host("https://example.net/subscribe").as_deref(),
            Some("example.net")
        );
        assert_eq!(
            subscription_host("https://example.net:443/path").as_deref(),
            Some("example.net")
        );
        assert_eq!(
            subscription_host("http://example.net?a=b").as_deref(),
            Some("example.net")
        );
        assert_eq!(
            subscription_host("vless://example.net:443").as_deref(),
            Some("example.net")
        );
        assert_eq!(subscription_host("example.net").as_deref(), None);
        assert_eq!(subscription_host("https:///path").as_deref(), None);
    }

    /// Запись `subscriptions.list` по хосту (ТЗ §3.3): максимум
    /// `added_at`; нет совпадений — None.
    #[test]
    fn subscription_pick_by_host_max_added_at() {
        let reply = json!({
            "subscriptions": [
                {"id": "old", "host": "example.net", "added_at": 100},
                {"id": "new", "host": "example.net", "added_at": 200},
                {"id": "other", "host": "other.net", "added_at": 300},
            ]
        });
        assert_eq!(
            subscription_pick_by_host(&reply, "example.net").as_deref(),
            Some("new")
        );
        assert_eq!(subscription_pick_by_host(&reply, "none.net"), None);
        assert_eq!(subscription_pick_by_host(&json!({}), "example.net"), None);
    }

    /// Шаг переименования (ТЗ §3.3): запись найдена и имя непустое —
    /// Some(id); имя пустое или записи нет — None (диалог закрыть).
    #[test]
    fn screen32_rename_step_rules() {
        let reply = json!({
            "subscriptions": [{"id": "sub-1", "host": "example.net", "added_at": 1}]
        });
        let rename = SubscriptionRename {
            host: "example.net".to_string(),
            name: "Имя".to_string(),
        };
        assert_eq!(
            screen32_rename_step(Some(&reply), &rename).as_deref(),
            Some("sub-1")
        );
        let empty_name = SubscriptionRename {
            host: "example.net".to_string(),
            name: String::new(),
        };
        assert_eq!(screen32_rename_step(Some(&reply), &empty_name), None);
        assert_eq!(screen32_rename_step(None, &rename), None);
    }

    /// «Добавить» для подписки ставит rename (хост из адреса, имя из
    /// поля); не подписка — None; смена источника/адреса сбрасывает
    /// rename (ТЗ §3.3).
    #[test]
    fn screen32_rename_request_source_and_reset() {
        let mut data = Screen32Data::default();
        screen32_open(&mut data);
        screen32_set_source(&mut data, SCREEN32_SOURCES[1]);
        data.address = "https://example.net/subscribe".to_string();
        data.preview_input = data.address.clone();
        data.name = "  Моя подписка ".to_string();
        assert_eq!(
            screen32_rename_request(&data),
            Some(SubscriptionRename {
                host: "example.net".to_string(),
                name: "Моя подписка".to_string(),
            })
        );
        // Пустое имя — rename есть (цепочка закроет диалог без patch).
        data.name = String::new();
        assert_eq!(
            screen32_rename_request(&data),
            Some(SubscriptionRename {
                host: "example.net".to_string(),
                name: String::new(),
            })
        );
        // Не подписка — None.
        screen32_set_source(&mut data, SCREEN32_SOURCES[0]);
        data.address = "vless://example.net:443".to_string();
        data.preview_input = data.address.clone();
        assert_eq!(screen32_rename_request(&data), None);
        // Смена источника/адреса сбрасывает rename.
        screen32_set_source(&mut data, SCREEN32_SOURCES[1]);
        data.address = "https://example.net/subscribe".to_string();
        data.preview_input = data.address.clone();
        data.rename = Some(SubscriptionRename {
            host: "example.net".to_string(),
            name: "x".to_string(),
        });
        screen32_set_source(&mut data, SCREEN32_SOURCES[2]);
        assert!(data.rename.is_none());
        screen32_set_address(&mut data, "https://example.net/subscribe");
        data.rename = Some(SubscriptionRename {
            host: "example.net".to_string(),
            name: "x".to_string(),
        });
        screen32_set_address(&mut data, "https://example.org/subscribe");
        assert!(data.rename.is_none());
    }

    /// `sync` снимает ответ Ok: предпросмотр разобран, проверка снята,
    /// сводка содержит счётчики; `preview_input` — адрес без пробелов.
    #[test]
    fn screen32_sync_takes_ok_reply() {
        let mut data = Screen32Data::default();
        screen32_open(&mut data);
        data.address = "  vless://example.net:443  ".to_string();
        screen32_begin_check(&mut data);
        assert!(data.checking && data.preview.is_none());
        let reply = serde_json::json!({
            "entries": [{"id": "e1", "name": "Сервер", "protocol": "vless", "action": "add"}],
            "added": 1,
            "unchanged": 0,
            "conflict": 0,
            "invalid": 0,
            "digest": "abc123",
        });
        let mut cache = UiData::default();
        cache.set("connection.import.preview", Ok(reply));
        screen32_sync(&mut data, &cache);
        assert!(!data.checking);
        let view = data.preview.as_ref().unwrap();
        assert!(view.ok);
        assert!(screen32_preview_note(&data).contains("Новых: 1"));
        assert_eq!(data.preview_input, "vless://example.net:443");
    }

    /// `sync` снимает ответ Err: `preview.ok=false`, сводка — текст
    /// ошибки ядра.
    #[test]
    fn screen32_sync_takes_err_reply() {
        let mut data = Screen32Data::default();
        screen32_open(&mut data);
        data.address = "vless://example.net:443".to_string();
        screen32_begin_check(&mut data);
        let mut cache = UiData::default();
        cache.set("connection.import.preview", Err("нет связи".to_string()));
        screen32_sync(&mut data, &cache);
        assert!(!data.checking);
        assert!(!data.preview.as_ref().unwrap().ok);
        assert_eq!(screen32_preview_note(&data), "нет связи");
    }

    /// Без `checking` `sync` не трогает состояние (ответ — на другой
    /// запрос или устаревший).
    #[test]
    fn screen32_sync_ignored_when_not_checking() {
        let mut data = Screen32Data::default();
        screen32_open(&mut data);
        let mut cache = UiData::default();
        cache.set(
            "connection.import.preview",
            Ok(serde_json::json!({"entries": []})),
        );
        screen32_sync(&mut data, &cache);
        assert!(data.preview.is_none());
        assert!(!data.checking);
    }

    /// `commit_request`: только при разрешающем предпросмотре и не в
    /// полёте; пустой digest — None; успешный commit сбрасывает всё,
    /// ошибка — только флаг полёта.
    #[test]
    fn screen32_commit_request_requires_enabled_and_not_committing() {
        let mut data = Screen32Data::default();
        screen32_open(&mut data);
        assert!(screen32_commit_request(&data).is_none());
        let view = |added: u32, digest: &str| ImportPreviewView {
            ok: true,
            added,
            digest: digest.to_string(),
            ..Default::default()
        };
        // Нечего добавлять — «Добавить» недоступна.
        data.preview = Some(view(0, "d"));
        data.preview_input = "input".to_string();
        assert!(screen32_commit_request(&data).is_none());
        // Разрешено — (input, digest).
        data.preview = Some(view(1, "d"));
        assert_eq!(
            screen32_commit_request(&data),
            Some(("input".to_string(), "d".to_string()))
        );
        // Пустой digest — None.
        data.preview = Some(view(1, ""));
        assert!(screen32_commit_request(&data).is_none());
        // Commit в полёте — None; ошибка снимает только флаг.
        data.preview = Some(view(1, "d"));
        screen32_begin_commit(&mut data);
        assert!(data.committing);
        assert!(screen32_commit_request(&data).is_none());
        screen32_after_commit_err(&mut data);
        assert!(!data.committing && data.preview.is_some());
        assert_eq!(screen32_after_commit_ok(), Screen32Data::default());
    }

    /// Правка адреса сбрасывает предпросмотр и ход проверки/импорта;
    /// смена источника — тоже; правка названия — нет.
    #[test]
    fn screen32_set_address_resets_preview() {
        let mut data = Screen32Data::default();
        screen32_open(&mut data);
        data.preview = Some(ImportPreviewView {
            ok: true,
            added: 1,
            digest: "d".to_string(),
            ..Default::default()
        });
        data.preview_input = "input".to_string();
        data.checking = true;
        data.committing = true;
        screen32_set_address(&mut data, "vless://other.net:443");
        assert!(data.preview.is_none());
        assert!(data.preview_input.is_empty());
        assert!(!data.checking && !data.committing);
        // Название в импорт не передаётся — предпросмотр остаётся.
        data.preview = Some(ImportPreviewView {
            ok: true,
            added: 1,
            digest: "d".to_string(),
            ..Default::default()
        });
        data.preview_input = "input".to_string();
        screen32_set_name(&mut data, "Имя");
        assert!(data.preview.is_some() && data.preview_input == "input");
        // Смена источника сбрасывает предпросмотр.
        screen32_set_source(&mut data, SCREEN32_SOURCES[2]);
        assert!(data.preview.is_none() && data.preview_input.is_empty());
    }

    /// Строки предпросмотра: «name · protocol · action» (пустые поля
    /// пропускаются); при `ok=false` и без предпросмотра — пусто;
    /// предупреждения — только при `ok`.
    #[test]
    fn screen32_preview_entries_lines() {
        let mut data = Screen32Data::default();
        screen32_open(&mut data);
        assert!(screen32_preview_entries(&data).is_empty());
        assert!(screen32_preview_note(&data).is_empty());
        assert!(screen32_preview_warnings(&data).is_empty());
        data.preview = Some(ImportPreviewView {
            ok: true,
            entries: vec![
                ImportEntryView {
                    id: "e1".to_string(),
                    name: "Сервер".to_string(),
                    protocol: "vless".to_string(),
                    action: "add".to_string(),
                },
                ImportEntryView {
                    id: "e2".to_string(),
                    protocol: "vmess".to_string(),
                    ..Default::default()
                },
            ],
            warnings: vec!["Предупреждение".to_string()],
            ..Default::default()
        });
        assert_eq!(
            screen32_preview_entries(&data),
            vec!["Сервер · vless · add".to_string(), "vmess".to_string()]
        );
        assert_eq!(
            screen32_preview_warnings(&data),
            vec!["Предупреждение".to_string()]
        );
        data.preview.as_mut().unwrap().ok = false;
        assert!(screen32_preview_entries(&data).is_empty());
        assert!(screen32_preview_warnings(&data).is_empty());
    }

    /// Маскирование: значение не попадает в строку (журнал/тосты); пустое
    /// значение — пустая строка.
    #[test]
    fn mask_or_none_hides_value() {
        let secret = "vless://secret@example.net:443?password=abc";
        let masked = mask_or_none(secret);
        assert!(!masked.contains("vless"));
        assert!(!masked.contains("secret"));
        assert!(!masked.contains("password"));
        assert!(!masked.contains("abc"));
        assert_eq!(masked, "••••");
        assert_eq!(mask_or_none(""), "");
        assert_eq!(mask_or_none("   "), "");
    }

    /// Экраны 06 и 32 в каталоге SCREEN_IDS (capture 32 не ломает 06).
    #[test]
    fn screen32_ids_keep_screen_06() {
        assert!(crate::fixtures::SCREEN_IDS.contains(&"06"));
        assert!(crate::fixtures::SCREEN_IDS.contains(&"32"));
    }

    // ---- Импорт ссылок (ТЗ P0-g) ----

    /// Отчёт предпросмотра: записи, счётчики, предупреждения и digest
    /// разобраны; сводка содержит счётчики; поля в обёртке `data` — тот
    /// же разбор.
    #[test]
    fn import_preview_view_summary() {
        let reply = serde_json::json!({
            "entries": [
                {"id": "e1", "name": "Сервер", "protocol": "vless", "action": "add"},
                {"id": "e2", "name": "Резерв", "protocol": "vmess", "action": "unchanged"},
            ],
            "added": 1,
            "unchanged": 1,
            "conflict": 0,
            "invalid": 0,
            "warnings": ["Предупреждение", ""],
            "digest": "abc123",
            "config_rev": 7,
            "catalog_rev": 3,
        });
        let view = import_preview_view(&reply);
        assert!(view.ok);
        assert_eq!(view.error, None);
        assert_eq!(view.entries.len(), 2);
        assert_eq!(
            view.entries[0],
            ImportEntryView {
                id: "e1".to_string(),
                name: "Сервер".to_string(),
                protocol: "vless".to_string(),
                action: "add".to_string(),
            }
        );
        assert_eq!(view.added, 1);
        assert_eq!(view.unchanged, 1);
        assert_eq!(view.conflict, 0);
        assert_eq!(view.invalid, 0);
        assert_eq!(view.warnings, vec!["Предупреждение".to_string()]);
        assert_eq!(view.digest, "abc123");
        let note = import_preview_note(&view);
        assert!(note.contains("Новых: 1"), "{note}");
        assert!(note.contains("уже есть: 1"), "{note}");
        assert!(import_commit_enabled(&view));
        // Поля в обёртке `data` — тот же разбор.
        let wrapped = serde_json::json!({"data": reply});
        let wrapped_view = import_preview_view(&wrapped);
        assert!(wrapped_view.ok && wrapped_view.digest == "abc123");
    }

    /// Ошибка предпросмотра: нет `entries` (или это не массив) либо
    /// `error` в ответе — `ok=false`, текст ошибки непустой (из ответа
    /// ядра), сводка равна ему, «Добавить» недоступна.
    #[test]
    fn import_preview_view_error() {
        let empty = import_preview_view(&serde_json::json!({}));
        assert!(!empty.ok);
        assert_eq!(empty.error.as_deref(), Some(IMPORT_NO_REPLY));
        assert!(!import_preview_note(&empty).is_empty());
        assert!(!import_commit_enabled(&empty));

        let failed = import_preview_view(&serde_json::json!({"error": "Неверный ввод"}));
        assert!(!failed.ok);
        assert_eq!(failed.error.as_deref(), Some("Неверный ввод"));
        assert_eq!(import_preview_note(&failed), "Неверный ввод");
        assert!(!import_commit_enabled(&failed));

        let not_array = import_preview_view(&serde_json::json!({"entries": "список"}));
        assert!(!not_array.ok);
        assert_eq!(not_array.error.as_deref(), Some(IMPORT_NO_REPLY));
    }

    /// «Добавить» доступна только при ok, `added > 0`, `conflict == 0` и
    /// `invalid == 0`.
    #[test]
    fn import_commit_enabled_rules() {
        let view = |added: u32, conflict: u32, invalid: u32| ImportPreviewView {
            ok: true,
            added,
            conflict,
            invalid,
            ..Default::default()
        };
        assert!(import_commit_enabled(&view(1, 0, 0)));
        assert!(!import_commit_enabled(&view(0, 0, 0)));
        assert!(!import_commit_enabled(&view(1, 1, 0)));
        assert!(!import_commit_enabled(&view(1, 0, 1)));
        let mut failed = view(1, 0, 0);
        failed.ok = false;
        assert!(!import_commit_enabled(&failed));
    }

    /// Секреты: текст ошибки берётся как есть из ответа ядра — функция
    /// сама не добавляет `input` (note при ok=false — это error ответа
    /// ядра).
    #[test]
    fn import_preview_never_leaks_input() {
        let reply = serde_json::json!({"error": "Неверная ссылка: vless://secret@example.net"});
        let view = import_preview_view(&reply);
        assert!(!view.ok);
        assert_eq!(
            view.error.as_deref(),
            Some("Неверная ссылка: vless://secret@example.net")
        );
        assert_eq!(
            import_preview_note(&view),
            "Неверная ссылка: vless://secret@example.net"
        );
    }
}
