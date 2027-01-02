//! Обезличенные фикстуры (R6): детерминированные данные для предпросмотра
//! компонентов и снимков `--capture`. Это FIXTURE, не REAL: домены
//! example.com, адреса TEST-NET (203.0.113.0/24, 192.0.2.0/24, 198.51.100.0/24),
//! имена узлов «Узел N». Никаких реальных хостов, токенов и путей.
//!
//! Значения согласованы: профиль `povsednevny` активен в `profiles.list` и
//! есть в `snapshot()`; `config_rev` = 12 во всех связанных ответах;
//! `instance_id` совпадает у `core.hello` и снимка.

use std::collections::BTreeMap;

use serde_json::{Value, json};

/// Идентификаторы 48 экранов Атласа («01»…«48») — для будущего capture.
#[allow(dead_code)] // в R6 capture понимает только shell/components
pub const SCREEN_IDS: &[&str] = &[
    "01", "02", "03", "04", "05", "06", "07", "08", "09", "10", "11", "12", "13", "14", "15", "16",
    "17", "18", "19", "20", "21", "22", "23", "24", "25", "26", "27", "28", "29", "30", "31", "32",
    "33", "34", "35", "36", "37", "38", "39", "40", "41", "42", "43", "44", "45", "46", "47", "48",
];

/// Типичный `StateSnapshot` (ключи — по serde-полям `state::StateSnapshot`):
/// ядро подключено, сеанс работает, профиль «Повседневный», режим automatic,
/// ревизия 12.
pub fn snapshot() -> Value {
    json!({
        "seq": 1,
        "link": "connected",
        "session": "running",
        "stale": false,
        "last_success_at": 1767139200,
        "config_rev": 12,
        "generation": 1,
        "instance_id": "fixture-instance",
        "session_generation": 1,
        "profile": {"id": "povsednevny", "name": "Повседневный", "active": true},
        "mode": null,
        "routing_mode": "automatic",
        "last_error": null,
    })
}

/// Снимок для экрана 40 «Подключение остановлено» (ТЗ R8): ядро подключено,
/// сеанс остановлен, профиль «Повседневный», режим automatic.
pub fn snapshot_stopped() -> Value {
    json!({
        "seq": 1,
        "link": "connected",
        "session": "stopped",
        "stale": false,
        "last_success_at": 1767139200,
        "config_rev": 12,
        "generation": 1,
        "instance_id": "fixture-instance",
        "session_generation": null,
        "profile": {"id": "povsednevny", "name": "Повседневный", "active": true},
        "mode": null,
        "routing_mode": "automatic",
        "last_error": null,
    })
}

/// Снимок экрана 31 «Профиль ожидает применения» (ТЗ R40, эталон 31.png):
/// сеанс работает, активный профиль «Повседневный», отложенный «Игровой» —
/// применение со следующей генерацией сеанса.
pub fn screen_31() -> Value {
    let mut snapshot = snapshot();
    snapshot["profile"]["pending"] = json!({"id": "igrovoy", "name": "Игровой"});
    snapshot
}

/// Данные схемы экрана 01 (FIXTURE): пути новых соединений, сервисы и
/// шапка группы. Реальных методов для этих данных в контракте нет — источник
/// только здесь (ТЗ R9). P0-c: рабочий UI (model::screen_01_with_routing)
/// берёт отсюда только каталог подписей/иконок (icon/name); caption/
/// status/dot/on — только для захвата эталонов (capture.rs).
pub fn screen_01() -> Value {
    json!({
        "group": {"icon": "WWW", "header": "Другие назначения"},
        "paths": [
            {"icon": "↗", "name": "Напрямую", "caption": "Без обхода", "status": ""},
            {"icon": "D", "name": "Обход DPI", "caption": "zapret2 · 18 доменов", "status": "Вкл."},
            {"icon": "V", "name": "VPN", "caption": "Франкфурт · 47 мс", "status": "Вкл."},
            {"icon": "T", "name": "Мост Telegram", "caption": "TGWS · порт 1443", "status": "Вкл."}
        ],
        "services": [
            {"icon": "W", "name": "WWW", "dot": true, "status": "Доступно · Авто"},
            {"icon": "S", "name": "Steam", "dot": true, "status": "Доступно · Авто"},
            {"icon": "▶", "name": "YouTube", "dot": false, "status": "Не проверено · Авто"},
            {"icon": "D", "name": "Discord", "dot": false, "status": "Не проверено · Авто"},
            {"icon": "↗", "name": "Рабочий портал", "dot": true, "status": "Доступно · правило · только VPN"},
            {"icon": "T", "name": "Telegram", "dot": true, "status": "Доступно · Авто"}
        ]
    })
}

/// Данные экрана 41 «Ручное управление» (ТЗ R41, эталон 41.png): состояние
/// экрана 01 «Схема» при режиме «Вручную» — пути выбирает пользователь
/// переключателями на карточках (тумблеры у DPI/VPN/моста, у «Напрямую» их
/// нет), сервисы — «Не проверено». Реальных методов для этих данных в
/// контракте нет — источник только здесь. P0-c: рабочий UI статусы больше
/// не берёт — источник для захвата эталонов и синхронизации тумблеров
/// (model::sync_routes).
pub fn screen_41() -> Value {
    json!({
        "group": {"icon": "", "header": ""},
        "caption": "Маршруты обновлены. Проверки можно запустить отдельно.",
        "info": "Пути выбираете вы. Измените их переключателями на схеме.",
        "paths": [
            {"icon": "↗", "name": "Напрямую", "caption": "Без обхода", "status": "", "toggle": false, "on": false},
            {"icon": "D", "name": "Обход DPI", "caption": "zapret2 · 18 доменов", "status": "Вкл.", "toggle": true, "on": true},
            {"icon": "V", "name": "VPN", "caption": "Франкфурт · 47 мс", "status": "Вкл.", "toggle": true, "on": true},
            {"icon": "T", "name": "Мост Telegram", "caption": "TGWS · порт 1443", "status": "Вкл.", "toggle": true, "on": true}
        ],
        "services": [
            {"icon": "W", "name": "Другие назначения", "dot": false, "status": "Не проверено · Вручную"},
            {"icon": "S", "name": "Steam", "dot": false, "status": "Не проверено · Вручную"},
            {"icon": "▶", "name": "YouTube", "dot": false, "status": "Не проверено · Вручную"},
            {"icon": "D", "name": "Discord", "dot": false, "status": "Не проверено · Вручную"},
            {"icon": "↗", "name": "Рабочий портал", "dot": false, "status": "Не проверено · Правило · только VPN"},
            {"icon": "T", "name": "Telegram", "dot": false, "status": "Не проверено · Вручную"}
        ]
    })
}

/// Данные экрана 42 «Автоматический резерв» (ТЗ R42, эталон 42.png):
/// состояние экрана 01 «Схема» в режиме «Автоматически», когда основной путь
/// (обход DPI) для YouTube недоступен и ядро выбрало разрешённый резерв (VPN).
/// В снимке ядра поля о выбранном резерве нет (`routing.state` в снимок не
/// входит) — источник только здесь (FIXTURE).
pub fn screen_42() -> Value {
    json!({
        "group": {"icon": "", "header": ""},
        "caption": "Для YouTube недоступен путь через DPI.",
        "info": "YouTube → VPN · основной путь недоступен. Для новых соединений выбран резерв.",
        "paths": [
            {"icon": "↗", "name": "Напрямую", "caption": "Без обхода", "status": ""},
            {"icon": "D", "name": "Обход DPI", "caption": "zapret2 · 18 доменов", "status": "Вкл."},
            {"icon": "V", "name": "VPN", "caption": "Франкфурт · 47 мс", "status": "Вкл."},
            {"icon": "T", "name": "Мост Telegram", "caption": "TGWS · порт 1443", "status": "Вкл."}
        ],
        "services": [
            {"icon": "W", "name": "Другие назначения", "state": "available", "policy": "auto"},
            {"icon": "S", "name": "Steam", "state": "available", "policy": "auto"},
            {"icon": "D", "name": "Discord", "state": "unchecked", "policy": "auto"},
            {"icon": "▶", "name": "YouTube", "state": "unchecked", "policy": "auto", "via_reserve": true},
            {"icon": "↗", "name": "Рабочий портал", "state": "available", "policy": "rule", "strict_vpn": true},
            {"icon": "T", "name": "Telegram", "state": "available", "policy": "auto"}
        ]
    })
}

/// Состояние экрана 01 для шторки 29 (ТЗ R38, эталон 29.png): подпись
/// «Для YouTube недоступен путь через DPI», инфополоса о резерве и данные
/// шторки «YouTube · почему через VPN?». Временные правила ядро не
/// подтверждает (`temp_rules: false` — инвариант A3).
pub fn screen_01_youtube_dpi_down() -> Value {
    json!({
        "caption": "Для YouTube недоступен путь через DPI",
        "info": "YouTube → VPN · основной путь недоступен. Для новых соединений выбран резерв.",
        "note": "Основной путь через DPI недоступен. Для новых подключений выбран разрешённый резерв.",
        "last_check": "14:32:18",
        "temp_rules": false
    })
}

/// Данные экрана 02 «Сеанс» (FIXTURE, ТЗ R10): только эталоны захвата
/// (capture.rs); рабочий UI фикстуру не использует.
pub fn screen_02() -> Value {
    json!({
        "uptime_sec": 5040,
        "capture": "Системный прокси",
        "mode": "automatic",
        "vpn_node": "Франкфурт · TCP",
        "vpn_latency": "47 мс",
        "events": [
            {"time": "14:32", "title": "Смена пути", "caption": "YouTube перешёл на резерв", "right": "Подробнее", "right_ok": false},
            {"time": "14:12", "title": "Проверка", "caption": "Discord доступен", "right": "Успешно", "right_ok": true},
            {"time": "13:08", "title": "Сеанс запущен", "caption": "", "right": "События", "right_ok": false}
        ]
    })
}

/// Данные экрана 03 «Профили» (FIXTURE, ТЗ R11): каталог неизменяемых
/// шаблонов (шесть, порядок как на эталоне) и свой профиль «Игры с друзьями»
/// (закреплён). Шаблоны — из каталога, не из ядра; объяснение «Подробнее»
/// и «Что изменится» — текст каталога; `compare` — краткое описание строки
/// шторки «Сравнение профилей» (ТЗ R33).
pub fn profiles03() -> Value {
    json!({
        "templates": [
            {"id": "povsednevny", "name": "Повседневный", "icon": "⌂",
             "description": "Подбирает доступный путь для сайтов и приложений.",
             "compare": "Выбор доступного маршрута для обычных задач",
             "explain": "Ядро само выбирает путь для новых соединений: прямой, обход DPI, VPN или мост. Для сайтов, которым нужен VPN по правилам, путь не меняется."},
            {"id": "igrovoy", "name": "Игровой", "icon": "G",
             "description": "Предпочитает прямой путь к игре и сохраняет активный матч.",
             "compare": "Приоритет прямого пути и стабильности матча",
             "explain": "Игровой трафик идёт напрямую, активный матч не перезапускается при изменениях; резерв — только при потере прямого пути."},
            {"id": "striming", "name": "Стриминг", "icon": "▶",
             "description": "Сохраняет путь эфира и откладывает лишние перезапуски.",
             "compare": "Минимум изменений во время эфира",
             "explain": "Путь эфира удерживается; при смене сети или профиля переключение откладывается до паузы в трафике."},
            {"id": "rabochiy", "name": "Рабочий", "icon": "R",
             "description": "Сохраняет доступ к локальным ресурсам и рабочим сервисам.",
             "compare": "Локальная сеть и рабочие исключения",
             "explain": "Локальные ресурсы и рабочие порталы идут по своим правилам (только VPN), остальное — по умолчанию профиля."},
            {"id": "tolko-vpn", "name": "Только VPN", "icon": "V",
             "description": "Если VPN недоступен, охваченный трафик блокируется.",
             "compare": "При сбое закрыть охваченный трафик",
             "explain": "Прямой путь и обходы не используются. При недоступности VPN охваченный трафик не уходит в обход."},
            {"id": "bez-vpn", "name": "Без VPN", "icon": "⚡",
             "description": "Использует прямой путь и доступные обходы без VPN.",
             "compare": "Некоторые ресурсы могут быть недоступны",
             "explain": "VPN отключён; используются прямой путь и доступные обходы DPI. Сервисы, которым нужен только VPN, недоступны."}
        ],
        "own": [
            {"id": "own-igry", "name": "Игры с друзьями", "pinned": true}
        ]
    })
}

/// Строки «Что изменится» диалога 30 «Переход на игровой профиль» (ТЗ R39):
/// изменения шаблона относительно активного профиля (1–3 строки); строки
/// «Игрового» — по эталону 30.png. Неизвестный шаблон — пустой список.
pub fn profile_changes(kind: &str) -> Vec<(String, String)> {
    let rows: &[(&str, &str)] = match kind {
        "igrovoy" => &[
            (
                "Игровые серверы",
                "Автоматически → предпочтительно напрямую",
            ),
            ("Фоновые проверки", "Обычные → экономичные"),
            ("Активный сеанс", "Может потребоваться перезапуск"),
        ],
        "striming" => &[
            ("Путь эфира", "Автоматически → удерживается"),
            ("Перезапуски", "Немедленно → в паузе трафика"),
        ],
        "rabochiy" => &[
            ("Локальные ресурсы", "По умолчанию → только VPN"),
            ("Рабочие порталы", "Автоматически → свои правила"),
        ],
        "tolko-vpn" => &[
            ("Прямой путь", "Доступен → выключен"),
            ("Сбой VPN", "Обход → блокировка охваченного"),
        ],
        "bez-vpn" => &[
            ("VPN", "Включён → выключен"),
            ("Обходы DPI", "Недоступны → доступны"),
        ],
        "povsednevny" => &[("Выбор маршрута", "Ручной → автоматический")],
        _ => &[],
    };
    rows.iter()
        .map(|(title, value)| (title.to_string(), value.to_string()))
        .collect()
}

/// Заголовок диалога 30: «Игровой» — прилагательное форма из эталона 30.png,
/// остальные шаблоны — имя из каталога экрана 03.
pub fn profile_switch_title(kind: &str) -> String {
    if kind == "igrovoy" {
        return "Переход на игровой профиль".to_string();
    }
    let catalog = profiles03();
    let name = catalog["templates"]
        .as_array()
        .and_then(|templates| {
            templates
                .iter()
                .find(|template| template["id"].as_str() == Some(kind))
        })
        .and_then(|template| template["name"].as_str())
        .unwrap_or(kind);
    format!("Переход на профиль «{name}»")
}

/// Данные экрана 05 «Сервисы» (FIXTURE, ТЗ R13): список правил профиля с
/// сервисами, применимыми действиями (порядок как в мини-меню эталона) и
/// адресом для правой панели. Реальных методов для списка сервисов в
/// контракте нет (`routing.state` отдаёт только число правил) — источник
/// только здесь.
pub fn screen_05() -> Value {
    json!({
        "rules": [
            {"id": "youtube", "title": "YouTube", "subtitle": "Видео · из каталога",
             "actions": ["Автоматически", "Напрямую", "Только VPN"], "action_idx": 0},
            {"id": "discord", "title": "Discord", "subtitle": "Голос и чат",
             "actions": ["Автоматически", "Напрямую", "Только VPN"], "action_idx": 0},
            {"id": "telegram", "title": "Telegram", "subtitle": "Мессенджер",
             "actions": ["Мост Telegram", "Автоматически", "Напрямую", "Только VPN"], "action_idx": 0},
            {"id": "work-portal", "title": "Рабочий портал", "subtitle": "Моё правило",
             "address": "portal.example.org",
             "actions": ["Только VPN", "Автоматически", "Напрямую"], "action_idx": 0},
            {"id": "steam", "title": "Steam", "subtitle": "Игровой сервис",
             "actions": ["Напрямую", "Автоматически", "Только VPN"], "action_idx": 0}
        ]
    })
}

/// Данные экрана 04 «Автоматика» (FIXTURE, ТЗ R12): значения переключателей
/// по умолчанию, варианты чипов «Проверки» и «Неизвестные сайты» и текст
/// инфоплашки. Реальных методов для чипов в контракте нет — источник только
/// здесь; переключатели берутся из `settings.get` (automation.overrides),
/// при отсутствии ключа — значения отсюда.
pub fn screen_04() -> Value {
    json!({
        "fallback_default": true,
        "ask_default": false,
        "checks_default": 1,
        "unknown_default": 0,
        "checks": ["Редкие", "Обычные", "Частые"],
        "unknown": ["Авто", "Прямо", "VPN", "Спрашивать"],
        "info": "Обязательные правила сохраняются. Рабочий портал не пойдёт напрямую даже при сбое VPN."
    })
}

/// Данные экрана 06 «Серверы VPN» (FIXTURE, ТЗ R14): узлы со статусами
/// (порядок как в эталоне), панель выбора узла и подписка. В контракте нет
/// метода списка узлов под эталон (`quality.nodes` отдаёт обезличенные
/// «Узел N» без статусов) — источник только здесь.
pub fn screen_06() -> Value {
    json!({
        "nodes": [
            {"name": "Франкфурт", "subtitle": "VLESS · основной", "status": "ping", "ping_ms": 47},
            {"name": "Хельсинки", "subtitle": "VLESS · резерв", "status": "ping", "ping_ms": 62},
            {"name": "Варшава", "subtitle": "Trojan · не проверен", "status": "unchecked"},
            {"name": "Амстердам", "subtitle": "Недоступен · тайм-аут", "status": "unavailable"}
        ],
        "auto_select": true,
        "ready_count": 1,
        "total_count": 3,
        "subscription": {
            "id": "fixture-sub",
            "name": "Подписка",
            "host": "example.org",
            "status": "ok",
            "last_ok_label": "Обновлена сегодня",
            "next_label": "Следующая через 24 ч",
            "error": "",
            "enabled": true,
            "interval_hours": 24
        }
    })
}

/// Данные экрана 07 «Модули» (FIXTURE, ТЗ R15): компоненты со статусами и
/// подписями правой панели (порядок как в эталоне 07.png). В контракте нет
/// метода списка компонентов под эталон (`modules.list` отдаёт другие id) —
/// источник только здесь; в живом режиме статусы сопоставляются по id.
pub fn screen_07() -> Value {
    json!({
        "modules": [
            {"id": "xray", "name": "Xray", "subtitle": "Соединение с VPN", "status": "running",
             "detail_state": "Готов к работе", "detail_dependents": "VPN, маршрутизация",
             "detail_control": "Режим «Вручную»"},
            {"id": "zapret2", "name": "zapret2", "subtitle": "Обход DPI", "status": "running",
             "detail_state": "Готов к работе", "detail_dependents": "YouTube, Discord",
             "detail_control": "Режим «Автоматически»"},
            {"id": "tgws", "name": "TGWS", "subtitle": "Локальный мост Telegram", "status": "running",
             "detail_state": "Готов к работе", "detail_dependents": "Telegram",
             "detail_control": "Режим «Автоматически»"},
            {"id": "sing-box", "name": "sing-box", "subtitle": "Туннельный режим", "status": "stopped",
             "detail_state": "Остановлен", "detail_dependents": "—",
             "detail_control": "Управление недоступно"},
            {"id": "wintun", "name": "Wintun", "subtitle": "Драйвер виртуального адаптера",
             "status": "not_installed",
             "detail_state": "Не установлен", "detail_dependents": "—",
             "detail_control": "Требуются права администратора"}
        ]
    })
}

/// Данные экрана 08 «Установка» (FIXTURE, ТЗ R16): пакеты со статусами и
/// типами (порядок как в эталоне 08.png), флаги выбора по умолчанию
/// (wintun — ВКЛ, extra — ВЫКЛ) и заметка про разрешение Windows. В
/// контракте нет метода списка пакетов установки — источник только здесь;
/// в живом режиме статусы сопоставляются по id из `modules.list`.
pub fn screen_08() -> Value {
    json!({
        "packages": [
            {"id": "core", "name": "Ядро Bypass Manager", "short": "Bypass Manager",
             "subtitle": "Установлено", "installed": true, "current": true, "kind": "core"},
            {"id": "xray", "name": "Xray", "short": "Xray",
             "subtitle": "Установлено", "installed": true, "current": true, "kind": "component"},
            {"id": "zapret2", "name": "Запрет DPI · zapret2", "short": "zapret2",
             "subtitle": "Установлено", "installed": true, "current": true, "kind": "component"},
            {"id": "wintun", "name": "Драйвер Wintun", "short": "Wintun",
             "subtitle": "Понадобятся права администратора",
             "installed": false, "current": false, "kind": "driver"},
            {"id": "extra", "name": "Дополнительные модули", "short": "Дополнительные модули",
             "subtitle": "По выбору", "installed": false, "current": false, "kind": "module"}
        ],
        "selected": {"wintun": true, "extra": false},
        "note": "Windows запросит разрешение. Отказ оставит прежний режим подключения."
    })
}

/// Данные экрана 09 «Проверки» (FIXTURE, ТЗ R17): сервисы со статусами
/// проверок (порядок как в эталоне 09.png), время последней проверки и два
/// скрытых результата для «Показать» (доступны — отсюда «4 из 6»). В
/// контракте нет метода под эталон (`checks.run` есть в белом списке чтений,
/// но форма ответа в контракте репозитория не описана) — источник только
/// здесь; в живом режиме проверка локальная (таймер Slint), по ТЗ.
pub fn screen_09() -> Value {
    json!({
        "rows": [
            {"name": "YouTube", "detail": "Через обход DPI · нет свежих данных", "status": "needs_check"},
            {"name": "Discord", "detail": "Через обход DPI", "status": "needs_check"},
            {"name": "Telegram", "detail": "Мост доступен", "status": "available"},
            {"name": "Steam", "detail": "Прямое соединение", "status": "available"},
            {"name": "WWW", "detail": "Через обход DPI", "status": "available", "hidden": true},
            {"name": "Рабочий портал", "detail": "Только VPN", "status": "available", "hidden": true}
        ],
        "last_at": "14:32"
    })
}

/// Данные экрана 10 «События» (FIXTURE, ТЗ R18): хронология событий
/// (первые пять строк — как в эталоне 10.png, далее дополнительные строки
/// разных источников и уровней для фильтров) и поток новых событий для
/// «паузы»/возобновления. В контракте нет метода списка событий — источник
/// только здесь; строка с `Authorization` проверяет очистку экспорта.
pub fn screen_10() -> Value {
    json!({
        "rows": [
            {"time": "14:32:18", "source": "routing", "level": "info", "event": "YouTube", "result": "Резерв через VPN"},
            {"time": "14:32:16", "source": "checks", "level": "warning", "event": "Основной путь", "result": "Тайм-аут"},
            {"time": "14:12:06", "source": "checks", "level": "info", "event": "Discord", "result": "Доступен"},
            {"time": "13:08:05", "source": "session", "level": "info", "event": "Подключение", "result": "Выполнено"},
            {"time": "13:08:01", "source": "app", "level": "info", "event": "Синхронизация", "result": "Завершена"},
            {"time": "14:32:12", "source": "routing", "level": "error", "event": "YouTube", "result": "Обход DPI не отвечает"},
            {"time": "14:20:44", "source": "core", "level": "info", "event": "Снимок состояния", "result": "Получен"},
            {"time": "14:05:31", "source": "app", "level": "error", "event": "Обновление", "result": "Не удалось"},
            {"time": "13:44:09", "source": "checks", "level": "warning", "event": "Telegram", "result": "Высокая задержка"},
            {"time": "13:30:57", "source": "routing", "level": "info", "event": "Discord", "result": "Прямой путь"},
            {"time": "13:15:22", "source": "session", "level": "warning", "event": "Сеанс", "result": "Переподключение"},
            {"time": "12:58:40", "source": "core", "level": "error", "event": "Команда", "result": "Отклонена ядром"},
            {"time": "12:41:18", "source": "app", "level": "info", "event": "Настройки", "result": "Прочитаны"},
            {"time": "12:22:03", "source": "routing", "level": "warning", "event": "Steam", "result": "Потери пакетов"},
            {"time": "12:05:49", "source": "checks", "level": "info", "event": "WWW", "result": "Доступен"},
            {"time": "11:47:26", "source": "session", "level": "info", "event": "Отключение", "result": "Завершено"},
            {"time": "11:30:14", "source": "core", "level": "info", "event": "Синхронизация", "result": "Ревизия 12"},
            {"time": "11:12:55", "source": "app", "level": "warning", "event": "Журнал", "result": "Ротация выполнена"},
            {"time": "10:58:02", "source": "core", "level": "error", "event": "Подключение", "result": "Authorization: Bearer fixture-token"}
        ],
        "stream": [
            {"time": "14:33:02", "source": "routing", "level": "info", "event": "YouTube", "result": "Проверка пути"},
            {"time": "14:33:05", "source": "checks", "level": "info", "event": "YouTube", "result": "Доступен"},
            {"time": "14:33:09", "source": "routing", "level": "warning", "event": "YouTube", "result": "Тайм-аут пробы"},
            {"time": "14:33:12", "source": "routing", "level": "info", "event": "YouTube", "result": "Резерв через VPN"},
            {"time": "14:33:20", "source": "app", "level": "info", "event": "Интерфейс", "result": "События обновлены"},
            {"time": "14:33:28", "source": "core", "level": "info", "event": "Ядро", "result": "Heartbeat получен"},
            {"time": "14:33:35", "source": "checks", "level": "warning", "event": "Discord", "result": "Задержка выше нормы"},
            {"time": "14:33:41", "source": "session", "level": "info", "event": "Сеанс", "result": "Uptime обновлён"},
            {"time": "14:33:49", "source": "routing", "level": "error", "event": "Steam", "result": "Соединение сброшено"},
            {"time": "14:33:55", "source": "app", "level": "info", "event": "Буфер", "result": "События записаны"}
        ]
    })
}

/// Данные экрана 11 «Маркеры» (FIXTURE, ТЗ R19): JSON-дерево последнего
/// снимка ядра (ключи верхнего уровня — строки дерева: пример эталона 11.png
/// `routing.state` с `automation`/`pool` и дополнительные ветки `state` и
/// `profile`) и порядок ключей как в эталоне (serde_json с `preserve_order`).
/// Реальных методов дерева состояния в контракте нет — источник только здесь;
/// в живом режиме дерево строится из кэша `routing.state` (REAL).
pub fn screen_11() -> Value {
    json!({
        "tree": {
            "routing.state": {
                "automation": {
                    "preset": "automatic",
                    "custom": false
                },
                "pool": {
                    "nodes": [
                        {"id": "node-1", "name": "Узел 1"},
                        {"id": "node-2", "name": "Узел 2"},
                        {"id": "node-3", "name": "Узел 3"}
                    ]
                }
            },
            "state": {"session": "running"},
            "profile": {"id": "povsednevny"}
        }
    })
}

/// Данные экрана 12 «Испытания» (FIXTURE, ТЗ R20): строки T01–T19 (T01–T04 —
/// статусы как в эталоне 12.png, T05–T19 — короткие подписи), каталог
/// тестового стенда и заметка про изолированные данные. Реальных методов
/// испытаний в контракте нет — источник только здесь; каталог задаётся
/// отдельно и не реальный личный.
pub fn screen_12() -> Value {
    json!({
        "rows": [
            {"code": "T01", "title": "Базовая проверка", "state": "passed"},
            {"code": "T02", "title": "Результат последнего запуска", "state": "passed"},
            {"code": "T03", "title": "Нужно подключить стенд", "state": "blocked"},
            {"code": "T04", "title": "Ожидает запуска", "state": "pending"},
            {"code": "T05", "title": "Смена профиля"},
            {"code": "T06", "title": "Обрыв VPN"},
            {"code": "T07", "title": "Возврат маршрута"},
            {"code": "T08", "title": "Отказ драйвера"},
            {"code": "T09", "title": "Двойное применение"},
            {"code": "T10", "title": "Чужая ревизия"},
            {"code": "T11", "title": "Остановка ядра"},
            {"code": "T12", "title": "Рестарт с pending"},
            {"code": "T13", "title": "Импорт подписки"},
            {"code": "T14", "title": "Нет прав"},
            {"code": "T15", "title": "Ошибка плагина"},
            {"code": "T16", "title": "Потеря связи"},
            {"code": "T17", "title": "Мини-окно"},
            {"code": "T18", "title": "DPI и масштаб"},
            {"code": "T19", "title": "Длинные имена"}
        ],
        "catalog": "D:/BypassLab/test-data",
        "note": "Изолированные данные. Конфигурация основного сеанса не изменится."
    })
}

/// Данные экрана 15 «Сеть» (FIXTURE, ТЗ R22): каталог данных ядра — в
/// контракте у `settings.get` такого ключа нет (ответ — `config_rev`,
/// `autostart`, `language`), источник только здесь; способ захвата берётся
/// из `settings.get` (`capture_mode`), без ключа — «Системный прокси».
pub fn screen_15() -> Value {
    json!({
        "core_dir": "D:/BypassLab/core"
    })
}

/// Данные экрана 24 «Настроить главную» (FIXTURE, ТЗ R27): 13 типов
/// плиток (kind/title/caption), четыре пресета с плитками и строки
/// библиотеки. В контракте метода раскладки нет — источник только здесь;
/// раскладка хранится локально (`home_layout`), сетевых команд нет.
pub fn screen_24() -> Value {
    json!({
        "tile_types": [
            {"kind": "status", "title": "Состояние и профиль", "caption": "Верхняя строка"},
            {"kind": "scheme", "title": "Схема маршрутов", "caption": ""},
            {"kind": "speed", "title": "Скорость и задержка", "caption": "Внизу страницы"},
            {"kind": "my-profiles", "title": "Мои профили", "caption": ""},
            {"kind": "active-node", "title": "Активный узел", "caption": ""},
            {"kind": "events", "title": "События", "caption": ""},
            {"kind": "speed-history", "title": "История скорости", "caption": ""},
            {"kind": "checks", "title": "Проверки", "caption": ""},
            {"kind": "connections", "title": "Соединения", "caption": ""},
            {"kind": "modules", "title": "Модули", "caption": ""},
            {"kind": "updates", "title": "Обновления", "caption": ""},
            {"kind": "logs", "title": "Журнал", "caption": ""},
            {"kind": "transfer", "title": "Перенос", "caption": ""}
        ],
        "presets": [
            {"id": "minimum", "title": "Минимум", "tiles": ["status", "scheme"]},
            {"id": "simple", "title": "Простой",
             "tiles": ["status", "scheme", "speed"]},
            {"id": "my-profiles", "title": "Мои профили",
             "tiles": ["status", "my-profiles", "speed"]},
            {"id": "diagnostics", "title": "Диагностика",
             "tiles": ["status", "scheme", "speed", "speed-history"]}
        ],
        "library": ["my-profiles", "active-node", "events", "speed-history"]
    })
}

/// Данные экрана 25 «Трафик» (FIXTURE, ТЗ R35): три потока (видео и CDN —
/// VPN, игра — напрямую), суммы 16 / 2 Мбит/с, маршруты 12 / 4 (эталон
/// 25.png) и кривая скорости за 60 секунд. Формат ядра `connections.list`
/// описан не полностью — поток и история берутся только здесь.
pub fn screen_25() -> Value {
    let rx = [
        5.0, 7.0, 7.0, 7.0, 15.0, 12.0, 14.0, 10.0, 13.0, 12.0, 19.0, 15.0, 17.0, 16.0, 6.0, 8.0,
        8.0, 9.0, 12.0, 10.0, 14.0, 11.0, 16.0, 13.0, 5.0, 9.0, 7.0, 10.0, 12.0, 14.0, 11.0, 15.0,
        13.0, 16.0, 7.0, 8.0, 10.0, 9.0, 12.0, 11.0, 14.0, 12.0, 15.0, 13.0, 6.0, 7.0, 9.0, 8.0,
        11.0, 10.0, 13.0, 12.0, 15.0, 14.0, 8.0, 9.0, 10.0, 11.0, 12.0, 16.0,
    ];
    let tx = [
        2.0, 2.0, 1.0, 2.0, 1.0, 2.0, 3.0, 2.0, 1.0, 2.0, 2.0, 3.0, 2.0, 2.0, 1.0, 2.0, 2.0, 1.0,
        2.0, 1.0, 2.0, 2.0, 1.0, 2.0, 2.0, 1.0, 2.0, 1.0, 2.0, 2.0, 1.0, 2.0, 2.0, 1.0, 2.0, 2.0,
        1.0, 2.0, 1.0, 2.0, 2.0, 1.0, 2.0, 2.0, 1.0, 2.0, 2.0, 1.0, 2.0, 2.0, 1.0, 2.0, 2.0, 1.0,
        2.0, 1.0, 2.0, 1.0, 2.0, 2.0,
    ];
    let history: Vec<Value> = rx
        .iter()
        .zip(tx.iter())
        .enumerate()
        .map(|(index, (rx, tx))| json!({"t": index as f64, "rx": rx, "tx": tx}))
        .collect();
    json!({
        "note": "Показаны только потоки, которые видит ядро.",
        "flows": [
            {"domain": "video.example", "path": "vpn", "rx_bps": 8.0, "tx_bps": 1.0},
            {"domain": "cdn.example", "path": "vpn", "rx_bps": 4.0, "tx_bps": 0.5},
            {"domain": "game.example", "path": "direct", "rx_bps": 4.0, "tx_bps": 0.5}
        ],
        "history": history
    })
}

/// Данные экрана 26 «Активные потоки» (FIXTURE, ТЗ R36): три потока (видео
/// и CDN — VPN, игра — напрямую), суммы 16 / 2 Мбит/с и время снимка
/// (эталон 26.png). Домены длиннее 20 символов: маскирование сокращает их
/// до «…две последние метки» — как в эталоне. Формат ядра `connections.list`
/// описан не полностью — потоки берутся только здесь.
pub fn screen_26() -> Value {
    json!({
        "snapshot_time": "14:32:18",
        "note": "Выберите строку, чтобы увидеть подробности соединения.",
        "flows": [
            {"domain": "streaming.video.example", "path": "vpn", "rx_bps": 8.0, "tx_bps": 1.0},
            {"domain": "streaming.cdn.example", "path": "vpn", "rx_bps": 4.0, "tx_bps": 0.5},
            {"domain": "multiplayer.game.example", "path": "direct", "rx_bps": 4.0, "tx_bps": 0.5}
        ]
    })
}

/// Данные экрана 27 «Разбор маршрута» (FIXTURE, ТЗ R37): цель YouTube, три
/// шага со статусами allowed/unavailable/active (эталон 27.png), время
/// проверки 14:32:18, источник «Решение ядра» и заметка про уже открытые
/// соединения. Контракт `reachability.explain`/`routing.state` поля шагов
/// не описывает — источник только здесь; если ответ ядра содержит
/// `explain`/`steps`, модель мапит их (docs/core-gaps).
pub fn screen_27() -> Value {
    json!({
        "target": "YouTube · новые подключения",
        "checked_at": "14:32:18",
        "source_label": "Решение ядра",
        "note": "Уже открытые соединения могут остаться на прежнем пути.",
        "steps": [
            {"index": 1, "title": "Правило профиля", "detail": "Автоматически",
             "status": "allowed",
             "explain": "Профиль «Повседневный»: для YouTube исключений нет."},
            {"index": 2, "title": "Обход DPI", "detail": "Проверка не прошла",
             "status": "unavailable",
             "explain": "Проба обхода DPI не прошла — шаг пропущен."},
            {"index": 3, "title": "Резерв через VPN", "detail": "Выбран для новых соединений",
             "status": "active", "explain": ""}
        ]
    })
}

/// Данные экрана 28 «Сценарии» (FIXTURE, ТЗ R28): три сценария эталона
/// 28.png (первый выбран; «Начало трансляции» и «Игра запущена» включены,
/// «В рабочей сети» выключен), каталоги триггеров/действий/профилей и
/// заметка про события Windows. В контракте ядра методов scenarios.* нет —
/// источник только здесь; хранение локальное (`scenarios`), сетевых команд нет.
pub fn screen_28() -> Value {
    json!({
        "scenarios": [
            {"id": "obs-start", "title": "Начало трансляции", "enabled": true,
             "trigger": "Запущена OBS Studio", "action": "Предложить профиль",
             "profile": "Стриминг", "return_prev": true, "priority": 1},
            {"id": "game-start", "title": "Игра запущена", "enabled": true,
             "trigger": "Избранная игра", "action": "Предложить профиль",
             "profile": "Игровой", "return_prev": false, "priority": 2},
            {"id": "work-network", "title": "В рабочей сети", "enabled": false,
             "trigger": "Подключение к сети", "action": "Предложить профиль",
             "profile": "Рабочий", "return_prev": false, "priority": 3}
        ],
        "triggers": ["Запущена OBS Studio", "Избранная игра", "Подключение к сети",
                     "Расписание", "Горячая клавиша"],
        "actions": ["Предложить профиль", "Применить профиль"],
        "profiles": ["Стриминг", "Игровой", "Рабочий", "Повседневный"],
        "note": "Сценарии используют события Windows и не опрашивают систему по таймеру"
    })
}

/// Снимок для экрана 35 «Связь с ядром потеряна» (FIXTURE, ТЗ R31): фон —
/// подключённый сеанс («Подключено», «01 ч 24 мин», «Повседневный»), время
/// последнего снимка 14:32 (строка — как в живом снимке `last_success_at`
/// формата ЧЧ:ММ; в ядре — эпох, см. `model::format_clock_local`).
pub fn screen_02_connected() -> Value {
    json!({
        "seq": 1,
        "link": "connected",
        "session": "running",
        "stale": false,
        "last_success_at": "14:32",
        "config_rev": 12,
        "generation": 1,
        "instance_id": "fixture-instance",
        "session_generation": 1,
        "profile": {"id": "povsednevny", "name": "Повседневный", "active": true},
        "mode": null,
        "routing_mode": "automatic",
        "uptime_sec": 5040,
        "last_error": null,
    })
}

/// Данные экрана 33 «Добро пожаловать» (FIXTURE, ТЗ R29): тексты модалки
/// первого запуска (эталон 33.png) и список профилей выбора. В контракте
/// ядра методов под этот экран нет — источник только здесь; отметка
/// завершения хранится локально (`first_run`), сетевых команд нет.
pub fn screen_33() -> Value {
    json!({
        "title": "Добро пожаловать в Bypass Tray",
        "subtitle": "Начните с повседневного профиля. Вы сможете изменить его позже.",
        "core_title": "Ядро",
        "core_caption": "Найдено на этом компьютере",
        "core_done": "Готово",
        "profile_title": "Профиль",
        "autostart_title": "Запускать вместе с Windows",
        "change": "Изменить",
        "later": "Настроить позже",
        "open": "Открыть главную",
        "profiles": ["Повседневный", "Игровой", "Стриминг", "Рабочий"]
    })
}

/// Событие `routing.action_required` экрана 36 «Разрешить VPN один раз?»
/// (FIXTURE, ТЗ R32): токен «fixture-token», сеть «portal.example.org»,
/// ревизия 12, срок 102 с, все три действия. В контракте ядра событие —
/// только источник открытия окна; тексты модалки — здесь.
pub fn screen_36() -> Value {
    json!({
        "token": "fixture-token",
        "network": "portal.example.org",
        "config_rev": 12,
        "generation": "gen-1",
        "deadline_secs": 102,
        "allowed_actions": ["ignore", "change_profile", "allow_once"],
        "title": "Разрешить VPN один раз?",
        "info": "Прямой путь недоступен. Разрешение действует на одно новое решение для этого назначения.",
        "deadline_title": "Срок действия",
    })
}

/// Состояние модалки 38 «Добавить исключение» (FIXTURE, ТЗ R34): тип,
/// домен и способ подключения при открытии (эталон 38.png). Конфликт даёт
/// правило экрана 23 «Рабочий портал»; в контракте ядра метода под модалку
/// нет — источник только здесь.
pub fn screen_38() -> Value {
    json!({
        "kind": 0,
        "target": "portal.example.org",
        "connection": 1,
    })
}

/// Результат `transfer.analyze` экрана 45 «Проверка резервной копии»
/// (FIXTURE, ТЗ R45, эталон 45.png): 2 профиля добавить, 1 оставить,
/// тема сохраняется, отсутствующий сервер, 1 неразрешённая ссылка;
/// восстановление возможно после выбора замены. `path` — соглашение
/// файла переноса (файлового диалога в UI нет, путь не показывается).
/// Формат ответа `transfer.analyze` в контракте не задокументирован
/// (docs/core-gaps): при неизвестном ответе модель берёт эти значения.
pub fn screen_45() -> Value {
    json!({
        "path": "transfer-backup.bypasstray",
        "profiles_add": 2,
        "profiles_unchanged": 1,
        "appearance_note": "Сохранить текущую тему",
        "missing_server": "Узел не разрешён",
        "blocked_links": ["vless://fixture@198.51.100.7:443"],
        "can_restore": true,
        "servers": ["Франкфурт", "Хельсинки", "Варшава", "Амстердам"],
    })
}

/// Ход обновления ядра экрана 46 «Обновление ядра» (FIXTURE, ТЗ R46,
/// эталон 46.png): стадия 3 из 5, «Создание резервной копии», 45%.
/// Контракт стадий `updater.*` неполон (docs/core-gaps): при неизвестном
/// ответе модель берёт эти значения.
pub fn screen_46() -> Value {
    json!({
        "state": "running",
        "stage": 3,
        "stage_total": 5,
        "percent": 45,
    })
}

/// Значения диалога 47 «Добавить сайт» (FIXTURE, ТЗ R47, эталон 47.png):
/// название «Рабочий портал», домен portal.example.org, путь «Только VPN»
/// (индекс 3 в `model::WHY_CONNECTIONS`), закрепление ВКЛ. Домен совпадает
/// с адресом строки «Рабочий портал» фикстуры экрана 05.
pub fn screen_47() -> Value {
    json!({
        "name": "Рабочий портал",
        "domain": "portal.example.org",
        "path": 3,
        "pin": true,
    })
}

/// Значения модалки 32 «Добавить сервер» (FIXTURE, ТЗ R49, эталон 32.png):
/// источник «Ссылка или подписка», название «Мой сервер», адрес —
/// TEST-NET-заполнитель (на экране маскируется точками; секрет не
/// логируется).
pub fn screen_32() -> Value {
    json!({
        "source": "Ссылка или подписка",
        "address": "vless://203.0.113.10:443?security=none#fixture",
        "name": "Мой сервер",
    })
}

/// Значения диалога 48 «Уведомления» (FIXTURE, ТЗ R48, эталон 48.png):
/// четыре строки с тумблерами (вкл, вкл, выкл, вкл) и кнопки низа.
/// Значения совпадают с дефолтом `model::NotificationsSettings`.
pub fn screen_48() -> Value {
    json!({
        "title": "Уведомления",
        "rows": [
            {"title": "Потеря подключения", "subtitle": "Только при изменении состояния", "on": true},
            {"title": "Нужно решение", "subtitle": "Запрос выбора маршрута", "on": true},
            {"title": "Успешные проверки", "subtitle": "Не показывать каждый результат", "on": false},
            {"title": "Во время эфира", "subtitle": "Отложить необязательные уведомления", "on": true}
        ],
        "cancel": "Отмена",
        "save": "Сохранить"
    })
}

/// Подписи экрана 17 «Обновления» (FIXTURE, эталон 17.png): строки
/// «Доступные версии» и тумблер «Проверять автоматически» (ВКЛ).
/// В библие не подключена: подписи держит модель (`SCREEN17_*_DEFAULT`),
/// фикстура — источник сверки в тестах.
#[allow(dead_code)]
pub fn screen_17() -> Value {
    json!({
        "tray": "Установлена последняя версия",
        "core": "Доступна новая версия ядра",
        "components": "Два доступных обновления",
        "auto_check": true,
    })
}

/// Ответы разрешённых read-методов (белый список `state::gateway`) с
/// обезличенными значениями. Ключи — имена методов как в registry.json.
pub fn data() -> BTreeMap<&'static str, Value> {
    let mut map = BTreeMap::new();
    map.insert(
        "core.hello",
        json!({
            "api_version": 1,
            "core_version": "1.0.0-fixture",
            "instance_id": "fixture-instance",
            "mode": "profile",
            "capabilities": ["tun", "profiles", "zapret"],
        }),
    );
    map.insert(
        "state.get",
        json!({
            "connection": {"status": "running", "generation": 1},
            "active_profile": {"id": "povsednevny", "name": "Повседневный"},
            "config_rev": 12,
            "routing_mode": "profile",
        }),
    );
    map.insert(
        "profiles.list",
        json!({"profiles": [
            {"id": "povsednevny", "name": "Повседневный", "active": true, "description": "Ядро выбирает путь в рамках профиля. Рабочий портал всегда через VPN."},
            {"id": "igrovoy", "name": "Игровой", "active": false, "description": "Низкая задержка"},
            {"id": "streaming", "name": "Стриминг", "active": false, "description": "Видео без блокировок"},
            {"id": "rabochiy", "name": "Рабочий", "active": false, "description": "Корпоративные сервисы"},
            {"id": "tolko-vpn", "name": "Только VPN", "active": false, "description": "Строгий режим"},
            {"id": "bez-vpn", "name": "Без VPN", "active": false, "description": "Прямое подключение"}
        ]}),
    );
    map.insert(
        "routing.state",
        json!({
            "mode": "profile",
            "active_profile": "povsednevny",
            "config_rev": 12,
            "rules_applied": 3,
        }),
    );
    map.insert(
        "reachability.status",
        json!({"reachable": true, "latency_ms": 12, "checked_at": 1767139200}),
    );
    map.insert(
        "connections.list",
        json!({"connections": [
            {"id": "conn-1", "process": "Браузер", "domain": "example.com", "address": "203.0.113.10", "mode": "vpn"},
            {"id": "conn-2", "process": "Мессенджер", "domain": "chat.example.com", "address": "203.0.113.11", "mode": "vpn"},
            {"id": "conn-3", "process": "Игра", "domain": "game.example.com", "address": "203.0.113.12", "mode": "direct"},
            {"id": "conn-4", "process": "Обновления", "domain": "update.example.com", "address": "203.0.113.13", "mode": "blocked"}
        ]}),
    );
    map.insert(
        "routes.list",
        json!({"routes": [
            {"id": "route-1", "name": "Маршрут 1", "nodes": ["Узел 1", "Узел 2"], "domain": "example.com"},
            {"id": "route-2", "name": "Маршрут 2", "nodes": ["Узел 1", "Узел 3"], "domain": "chat.example.com"}
        ]}),
    );
    map.insert(
        "networks.list",
        json!({"networks": [
            {"id": "net-1", "name": "Локальная сеть", "cidr": "192.0.2.0/24"},
            {"id": "net-2", "name": "Тестовая сеть", "cidr": "198.51.100.0/24"}
        ]}),
    );
    map.insert(
        "settings.get",
        json!({"config_rev": 12, "autostart": false, "language": "ru"}),
    );
    map.insert(
        "modules.list",
        json!({"modules": [
            {"id": "zapret", "name": "Zapret", "enabled": true},
            {"id": "tun", "name": "TUN", "enabled": true},
            {"id": "dns", "name": "DNS", "enabled": true}
        ]}),
    );
    map.insert(
        "health.get",
        json!({
            "status": "ok",
            "checked_at": 1767139200,
            "checks": [
                {"name": "связь", "status": "ok"},
                {"name": "dns", "status": "ok"}
            ],
        }),
    );
    map.insert(
        "jobs.list",
        json!({"jobs": [
            {"id": "job-1", "kind": "update", "status": "idle"},
            {"id": "job-2", "kind": "check", "status": "idle"}
        ]}),
    );
    map.insert(
        "quality.nodes",
        json!({"nodes": [
            {"id": "node-1", "name": "Узел 1", "latency_ms": 12, "loss_pct": 0},
            {"id": "node-2", "name": "Узел 2", "latency_ms": 18, "loss_pct": 0},
            {"id": "node-3", "name": "Узел 3", "latency_ms": 25, "loss_pct": 1}
        ]}),
    );
    map.insert(
        "quality.history",
        json!({"metric": "latency_ms", "points": [
            {"t": 1767139140, "value": 12},
            {"t": 1767139200, "value": 14}
        ]}),
    );
    map.insert(
        "updater.status",
        json!({
            "state": "idle",
            "current_version": "1.0.0-fixture",
            "latest_version": "1.0.0-fixture",
        }),
    );
    map
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::model;

    /// Ключи снимка — ровно serde-поля `StateSnapshot` (сериализация initial()).
    #[test]
    fn snapshot_keys_match_state_snapshot_serde() {
        let expected = serde_json::to_value(state::StateSnapshot::initial()).unwrap();
        let got = snapshot();
        let mut expected_keys: Vec<_> = expected
            .as_object()
            .unwrap()
            .keys()
            .map(String::as_str)
            .collect();
        expected_keys.sort_unstable();
        let mut got_keys: Vec<_> = got
            .as_object()
            .unwrap()
            .keys()
            .map(String::as_str)
            .collect();
        got_keys.sort_unstable();
        assert_eq!(got_keys, expected_keys);
    }

    #[test]
    fn snapshot_values_consistent_with_data() {
        let snap = snapshot();
        let data = data();
        // Активный профиль снимка есть в profiles.list и тот же по имени.
        let profiles = data["profiles.list"]["profiles"].as_array().unwrap();
        let snap_profile = &snap["profile"];
        let found = profiles.iter().find(|p| p["id"] == snap_profile["id"]);
        assert!(found.is_some(), "профиль снимка есть в profiles.list");
        assert_eq!(found.unwrap()["name"], snap_profile["name"]);
        assert!(found.unwrap()["active"].as_bool().unwrap());
        // config_rev согласован.
        assert_eq!(snap["config_rev"], json!(12));
        assert_eq!(data["settings.get"]["config_rev"], json!(12));
        assert_eq!(data["routing.state"]["config_rev"], json!(12));
        assert_eq!(data["state.get"]["config_rev"], json!(12));
        // instance_id согласован.
        assert_eq!(snap["instance_id"], data["core.hello"]["instance_id"]);
        // Сеанс: снимок running — state.get тоже.
        assert_eq!(snap["session"], json!("running"));
        assert_eq!(data["state.get"]["connection"]["status"], json!("running"));
    }

    #[test]
    fn all_json_roundtrips() {
        let snap = snapshot();
        let text = serde_json::to_string(&snap).unwrap();
        assert!(serde_json::from_str::<Value>(&text).is_ok());
        for (method, value) in data() {
            let text = serde_json::to_string(&value).unwrap();
            assert!(serde_json::from_str::<Value>(&text).is_ok(), "{method}");
            assert!(value.is_object(), "{method} — объект");
        }
    }

    #[test]
    fn screen_ids_48_unique() {
        assert_eq!(SCREEN_IDS.len(), 48);
        let mut sorted: Vec<_> = SCREEN_IDS.to_vec();
        sorted.sort_unstable();
        let unique: Vec<_> = sorted.iter().collect();
        let mut dedup = unique.clone();
        dedup.dedup();
        assert_eq!(dedup.len(), 48, "id уникальны");
        for id in SCREEN_IDS {
            assert_eq!(id.len(), 2, "формат «NN»: {id}");
            assert!(id.chars().all(|c| c.is_ascii_digit()), "только цифры: {id}");
        }
        assert_eq!(SCREEN_IDS[0], "01");
        assert_eq!(SCREEN_IDS[47], "48");
    }

    /// Снимок 40: те же ключи, что у `snapshot()`, но сеанс stopped и
    /// режим automatic; профиль активен и совпадает с `profiles.list`.
    #[test]
    fn snapshot_stopped_valid() {
        let snap = snapshot_stopped();
        let mut keys: Vec<&str> = snap
            .as_object()
            .unwrap()
            .keys()
            .map(String::as_str)
            .collect();
        keys.sort_unstable();
        let initial = serde_json::to_value(state::StateSnapshot::initial()).unwrap();
        let mut expected: Vec<&str> = initial
            .as_object()
            .unwrap()
            .keys()
            .map(String::as_str)
            .collect();
        expected.sort_unstable();
        assert_eq!(keys, expected);
        assert_eq!(snap["link"], json!("connected"));
        assert_eq!(snap["session"], json!("stopped"));
        assert_eq!(snap["routing_mode"], json!("automatic"));
        assert_eq!(snap["profile"]["name"], json!("Повседневный"));
        assert!(model::screen_40(&snap["link"], &snap["session"]));
    }

    #[test]
    fn deterministic_between_calls() {
        assert_eq!(snapshot(), snapshot());
        assert_eq!(data(), data());
        assert_eq!(screen_02(), screen_02());
        assert_eq!(profiles03(), profiles03());
        assert_eq!(screen_04(), screen_04());
        assert_eq!(screen_05(), screen_05());
        assert_eq!(screen_06(), screen_06());
        assert_eq!(screen_07(), screen_07());
        assert_eq!(screen_08(), screen_08());
        assert_eq!(screen_09(), screen_09());
    }

    /// Фикстура экрана 09: шесть сервисов в порядке эталона (видимые и два
    /// скрытых), статусы needs_check/needs_check/available×4, время 14:32.
    #[test]
    fn screen_09_fixture_values() {
        let fixture = screen_09();
        let rows = fixture["rows"].as_array().unwrap();
        assert_eq!(rows.len(), 6);
        let names: Vec<&str> = rows
            .iter()
            .map(|row| row["name"].as_str().unwrap())
            .collect();
        assert_eq!(
            names,
            [
                "YouTube",
                "Discord",
                "Telegram",
                "Steam",
                "WWW",
                "Рабочий портал"
            ]
        );
        let statuses: Vec<&str> = rows
            .iter()
            .map(|row| row["status"].as_str().unwrap())
            .collect();
        assert_eq!(
            statuses,
            [
                "needs_check",
                "needs_check",
                "available",
                "available",
                "available",
                "available"
            ]
        );
        assert!(rows[0]["hidden"].is_null(), "видимые — без флага");
        assert_eq!(rows[4]["hidden"], json!(true));
        assert_eq!(rows[5]["hidden"], json!(true));
        assert_eq!(fixture["last_at"], json!("14:32"));
    }

    /// Фикстура экрана 08: пять пакетов в порядке эталона, статусы
    /// installed/current, типы core/component/driver/module, выбор
    /// wintun=true/extra=false, заметка про разрешение Windows.
    #[test]
    fn screen_08_fixture_values() {
        let fixture = screen_08();
        let packages = fixture["packages"].as_array().unwrap();
        assert_eq!(packages.len(), 5);
        let ids: Vec<&str> = packages
            .iter()
            .map(|package| package["id"].as_str().unwrap())
            .collect();
        assert_eq!(ids, ["core", "xray", "zapret2", "wintun", "extra"]);
        let kinds: Vec<&str> = packages
            .iter()
            .map(|package| package["kind"].as_str().unwrap())
            .collect();
        assert_eq!(
            kinds,
            ["core", "component", "component", "driver", "module"]
        );
        for package in packages {
            assert!(package["name"].as_str().unwrap().len() > 2);
            assert!(package["subtitle"].as_str().unwrap().len() > 2);
            assert!(package["short"].as_str().unwrap().len() > 2);
            assert!(package["installed"].is_boolean());
            assert!(package["current"].is_boolean());
        }
        assert_eq!(packages[0]["current"], json!(true));
        assert_eq!(packages[3]["installed"], json!(false));
        assert_eq!(fixture["selected"]["wintun"], json!(true));
        assert_eq!(fixture["selected"]["extra"], json!(false));
        assert!(fixture["note"].as_str().unwrap().len() > 10);
    }

    /// Фикстура экрана 07: пять компонентов в порядке эталона, статусы
    /// running/running/running/stopped/not_installed, подписи непустые.
    #[test]
    fn screen_07_fixture_values() {
        let fixture = screen_07();
        let modules = fixture["modules"].as_array().unwrap();
        assert_eq!(modules.len(), 5);
        let ids: Vec<&str> = modules
            .iter()
            .map(|module| module["id"].as_str().unwrap())
            .collect();
        assert_eq!(ids, ["xray", "zapret2", "tgws", "sing-box", "wintun"]);
        let statuses: Vec<&str> = modules
            .iter()
            .map(|module| module["status"].as_str().unwrap())
            .collect();
        assert_eq!(
            statuses,
            ["running", "running", "running", "stopped", "not_installed"]
        );
        for module in modules {
            assert!(module["subtitle"].as_str().unwrap().len() > 2);
            assert!(module["detail_state"].as_str().unwrap().len() > 1);
            assert!(module["detail_control"].as_str().unwrap().len() > 1);
        }
        assert_eq!(modules[1]["name"], json!("zapret2"));
        assert_eq!(modules[1]["detail_dependents"], json!("YouTube, Discord"));
    }

    /// Фикстура экрана 06: четыре узла в порядке эталона, статусы
    /// ping/ping/unchecked/unavailable, счётчик «1 / 3», подписка
    /// (ТЗ §3.3): имя, хост, подписи времени и интервал.
    #[test]
    fn screen_06_fixture_values() {
        let fixture = screen_06();
        let nodes = fixture["nodes"].as_array().unwrap();
        assert_eq!(nodes.len(), 4);
        let statuses: Vec<&str> = nodes
            .iter()
            .map(|node| node["status"].as_str().unwrap())
            .collect();
        assert_eq!(statuses, ["ping", "ping", "unchecked", "unavailable"]);
        assert_eq!(nodes[0]["name"], json!("Франкфурт"));
        assert_eq!(nodes[0]["ping_ms"], json!(47));
        assert_eq!(nodes[1]["ping_ms"], json!(62));
        assert_eq!(fixture["auto_select"], json!(true));
        assert_eq!(fixture["ready_count"], json!(1));
        assert_eq!(fixture["total_count"], json!(3));
        let sub = &fixture["subscription"];
        assert_eq!(sub["name"], json!("Подписка"));
        assert_eq!(sub["host"], json!("example.org"));
        assert_eq!(sub["last_ok_label"], json!("Обновлена сегодня"));
        assert_eq!(sub["next_label"], json!("Следующая через 24 ч"));
        assert_eq!(sub["enabled"], json!(true));
        assert_eq!(sub["interval_hours"], json!(24));
    }

    /// Фикстура экрана 05: пять правил в порядке эталона, у каждого
    /// название/подпись/список действий; у «Рабочего портала» есть адрес.
    #[test]
    fn screen_05_fixture_values() {
        let fixture = screen_05();
        let rules = fixture["rules"].as_array().unwrap();
        assert_eq!(rules.len(), 5);
        let titles: Vec<&str> = rules
            .iter()
            .map(|rule| rule["title"].as_str().unwrap())
            .collect();
        assert_eq!(
            titles,
            ["YouTube", "Discord", "Telegram", "Рабочий портал", "Steam"]
        );
        for rule in rules {
            assert!(rule["subtitle"].as_str().unwrap().len() > 2);
            let actions = rule["actions"].as_array().unwrap();
            assert!(!actions.is_empty());
            assert!(rule["action_idx"].as_u64().unwrap() < actions.len() as u64);
        }
        // У Telegram первое действие — «Мост Telegram» (эталон).
        assert_eq!(rules[2]["actions"][0], json!("Мост Telegram"));
        assert_eq!(rules[3]["address"], json!("portal.example.org"));
    }

    /// Фикстура экрана 04: чипы по три/четыре варианта, значения по
    /// умолчанию и инфотекст непустые.
    #[test]
    fn screen_04_fixture_values() {
        let fixture = screen_04();
        let checks = fixture["checks"].as_array().unwrap();
        let unknown = fixture["unknown"].as_array().unwrap();
        assert_eq!(checks.len(), 3);
        assert_eq!(unknown.len(), 4);
        assert!(fixture["info"].as_str().unwrap().len() > 10);
        assert_eq!(fixture["checks_default"], json!(1));
        assert_eq!(fixture["unknown_default"], json!(0));
        assert_eq!(fixture["fallback_default"], json!(true));
        assert_eq!(fixture["ask_default"], json!(false));
    }

    /// Фикстура экрана 03: шесть шаблонов в порядке эталона, у каждого
    /// описание и объяснение; свой профиль один и закреплён.
    #[test]
    fn screen_03_fixture_values() {
        let fixture = profiles03();
        let templates = fixture["templates"].as_array().unwrap();
        assert_eq!(templates.len(), 6);
        let ids: Vec<&str> = templates
            .iter()
            .map(|template| template["id"].as_str().unwrap())
            .collect();
        assert_eq!(
            ids,
            [
                "povsednevny",
                "igrovoy",
                "striming",
                "rabochiy",
                "tolko-vpn",
                "bez-vpn"
            ]
        );
        assert_eq!(templates[0]["name"], json!("Повседневный"));
        for template in templates {
            assert!(template["description"].as_str().unwrap().len() > 10);
            assert!(template["explain"].as_str().unwrap().len() > 10);
            assert!(!template["icon"].as_str().unwrap().is_empty());
        }
        let own = fixture["own"].as_array().unwrap();
        assert_eq!(own.len(), 1);
        assert_eq!(own[0]["name"], json!("Игры с друзьями"));
        assert_eq!(own[0]["pinned"], json!(true));
    }

    /// Диалог 30 (ТЗ R39): строки «Игрового» — как в эталоне 30.png; у
    /// остальных шаблонов каталога 1–3 строки; неизвестный шаблон — пусто.
    #[test]
    fn profile_changes_rows() {
        assert_eq!(
            profile_changes("igrovoy"),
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
        for template in profiles03()["templates"].as_array().unwrap() {
            let kind = template["id"].as_str().unwrap();
            let rows = profile_changes(kind);
            assert!(!rows.is_empty() && rows.len() <= 3, "{kind}");
        }
        assert!(profile_changes("unknown").is_empty());
        assert_eq!(
            profile_switch_title("igrovoy"),
            "Переход на игровой профиль"
        );
        assert_eq!(
            profile_switch_title("striming"),
            "Переход на профиль «Стриминг»"
        );
        assert_eq!(
            profile_switch_title("unknown"),
            "Переход на профиль «unknown»"
        );
    }

    /// Фикстура экрана 02: uptime 84 мин, три изменения, режим automatic.
    #[test]
    fn screen_02_fixture_values() {
        let fixture = screen_02();
        assert_eq!(fixture["uptime_sec"], json!(5040));
        assert_eq!(fixture["capture"], json!("Системный прокси"));
        assert_eq!(fixture["vpn_latency"], json!("47 мс"));
        let events = fixture["events"].as_array().unwrap();
        assert_eq!(events.len(), 3);
        assert_eq!(events[0]["right_ok"], json!(false));
        assert_eq!(events[1]["right_ok"], json!(true));
        assert_eq!(events[2]["caption"], json!(""));
    }

    /// Фикстура экрана 12: 19 строк T01–T19 (T01–T04 со статусами), каталог
    /// стенда и заметка про изолированные данные.
    #[test]
    fn screen_12_fixture_values() {
        let fixture = screen_12();
        let rows = fixture["rows"].as_array().unwrap();
        assert_eq!(rows.len(), 19);
        assert_eq!(rows[0]["code"], json!("T01"));
        assert_eq!(rows[0]["state"], json!("passed"));
        assert_eq!(rows[2]["state"], json!("blocked"));
        assert_eq!(rows[3]["state"], json!("pending"));
        assert!(rows[4]["state"].is_null());
        assert_eq!(rows[18]["code"], json!("T19"));
        assert_eq!(rows[4]["title"], json!("Смена профиля"));
        assert_eq!(fixture["catalog"], json!("D:/BypassLab/test-data"));
        assert!(fixture["note"].as_str().unwrap().contains("Изолированные"));
    }

    /// Фикстура экрана 24: 13 типов плиток, пресеты 2/3/3/4, библиотека —
    /// четыре строки; все kind пресетов есть среди типов.
    #[test]
    fn screen_24_fixture_values() {
        let fixture = screen_24();
        let types = fixture["tile_types"].as_array().unwrap();
        assert_eq!(types.len(), 13);
        let kinds: Vec<&str> = types
            .iter()
            .map(|type_| type_["kind"].as_str().unwrap())
            .collect();
        let unique: std::collections::BTreeSet<&str> = kinds.iter().copied().collect();
        assert_eq!(unique.len(), 13, "kind уникальны");
        for type_ in types {
            assert!(type_["title"].as_str().unwrap().len() > 2);
        }
        let presets = fixture["presets"].as_array().unwrap();
        assert_eq!(presets.len(), 4);
        let counts: Vec<usize> = presets
            .iter()
            .map(|preset| preset["tiles"].as_array().unwrap().len())
            .collect();
        assert_eq!(counts, [2, 3, 3, 4]);
        let ids: Vec<&str> = presets
            .iter()
            .map(|preset| preset["id"].as_str().unwrap())
            .collect();
        assert_eq!(ids, ["minimum", "simple", "my-profiles", "diagnostics"]);
        for preset in presets {
            for kind in preset["tiles"].as_array().unwrap() {
                assert!(
                    kinds.contains(&kind.as_str().unwrap()),
                    "kind пресета есть среди типов: {kind}"
                );
            }
        }
        assert_eq!(fixture["library"].as_array().unwrap().len(), 4);
    }

    /// Секретов нет: подстрок `token|password|secret|api_key` в JSON нет вовсе
    /// (regex-crate не добавляем — проверка подстрокой эквивалентна для этих данных).
    #[test]
    fn no_secret_strings() {
        let mut all = serde_json::to_string(&snapshot()).unwrap();
        for (_, value) in data() {
            all.push_str(&serde_json::to_string(&value).unwrap());
        }
        all.push_str(&serde_json::to_string(&profiles03()).unwrap());
        all.push_str(&serde_json::to_string(&screen_04()).unwrap());
        all.push_str(&serde_json::to_string(&screen_07()).unwrap());
        all.push_str(&serde_json::to_string(&screen_08()).unwrap());
        let lower = all.to_lowercase();
        for needle in ["token", "password", "secret", "api_key"] {
            assert!(!lower.contains(needle), "секретная подстрока: {needle}");
        }
    }

    /// Подписи экрана 17 из фикстуры совпадают с дефолтами модели и
    /// эталоном 17.png (ТЗ R46).
    #[test]
    fn screen_17_fixture_matches_model_defaults() {
        let fixture = screen_17();
        let data = model::screen_17_data(None, "2.4.1", true);
        assert_eq!(
            fixture["tray"].as_str().unwrap(),
            "Установлена последняя версия"
        );
        assert_eq!(
            fixture["core"].as_str().unwrap(),
            model::SCREEN17_CORE_DEFAULT
        );
        assert_eq!(
            fixture["components"].as_str().unwrap(),
            model::SCREEN17_COMPONENTS_DEFAULT
        );
        assert_eq!(fixture["auto_check"].as_bool().unwrap(), data.auto_check);
    }

    /// Фикстура 46 — ход стадии 3 из 5 с процентом (эталон 46.png, ТЗ R46).
    #[test]
    fn screen_46_fixture_stage_and_percent() {
        let fixture = screen_46();
        assert_eq!(fixture["state"].as_str().unwrap(), "running");
        assert_eq!(fixture["stage"].as_u64().unwrap(), 3);
        assert_eq!(fixture["stage_total"].as_u64().unwrap(), 5);
        assert_eq!(fixture["percent"].as_u64().unwrap(), 45);
    }

    /// Фикстура 47: значения эталона 47.png; домен совпадает с адресом
    /// строки «Рабочий портал» экрана 05, путь — «Только VPN» (ТЗ R47).
    #[test]
    fn screen_47_fixture_matches_screen_05_row() {
        let fixture = screen_47();
        assert_eq!(fixture["name"].as_str().unwrap(), "Рабочий портал");
        assert_eq!(fixture["domain"].as_str().unwrap(), "portal.example.org");
        assert_eq!(fixture["path"].as_u64().unwrap(), 3);
        assert!(fixture["pin"].as_bool().unwrap());
        let fixture05 = screen_05();
        let address = fixture05["rules"]
            .as_array()
            .and_then(|rules| {
                rules.iter().find_map(|rule| {
                    (rule["id"].as_str() == Some("work-portal"))
                        .then(|| rule["address"].as_str().unwrap_or_default())
                })
            })
            .unwrap_or_default();
        assert_eq!(address, fixture["domain"].as_str().unwrap());
        assert_eq!(
            model::WHY_CONNECTIONS[fixture["path"].as_u64().unwrap() as usize],
            "Только VPN"
        );
    }
}
