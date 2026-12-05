"""Пользовательские профили: свои наборы маршрутов вместо встроенного каталога.

Профиль хранится в ``config.json`` под ключом ``custom_profiles`` — список
словарей ``{id, title, note, path, domains, ports, game_filter, youtube_ws,
droute, tun, created_at}``. ``id`` — ``custom-<8 hex>``, уникальный.

Модуль чистый: функции принимают конфиг и возвращают новый словарь, файл не
пишут. Запись ``config.json``, файлы ``utils\\*.enabled`` и перезапуск
сервисов остаются за вызывающим.

Маршруты профиля, как и у встроенных, ведутся через ``profile_routes``: при
выключении удаляются только собственные записи, пользовательские правила
``xray_routes`` не трогаются.
"""

from __future__ import annotations

import json
import re
import time
import uuid

from . import config, profiles, routes

#: Префикс и формат id пользовательского профиля.
CUSTOM_PREFIX = "custom-"
ID_RE = re.compile(r"^custom-[0-9a-f]{8}$")
#: Сколько профилей помещается в конфиг.
MAX_PROFILES = 50
#: Сколько доменов допускается в одном профиле.
MAX_DOMAINS = 200
#: Предел длины названия.
MAX_TITLE = 60
#: Предел размера текста импорта: как у вставки VPN-ссылок.
MAX_IMPORT_BYTES = 512 * 1024
#: Сколько записей принимается за один импорт.
MAX_IMPORT_ITEMS = 200

#: Куда вести трафик профиля.
PATHS = ("direct", "zapret", "vpn")

#: Что перезапустить после включения/выключения профиля. ``vpn`` — это
#: прокси-маршрут Xray (встроенные профили зовут его ``proxy``).
_RESTART_BY_PATH = {
    "direct": (),
    "zapret": ("zapret",),
    "vpn": ("xray",),
}

#: Поле профиля в хранимом виде.
_FIELDS = ("title", "note", "path", "domains", "ports", "game_filter",
           "youtube_ws", "droute", "tun")

#: Метка DNS-хоста: буквы/цифры/дефис, без дефиса по краям.
_LABEL_RE = re.compile(r"^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$")


def _as_bool(value) -> bool:
    """Флаг из правленого вручную конфига; мусор выключает, а не включает."""
    if isinstance(value, bool):
        return value
    if isinstance(value, (int, float)):
        return bool(value)
    if isinstance(value, str):
        return value.strip().lower() in ("1", "true", "yes", "on")
    return False


def new_id(taken=()) -> str:
    """Свежий id ``custom-<8 hex>``, не совпадающий с ``taken``."""
    used = {str(item) for item in taken}
    while True:
        candidate = CUSTOM_PREFIX + uuid.uuid4().hex[:8]
        if candidate not in used:
            return candidate


def _clean_domain(raw) -> tuple[str, str]:
    """Домен в каноническом виде и причина отказа (пустая — всё хорошо).

    Принимает ``*.`` в начале и ``domain:port``; кириллица переводится в
    punycode, регистр приводится к нижнему.
    """
    text = str(raw or "").strip().lower()
    if not text:
        return "", "пустой домен"
    wildcard = text.startswith("*.")
    if wildcard:
        text = text[2:]
    port = ""
    if ":" in text:
        host, _sep, raw_port = text.rpartition(":")
        if not host:
            return "", "пустой домен"
        if not raw_port.isdigit() or not 1 <= int(raw_port) <= 65535:
            return "", "порт должен быть числом 1–65535"
        port = str(int(raw_port))
        text = host
    if "." not in text or ".." in text or text.startswith(".") \
            or text.endswith("."):
        return "", "не похож на домен: нужны точки между частями"
    try:
        text = text.encode("idna").decode("ascii")
    except UnicodeError:
        return "", "не похож на домен (IDN)"
    labels = text.split(".")
    if len(text) > 253 or len(labels) < 2:
        return "", "не похож на домен"
    if any(not _LABEL_RE.match(label) for label in labels):
        return "", "не похож на домен: допустимы буквы, цифры и дефис"
    if not any(ch.isalpha() for ch in labels[-1]):
        return "", "домен верхнего уровня должен содержать буквы"
    host = text + (":" + port if port else "")
    return ("*." + host if wildcard else host), ""


def _clean_domains(value) -> tuple[list[str], list[str]]:
    """Список доменов без повторов плюс ошибки по каждому плохому."""
    if value in (None, ""):
        return [], []
    if isinstance(value, str):
        raw_items = [item for item in re.split(r"[,;\s]+", value) if item]
    elif isinstance(value, (list, tuple)):
        raw_items = list(value)
    else:
        return [], ["домены: ожидался список строк"]
    if len(raw_items) > MAX_DOMAINS:
        return [], [f"домены: не больше {MAX_DOMAINS}"]
    clean: list[str] = []
    errors: list[str] = []
    for raw in raw_items:
        name, problem = _clean_domain(raw)
        if problem:
            errors.append(f"домен «{raw}»: {problem}")
        elif name and name not in clean:
            clean.append(name)
    return clean, errors


def _clean_ports(value) -> tuple[dict, list[str]]:
    """Полосы портов TCP/UDP: та же проверка, что у game_filter."""
    if value in (None, "", {}):
        return {}, []
    if not isinstance(value, dict):
        return {}, ["порты: ожидался набор tcp/udp"]
    clean: dict[str, list[str]] = {}
    errors: list[str] = []
    for proto in ("tcp", "udp"):
        raw_items = value.get(proto)
        if raw_items in (None, ""):
            continue
        if isinstance(raw_items, str):
            raw_items = [raw_items]
        if not isinstance(raw_items, (list, tuple)):
            errors.append(f"порты {proto.upper()}: ожидался список")
            continue
        kept: list[str] = []
        for raw in raw_items:
            text = config.normalise_game_filter(raw)
            if not text:
                errors.append(
                    f"порты {proto.upper()}: «{raw}» — неверный диапазон "
                    "(1–65535, начало не больше конца)")
            elif text not in kept:
                kept.append(text)
        if kept:
            clean[proto] = kept
    return clean, errors


def _clean_game_filter(value) -> tuple[str | None, str]:
    """Режим игрового фильтра или ``None``."""
    text = str(value or "").strip().lower()
    if not text or text == "disabled":
        return None, ""
    if text not in ("tcp", "udp", "all"):
        return None, "игровой фильтр: допустимо tcp, udp или all"
    return text, ""


def _clean_youtube_ws(value) -> tuple[str | None, str]:
    """Режим YouTube WS или ``None``."""
    text = str(value or "").strip().lower()
    if not text or text == "disabled":
        return None, ""
    if text not in config.YOUTUBE_WS_MODES:
        return None, f"YouTube WS: неизвестный режим «{text}»"
    return text, ""


def validate(data) -> tuple[dict, list[str]]:
    """Проверить данные профиля: ``(чистые поля, ошибки)``.

    Ошибки — готовые фразы для человека. Даже при ошибках ``clean`` несёт
    всё, что удалось разобрать: вызывающий решает, сохранять ли.
    """
    if not isinstance(data, dict):
        return {}, ["профиль: ожидался объект"]
    errors: list[str] = []

    title = str(data.get("title") or "").strip()
    if not title or len(title) > MAX_TITLE or "\n" in title or "\r" in title:
        errors.append(
            f"название: 1–{MAX_TITLE} символов без переводов строк")
    note = str(data.get("note") or "").strip()

    path = str(data.get("path") or "").strip().lower()
    if path not in PATHS:
        errors.append("путь: укажите direct, zapret или vpn")
        path = ""

    domains, domain_errors = _clean_domains(data.get("domains"))
    errors.extend(domain_errors)

    ports, port_errors = _clean_ports(data.get("ports"))
    errors.extend(port_errors)

    game_filter, filter_error = _clean_game_filter(data.get("game_filter"))
    if filter_error:
        errors.append(filter_error)

    youtube_ws, ws_error = _clean_youtube_ws(data.get("youtube_ws"))
    if ws_error:
        errors.append(ws_error)

    clean = {
        "title": title,
        "note": note,
        "path": path,
        "domains": domains,
        "ports": ports,
        "game_filter": game_filter,
        "youtube_ws": youtube_ws,
        "droute": _as_bool(data.get("droute")),
        "tun": _as_bool(data.get("tun")),
    }
    return clean, errors


def dedupe(cfg) -> dict:
    """Конфиг с очищенным ``custom_profiles`` для сохранения на диск."""
    stored, _warnings = load(cfg)
    merged = dict(cfg) if isinstance(cfg, dict) else {}
    merged["custom_profiles"] = stored
    return merged


def load(cfg) -> tuple[list[dict], list[str]]:
    """Профили из конфига: битые записи не ломают остальные.

    Возвращает ``(профили, предупреждения)``. Запись без полей, с неверным
    путём или доменом пропускается с понятной причиной; неверный или
    повторный ``id`` заменяется новым, чтобы профиль не потерялся.
    """
    raw = cfg.get("custom_profiles") if isinstance(cfg, dict) else None
    if not isinstance(raw, (list, tuple)):
        return [], []
    stored: list[dict] = []
    warnings: list[str] = []
    seen: set[str] = set()
    for index, item in enumerate(raw, start=1):
        if not isinstance(item, dict):
            warnings.append(
                f"пользовательский профиль {index}: ожидался объект — пропущен")
            continue
        clean, errors = validate(item)
        if errors:
            warnings.append(
                f"пользовательский профиль {index}: "
                + "; ".join(errors) + " — пропущен")
            continue
        profile_id = str(item.get("id") or "").strip()
        if not ID_RE.match(profile_id) or profile_id in seen:
            replacement = new_id(seen)
            warnings.append(
                f"пользовательский профиль {index}: id «{profile_id}» "
                f"неверный или занят — заменён на {replacement}")
            profile_id = replacement
        seen.add(profile_id)
        created_at = item.get("created_at")
        if isinstance(created_at, bool) or not isinstance(created_at, (int, float)):
            created_at = time.time()
        record = {"id": profile_id}
        record.update(clean)
        record["created_at"] = float(created_at)
        stored.append(record)
    return stored, warnings


def get(cfg, profile_id) -> dict | None:
    """Пользовательский профиль по id или ``None``."""
    profile_id = str(profile_id or "").strip()
    for item in load(cfg)[0]:
        if item["id"] == profile_id:
            return item
    return None


def _failure(cfg, errors) -> dict:
    errors = [str(item) for item in errors or []]
    return {"ok": False, "cfg": cfg, "profile": None,
            "error": "; ".join(errors)[:300] or "профиль не сохранён",
            "errors": errors, "warnings": []}


def create(cfg, data) -> dict:
    """Добавить профиль: ``{"ok", "cfg", "profile", "errors", "warnings"}``.

    Валидация и предел ``MAX_PROFILES`` проверяются до добавления; файл не
    пишется — конфиг возвращается в ``cfg``.
    """
    if not isinstance(cfg, dict):
        return _failure(cfg, ["конфиг не словарь"])
    clean, errors = validate(data)
    if errors:
        return _failure(cfg, errors)
    stored, warnings = load(cfg)
    if len(stored) >= MAX_PROFILES:
        return _failure(
            cfg, [f"достигнут предел: не больше {MAX_PROFILES} профилей"])
    record = {"id": new_id(item["id"] for item in stored)}
    record.update(clean)
    record["created_at"] = time.time()
    stored.append(record)
    merged = dict(cfg)
    merged["custom_profiles"] = stored
    return {"ok": True, "cfg": merged, "profile": record, "error": "",
            "errors": [], "warnings": warnings}


def update(cfg, profile_id, data) -> dict:
    """Изменить профиль: поля из ``data`` поверх текущих, затем валидация."""
    if not isinstance(cfg, dict):
        return _failure(cfg, ["конфиг не словарь"])
    profile_id = str(profile_id or "").strip()
    stored, warnings = load(cfg)
    index = next((pos for pos, item in enumerate(stored)
                  if item["id"] == profile_id), None)
    if index is None:
        return _failure(cfg, [f"неизвестный профиль: {profile_id}"])
    current = dict(stored[index])
    patch = data if isinstance(data, dict) else {}
    for key in _FIELDS:
        if key in patch:
            current[key] = patch[key]
    clean, errors = validate(current)
    if errors:
        result = _failure(cfg, errors)
        result["warnings"] = warnings
        return result
    record = {"id": profile_id}
    record.update(clean)
    record["created_at"] = stored[index].get("created_at", time.time())
    stored[index] = record
    merged = dict(cfg)
    merged["custom_profiles"] = stored
    return {"ok": True, "cfg": merged, "profile": record, "error": "",
            "errors": [], "warnings": warnings}


def delete(cfg, profile_id) -> dict:
    """Удалить профиль и снять его маршруты; план совместим с ``apply``.

    Возвращает ``{"ok", "cfg", "profile", "files", "routes_add",
    "routes_remove", "restart", "warnings", "error", "errors"}``.
    """
    if not isinstance(cfg, dict):
        result = _failure(cfg, ["конфиг не словарь"])
        result.update({"files": {}, "routes_add": [], "routes_remove": [],
                       "restart": ()})
        return result
    profile_id = str(profile_id or "").strip()
    stored, warnings = load(cfg)
    profile = next((item for item in stored if item["id"] == profile_id), None)
    if profile is None:
        result = _failure(cfg, [f"неизвестный профиль: {profile_id}"])
        result.update({"files": {}, "routes_add": [], "routes_remove": [],
                       "restart": ()})
        return result
    removed = remove(cfg, profile_id)
    merged = dict(removed["cfg"])
    merged["custom_profiles"] = [item for item in stored
                                 if item["id"] != profile_id]
    return {"ok": True, "cfg": merged, "profile": profile, "files": {},
            "routes_add": [], "routes_remove": removed["routes_remove"],
            "restart": removed["restart"], "error": "",
            "errors": [], "warnings": warnings + removed["warnings"]}


def _wanted_routes(profile: dict) -> dict[str, list[str]]:
    """Домены профиля по маршрутам: direct/vpn; zapret маршрутов не пишет."""
    path = str(profile.get("path") or "")
    names = [routes.normalize_user_domain(raw)
             for raw in profile.get("domains") or []]
    names = [name for name in names if name]
    if path == "direct":
        return {"direct": names, "proxy": []}
    if path == "vpn":
        return {"direct": [], "proxy": names}
    return {"direct": [], "proxy": []}


def _restart_for(profile: dict | None) -> tuple[str, ...]:
    if not profile:
        return ()
    restart = list(_RESTART_BY_PATH.get(str(profile.get("path") or ""), ()))
    if profile.get("tun"):
        restart.append("tun")
    return tuple(restart)


def _files_for(profile: dict) -> dict:
    files: dict = {}
    if profile.get("youtube_ws"):
        files["youtube_ws"] = str(profile["youtube_ws"])
    if profile.get("game_filter"):
        files["game_filter"] = str(profile["game_filter"])
    return files


def apply(cfg: dict, profile_id) -> dict:
    """Включить пользовательский профиль: маршруты, файлы, что перезапустить.

    Формат результата тот же, что у :func:`profiles.apply_profile`. Домены
    пишутся в ``xray_routes`` через ``profile_routes``: ``direct`` — напрямую,
    ``vpn`` — через прокси, ``zapret`` — маршруты не нужны, работают секции
    стратегии zapret. Чужие правила не перебиваются — конфликт в ``warnings``.
    """
    profile = get(cfg, profile_id)
    if profile is None or not isinstance(cfg, dict):
        return {"cfg": cfg, "files": {}, "routes_add": [], "routes_remove": [],
                "restart": (), "warnings": [
                    f"неизвестный профиль: {profile_id}"]}
    merged = dict(cfg)
    enabled = [item for item in (merged.get("profiles") or [])
               if isinstance(item, str)]
    if profile["id"] not in enabled:
        enabled.append(profile["id"])
    merged["profiles"] = enabled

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
                warnings.append(
                    f"{name}: уже направлен {existing} — профиль не перебивает")
                continue
            user_map[name] = route
            owned[route].append(name)
            added.append({"domain": name, "route": route})

    merged["xray_routes"] = user_map
    all_routes[profile["id"]] = {"direct": list(owned["direct"]),
                                 "proxy": list(owned["proxy"])}
    merged["profile_routes"] = all_routes

    if profile.get("tun") and not profiles.tun_active(merged):
        warnings.append("нужен полный туннель (TUN)")

    return {"cfg": merged, "files": _files_for(profile), "routes_add": added,
            "routes_remove": removed, "restart": _restart_for(profile),
            "warnings": warnings}


def remove(cfg: dict, profile_id) -> dict:
    """Выключить профиль: убрать только его собственные маршруты."""
    if not isinstance(cfg, dict):
        return {"cfg": cfg, "routes_remove": [], "restart": (),
                "warnings": ["конфиг не словарь"]}
    profile_id = str(profile_id or "").strip()
    profile = get(cfg, profile_id)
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
                warnings.append(
                    f"{name}: маршрут изменён пользователем — оставлен")
    merged["xray_routes"] = user_map
    merged["profile_routes"] = all_routes
    return {"cfg": merged, "routes_remove": removed,
            "restart": _restart_for(profile), "warnings": warnings}


def list_all(cfg=None) -> list[dict]:
    """Встроенные и пользовательские профили в единой форме.

    У каждой записи ``source`` — ``builtin`` или ``custom``, ``enabled`` —
    включён ли профиль сейчас, ``domains_direct``/``domains_proxy`` — куда
    пойдут его домены.
    """
    cfg = cfg if isinstance(cfg, dict) else {}
    result: list[dict] = []
    for item in profiles.list_profiles(cfg):
        wanted = item.get("routes") or {}
        direct = list(wanted.get("direct") or [])
        proxy = list(wanted.get("proxy") or [])
        domains = sorted(set(direct) | set(proxy))
        result.append({
            "id": item["id"],
            "title": item["title"],
            "note": str(item.get("notes") or ""),
            "path": item["path"],
            "domains": domains,
            "domains_direct": direct,
            "domains_proxy": proxy,
            "ports": dict(item.get("ports") or {}),
            "game_filter": item.get("game_filter"),
            "youtube_ws": item.get("youtube_ws"),
            "droute": bool(item.get("droute")),
            "tun": bool((item.get("tun") or {}).get("required")),
            "created_at": None,
            "source": "builtin",
            "enabled": bool(item.get("enabled")),
        })
    enabled = {item for item in (cfg.get("profiles") or [])
               if isinstance(item, str)}
    for item in load(cfg)[0]:
        wanted = _wanted_routes(item)
        result.append({
            "id": item["id"],
            "title": item["title"],
            "note": item["note"],
            "path": item["path"],
            "domains": list(item["domains"]),
            "domains_direct": wanted["direct"],
            "domains_proxy": wanted["proxy"],
            "ports": dict(item["ports"]),
            "game_filter": item["game_filter"],
            "youtube_ws": item["youtube_ws"],
            "droute": item["droute"],
            "tun": item["tun"],
            "created_at": item["created_at"],
            "source": "custom",
            "enabled": item["id"] in enabled,
        })
    return result


def export_text(cfg, id=None) -> str:
    """Профили пользователя как JSON-текст: с ``id`` — один, без — все.

    В документ попадают только поля профиля из :data:`_FIELDS` и его ``id``;
    ``created_at`` и прочие служебные ключи остаются в конфиге. Порядок —
    порядок конфига, он стабилен между вызовами.
    """
    stored = load(cfg)[0]
    wanted = str(id or "").strip()
    if wanted:
        stored = [item for item in stored if item["id"] == wanted]
    records: list[dict] = []
    for item in stored:
        record = {"id": item["id"]}
        for key in _FIELDS:
            record[key] = item.get(key)
        records.append(record)
    return json.dumps(records, ensure_ascii=False, indent=2)


def _normalise_import_text(text) -> str:
    """BOM и все варианты переводов строк → обычный текст с ``\\n``."""
    if not isinstance(text, str):
        return ""
    text = text.replace("\ufeff", "")
    return text.replace("\r\n", "\n").replace("\r", "\n")


def import_text(cfg, text) -> dict:
    """Импортировать профили из JSON: один объект или массив.

    Возвращает ``{imported, skipped, errors, profiles, cfg}``. Каждая запись
    проверяется тем же :func:`validate`; битый или занятый ``id`` заменяется
    новым. Хранилище заполняется до :data:`MAX_PROFILES`, остаток считается
    пропущенным одной строкой. ``cfg`` — новый конфиг, если есть что записать,
    иначе исходный: файл не пишется.
    """
    raw_text = _normalise_import_text(text)
    if not raw_text.strip():
        raise ValueError("пустой текст импорта")
    if len(raw_text.encode("utf-8")) > MAX_IMPORT_BYTES:
        raise ValueError(
            f"текст больше {MAX_IMPORT_BYTES // 1024} КБ — импорт отменён")
    try:
        data = json.loads(raw_text)
    except ValueError as exc:
        raise ValueError(f"не разобрать JSON: {exc}") from None
    if isinstance(data, dict):
        records = [data]
    elif isinstance(data, list):
        records = data
    else:
        raise ValueError("ожидался объект или массив профилей")
    if len(records) > MAX_IMPORT_ITEMS:
        raise ValueError(
            f"слишком много записей: не больше {MAX_IMPORT_ITEMS} за раз")

    existing, _warnings = load(cfg)
    taken = {item["id"] for item in existing}
    slot = max(0, MAX_PROFILES - len(existing))
    errors: list[str] = []
    profiles: list[dict] = []
    imported = 0
    skipped = 0
    overflow = 0
    for index, raw in enumerate(records, start=1):
        if len(profiles) >= slot:
            overflow += 1
            continue
        if not isinstance(raw, dict):
            errors.append(f"запись {index}: ожидался объект — пропущена")
            skipped += 1
            continue
        clean, problems = validate(raw)
        if problems:
            errors.append(f"запись {index}: " + "; ".join(problems))
            skipped += 1
            continue
        profile_id = str(raw.get("id") or "").strip()
        if not ID_RE.match(profile_id) or profile_id in taken:
            profile_id = new_id(taken)
        taken.add(profile_id)
        record = {"id": profile_id}
        record.update(clean)
        record["created_at"] = time.time()
        profiles.append(record)
        imported += 1
    if overflow:
        errors.append(
            f"достигнут предел {MAX_PROFILES} профилей — пропущено {overflow}")
        skipped += overflow

    merged = cfg
    if profiles:
        merged = dict(cfg) if isinstance(cfg, dict) else {}
        merged["custom_profiles"] = existing + profiles
    return {"imported": imported, "skipped": skipped, "errors": errors,
            "profiles": profiles, "cfg": merged}
