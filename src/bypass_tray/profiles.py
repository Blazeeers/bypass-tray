"""Профили игр и стримов: один клик вместо ручного набора маршрутов.

Профиль — это готовый набор: куда вести домены (напрямую, через прокси,
под zapret или через TUN), какие порты открыть, нужен ли игровой фильтр
zapret или режим YouTube WS. Маршруты профиля хранятся отдельно от
пользовательских: в конфиге есть ``profile_routes``, и при выключении
профиля удаляются только его собственные записи из ``xray_routes``.

Модуль чистый: функции принимают конфиг и возвращают новый словарь, ничего
не пишут на диск. Файлы ``utils\\*.enabled`` и перезапуск сервисов остаются
за вызывающим (мастер и панель).
"""

from __future__ import annotations

from . import config, routes

#: Виды профилей и способы доставки трафика.
PROFILE_KINDS = ("launcher", "voice", "video", "stream", "game")
PROFILE_PATHS = ("direct", "zapret", "proxy", "tun")
PROFILE_LEVELS = ("beginner", "advanced")


def _steam_domains() -> list[str]:
    """Steam direct-домены из умолчаний конфига, без повторов."""
    names: list[str] = []
    for raw in config.DEFAULTS.get("xray_direct_domains") or []:
        name = routes.normalize_user_domain(raw)
        if name and name not in names:
            names.append(name)
    return names


#: Каталог профилей. Домены — только имена хостов (``routes.is_valid_domain``).
PROFILES: list[dict] = [
    {
        "id": "steam",
        "title": "Steam",
        "platform": "PC",
        "kind": "launcher",
        "level": "beginner",
        "path": "direct",
        "domains_direct": _steam_domains(),
        "domains_proxy": [],
        "ports": {"tcp": ["80", "443"], "udp": ["27015-27050"]},
        "game_filter": None,
        "youtube_ws": None,
        "droute": False,
        "tun": {"required": False,
                "reason": "CDN и CM Steam работают напрямую, TUN не нужен"},
        "verify": ["steampowered.com", "steamcommunity.com"],
        "notes": "CDN/CM только direct: Steam плохо работает через прокси.",
        "why": "CDN и CM Steam плохо работают через прокси, поэтому домены "
               "ведутся напрямую.",
        "explain": "Включает direct-маршруты Steam: магазин, сообщество "
                   "и загрузки идут мимо VPN.",
        "needs": [],
        "limits": ["не обходит блокировку самих CDN Steam, если провайдер "
                   "режет их напрямую"],
    },
    {
        "id": "discord",
        "title": "Discord",
        "platform": "PC",
        "kind": "voice",
        "level": "beginner",
        "path": "zapret",
        "domains_direct": [],
        "domains_proxy": [],
        "ports": {"tcp": ["443"], "udp": ["50000-65535"]},
        "game_filter": None,
        "youtube_ws": None,
        "droute": False,
        "tun": {"required": False,
                "reason": "Discord идёт через zapret — TUN и Droute не нужны"},
        "verify": ["discord.com"],
        "notes": "Голос — UDP: его обрабатывают секции Discord Voice в стратегии zapret. Droute/TUN для голоса не нужны.",
        "why": "Через VPN Discord теряет голос: UDP режется, а DPI обходит zapret — его "
               "секции Discord Voice работают напрямую.",
        "explain": "Оставляет домены Discord прямым каналом и полагается на "
                   "секции Discord в стратегии zapret.",
        "needs": ["запущенная служба zapret со стратегией, где есть Discord"],
        "limits": ["если провайдер режет голосовой UDP мимо обхода DPI, понадобится Droute или полный TUN"],
    },
    {
        "id": "youtube",
        "title": "YouTube",
        "platform": "PC",
        "kind": "video",
        "level": "beginner",
        "path": "zapret",
        "domains_direct": [],
        "domains_proxy": [],
        "ports": {"tcp": ["443"]},
        "game_filter": None,
        "youtube_ws": "ws-disorder",
        "droute": False,
        "tun": {"required": False, "reason": "YouTube идёт под zapret"},
        "verify": ["youtube.com"],
        "notes": "Видео и трансляции — режим YouTube WS.",
        "why": "YouTube режется по TLS/QUIC, zapret обходит это без VPN.",
        "explain": "Включает zapret и режим YouTube WS (ws-disorder) "
                   "для видео и трансляций.",
        "needs": ["установлен zapret", "права администратора для службы zapret"],
        "limits": ["TUN выключает zapret: при полном туннеле режим "
                   "YouTube WS не работает"],
    },
    {
        "id": "twitch",
        "title": "Twitch",
        "platform": "PC",
        "kind": "stream",
        "level": "beginner",
        "path": "zapret",
        "domains_direct": [],
        "domains_proxy": ["twitch.tv", "ttvnw.net"],
        "ports": {"tcp": ["443"]},
        "game_filter": None,
        "youtube_ws": None,
        "droute": False,
        "tun": {"required": False, "reason": "zapret справляется со стримами"},
        "verify": ["twitch.tv"],
        "notes": "Стримы и чат — под zapret; VPN не обязателен.",
        "why": "Стримы Twitch стабильнее под zapret, VPN для них не обязателен.",
        "explain": "Включает zapret, домены Twitch ведёт через прокси "
                   "на TCP 443.",
        "needs": ["установлен zapret", "прокси Xray для доменов Twitch"],
        "limits": ["если zapret не справляется с плеером, нужен прокси "
                   "или TUN"],
    },
    {
        "id": "roblox",
        "title": "Roblox",
        "platform": "PC",
        "kind": "game",
        "level": "beginner",
        "path": "zapret",
        "domains_direct": [],
        "domains_proxy": ["roblox.com", "rbxcdn.com"],
        "ports": {"udp": ["1024-65535"]},
        "game_filter": "udp",
        "youtube_ws": None,
        "droute": False,
        "tun": {"required": False,
                "reason": "сначала игровой фильтр UDP; если UDP не проходит — TUN"},
        "verify": ["roblox.com"],
        "notes": "Сначала UDP-фильтр; не помогло — включите TUN.",
        "why": "Roblox рвётся по UDP: сначала игровой фильтр zapret, "
               "TUN — запасной вариант.",
        "explain": "Включает UDP-фильтр zapret для Roblox, домены ведёт "
                   "через прокси.",
        "needs": ["установлен zapret", "UDP-фильтр zapret"],
        "limits": ["если UDP не проходит, фильтр не поможет — нужен TUN"],
    },
    {
        "id": "epic",
        "title": "Epic Games",
        "platform": "PC",
        "kind": "launcher",
        "level": "beginner",
        "path": "direct",
        "domains_direct": ["epicgames.com", "epicgames.dev", "unrealengine.com",
                           "epicgamescdn.com"],
        "domains_proxy": [],
        "ports": {"tcp": ["80", "443"]},
        "game_filter": None,
        "youtube_ws": None,
        "droute": False,
        "tun": {"required": False, "reason": "лаунчер работает напрямую"},
        "verify": ["epicgames.com"],
        "notes": "Загрузки идут с CDN напрямую.",
        "why": "Лаунчер и CDN Epic работают напрямую, прокси только мешает "
               "загрузкам.",
        "explain": "Включает direct-маршруты Epic и Unreal Engine.",
        "needs": [],
        "limits": ["не обходит блокировку самих CDN Epic"],
    },
    {
        "id": "gog",
        "title": "GOG",
        "platform": "PC",
        "kind": "launcher",
        "level": "beginner",
        "path": "direct",
        "domains_direct": ["gog.com", "gog-statics.com", "gogcdn.net"],
        "domains_proxy": [],
        "ports": {"tcp": ["80", "443"]},
        "game_filter": None,
        "youtube_ws": None,
        "droute": False,
        "tun": {"required": False, "reason": "лаунчер работает напрямую"},
        "verify": ["gog.com"],
        "notes": "GOG Galaxy и CDN — напрямую.",
        "why": "GOG Galaxy и его CDN доступны напрямую, прокси не нужен.",
        "explain": "Включает direct-маршруты GOG.",
        "needs": [],
        "limits": ["не ускоряет загрузки, если CDN режется провайдером"],
    },
    {
        "id": "battlenet",
        "title": "Battle.net",
        "platform": "PC",
        "kind": "launcher",
        "level": "beginner",
        "path": "zapret",
        "domains_direct": [],
        "domains_proxy": ["battle.net", "blizzard.com", "blzstatic.cn"],
        "ports": {"tcp": ["1119", "3724", "443"], "udp": ["1119"]},
        "game_filter": "tcp",
        "youtube_ws": None,
        "droute": False,
        "tun": {"required": False, "reason": "лаунчер и игры идут под zapret"},
        "verify": ["battle.net"],
        "notes": "TCP-фильтр для лаунчера и игр.",
        "why": "Лаунчер и игры Battle.net стабильнее под zapret "
               "с TCP-фильтром.",
        "explain": "Включает TCP-фильтр zapret, домены Battle.net ведёт "
                   "через прокси.",
        "needs": ["установлен zapret", "прокси Xray для доменов Blizzard"],
        "limits": ["без TCP-фильтра лаунчер может не авторизоваться"],
    },
    {
        "id": "ea",
        "title": "EA app",
        "platform": "PC",
        "kind": "launcher",
        "level": "beginner",
        "path": "direct",
        "domains_direct": ["ea.com", "origin.com",
                           "eaassets-a.akamaihd.net"],
        "domains_proxy": [],
        "ports": {"tcp": ["80", "443"]},
        "game_filter": None,
        "youtube_ws": None,
        "droute": False,
        "tun": {"required": False, "reason": "лаунчер работает напрямую"},
        "verify": ["ea.com"],
        "notes": "EA app и загрузки — напрямую.",
        "why": "EA app и его CDN работают напрямую, прокси мешает загрузкам.",
        "explain": "Включает direct-маршруты EA и Origin.",
        "needs": [],
        "limits": ["не обходит блокировку самих CDN EA"],
    },
    {
        "id": "ubisoft",
        "title": "Ubisoft Connect",
        "platform": "PC",
        "kind": "launcher",
        "level": "beginner",
        "path": "direct",
        "domains_direct": ["ubisoft.com", "ubi.com", "ubisoftconnect.com"],
        "domains_proxy": [],
        "ports": {"tcp": ["80", "443"]},
        "game_filter": None,
        "youtube_ws": None,
        "droute": False,
        "tun": {"required": False, "reason": "лаунчер работает напрямую"},
        "verify": ["ubisoft.com"],
        "notes": "Ubisoft Connect — напрямую.",
        "why": "Ubisoft Connect и загрузки работают напрямую.",
        "explain": "Включает direct-маршруты Ubisoft и открывает TCP 80/443.",
        "needs": ["Xray с правилами direct"],
        "limits": ["не обходит блокировку самих CDN Ubisoft"],
    },
    {
        "id": "minecraft",
        "title": "Minecraft",
        "platform": "PC",
        "kind": "game",
        "level": "beginner",
        "path": "direct",
        "domains_direct": ["minecraft.net", "mojang.com"],
        "domains_proxy": [],
        "ports": {"tcp": ["25565", "443"]},
        "game_filter": None,
        "youtube_ws": None,
        "droute": False,
        "tun": {"required": False, "reason": "серверы Minecraft доступны напрямую"},
        "verify": ["minecraft.net"],
        "notes": "Серверы и авторизация — напрямую, порт 25565.",
        "why": "Серверы и авторизация Minecraft доступны напрямую.",
        "explain": "Включает direct-маршруты Mojang и Minecraft, "
                   "открывает TCP 25565/443.",
        "needs": ["Xray с правилами direct"],
        "limits": ["не помогает на серверах, заблокированных провайдером"],
    },
    {
        "id": "vkplay",
        "title": "VK Play",
        "platform": "PC",
        "kind": "launcher",
        "level": "beginner",
        "path": "zapret",
        "domains_direct": [],
        "domains_proxy": ["vkplay.ru", "vk.com", "my.games"],
        "ports": {"tcp": ["80", "443"]},
        "game_filter": "tcp",
        "youtube_ws": None,
        "droute": False,
        "tun": {"required": False, "reason": "лаунчер идёт под zapret"},
        "verify": ["vkplay.ru"],
        "notes": "Лаунчер и магазин — под zapret, TCP-фильтр.",
        "why": "Лаунчер и магазин VK Play идут под zapret с TCP-фильтром.",
        "explain": "Включает TCP-фильтр zapret, домены vkplay.ru, vk.com "
                   "и my.games ведёт через прокси.",
        "needs": ["установлен zapret", "прокси Xray для доменов VK"],
        "limits": ["если VK требует российский IP, прокси не подходит"],
    },
    {
        "id": "riot",
        "title": "Riot Games",
        "platform": "PC",
        "kind": "game",
        "level": "advanced",
        "path": "tun",
        "domains_direct": [],
        "domains_proxy": ["riotgames.com", "leagueoflegends.com",
                          "valorant.com"],
        "ports": {"tcp": ["443"], "udp": ["5000-5500"]},
        "game_filter": "udp",
        "youtube_ws": None,
        "droute": False,
        "tun": {"required": True,
                "reason": "Vanguard и античиты требуют полный туннель"},
        "verify": ["riotgames.com"],
        "notes": "Античиты могут блокировать WinDivert и Droute: надёжен только TUN.",
        "why": "Античиты Vanguard блокируют WinDivert и Droute — надёжен "
               "только полный туннель.",
        "explain": "Требует TUN: домены Riot идут через прокси, TCP 443 "
                   "и UDP 5000–5500 — внутри туннеля.",
        "needs": ["полный туннель (TUN)", "рабочий VPN-сервер"],
        "limits": ["TUN выключает zapret на время игры",
                   "Vanguard может не пустить и туннель — проверяйте "
                   "после обновлений игры"],
    },
    {
        "id": "obs",
        "title": "OBS Studio",
        "platform": "PC",
        "kind": "stream",
        "level": "advanced",
        "path": "tun",
        "domains_direct": [],
        "domains_proxy": [],
        "ports": {"tcp": ["1935", "443"]},
        "game_filter": None,
        "youtube_ws": None,
        "droute": False,
        "tun": {"required": True,
                "reason": "OBS не умеет прокси; RTMPS/443 иногда через zapret, "
                          "RTMP/1935 — только TUN"},
        "verify": [],
        "notes": "TUN выключает zapret: пока идёт стрим, обход идёт туннелем.",
        "why": "OBS не умеет системный прокси: RTMP на 1935 идёт только "
               "через TUN.",
        "explain": "Требует TUN и открывает TCP 1935/443 для RTMP(S).",
        "needs": ["полный туннель (TUN)", "рабочий VPN-сервер"],
        "limits": ["TUN выключает zapret: пока идёт стрим, обход идёт "
                   "туннелем"],
    },
]

_PROFILE_BY_ID: dict[str, dict] = {item["id"]: item for item in PROFILES}

#: Что перезапустить после включения/выключения профиля.
_RESTART_BY_PATH = {
    "direct": (),
    "zapret": ("zapret",),
    "proxy": ("xray",),
    "tun": ("tun",),
}


def get(profile_id) -> dict | None:
    """Профиль по id или ``None``."""
    return _PROFILE_BY_ID.get(str(profile_id or "").strip())


def _cfg_dict(cfg) -> dict:
    return cfg if isinstance(cfg, dict) else {}


def tun_active(cfg) -> bool:
    """Включён ли полный туннель в конфиге."""
    return bool(_cfg_dict(cfg).get("tun_enabled"))


def enabled(cfg) -> list[str]:
    """id включённых профилей — известных каталогу, по порядку конфига."""
    raw = _cfg_dict(cfg).get("profiles")
    if isinstance(raw, str):
        raw = [raw]
    if not isinstance(raw, (list, tuple)):
        return []
    result: list[str] = []
    for item in raw:
        profile_id = str(item or "").strip()
        if profile_id in _PROFILE_BY_ID and profile_id not in result:
            result.append(profile_id)
    return result


def _profile_facts(profile: dict | None) -> dict:
    """Описание профиля для UI: причина, требования, ограничения, маршруты."""
    if not profile:
        return {"why": "", "needs": [], "limits": [],
                "routes": {"direct": [], "proxy": []}}
    return {
        "why": str(profile.get("why") or ""),
        "needs": [str(item) for item in profile.get("needs") or []],
        "limits": [str(item) for item in profile.get("limits") or []],
        "routes": _wanted_routes(profile),
    }


def profile_status(cfg, profile_id) -> dict:
    """Состояние профиля: включён, нужен ли TUN, работает ли он сейчас."""
    profile = get(profile_id)
    cfg = _cfg_dict(cfg)
    if profile is None:
        return {"enabled": False, "path": "", "needs_tun": False,
                "tun_active": tun_active(cfg), "works": False, "badge": "",
                "explain": "неизвестный профиль", **_profile_facts(None)}
    on = profile["id"] in enabled(cfg)
    needs_tun = bool((profile.get("tun") or {}).get("required"))
    tun_on = tun_active(cfg)
    works = on and (not needs_tun or tun_on)
    if not needs_tun:
        badge = "работает без TUN"
    elif tun_on:
        badge = "работает через TUN"
    else:
        badge = "нужен TUN"
    if not on:
        explain = "профиль выключен"
    elif works:
        explain = "профиль включён и работает"
    elif needs_tun:
        explain = "включите полный туннель (TUN)"
    else:
        explain = ""
    return {"enabled": on, "path": str(profile.get("path") or ""),
            "needs_tun": needs_tun, "tun_active": tun_on, "works": works,
            "badge": badge, "explain": explain, **_profile_facts(profile)}


def list_profiles(cfg=None) -> list[dict]:
    """Каталог профилей с включённостью, статусом и маршрутами (для панели)."""
    cfg = _cfg_dict(cfg)
    result: list[dict] = []
    for profile in PROFILES:
        item = dict(profile)
        item["enabled"] = profile["id"] in enabled(cfg)
        item["routes"] = _wanted_routes(profile)
        item["restart"] = list(_restart_for(profile))
        item["files"] = _files_for(profile)
        item["status"] = profile_status(cfg, profile["id"])
        result.append(item)
    return result


def _wanted_routes(profile: dict) -> dict[str, list[str]]:
    """Домены профиля по маршрутам; у Steam — свежие из умолчаний конфига."""
    direct = (list(_steam_domains()) if profile["id"] == "steam"
              else list(profile.get("domains_direct") or []))
    proxy = list(profile.get("domains_proxy") or [])
    return {
        "direct": [name for name in (routes.normalize_user_domain(raw)
                                     for raw in direct) if name],
        "proxy": [name for name in (routes.normalize_user_domain(raw)
                                    for raw in proxy) if name],
    }


def _restart_for(profile: dict) -> tuple[str, ...]:
    return tuple(_RESTART_BY_PATH.get(str(profile.get("path") or "direct"), ()))


def _files_for(profile: dict) -> dict:
    files: dict = {}
    if profile.get("youtube_ws"):
        files["youtube_ws"] = str(profile["youtube_ws"])
    if profile.get("game_filter"):
        files["game_filter"] = str(profile["game_filter"])
    return files


def apply_profile(cfg: dict, profile_id) -> dict:
    """Включить профиль: маршруты, файлы zapret, что перезапустить.

    Возвращает ``{"cfg", "files", "routes_add", "routes_remove", "restart",
    "warnings"}``. В ``cfg`` профиль добавляется в ``profiles``, его домены —
    в ``xray_routes`` (только отсутствующие), а собственные записи — в
    ``profile_routes``. Чужие правила не перебиваются: конфликт попадает в
    ``warnings``. Пользовательские ``xray_routes`` при выключении не тронутся
    (см. :func:`remove_profile`).
    """
    profile = get(profile_id)
    if profile is None or not isinstance(cfg, dict):
        return {"cfg": cfg, "files": {}, "routes_add": [], "routes_remove": [],
                "restart": (), "warnings": [f"неизвестный профиль: {profile_id}"]}
    merged = dict(cfg)
    profiles = [item for item in (merged.get("profiles") or [])
                if isinstance(item, str)]
    if profile["id"] not in profiles:
        profiles.append(profile["id"])
    merged["profiles"] = profiles

    wanted = _wanted_routes(profile)
    known = routes.normalise_routes(merged)
    raw_routes = merged.get("xray_routes")
    user_map = dict(raw_routes) if isinstance(raw_routes, dict) else {}
    all_routes = dict(merged.get("profile_routes") or {})
    previous = all_routes.get(profile["id"]) or {}
    owned = {
        "direct": [str(name) for name in previous.get("direct") or []],
        "proxy": [str(name) for name in previous.get("proxy") or []],
    }
    added: list[dict] = []
    removed: list[dict] = []
    warnings: list[str] = []

    def current_route(name: str) -> str:
        info = known.get(name) or {}
        return str(info.get("route") or "")

    # Сначала убираем свои записи, которых больше нет в профиле.
    for route in ("direct", "proxy"):
        kept: list[str] = []
        for name in owned[route]:
            if name in wanted[route]:
                kept.append(name)
                continue
            if current_route(name) == route:
                user_map.pop(name, None)
                removed.append({"domain": name, "route": route})
        owned[route] = kept

    # Затем добавляем недостающие: чужие маршруты не перебиваем и не
    # присваиваем — иначе выключение профиля удалило бы правило пользователя.
    for route in ("direct", "proxy"):
        for name in wanted[route]:
            existing = current_route(name)
            if existing == route:
                continue
            if existing:
                warnings.append(f"{name}: уже направлен {existing} — профиль не перебивает")
                continue
            user_map[name] = route
            owned[route].append(name)
            added.append({"domain": name, "route": route})

    merged["xray_routes"] = user_map
    all_routes[profile["id"]] = {"direct": list(owned["direct"]),
                                 "proxy": list(owned["proxy"])}
    merged["profile_routes"] = all_routes

    if (profile.get("tun") or {}).get("required") and not tun_active(merged):
        reason = str((profile.get("tun") or {}).get("reason") or "")
        if reason:
            warnings.append(reason)
    notes = str(profile.get("notes") or "")
    if "TUN выключает" in notes:
        warnings.append("TUN выключает zapret")

    return {"cfg": merged, "files": _files_for(profile), "routes_add": added,
            "routes_remove": removed, "restart": _restart_for(profile),
            "warnings": warnings}


def remove_profile(cfg: dict, profile_id) -> dict:
    """Выключить профиль: убрать только его собственные маршруты.

    Пользовательские правила ``xray_routes`` не трогаются: домен удаляется,
    только если его маршрут совпадает с тем, что записал профиль. Иначе он
    оставлен, а причина — в ``warnings``.
    """
    if not isinstance(cfg, dict):
        return {"cfg": cfg, "routes_remove": [], "restart": (),
                "warnings": ["конфиг не словарь"]}
    profile_id = str(profile_id or "").strip()
    merged = dict(cfg)
    merged["profiles"] = [item for item in (merged.get("profiles") or [])
                          if isinstance(item, str) and item != profile_id]
    all_routes = dict(merged.get("profile_routes") or {})
    owned = all_routes.pop(profile_id, None) or {}
    known = routes.normalise_routes(merged)
    raw_routes = merged.get("xray_routes")
    user_map = dict(raw_routes) if isinstance(raw_routes, dict) else {}
    removed: list[dict] = []
    warnings: list[str] = []
    for route in ("direct", "proxy"):
        for name in owned.get(route) or []:
            name = str(name)
            info = known.get(name) or {}
            if str(info.get("route") or "") == route:
                user_map.pop(name, None)
                removed.append({"domain": name, "route": route})
            else:
                warnings.append(f"{name}: маршрут изменён пользователем — оставлен")
    merged["xray_routes"] = user_map
    merged["profile_routes"] = all_routes
    profile = get(profile_id)
    restart = _restart_for(profile) if profile else ()
    return {"cfg": merged, "routes_remove": removed, "restart": restart,
            "warnings": warnings}
