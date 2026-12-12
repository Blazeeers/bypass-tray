"""Фасад для WebView2-UI: чтение состояния и белый список действий.

Модуль не тянет tkinter/pystray: UI может подняться отдельным процессом или
быть проверен без графики. Все методы чтения берут уже собранные данные
(TrayApp.status/proxy/health_report), не ходя в сеть и не перечитывая
подписку. Действия идут через методы TrayApp либо через фоновые задачи
``jobs``; исключения не выходят наружу — только ``accepted=False``.

Сценарии и профили чистые (``presets``/``profiles``): фасад сохраняет их
конфиг тем же путём, что и TrayApp (``config.save_config``), пишет файлы
``utils\\*.enabled`` и запускает перезапуски через существующие методы.
"""

from __future__ import annotations

import copy
import json
import math
import os
import sys
import threading
import time
import types
from pathlib import Path

from . import (actions, activity, app_paths, app_update, blocked, components,
               components_auto, config, custom_profiles, diagnostics, health,
               panic, presets, profile_templates, profiles, routes, secrets,
               self_update, status, strategy, telegram_config, traffic,
               transfer, tun, uninstall, vpn_import, vpn_subscription, wizard,
               xray, zapret_core)
from .jobs import JobRunner

#: Публичные методы фасада. Список заморожен: ``test_api_contract`` сверяет
#: его с фактическим набором, чтобы фронт не разошёлся с бэкендом молча.
PUBLIC_METHODS = (
    "action",
    "attach",
    "fix",
    "get_activity",
    "get_config",
    "get_diagnostics",
    "get_jobs",
    "get_profiles",
    "get_scenarios",
    "get_servers",
    "get_wizard",
    "probe_destinations",
    "resample_traffic",
    "snapshot",
    "wizard_status",
)

#: Включённый профиль на схеме — отдельный блок под ветвью своего пути.
#: Больше восьми блоков схема становится нечитаемой: хвост сводится в «и ещё N».
PROFILE_DEST_LIMIT = 8
#: Путь профиля → ветка схемы. ``proxy`` и ``vpn`` ведут в туннель, ``tun`` —
#: полный туннель поверх того же VPN-выхода; отдельной ветки TUN у адресатов нет.
PROFILE_DEST_PATHS = {"direct": "direct", "zapret": "zapret",
                      "proxy": "vpn", "vpn": "vpn", "tun": "vpn"}
#: У этих сервисов уже есть своя карточка адресата — профиль её не дублирует.
PROFILE_DEST_HAS_CARD = ("youtube", "discord", "telegram")

#: Белый список действий ``action(name, args)``.
ACTIONS = (
    "proxy_connect",
    "proxy_disconnect",
    "proxy_restart",
    "select_server",
    "pick_best_server",
    "zapret_start",
    "zapret_stop",
    "zapret_restart",
    "zapret_set",
    "set_strategy",
    "sweep_strategies",
    "tun_set",
    "droute_set",
    "telegram_mode",
    "telegram_config",
    "set_youtube_via_vpn",
    "set_system_proxy",
    "set_discord_via",
    "scenario_apply",
    "scenario_preview",
    "profile_apply",
    "profile_remove",
    "profile_create",
    "profile_update",
    "profile_delete",
    "profile_templates",
    "profile_from_template",
    "profile_export",
    "profile_export_file",
    "profile_import",
    "health_check",
    "check_target",
    "install_components",
    "components_status",
    "components_check",
    "components_update",
    "components_ensure",
    "set_auto_update_components",
    "updates_check",
    "update_all",
    "update_zapret",
    "zapret_recheck",
    "set_theme",
    "set_autostart",
    "set_quiet",
    "export_settings",
    "import_settings",
    "wizard_install",
    "wizard_test",
    "wizard_finish",
    "wizard_skip",
    "wizard_next",
    "wizard_back",
    "wizard_install_all",
    "wizard_vpn_save",
    "wizard_transfer",
    "wizard_transfer_status",
    "wizard_reset",
    "relaunch_elevated",
    "set_youtube_ws",
    "set_game_filter",
    "update_app",
    "check_app_update",
    "disable_all",
    "uninstall",
    "connect_best",
    "vpn_import",
    "vpn_save",
    "vpn_servers",
    "vpn_clear",
    "vpn_subscription_refresh",
)

#: Действия, которые выполняются фоновой задачей, а не в вызове.
JOB_ACTIONS = (
    "sweep_strategies",
    "health_check",
    "check_target",
    "install_components",
    "components_check",
    "components_update",
    "components_ensure",
    "update_all",
    "update_zapret",
    "zapret_recheck",
    "wizard_install",
    "wizard_test",
    "wizard_install_all",
    "check_app_update",
    "update_app",
)

#: Вердикт health → трёхцветный уровень (как ``ui.report_level``, но без Tk).
_VERDICT_LEVELS = {"ok": "ok", "warn": "degraded", "fail": "down"}


def _copy(value):
    """Глубокая копия безопасно: несериализуемое остаётся как есть."""
    try:
        return copy.deepcopy(value)
    except Exception:  # noqa: BLE001
        return value


def _clone(value):
    """Структурная копия dict/list/tuple; скаляры остаются по ссылке.

    Для снимка панели этого достаточно: заменить объект можно только внутри
    контейнера, а строки и числа неизменяемы. ``deepcopy`` на 500 тиков
    стоил дороже, чем весь остальной снимок.
    """
    return _clone_into(value, {})


def _clone_into(value, seen: dict):
    if isinstance(value, dict):
        marker = id(value)
        if marker in seen:
            return seen[marker]
        out: dict = {}
        seen[marker] = out
        for key, item in value.items():
            out[key] = _clone_into(item, seen)
        return out
    if isinstance(value, list):
        marker = id(value)
        if marker in seen:
            return seen[marker]
        out = []
        seen[marker] = out
        for item in value:
            out.append(_clone_into(item, seen))
        return out
    if isinstance(value, tuple):
        # Цикл через tuple невозможен без изменяемого звена: повтор отдаём
        # как есть, чтобы не строить бесконечную копию.
        if id(value) in seen:
            return value
        seen[id(value)] = value
        return tuple(_clone_into(item, seen) for item in value)
    return value


def _redact(payload):
    """Маскировать секреты. Сбой маскировки — отказ, а не сырое значение."""
    redact = getattr(secrets, "redact_obj", None)
    if not callable(redact):
        return payload
    try:
        return redact(payload)
    except Exception as exc:  # noqa: BLE001 - fail-closed
        try:
            activity.log(f"маскировка секретов упала: {exc}", kind="warn")
        except Exception:  # noqa: BLE001 - журнал не должен ломать ответ
            pass
        if isinstance(payload, dict):
            return {}
        return str(getattr(secrets, "MASK", "***"))


def _level_of(report: dict) -> str:
    report = report if isinstance(report, dict) else {}
    level = str(report.get("level") or "")
    if level:
        return level
    return _VERDICT_LEVELS.get(str(report.get("verdict") or ""), "")


def _links_count(value) -> int:
    if isinstance(value, str):
        return 1 if value.strip() else 0
    if isinstance(value, (list, tuple)):
        return sum(1 for item in value if str(item or "").strip())
    return 0


def _wizard_components(cfg: dict) -> dict:
    """Единый контракт компонентов мастера: таблица и готовность шага.

    ``components_auto.status`` — единственный источник: иначе таблица могла
    показывать «нет» у установленного компонента, пока переход «Далее» уже
    разрешён (или наоборот). Ядро zapret берётся из ``components.installed``:
    по нему шаг отличает рабочую 2.0 от старой 1.x.
    """
    try:
        rows = components_auto.status(cfg)
    except Exception:  # noqa: BLE001 - снимок не должен падать из-за кэша
        rows = []
    by_id = {str(row.get("id") or ""): row for row in rows
             if isinstance(row, dict)}
    try:
        core = str(components.installed(cfg).get("zapret_core") or "")
    except Exception:  # noqa: BLE001
        core = zapret_core.CORE_UNKNOWN
    result: dict[str, dict] = {}
    for name in components_auto.IDS:
        row = by_id.get(name) or {}
        entry = {
            "installed": bool(row.get("installed")),
            "version": str(row.get("version") or ""),
            "latest": row.get("latest"),
            "update_available": row.get("update_available"),
        }
        if name == "zapret":
            entry["core"] = core
        result[name] = entry
    return result


#: Ключи прежних настроек, которые переносит импорт мастера.
_LEGACY_KEYS = ("xray_links", "xray_subscription", "profiles",
                "profile_routes", "zapret_dir", "zapret_bat", "xray_routes")


def _legacy_source(path) -> tuple[dict | None, str]:
    """Прочитать файл прежней установки или объяснить, почему нельзя.

    Подходит и сырой ``config.json``, и файл переноса (``settings`` +
    ``xray_routes``). Чужой JSON без знакомых ключей — отказ: импорт не
    должен молча стирать текущий конфиг пустыми значениями.
    """
    if path is None:
        return None, "прежние настройки не найдены"
    try:
        text = Path(path).read_text(encoding="utf-8")
    except OSError as exc:
        return None, (f"не прочитать файл прежних настроек: "
                      f"{type(exc).__name__}: {exc}")
    try:
        data = json.loads(text)
    except ValueError:
        return None, "файл прежних настроек не является JSON"
    if not isinstance(data, dict):
        return None, "чужой формат: ожидался объект JSON"
    if data.get("app") == config.APP_NAME and isinstance(data.get("settings"),
                                                        dict):
        source = dict(data["settings"])
        if isinstance(data.get("xray_routes"), dict):
            source.setdefault("xray_routes", data["xray_routes"])
    else:
        source = data
    if not any(key in source for key in _LEGACY_KEYS):
        return None, "в файле нет прежних настроек"
    return source, ""


def _legacy_import_data(source: dict) -> dict:
    """Нормализованный вид найденных настроек: ссылки, профили, маршруты."""
    raw_links = source.get("xray_links")
    if isinstance(raw_links, str):
        links = [raw_links] if raw_links.strip() else []
    elif isinstance(raw_links, (list, tuple)):
        links = [item for item in raw_links
                 if isinstance(item, str) and item.strip()]
    else:
        links = []
    subscription = str(source.get("xray_subscription") or "").strip()
    raw_profiles = source.get("profiles")
    if isinstance(raw_profiles, str):
        profiles_list = [raw_profiles] if raw_profiles.strip() else []
    elif isinstance(raw_profiles, (list, tuple)):
        profiles_list = [item.strip() for item in raw_profiles
                         if isinstance(item, str) and item.strip()]
    else:
        profiles_list = []
    raw_profile_routes = source.get("profile_routes")
    profile_routes = (dict(raw_profile_routes)
                      if isinstance(raw_profile_routes, dict) else {})
    zapret_dir = str(source.get("zapret_dir") or "").strip()
    zapret_bat = str(source.get("zapret_bat") or "").strip()
    raw_routes = source.get("xray_routes")
    routes_payload: dict = {}
    if isinstance(raw_routes, dict):
        normalised = routes.normalise_routes({"xray_routes": raw_routes})
        routes_payload = routes.routes_payload(
            {name: info["route"] for name, info in normalised.items()},
            {name: info["server"] for name, info in normalised.items()})
    return {
        "links": links,
        "subscription": subscription,
        "profiles": profiles_list,
        "profile_routes": profile_routes,
        "zapret_dir": zapret_dir,
        "zapret_bat": zapret_bat,
        "routes": routes_payload,
        "has_routes": isinstance(raw_routes, dict),
    }


def _legacy_summary(data: dict) -> dict:
    """Сводка для UI до применения: серверы, подписка, профили, маршруты."""
    return {
        "servers": len(data.get("links") or []),
        "subscription": bool(data.get("subscription")),
        "profiles": len(data.get("profiles") or []),
        "zapret_dir": data.get("zapret_dir") or None,
        "routes": len(data.get("routes") or {}),
    }


def _transfer_path_error(raw: str) -> str:
    """Причина отказа пути переноса из WebView или ``""``, если путь годен.

    Путь приходит со страницы, поэтому форму проверяем до обращения к
    диску: относительный путь уехал бы в текущий каталог процесса, ``..``
    поднялся бы из него, UNC и пространства имён устройств (``\\\\.\\``,
    ``\\\\?\\``) вывели бы за пределы локальной ФС. Легитимный выбор файла
    (любой локальный диск, включая съёмный) не затрагивается.
    """
    if any(ord(ch) < 32 for ch in raw):
        return "путь содержит управляющие символы"
    if any(part == ".." for part in Path(raw).parts):
        return "путь не должен содержать «..»"
    if raw.startswith(("\\\\", "//")):
        return "путь должен быть локальным (без UNC и устройств)"
    if not Path(raw).is_absolute():
        return "укажите полный путь к файлу"
    return ""


#: Подсказки на шаге «Проверка»: что делать, если сервис не открылся.
_VERIFY_HINTS = {
    "youtube": ("YouTube: включите обход DPI (zapret) или переключите "
                "YouTube на VPN"),
    "discord": ("Discord: включите профиль или переключите на обход DPI"),
    "telegram": ("Telegram: проверьте режим Xray или включите TG WS Proxy"),
}


def _wizard_verify_services(cfg: dict, report: dict, streams: dict,
                            elapsed_ms: int = 0) -> list[dict]:
    """Строки проверки: путь · состояние · время и подсказка при провале."""
    items: dict[str, dict] = {}
    for item in (report or {}).get("items") or []:
        if isinstance(item, dict) and item.get("id"):
            items[str(item["id"])] = item
    mode = config.normalise_routing_mode((cfg or {}).get("routing_mode"))
    youtube_vpn = mode == "all" or bool((cfg or {}).get("youtube_via_vpn"))
    discord_vpn = mode == "all" or config.normalise_discord_via(
        (cfg or {}).get("discord_via")) == "vpn"
    telegram_mode = config.normalise_telegram_mode(
        (cfg or {}).get("telegram_mode"))

    def state_for(value, item) -> str:
        if value is True:
            return "ok"
        if value is False:
            return "fail"
        state = str((item or {}).get("state") or "")
        if state == "ok":
            return "ok"
        if state == "bad":
            return "fail"
        return "warn"

    def ms_of(item, fallback) -> int:
        try:
            return int((item or {}).get("ms") or fallback or 0)
        except (TypeError, ValueError):
            return int(fallback or 0)

    def row(service_id: str, title: str, path: str, state: str,
            item: dict, fallback_ms: int) -> dict:
        entry = {
            "id": service_id,
            "title": title,
            "path": path,
            "state": state,
            "ms": ms_of(item, fallback_ms),
            "detail": str((item or {}).get("detail") or ""),
            "hint": _VERIFY_HINTS.get(service_id, "") if state == "fail" else "",
        }
        return entry

    youtube_item = items.get("youtube") or {}
    discord_item = items.get("discord") or {}
    telegram_item = items.get("telegram") or {}
    return [
        row("youtube", "YouTube",
            "через VPN" if youtube_vpn else "обход DPI",
            state_for((streams or {}).get("youtube"), youtube_item),
            youtube_item, elapsed_ms),
        row("discord", "Discord",
            "через VPN" if discord_vpn else "обход DPI",
            state_for((streams or {}).get("discord"), discord_item),
            discord_item, elapsed_ms),
        row("telegram", "Telegram",
            "через TG WS Proxy" if telegram_mode == "tgws" else "через Xray",
            state_for(None, telegram_item), telegram_item, elapsed_ms),
    ]


def _vpn_link_list(value) -> list[str]:
    """Ссылки из аргумента UI: строка или список → проверенный список.

    Разбор тот же, что при импорте: мусор и повторы отбрасываются, иначе
    в конфиг попало бы то, что Xray потом не разберёт.
    """
    if isinstance(value, str):
        text = value
    elif isinstance(value, (list, tuple)):
        text = "\n".join(str(item) for item in value
                         if isinstance(item, str) and item.strip())
    else:
        return []
    return xray.links_from_text(text)[:vpn_import.MAX_LINKS]


def _vpn_active(app) -> tuple[str, str]:
    """Текущий выбор сервера: ``(ссылка, имя)`` из состояния Xray.

    ``xray-state.json`` пишется при старте и хранит ссылку поднятого сервера;
    пока прокси не поднимался, остаётся только имя из ``app.proxy``.
    """
    link = name = ""
    try:
        saved = xray.saved_server() or {}
    except (OSError, ValueError, TypeError, KeyError):  # состояние не читается
        saved = {}
    if isinstance(saved, dict):
        link = str(saved.get("link") or "")
        name = str(saved.get("name") or "")
    if not name:
        proxy = getattr(app, "proxy", None)
        proxy = proxy if isinstance(proxy, dict) else {}
        name = str(proxy.get("server") or "")
    if not name:
        name = str(getattr(app, "server_selected", "") or "")
    return link, name


#: Путь своего профиля → короткое пояснение, что даст включение.
_CUSTOM_EXPLAIN = {
    "direct": "Ведёт домены профиля напрямую.",
    "zapret": "Включает обход DPI; маршруты Xray не меняются.",
    "vpn": "Ведёт домены профиля через прокси Xray.",
}


def _custom_profile_entry(cfg: dict, item: dict) -> dict:
    """Свой профиль в форме каталога: те же поля, что у встроенных.

    Поля, которых у своего профиля нет, получают честные пустые значения:
    ``platform`` — «свой», ``kind`` — ``custom``, ``why`` — заметка профиля
    или пустая строка. ``custom: True`` отличает его от каталога.
    """
    path = str(item.get("path") or "direct")
    direct = [str(name) for name in item.get("domains_direct") or []]
    proxy = [str(name) for name in item.get("domains_proxy") or []]
    note = str(item.get("note") or "")
    enabled = bool(item.get("enabled"))
    needs_tun = bool(item.get("tun"))
    tun_on = profiles.tun_active(cfg)
    works = enabled and (not needs_tun or tun_on)
    if not needs_tun:
        badge = "работает без TUN"
    elif tun_on:
        badge = "работает через TUN"
    else:
        badge = "нужен TUN"
    if not enabled:
        state = "профиль выключен"
    elif works:
        state = "профиль включён и работает"
    elif needs_tun:
        state = "включите полный туннель (TUN)"
    else:
        state = ""
    needs: list[str] = []
    if path == "zapret":
        needs.append("запущенный zapret")
    elif path == "vpn":
        needs.append("рабочий VPN-сервер")
    limits: list[str] = []
    if needs_tun:
        needs.append("полный туннель (TUN)")
        limits.append("TUN выключает zapret")
    routes = {"direct": list(direct), "proxy": list(proxy)}
    return {
        "id": item["id"],
        "title": item["title"],
        "platform": "свой",
        "kind": "custom",
        "level": "",
        "category": "",
        "vpn": "no",
        "anticheat": None,
        "rf_status": "",
        "vpn_note": "",
        "path": path,
        "domains": sorted(set(direct) | set(proxy)),
        "domains_direct": direct,
        "domains_proxy": proxy,
        "ports": dict(item.get("ports") or {}),
        "game_filter": item.get("game_filter"),
        "youtube_ws": item.get("youtube_ws"),
        "droute": bool(item.get("droute")),
        "tun": {"required": needs_tun,
                "reason": ("профиль просит полный туннель" if needs_tun
                           else "TUN не нужен")},
        "verify": [],
        "notes": note,
        "note": note,
        "why": note,
        "explain": _CUSTOM_EXPLAIN.get(path, ""),
        "needs": needs,
        "limits": limits,
        "enabled": enabled,
        "badge": badge,
        "routes": routes,
        "restart": list(custom_profiles._restart_for(item)),
        "files": custom_profiles._files_for(item),
        "status": {
            "enabled": enabled, "path": path, "needs_tun": needs_tun,
            "tun_active": tun_on, "works": works, "badge": badge,
            "explain": state, "why": note, "needs": list(needs),
            "limits": list(limits), "routes": routes, "category": "",
            "vpn": "no", "anticheat": None, "rf_status": "", "vpn_note": "",
        },
        "created_at": item.get("created_at"),
        "custom": True,
    }


def _profiles_payload(cfg) -> dict:
    """Профили для UI: встроенные, затем свои, с маршрутами и статусом."""
    cfg = cfg if isinstance(cfg, dict) else {}
    custom = [_custom_profile_entry(cfg, item)
              for item in custom_profiles.list_all(cfg)
              if isinstance(item, dict) and item.get("source") == "custom"]
    enabled = list(profiles.enabled(cfg))
    for item in custom:
        if item["enabled"] and item["id"] not in enabled:
            enabled.append(item["id"])
    return {"profiles": profiles.list_profiles(cfg) + custom,
            "enabled": enabled}


#: Границы числовых аргументов действий: остальное — мусор из WebView.
ARGS_RANGES = {"timeout": (1, 30), "limit": (1, 500)}


def _arg_number(value):
    """Число из аргумента; ``None``/нечисловое/строка-не-цифра — ``None``."""
    if isinstance(value, bool):
        return None
    if isinstance(value, (int, float)):
        number = float(value)
    elif isinstance(value, str):
        try:
            number = float(value.strip())
        except ValueError:
            return None
    else:
        return None
    if not math.isfinite(number):
        return None
    return int(number) if number.is_integer() else number


def _sanitize_args(args: dict | None) -> dict:
    """Аргументы действия без мусора: ``None`` и границы числовых полей.

    ``timeout``/``limit`` приходят из HTML произвольным значением; вне
    диапазона они ломают проверку (окно в 0 с) или грузят лишнее.
    """
    clean = {}
    for key, value in dict(args or {}).items():
        if value is None:
            continue
        bounds = ARGS_RANGES.get(key)
        if bounds is None:
            clean[key] = value
            continue
        number = _arg_number(value)
        if number is None:
            continue
        low, high = bounds
        clean[key] = min(high, max(low, number))
    return clean


class LiveChecks:
    """Фоновые пробы для схемы: снимок читает только готовый кэш.

    Панель опрашивает снимок каждую секунду, поэтому проба не выполняется
    внутри ``snapshot``: она ставится в отдельный поток, а результат живёт
    ``FRESH`` секунд. Устаревший ответ отдаётся как отсутствие данных —
    иначе схема показывала бы старый провал после того, как сеть ожила.
    """

    #: Как часто повторять пробу, пока экран открыт.
    TTL = 30.0
    #: Сколько секунд результат считается свежим доказательством.
    FRESH = 60.0

    def __init__(self, spawn=None) -> None:
        self._spawn = spawn or self._thread
        self._lock = threading.Lock()
        self._done: dict[str, tuple[float, dict]] = {}
        self._running: set[str] = set()

    @staticmethod
    def _thread(run) -> None:
        threading.Thread(target=run, daemon=True, name="live-probe").start()

    def get(self, key: str, probe):
        """Свежий результат пробы или ``None``; устаревший обновляется в фоне.

        ``None`` — не сбой, а «ещё не знаем»: вызывающий подставит ``unknown``
        или свежий health-отчёт. Проба не дублируется, пока предыдущая идёт.
        """
        now = time.monotonic()
        with self._lock:
            record = self._done.get(key)
            if record is not None and now - record[0] <= self.FRESH:
                return _copy(record[1])
            if key in self._running or (record is not None
                                        and now - record[0] < self.TTL):
                return None
            self._running.add(key)
        self._spawn(lambda: self._run(key, probe))
        return None

    def result(self, key: str, probe, force: bool = False) -> dict:
        """Состояние пробы для кнопки «Проверить», а не ``None``.

        В отличие от ``get`` панель должна отличать «идёт проверка» от «ещё
        не начинали», поэтому отдаём словарь с ``running``. ``force``
        запускает пробу заново, не дожидаясь ``TTL``; пока прошлая идёт,
        вторую не ставим — иначе двойной клик порождает два запроса.
        """
        now = time.monotonic()
        started = False
        with self._lock:
            record = self._done.get(key)
            running = key in self._running
            fresh = record is not None and now - record[0] <= self.FRESH
            if not force and fresh:
                return self._payload(record, now, False)
            stale = record is None or now - record[0] >= self.TTL
            if not running and (force or stale):
                self._running.add(key)
                running = True
                started = True
        if started:
            self._spawn(lambda: self._run(key, probe))
        with self._lock:
            record = self._done.get(key)
            # Быстрая (или синхронная в тестах) проба уже могла закончиться:
            # ``running`` берём по факту, иначе бейдж вечно показывал «проверяю…».
            running = key in self._running
        return self._payload(record, time.monotonic(), running)

    def peek(self, key: str, max_age: float | None = None) -> dict | None:
        """Свежий готовый результат без запуска пробы.

        Снимок показывает только уже доказанное и не начинает сетевую
        проверку сам: схему опрашивают каждую секунду, проба сюда не влезает.
        ``max_age`` — свой срок жизни для адресатов (``Api.DEST_FRESH``);
        без него действует ``FRESH`` самой пробы.
        """
        limit = self.FRESH if max_age is None else float(max_age)
        with self._lock:
            record = self._done.get(key)
        if record is None or time.monotonic() - record[0] > limit:
            return None
        return self._payload(record, time.monotonic(), False)

    @staticmethod
    def _payload(record, now: float, running: bool) -> dict:
        data = _copy(record[1]) if record is not None else {}
        data["state"] = str(data.get("state") or "")
        data["detail"] = str(data.get("detail") or "")
        data["age"] = (round(max(0.0, now - record[0]), 1)
                       if record is not None else None)
        data["running"] = bool(running)
        return data

    def _run(self, key: str, probe) -> None:
        try:
            result = probe()
        except Exception:  # noqa: BLE001 - сбой пробы не должен ронять UI
            result = {"state": "unknown", "detail": "проверка не удалась"}
        result = result if isinstance(result, dict) else {}
        with self._lock:
            self._done[key] = (time.monotonic(), result)
            self._running.discard(key)


class Api:
    """Фасад над ``TrayApp`` для HTML-интерфейса."""

    #: TTL кэша ``tun.status``: файл состояния не перечитывается на каждый
    #: тик панели (500 снимков — 500 чтений диска ни к чему).
    TUN_TTL = 1.5
    #: TTL кэша числа доменов в VPN-списке: ``blocked.info`` разбирает geosite
    #: (~1 МБ) и не должен стоить этого на каждый тик панели.
    DEST_DOMAINS_TTL = 60.0
    #: URL живой пробы адресата для кнопки «Проверить» на Главной.
    PROBE_URLS = {
        "youtube": "https://www.youtube.com/",
        "discord": "https://discord.com/api/v9/gateway",
    }
    #: Таймаут одной попытки пробы, секунд (в деталь уходит как «за N с»).
    PROBE_TIMEOUT = 6.0

    def __init__(self, app, jobs=None, bridge=None, live=None) -> None:
        self.app = app
        self.jobs = jobs if jobs is not None else JobRunner()
        self.bridge = bridge
        # Живые пробы нужны экрану, а не офлайн-чтению: фасад без моста
        # (CLI, тесты) остаётся снимком без сети. Переданный ``live`` важнее.
        self.live = live if live is not None else (
            LiveChecks() if bridge is not None else None)
        self._tun_cache: tuple[float, dict] | None = None
        self._domains_cache: tuple[float, int, tuple[str, ...]] | None = None
        self._traffic = traffic.Rates()
        self._shutting_down = False
        #: Фоновая проверка релиза zapret: сеть не должна попадать в get_config.
        self._zapret_lock = threading.Lock()
        self._zapret_refreshing = False
        setter = getattr(self.jobs, "set_listener", None)
        if callable(setter):
            setter(self._job_event)
        self._handlers = {
            "proxy_connect": self._a_proxy_connect,
            "proxy_disconnect": self._a_proxy_disconnect,
            "proxy_restart": self._a_proxy_restart,
            "select_server": self._a_select_server,
            "pick_best_server": self._a_pick_best_server,
            "zapret_start": self._a_zapret_start,
            "zapret_stop": self._a_zapret_stop,
            "zapret_restart": self._a_zapret_restart,
            "zapret_set": self._a_zapret_set,
            "set_strategy": self._a_set_strategy,
            "sweep_strategies": self._a_sweep_strategies,
            "tun_set": self._a_tun_set,
            "droute_set": self._a_droute_set,
            "telegram_mode": self._a_telegram_mode,
            "telegram_config": self._a_telegram_config,
            "set_youtube_via_vpn": self._a_set_youtube_via_vpn,
            "set_system_proxy": self._a_set_system_proxy,
            "set_discord_via": self._a_set_discord_via,
            "scenario_apply": self._a_scenario_apply,
            "scenario_preview": self._a_scenario_preview,
            "profile_apply": self._a_profile_apply,
            "profile_remove": self._a_profile_remove,
            "profile_create": self._a_profile_create,
            "profile_update": self._a_profile_update,
            "profile_delete": self._a_profile_delete,
            "profile_templates": self._a_profile_templates,
            "profile_from_template": self._a_profile_from_template,
            "profile_export": self._a_profile_export,
            "profile_export_file": self._a_profile_export_file,
            "profile_import": self._a_profile_import,
            "health_check": self._a_health_check,
            "check_target": self._a_check_target,
            "install_components": self._a_install_components,
            "components_status": self._a_components_status,
            "components_check": self._a_components_check,
            "components_update": self._a_components_update,
            "components_ensure": self._a_components_ensure,
            "set_auto_update_components": self._a_set_auto_update_components,
            "updates_check": self._a_updates_check,
            "update_all": self._a_update_all,
            "update_zapret": self._a_update_zapret,
            "zapret_recheck": self._a_zapret_recheck,
            "set_theme": self._a_set_theme,
            "set_autostart": self._a_set_autostart,
            "set_quiet": self._a_set_quiet,
            "export_settings": self._a_export_settings,
            "import_settings": self._a_import_settings,
            "wizard_install": self._a_wizard_install,
            "wizard_test": self._a_wizard_test,
            "wizard_finish": self._a_wizard_finish,
            "wizard_skip": self._a_wizard_skip,
            "wizard_next": self._a_wizard_next,
            "wizard_back": self._a_wizard_back,
            "wizard_install_all": self._a_wizard_install_all,
            "wizard_vpn_save": self._a_wizard_vpn_save,
            "wizard_transfer": self._a_wizard_transfer,
            "wizard_transfer_status": self._a_wizard_transfer_status,
            "wizard_reset": self._a_wizard_reset,
            "relaunch_elevated": self._a_relaunch_elevated,
            "set_youtube_ws": self._a_set_youtube_ws,
            "set_game_filter": self._a_set_game_filter,
            "update_app": self._a_update_app,
            "check_app_update": self._a_check_app_update,
            "disable_all": self._a_disable_all,
            "uninstall": self._a_uninstall,
            "connect_best": self._a_connect_best,
            "vpn_import": self._a_vpn_import,
            "vpn_save": self._a_vpn_save,
            "vpn_servers": self._a_vpn_servers,
            "vpn_clear": self._a_vpn_clear,
            "vpn_subscription_refresh": self._a_vpn_subscription_refresh,
        }

    # ---- подключение моста -------------------------------------------------
    def attach(self, bridge):
        """Подключить ``WebBridge`` для событий UI (позднее связывание)."""
        self.bridge = bridge
        return self

    def public_api(self):
        """Обёртка для фронта: только методы из ``PUBLIC_METHODS``.

        pywebview берёт у объекта все публичные атрибуты; ``SimpleNamespace``
        с явным списком не даёт странице добраться до ``app``, ``jobs`` и
        прочих внутренностей фасада.
        """
        return types.SimpleNamespace(
            **{name: getattr(self, name) for name in PUBLIC_METHODS})

    def shutdown(self) -> None:
        """Остановить фасад: новые вызовы отказывают, задачи отменяются."""
        if self._shutting_down:
            return
        self._shutting_down = True
        self._tun_cache = None
        try:
            self.jobs.shutdown()
        except Exception:  # noqa: BLE001 - выход не должен падать
            pass

    # ---- конфиг под замком -------------------------------------------------
    def _cfg_locked(self, copy_value: bool = False) -> dict:
        """Текущий конфиг приложения; ссылка или копия — под ``_cfg_lock``."""
        lock = getattr(self.app, "_cfg_lock", None)
        if lock is None:
            cfg = getattr(self.app, "cfg", None)
            cfg = cfg if isinstance(cfg, dict) else {}
            return dict(cfg) if copy_value else cfg
        with lock:
            cfg = getattr(self.app, "cfg", None)
            cfg = cfg if isinstance(cfg, dict) else {}
            return dict(cfg) if copy_value else cfg

    # ---- события -----------------------------------------------------------
    def _emit(self, event: str, payload) -> None:
        bridge = self.bridge
        if bridge is None:
            return
        try:
            bridge.emit(event, payload)
        except Exception:  # noqa: BLE001
            pass

    def _job_event(self, snapshot: dict) -> None:
        self._emit("job", _redact(snapshot))

    def _changed(self) -> None:
        # Состояние TUN могло измениться действием — кэш снимка устарел.
        self._tun_cache = None
        self._emit("state", self.snapshot())

    def _toast(self, text: str, kind: str = "info") -> None:
        self._emit("toast", {"text": str(text), "kind": str(kind)})

    # ---- чтение ------------------------------------------------------------
    #: Свежесть результата пробы адресата, секунд: старше — не доказательство.
    #: 10 минут, чтобы бейдж не гас через минуту после единственной проверки.
    DEST_FRESH = 600.0

    def _tun_state(self) -> dict:
        """``tun.status()`` с коротким кэшем: чтение state-файла не на каждый тик."""
        cached = self._tun_cache
        now = time.monotonic()
        if cached is not None and now - cached[0] < self.TUN_TTL:
            return cached[1]
        try:
            state = tun.status()
        except Exception:  # noqa: BLE001
            state = {}
        state = state if isinstance(state, dict) else {}
        self._tun_cache = (now, state)
        return state

    def resample_traffic(self) -> dict:
        """Принудительный опрос счётчиков трафика мимо кэша ``MIN_INTERVAL``."""
        return _copy(self._traffic.update(force=True))

    @staticmethod
    def _guarded(value, redact: bool):
        """Копия поля снимка; ``redact`` — прогнать через маску секретов."""
        value = value if value is not None else {}
        if redact:
            cleaned = _redact(value)
            if cleaned is not value:
                return cleaned
        return _clone(value)

    def _vpn_sources(self, cfg: dict) -> tuple[int, tuple[str, ...]]:
        """Домены, реально уходящие в VPN: ``(сколько, какие)``.

        ``blocked.info`` разбирает geosite (~1 МБ), а файл оверрайдов читается
        с диска — поэтому кэш на ``DEST_DOMAINS_TTL``: снимок опрашивается
        каждую секунду, а списки меняются редко. Без установленного списка
        считаем домены аудита (``routes.proxy_domains``) — они тоже через VPN.
        """
        cached = self._domains_cache
        now = time.monotonic()
        if cached is not None and now - cached[0] < self.DEST_DOMAINS_TTL:
            return cached[1], cached[2]
        proxied: tuple[str, ...] = ()
        try:
            proxied = tuple(str(d) for d in routes.proxy_domains() if d)
        except Exception:  # noqa: BLE001 - нет файла маршрутов — пусто
            proxied = ()
        count = 0
        try:
            info = blocked.info(cfg)
            if info.get("enabled", True) and info.get("installed"):
                count = int(info.get("count") or 0)
        except Exception:  # noqa: BLE001 - нет списка — считаем по оверрайдам
            count = 0
        if count <= 0:
            count = len(proxied)
        self._domains_cache = (now, count, proxied)
        return count, proxied

    @staticmethod
    def _probe_items(report: dict) -> dict[str, dict]:
        """Пункты health-отчёта по id: только то, что уже проверено."""
        items: dict[str, dict] = {}
        for item in (report or {}).get("items") or []:
            if isinstance(item, dict) and item.get("id"):
                items[str(item["id"])] = item
        return items

    @staticmethod
    def _route_has_service(entries, service: str) -> bool:
        """Есть ли домены сервиса (или ``geosite:<service>``) в списке правил."""
        wanted = set(routes.SERVICE_DOMAINS.get(service, ()))
        for raw in entries or ():
            entry = str(raw or "").strip().lower()
            if not entry:
                continue
            if entry == f"geosite:{service}":
                return True
            base = entry.split(":", 1)[-1] if ":" in entry else entry
            base = base[2:] if base.startswith("*.") else base
            if base in wanted:
                return True
        return False

    @staticmethod
    def _report_fresh(report: dict) -> bool:
        """Отчёт моложе ``DEST_FRESH`` секунд; часы из будущего — не свежий."""
        try:
            checked = float((report or {}).get("checked") or 0)
        except (TypeError, ValueError):
            return False
        age = time.time() - checked
        return 0.0 <= age <= Api.DEST_FRESH

    @staticmethod
    def _telegram_probe(proxy: dict):
        """Проба Telegram: Bot API тем же путём, что и в ``health.collect``."""
        proxy = proxy or {}
        try:
            port = int(proxy.get("port") or 0)
        except (TypeError, ValueError):
            port = 0
        if not proxy.get("running"):
            port = 0

        def probe() -> dict:
            item = health._check_telegram(port or None, 4.0)
            state = str(item.get("state") or "")
            if state == "ok":
                return {"state": "ok", "detail": "Bot API отвечает"}
            if state == "bad":
                return {"state": "fail",
                        "detail": str(item.get("detail") or "Bot API недоступен")}
            # off — прокси выключен; это факт только что снятой пробы.
            return {"state": "fail" if not port else "unknown",
                    "detail": "нужен VPN" if not port else "не проверено"}

        return probe

    def _media_paths(self, cfg: dict, tun_state: dict,
                     status_state: dict) -> dict:
        """Фактический путь YouTube/Discord и факты, на которых он держится.

        Один расчёт на карточку схемы и на живую пробу: иначе кнопка
        «Проверить» проверяет не тот путь, который нарисован.
        """
        status_state = status_state if isinstance(status_state, dict) else {}
        proxy = getattr(self.app, "proxy", None)
        proxy = proxy if isinstance(proxy, dict) else {}
        proxy_up = bool(proxy.get("running"))
        tun_up = bool((tun_state or {}).get("running"))
        zapret_up = bool((status_state.get("zapret") or {}).get("running"))
        youtube_via_vpn = bool(cfg.get("youtube_via_vpn"))
        domains, proxied = self._vpn_sources(cfg)

        if youtube_via_vpn:
            youtube_path, youtube_rule = "vpn", "youtube_via_vpn"
        elif zapret_up:
            youtube_path, youtube_rule = "zapret", "zapret"
        else:
            youtube_path, youtube_rule = "direct", "direct"

        manual = cfg.get("xray_routes") or ()
        discord_proxy_flag = bool(proxy.get("discord_proxy"))
        discord_listed = self._route_has_service(manual, "discord") or \
            self._route_has_service(proxied, "discord")
        discord_rule = ""
        # Явный выбор пользователя сильнее аудита: при discord_via=zapret
        # домены не попадают в прокси-правила, даже если старые оверрайды
        # эскалации ещё лежат в route_overrides.json.
        if config.normalise_discord_via(cfg.get("discord_via")) == "zapret" \
                and zapret_up:
            discord_path, discord_rule = "zapret", "discord_via"
        elif discord_proxy_flag or discord_listed or bool(cfg.get("droute_enabled")):
            discord_path = "vpn"
            if discord_proxy_flag:
                discord_rule = "discord_proxy"
            elif discord_listed:
                discord_rule = "discord-домены в прокси"
            else:
                discord_rule = "droute_enabled"
        elif zapret_up:
            discord_path, discord_rule = "zapret", "zapret"
        else:
            discord_path, discord_rule = "direct", "direct"

        return {
            "proxy_up": proxy_up, "tun_up": tun_up, "zapret_up": zapret_up,
            "youtube_via_vpn": youtube_via_vpn, "domains": domains,
            "proxied": proxied, "discord_proxy_flag": discord_proxy_flag,
            "youtube": (youtube_path, youtube_rule),
            "discord": (discord_path, discord_rule),
        }

    def _dest_probe(self, item: str, path: str | None = None,
                    cfg: dict | None = None, proxy: dict | None = None):
        """Ключ кэша и проба адресата по его фактическому маршруту.

        ``path`` — та же линия, что на схеме (``_media_paths``): ``zapret``
        идёт прямым HTTP (обход DPI работает на уровне системы, прокси тут
        ни при чём), ``vpn`` — через локальный прокси. Иначе карточка
        показывала бы один путь, а проба проверяла другой.
        """
        if cfg is None:
            cfg = self._cfg_locked(copy_value=True)
        if proxy is None:
            proxy = getattr(self.app, "proxy", None)
        proxy = proxy if isinstance(proxy, dict) else {}
        if item == "telegram":
            # Ключ стабилен: результат пробы не должен теряться из-за того,
            # что сменился порт прокси. Чтение в ``_destinations`` — тот же ключ.
            return "probe:telegram", self._telegram_probe(proxy)
        url = self.PROBE_URLS.get(item)
        if not url:
            return None, None
        if path is None:
            paths = self._media_paths(cfg, self._tun_state(),
                                      getattr(self.app, "status", None))
            path = paths.get(item, ("direct", ""))[0]
        port = None
        proxied = path == "vpn"
        if proxied and proxy.get("running"):
            try:
                port = int(proxy.get("port") or cfg.get("xray_port") or 0) or None
            except (TypeError, ValueError):
                port = None
        timeout = self.PROBE_TIMEOUT
        where = "через VPN · " if proxied else "напрямую · "
        # Ключ не зависит от пути: проба, снятая при ``zapret``, остаётся
        # видна, когда схема уже показывает ``vpn``. Фактический путь проба
        # записывает в ``probe_path``, и карточка честно отметит расхождение.
        key = f"probe:{item}"

        def probe() -> dict:
            stamp = round(time.time())
            if proxied and port is None:
                return {"state": "fail", "detail": "нужен VPN",
                        "probe_path": path, "probe_at": stamp}
            result = health._http_retry(url, port if proxied else None, timeout)
            base = {"probe_path": path, "probe_at": stamp}
            if result.get("ok"):
                # ok только по реальному HTTP-ответу младше 500.
                return {"state": "ok",
                        "detail": where + f"страница отвечает, {result['status']}",
                        **base}
            if result.get("error"):
                return {"state": "fail",
                        "detail": where + f"нет ответа за {timeout:g} с",
                        **base}
            return {"state": "fail",
                    "detail": where + f"ответ {result.get('status')}",
                    **base}

        return key, probe

    def probe_destinations(self, ids=None, force=False) -> dict:
        """Живая проба YouTube, Discord и Telegram для кнопки «Проверить».

        Сеть уходит в фоновый поток ``LiveChecks``: ``snapshot`` сюда не
        обращается. По каждому id отдаём ``state``/``detail`` либо
        ``running: true`` — панель опрашивает повторно, пока проверка идёт.
        ``ok`` ставится только по реальному ответу, таймаут — ``fail``.
        """
        if isinstance(ids, str):
            wanted = [ids]
        elif isinstance(ids, (list, tuple)):
            wanted = [str(item) for item in ids]
        else:
            wanted = list(self.PROBE_URLS) + ["telegram"]
        out: dict[str, dict] = {}
        for item in wanted:
            if item not in self.PROBE_URLS and item != "telegram":
                continue
            key, probe = self._dest_probe(item)
            if self.live is None or key is None:
                out[item] = {"state": "", "detail": "проба недоступна",
                             "running": False, "age": None}
                continue
            try:
                out[item] = self.live.result(key, probe, force=bool(force))
            except Exception:  # noqa: BLE001 - кнопка не должна ронять панель
                out[item] = {"state": "", "detail": "проба не запустилась",
                             "running": False, "age": None}
        return out

    def _destinations(self, cfg: dict, report: dict, tun_state: dict,
                      status_state: dict) -> list[dict]:
        """Второй уровень схемы: куда реально ведёт каждый путь.

        ``path`` считается из фактов — флагов конфига и живого статуса
        процессов, — а не зашит: сняли ``youtube_via_vpn`` или остановили
        прокси, и линия на схеме честно переезжает.

        Статусы берутся только из свежих данных, и живая проба сильнее
        отчёта: результат «Проверить» моложе ``LiveChecks.FRESH`` перекрывает
        ``health.json``, а сам отчёт учитывается, только если моложе
        ``DEST_FRESH``. Старый ``health.json`` (например, ``vpn: off`` с
        прошлого запуска) статусом не считается — иначе карточка показывала бы
        провал при живом прокси. Нет ни того, ни другого — ``unknown``, а не
        ``fail``.
        """
        fresh = self._report_fresh(report)
        items = self._probe_items(report) if fresh else {}
        status_state = status_state if isinstance(status_state, dict) else {}
        proxy = getattr(self.app, "proxy", None)
        proxy = proxy if isinstance(proxy, dict) else {}
        media = self._media_paths(cfg, tun_state, status_state)
        proxy_up = media["proxy_up"]
        tun_up = media["tun_up"]
        zapret_up = media["zapret_up"]
        youtube_via_vpn = media["youtube_via_vpn"]
        domains = media["domains"]
        discord_proxy_flag = media["discord_proxy_flag"]
        youtube_path, youtube_rule = media["youtube"]
        discord_path, discord_rule = media["discord"]
        tgws_info = status_state.get("tgwsproxy") or {}
        tgws_up = bool(tgws_info.get("running") or tgws_info.get("listening"))

        def live_status(item_id: str,
                        path: str) -> tuple[str, str, float | None, str] | None:
            """Свежий результат кнопки «Проверить»: он перекрывает кэш.

            Третьим элементом — возраст пробы в секундах: карточка пишет по
            нему «проверено N мин назад», не заводя свой таймер. Четвёртым —
            путь, по которому проба шла: ключ больше не кодирует путь, и без
            него нельзя отличить «проверено здесь» от «проверено не здесь».
            """
            if self.live is None:
                return None
            try:
                key, _probe = self._dest_probe(item_id, path, cfg=cfg,
                                               proxy=proxy)
                live = (self.live.peek(key, max_age=self.DEST_FRESH)
                        if key else None)
            except Exception:  # noqa: BLE001 - проба не должна ронять схему
                return None
            if not isinstance(live, dict):
                return None
            state = str(live.get("state") or "")
            if state not in ("ok", "fail", "bad"):
                return None
            try:
                age = max(0.0, float(live.get("age")))
            except (TypeError, ValueError):
                age = None
            detail = str(live.get("detail") or "")
            probe_path = str(live.get("probe_path") or "")
            if state == "ok":
                return "ok", detail or "работает", age, probe_path
            return "fail", detail or "не работает", age, probe_path

        def stream_status(item_id: str,
                          path: str) -> tuple[str, str, str, float | None, str]:
            live = live_status(item_id, path)
            if live is not None:
                state, detail, age, probe_path = live
                if probe_path and probe_path != path:
                    detail = f"{detail} · проверено по пути {probe_path}"
                return state, detail, "live", age, probe_path
            # Только свежий отчёт: bad из устаревшего — не приговор.
            state = str((items.get(item_id) or {}).get("state") or "")
            if state == "ok":
                return "ok", "открывается", "health", None, ""
            if state == "bad":
                return "fail", "не открывается", "health", None, ""
            return "unknown", "не проверено", "health", None, ""

        youtube_status, youtube_detail, youtube_from, youtube_age, \
            youtube_probe_path = stream_status("youtube", youtube_path)
        if youtube_status == "ok" and youtube_from == "health":
            # health качает поток, а не только страницу — «видео» точнее.
            youtube_detail = "видео открывается"

        discord_status, discord_detail, _, discord_age, discord_probe_path = \
            stream_status("discord", discord_path)

        def probe_fields(age: float | None) -> dict:
            """Время живой пробы для карточки: unix-момент и возраст в секундах."""
            if age is None:
                return {"probe_at": None, "probe_age": None}
            return {"probe_at": round(time.time() - age),
                    "probe_age": round(age, 1)}

        if proxy_up or tun_up:
            blocked_path, blocked_status = "vpn", "ok"
            blocked_detail = f"{domains} доменов через VPN"
        else:
            # Прокси выключен: список ведёт напрямую, часть сайтов не откроется.
            blocked_path, blocked_status = "direct", "fail"
            blocked_detail = "идёт напрямую — часть сайтов может не открыться"

        mode = config.normalise_telegram_mode(cfg.get("telegram_mode"))
        telegram_probe_age: float | None = None
        telegram_probe_path = ""
        if mode == "tgws":
            telegram_path = "tgws"
            try:
                tgws_port = int(tgws_info.get("port")
                                or cfg.get("tgws_port") or 1443)
            except (TypeError, ValueError):
                tgws_port = 1443
            service_detail = f"через tg-ws-proxy · порт {tgws_port} слушает"
            if not tgws_up:
                telegram_status = "fail"
                telegram_detail = "не отвечает: служба не запущена"
            else:
                telegram_status = "ok"
                telegram_detail = service_detail
            # Свежая проба Bot API сильнее факта службы: она говорит, отвечает
            # ли Telegram по существу. Факт службы не подменяем — обе части
            # остаются в detail, иначе пропадёт «порт слушает».
            live = live_status("telegram", telegram_path)
            if live is not None:
                live_state, live_detail, telegram_probe_age, \
                    telegram_probe_path = live
                telegram_detail = f"{live_detail} · {telegram_detail}"
                if tgws_up:
                    telegram_status = "ok" if live_state == "ok" else live_state
        else:
            telegram_path = "vpn" if proxy_up else "direct"
            where = "через VPN" if telegram_path == "vpn" else "напрямую"
            telegram_status, telegram_detail = "unknown", f"{where} · не проверено"
            live = None
            if self.live is not None:
                live = self.live.get("probe:telegram",
                                     self._telegram_probe(proxy))
            if live is not None:
                telegram_status = str(live.get("state") or "unknown")
                telegram_detail = (f"{where} · {live.get('detail')}"
                                   if live.get("detail")
                                   else f"{where} · не проверено")
                # Путь и возраст пробы — для карточки, как у youtube/discord:
                # ``get`` отдаёт только результат, время берём из кэша проб.
                telegram_probe_path = telegram_path
                stamp = self.live.peek("probe:telegram",
                                       max_age=self.DEST_FRESH)
                if stamp is not None:
                    try:
                        telegram_probe_age = max(0.0,
                                                 float(stamp.get("age")))
                    except (TypeError, ValueError):
                        telegram_probe_age = None
            elif fresh:
                state = str((items.get("telegram") or {}).get("state") or "")
                if state == "ok":
                    telegram_status = "ok"
                    telegram_detail = f"{where} · Bot API отвечает"
                elif state in ("bad", "off"):
                    telegram_status = "fail"
                    telegram_detail = f"{where} · " + (
                        "нужен VPN" if state == "off" else "Bot API не отвечает")

        telegram_node = {
            "id": "telegram", "title": "Telegram", "path": telegram_path,
            "status": telegram_status, "detail": telegram_detail,
            "rule": ("tgws" if telegram_path == "tgws"
                     else "proxy" if telegram_path == "vpn" else "direct"),
            "flags": {"telegram_mode": mode, "tgws_running": tgws_up,
                      "proxy_running": proxy_up},
        }
        if mode in ("tgws", "xray"):
            # Кнопка «Проверить» и возраст пробы — как у youtube/discord:
            # даже без пробы карточка даёт кнопку и не прячет статус службы
            # (в xray-ветке — прежний факт «через VPN»/«напрямую»).
            telegram_node["probe"] = True
            telegram_node["probe_path"] = telegram_probe_path or None
            telegram_node.update(probe_fields(telegram_probe_age))

        return [
            {"id": "youtube", "title": "YouTube", "path": youtube_path,
             "status": youtube_status, "detail": youtube_detail,
             "rule": youtube_rule, "probe": True,
             "probe_path": youtube_probe_path or None,
             **probe_fields(youtube_age),
             "flags": {"youtube_via_vpn": youtube_via_vpn,
                       "zapret_running": zapret_up,
                       "proxy_running": proxy_up}},
            {"id": "discord", "title": "Discord", "path": discord_path,
             "status": discord_status, "detail": discord_detail,
             "rule": discord_rule, "probe": True,
             "probe_path": discord_probe_path or None,
             **probe_fields(discord_age),
             "flags": {"droute_enabled": bool(cfg.get("droute_enabled")),
                       "discord_proxy": discord_proxy_flag,
                       "zapret_running": zapret_up,
                       "proxy_running": proxy_up}},
            {"id": "blocked", "title": "Заблокированные сайты",
             "path": blocked_path, "status": blocked_status,
             "detail": blocked_detail,
             "rule": "proxy" if blocked_path == "vpn" else "direct",
             "flags": {"proxy_running": proxy_up, "tun_running": tun_up}},
            telegram_node,
            {"id": "other", "title": "Остальные сайты", "path": "direct",
             "status": "ok", "detail": "напрямую", "rule": "direct",
             "flags": {}},
        ] + self._profile_destinations(cfg, tun_state)

    def _profile_destinations(self, cfg: dict, tun_state: dict) -> list[dict]:
        """Включённые профили отдельными блоками на схеме.

        Блок висит на ветке своего пути — по тем же правилам, что чипы
        профилей в узле (``PROFILE_OWNERS`` на клиенте): ``direct``/``zapret``
        остаются собой, ``proxy`` и ``vpn`` идут в VPN, ``tun`` — туда же,
        потому что отдельной ветки TUN среди адресатов нет.

        Статус — ``ok`` только у работающего профиля: включённый, но
        требующий TUN при выключенном туннеле сейчас не работает. У сервисов
        со своей карточкой (YouTube, Discord, Telegram) блок не дублируется.
        """
        try:
            listed = custom_profiles.list_all(cfg)
        except Exception:  # noqa: BLE001 - схема не должна падать из-за каталога
            listed = []
        tun_on = bool(profiles.tun_active(cfg)) or \
            bool((tun_state or {}).get("running"))
        rows: list[dict] = []
        for item in listed:
            if not item or not item.get("enabled"):
                continue
            profile_id = str(item.get("id") or "")
            if not profile_id or profile_id in PROFILE_DEST_HAS_CARD:
                continue
            path = PROFILE_DEST_PATHS.get(str(item.get("path") or ""))
            if not path:
                continue
            needs_tun = bool(item.get("tun"))
            rows.append({
                "id": f"profile:{profile_id}",
                "title": str(item.get("title") or profile_id),
                "path": path,
                "status": "ok" if (not needs_tun or tun_on) else "unknown",
                "detail": "профиль включён",
                "profile": profile_id,
            })
        rows.sort(key=lambda row: row["path"])
        if len(rows) > PROFILE_DEST_LIMIT:
            tail = len(rows) - PROFILE_DEST_LIMIT
            rest_path = rows[PROFILE_DEST_LIMIT]["path"]
            rows = rows[:PROFILE_DEST_LIMIT] + [{
                "id": "profile:more",
                "title": f"и ещё {tail}",
                "path": rest_path,
                "status": "unknown",
                "detail": "включённые профили",
                "profile": "",
            }]
        return rows


    def snapshot(self) -> dict:
        """Снимок состояния для дашборда: без сети; диск — только через кэш."""
        app = self.app
        cfg = self._cfg_locked(copy_value=True)
        # Секреты живут только в путях конфига и серверов (status/proxy) и в
        # текстах отчётов (updates/sweep). Остальные поля снимка заведомо
        # безопасны: гонять по ним re.sub в 500 тиков — это секунды впустую.
        report = _clone(getattr(app, "health_report", None) or {})
        report = report if isinstance(report, dict) else {}
        level = str(getattr(app, "_level", "") or "") or _level_of(report)
        try:
            admin = bool(status.is_admin())
        except Exception:  # noqa: BLE001
            admin = False
        tun_state = self._tun_state()
        status_state = getattr(app, "status", None)
        status_state = status_state if isinstance(status_state, dict) else {}
        status_payload = self._guarded(status_state, True)
        if not isinstance(status_payload, dict):
            status_payload = {}
        # Четвёртая ветка схемы: tg-ws-proxy. ``mode`` — куда сейчас ведёт
        # Telegram; ``enabled`` — включён ли режим, ``running`` — живой процесс.
        tgws_info = status_state.get("tgwsproxy") or {}
        mode = config.normalise_telegram_mode(cfg.get("telegram_mode"))
        status_payload["tgws"] = {
            "enabled": mode == "tgws",
            "running": bool(tgws_info.get("running")
                            or tgws_info.get("listening")),
            "mode": mode,
            "port": tgws_info.get("port"),
        }
        payload = {
            "status": status_payload,
            "proxy": self._guarded(getattr(app, "proxy", None), True),
            "tun": _clone(tun_state),
            # Счётчики трафика: не чаще раза в ``traffic.MIN_INTERVAL``,
            # остальные вызовы отдают последний снимок.
            "traffic": _copy(self._traffic.update()),
            "health": report,
            # Второй уровень схемы «куда ведут пути»: только уже снятый отчёт.
            "destinations": self._destinations(cfg, report, tun_state,
                                               status_state),
            "level": level,
            "verdict": str(report.get("verdict") or ""),
            "busy": _clone(getattr(app, "busy", None) or {}),
            "admin": admin,
            "updates": self._guarded(getattr(app, "updates_report", None), True),
            # Только кэш релиза программы: как и ``zapret_state``, без сети.
            "app_update": self._app_update_block(),
            # Снимок компонентов — тоже только кэш тегов, без сети.
            "components_auto": self._components_auto_block(cfg),
            "sweep": self._guarded(getattr(app, "sweep", None), True),
            # Только кэш релиза: снимок опрашивается каждую секунду, сеть здесь
            # недопустима. Полную проверку делает wizard_status/zapret_recheck.
            "zapret_state": self._zapret_state(cfg, blocking=False),
            "updated_at": float(getattr(app, "updated_at", 0.0) or 0.0),
            "servers_loading": bool(getattr(app, "_servers_loading", False)),
            "ui_engine": config.normalise_ui_engine(cfg.get("ui_engine")),
        }
        return payload

    def get_config(self) -> dict:
        """Конфиг без секретов: подписка → флаг, ссылки → счётчик."""
        cfg = self._cfg_locked(copy_value=True)
        if "xray_subscription" in cfg:
            raw = cfg.pop("xray_subscription")
            cfg["has_subscription"] = bool(str(raw or "").strip())
        if "xray_links" in cfg:
            raw = cfg.pop("xray_links")
            cfg["links_count"] = _links_count(raw)
        else:
            cfg["links_count"] = 0
        cfg["zapret_state"] = self._zapret_state(cfg, blocking=False)
        # Свежий релиз zapret подтягиваем в фоне: страница настроек не должна
        # ждать GitHub (зависший DNS держал бы её в «скелетоне»).
        self._refresh_zapret_state()
        cfg["app_update"] = self._app_update_block()
        cfg["components_auto"] = self._components_auto_block(cfg)
        return _redact(cfg)

    @staticmethod
    def _app_update_block() -> dict:
        """Последний известный релиз программы без сети (кэш ``app_update``).

        ``dir`` — фактическая папка, которую удалит деинсталлятор: диалог
        удаления показывает её пользователю.
        """
        try:
            block = _clone(app_update.cached())
        except Exception:  # noqa: BLE001 - кэш не должен ронять снимок
            block = {}
        try:
            block["dir"] = str(app_paths.app_dir())
        except Exception:  # noqa: BLE001
            block["dir"] = ""
        return block

    @staticmethod
    def _components_auto_block(cfg: dict) -> dict:
        """Компоненты в снимке: только кэш тегов (без сети) и флаг автоправки."""
        try:
            items = components_auto.status(cfg)
        except Exception:  # noqa: BLE001 - снимок не должен падать из-за кэша
            items = []
        return {"items": items,
                "auto": bool((cfg or {}).get("auto_update_components"))}

    @staticmethod
    def _zapret_state(cfg: dict, blocking: bool = True) -> dict:
        """Состояние zapret для UI; ошибка чтения не должна ронять снимок."""
        try:
            return _clone(components.zapret_state(cfg, blocking=blocking))
        except Exception:  # noqa: BLE001
            return {"installed": False, "core": "", "tag": None, "latest": None,
                    "update_available": None, "checked_at": 0.0, "stale": False}

    def _refresh_zapret_state(self) -> None:
        """Обновить кэш релиза zapret в фоне — одна проверка за раз.

        Вызывается из ``get_config``: сам ответ отдаётся сразу из кэша, а
        свежий тег появится в следующем снимке. Вторую проверку не запускаем,
        пока идёт первая; без моста (CLI, тесты) сеть не трогаем вовсе.
        """
        if self.bridge is None:
            return
        with self._zapret_lock:
            if self._zapret_refreshing:
                return
            self._zapret_refreshing = True

        def worker() -> None:
            try:
                components.latest_zapret_release(blocking=True)
            except Exception:  # noqa: BLE001 - сеть: остаётся прежний кэш
                pass
            finally:
                with self._zapret_lock:
                    self._zapret_refreshing = False

        threading.Thread(target=worker, daemon=True,
                         name="zapret-release").start()

    def get_scenarios(self) -> dict:
        """Каталог сценариев и состояние выбранного."""
        cfg = getattr(self.app, "cfg", None)
        cfg = cfg if isinstance(cfg, dict) else {}
        return _redact({
            "scenarios": _copy(presets.SCENARIOS),
            "presets": _copy(presets.PRESETS),
            "state": presets.scenario_state(cfg),
            "preset": presets.active(cfg),
        })

    def get_profiles(self) -> dict:
        """Каталог профилей с включённостью, описанием, маршрутами и статусом."""
        cfg = getattr(self.app, "cfg", None)
        payload = _profiles_payload(cfg)
        redacted = _redact(payload)
        # id своего профиля — ключ действия, а не секрет: «custom-1a2b3c4d»
        # маскировщик принимает за токен. Возвращаем id и список включённых
        # как есть, остальное остаётся замаскированным (заметка может нести
        # ссылку, и она должна остаться под маской).
        if isinstance(redacted, dict):
            source, clean = payload["profiles"], redacted.get("profiles")
            if isinstance(clean, list) and len(clean) == len(source):
                for raw, safe in zip(source, clean, strict=True):
                    if isinstance(safe, dict):
                        safe["id"] = raw["id"]
                redacted["enabled"] = list(payload["enabled"])
        return redacted

    def get_diagnostics(self) -> list:
        """Список найденных проблем с готовыми действиями исправления."""
        app = self.app
        cfg = getattr(app, "cfg", None)
        cfg = cfg if isinstance(cfg, dict) else {}
        report = getattr(app, "health_report", None) or {}
        try:
            admin = bool(status.is_admin())
        except Exception:  # noqa: BLE001
            admin = False
        try:
            items = diagnostics.diagnose(
                cfg,
                status_state=getattr(app, "status", None) or None,
                proxy=getattr(app, "proxy", None) or None,
                state={"health": report},
                admin=admin,
            )
        except Exception:  # noqa: BLE001
            items = []
        return _redact(items)

    def get_wizard(self) -> dict:
        """Состояние мастера первого запуска."""
        return self.wizard_status()

    def wizard_status(self) -> dict:
        state = getattr(self.app, "state", None)
        handle = wizard.Wizard.load(state)
        data = handle.data
        slice_ = {"wizard": data}
        done = wizard.is_done(slice_)
        cfg = getattr(self.app, "cfg", None)
        cfg = cfg if isinstance(cfg, dict) else {}
        step = handle.current_step()
        failed = str(data.get("step") or "").startswith("failed:")
        components_now = _wizard_components(cfg)
        reason = ""
        try:
            ok, reason = self._wizard_ready(step, cfg, components_now)
            ready = not failed and ok
        except Exception:  # noqa: BLE001
            ready = False
        try:
            needs = wizard.needs_run(slice_, cfg)
        except Exception:  # noqa: BLE001
            needs = True
        return {
            "schema": int(data.get("schema") or wizard.SCHEMA),
            "step": step,
            "raw": str(data.get("step") or ""),
            "done": bool(done),
            "is_done": bool(done),
            "needs_run": bool(needs),
            "can_back": handle.can_back(),
            "can_next": bool(ready and handle.can_next()),
            # Причина, почему «Далее» недоступна: показывается строкой под
            # кнопками, чтобы не жить только в title.
            "reason": "" if ready else str(reason or ""),
            "steps": list(wizard.STEPS),
            "skippable": list(wizard.SKIPPABLE),
            "skipped": list(data.get("skipped") or []),
            "results": _copy(data.get("results") or {}),
            "notes": _copy(data.get("notes") or {}),
            "done_at": float(data.get("done_at") or 0.0),
            # Для шага «Компоненты»: единая структура и для таблицы, и для
            # условия готовности шага (`_wizard_ready`).
            "components": components_now,
            # deprecated: плоский вид прежнего контракта (zapret/tgws — bool,
            # core — строка). Оставлен алиасом для старых потребителей; новый
            # код читает вложенные поля выше.
            "components_legacy": {
                "zapret": components_now["zapret"]["installed"],
                "core": components_now["zapret"]["core"],
                "tgws": components_now["tgws"]["installed"],
            },
            # Полное состояние с проверкой последнего релиза (с кэшем).
            "zapret_state": self._zapret_state(cfg),
        }

    def get_activity(self, limit: int = 50) -> list:
        """Последние записи журнала (новые сверху)."""
        try:
            count = max(0, int(limit))
        except (TypeError, ValueError):
            count = 50
        try:
            return _redact(activity.recent(count))
        except Exception:  # noqa: BLE001
            return []

    def get_servers(self) -> list:
        """Список серверов без ссылок: только имя, хост, порт, задержка."""
        result = []
        for row in getattr(self.app, "servers", None) or []:
            if not isinstance(row, dict):
                continue
            result.append({
                "name": str(row.get("name") or ""),
                "host": str(row.get("host") or ""),
                "port": row.get("port"),
                "latency": row.get("latency", -1),
            })
        return _redact(result)

    def get_jobs(self) -> list:
        """Копии задач ``JobRunner`` (новые сверху), результат замаскирован."""
        try:
            return _redact(self.jobs.list())
        except Exception:  # noqa: BLE001
            return []

    # ---- действия ----------------------------------------------------------
    def action(self, name: str, args: dict | None = None) -> dict:
        """Выполнить действие по белому списку. Никогда не бросает."""
        try:
            handler = self._handlers.get(str(name))
            if handler is None:
                return {"accepted": False, "job": None,
                        "error": f"неизвестное действие: {name}"}
            result = handler(_sanitize_args(args))
            return self._normalise(result)
        except Exception as exc:  # noqa: BLE001
            return {"accepted": False, "job": None,
                    "error": f"{type(exc).__name__}: {exc}"}

    @staticmethod
    def _normalise(value) -> dict:
        if isinstance(value, dict) and any(
                key in value for key in ("accepted", "job", "error", "ok")):
            out = {
                "accepted": bool(value.get("accepted", value.get("ok", True))),
                "job": value.get("job"),
                "error": value.get("error"),
            }
            for key in ("reason", "result", "steps", "warnings", "preview",
                        "value", "restarted", "version", "restarting",
                        "results", "internet_direct", "script", "servers",
                        "links", "links_count", "subscription", "kind",
                        "subscription_state", "subscription_at",
                        "subscription_error", "connected", "server",
                        "items", "templates", "errors", "clean",
                        "mode", "xray", "tgws", "active", "notes",
                        "instructions", "backup", "installed", "updated",
                        "legacy_found", "legacy_path", "has_settings",
                        "current", "text", "count", "path", "imported", "skipped",
                        "legacy", "legacy_error", "applied"):
                if key in value:
                    out[key] = value[key]
            return out
        if value is False:
            return {"accepted": False, "job": None, "error": "занято"}
        return {"accepted": True, "job": None, "error": None}

    def _invoke(self, name: str, *args) -> tuple[bool, str]:
        """Вызвать метод ``app``; ``(ok, error)`` без выброса наружу."""
        if self._shutting_down:
            return False, "приложение закрывается"
        method = getattr(self.app, name, None)
        if not callable(method):
            return False, f"у приложения нет метода {name}"
        try:
            value = method(*args)
        except Exception as exc:  # noqa: BLE001
            return False, f"{type(exc).__name__}: {exc}"
        if isinstance(value, dict) and "ok" in value:
            return bool(value.get("ok")), str(value.get("error") or "")
        if value is False:
            return False, "занято"
        return True, ""

    def _submit(self, kind: str, fn, title: str) -> dict:
        if self._shutting_down:
            return {"accepted": False, "job": None,
                    "error": "приложение закрывается"}
        try:
            return self.jobs.submit(kind, fn, title=title)
        except Exception as exc:  # noqa: BLE001
            return {"accepted": False, "job": None,
                    "error": f"{type(exc).__name__}: {exc}"}

    def _wait(self, predicate, progress=None, timeout: float = 900.0,
              text: str = "") -> bool:
        """Дождаться условия, изредка обновляя сообщение задачи."""
        if self._shutting_down:
            return False
        deadline = time.monotonic() + max(0.0, float(timeout))
        while time.monotonic() < deadline:
            try:
                if predicate():
                    return True
            except Exception:  # noqa: BLE001
                return False
            if progress is not None:
                progress(text=text or None)
            time.sleep(0.2)
        return False

    # ---- конфиг и план -----------------------------------------------------
    def _save_cfg(self, cfg: dict) -> bool:
        """Сохранить конфиг существующим способом (app.save_config или config)."""
        save = getattr(self.app, "save_config", None)
        if callable(save):
            try:
                return bool(save(cfg))
            except Exception:  # noqa: BLE001
                return False
        try:
            return bool(config.save_config(cfg))
        except Exception:  # noqa: BLE001
            return False

    def _log_save_failure(self) -> None:
        """Журнал: запись конфига не удалась — прежний ``app.cfg`` не тронут."""
        reason = ""
        try:
            reason = str(config.last_write_error() or "")
        except Exception:  # noqa: BLE001 - журнал не должен ронять ответ
            reason = ""
        message = "не удалось сохранить настройки"
        if reason:
            message = f"{message}: {reason}"
        try:
            activity.log(message, kind="warn")
        except Exception:  # noqa: BLE001 - журнал не должен ронять ответ
            pass

    def _publish_cfg(self, value: dict, writer=None) -> bool:
        """Записать конфиг на диск и только потом опубликовать его.

        Вызывается под ``_cfg_lock``. Новый словарь вместо правки старого:
        читатели со ссылкой не увидят наполовину обновлённый конфиг. Если
        запись не удалась, ``app.cfg`` остаётся прежним и статус не
        сбрасывается — иначе интерфейс показал бы то, чего нет на диске.
        """
        save = writer if callable(writer) else self._save_cfg
        try:
            written = bool(save(value))
        except Exception:  # noqa: BLE001 - запись не должна ронять фасад
            written = False
        if not written:
            self._log_save_failure()
            return False
        self.app.cfg = value
        # Конфиг изменился: собранный статус (маршрут, Telegram, порты) устарел.
        status.invalidate()
        return True

    def _store_cfg(self, cfg: dict) -> bool:
        """Слить ``cfg`` с текущим и записать — всё под ``_cfg_lock``.

        Порядок важен: прочитать текущий → слить → записать на диск → и только
        потом опубликовать ``app.cfg`` и инвалидировать статус. Параллельные
        записи не теряют ключи, а при ошибке записи конфиг в памяти остаётся
        прежним.
        """
        lock = getattr(self.app, "_cfg_lock", None)
        if lock is None:
            return self._store_cfg_locked(cfg)
        with lock:
            return self._store_cfg_locked(cfg)

    def _store_cfg_locked(self, cfg: dict) -> bool:
        target = getattr(self.app, "cfg", None)
        merged = dict(target) if isinstance(target, dict) else {}
        merged.update(dict(cfg))
        return self._publish_cfg(merged)

    def _replace_cfg(self, cfg: dict) -> bool:
        """Заменить ``app.cfg`` целиком (сброс мастера) тем же порядком.

        Пишет ``config.save_config``, как сброс и раньше, но под общим замком
        и с публикацией только после успешной записи.
        """
        value = dict(cfg)

        def writer(payload: dict) -> bool:
            return config.save_config(payload)

        lock = getattr(self.app, "_cfg_lock", None)
        if lock is None:
            return self._publish_cfg(value, writer)
        with lock:
            return self._publish_cfg(value, writer)

    def _prepare_plan(self, plan: dict) -> dict:
        """Синхронная часть плана: конфиг и файлы zapret."""
        merged = plan.get("cfg")
        if not isinstance(merged, dict) or merged is getattr(self.app, "cfg", None):
            return {"ok": False, "error": "план не применён", "steps": []}
        steps: list[dict] = []
        if not self._store_cfg(merged):
            return {"ok": False, "error": "конфиг не сохранён", "steps": steps}
        files = plan.get("files") or {}
        zapret_dir = str((getattr(self.app, "cfg", None) or {}).get("zapret_dir")
                         or "").strip()
        if zapret_dir and files:
            if files.get("youtube_ws"):
                ok = bool(config.set_youtube_ws(zapret_dir, files["youtube_ws"]))
                steps.append({"step": "files.youtube_ws", "ok": ok})
            if files.get("game_filter"):
                ok = bool(config.set_game_filter(
                    zapret_dir, files["game_filter"],
                    merged.get("game_filter_tcp"),
                    merged.get("game_filter_udp")))
                steps.append({"step": "files.game_filter", "ok": ok})
        failed = [step for step in steps if not step.get("ok")]
        return {"ok": not failed,
                "error": "" if not failed else "файлы zapret не записаны",
                "steps": steps}

    def _restart_steps(self, plan: dict, progress) -> dict:
        """Перезапуски плана — тело задачи; каждый шаг виден в ``job``."""
        merged = plan.get("cfg") or {}
        restart = tuple(plan.get("restart") or ())
        total = max(1, len(restart))
        steps: list[dict] = []
        for index, item in enumerate(restart):
            if self._shutting_down:
                return {"ok": False, "error": "приложение закрывается",
                        "steps": steps}
            percent = 10 + int(85 * index / total)
            if item == "tun":
                ok, error = self._invoke(
                    "set_tun_enabled", bool(merged.get("tun_enabled")))
                label = "полный туннель"
            elif item == "zapret":
                if merged.get("tun_enabled"):
                    # TUN сам гасит zapret: перезапуск вернул бы конфликт.
                    steps.append({"step": "zapret", "ok": True,
                                  "message": "пропущен: включён TUN"})
                    continue
                ok, error = self._invoke("restart_zapret")
                label = "zapret"
            elif item == "xray":
                ok, error = self._invoke("restart_proxy")
                label = "Xray"
            else:
                continue
            step = {"step": item, "ok": bool(ok)}
            if not ok and error:
                step["error"] = error
            steps.append(step)
            progress(text=f"перезапуск: {label}", percent=percent,
                     step="restart")
        failed = [step for step in steps if not step.get("ok")]
        return {"ok": not failed,
                "error": "" if not failed else "часть шагов не удалась",
                "steps": steps}

    def _start_plan(self, plan: dict, kind: str, title: str) -> dict:
        """Сохранить конфиг/файлы и запустить перезапуски фоновой задачей."""
        prepared = self._prepare_plan(plan)
        if not prepared.get("ok"):
            return {"accepted": False, "job": None,
                    "error": prepared.get("error"),
                    "steps": prepared.get("steps"), "warnings": []}
        warnings = list(plan.get("warnings") or [])
        if not tuple(plan.get("restart") or ()):
            return {"accepted": True, "job": None, "error": None,
                    "steps": prepared.get("steps"), "warnings": warnings}
        submitted = self._submit(
            kind, lambda progress: self._restart_steps(plan, progress), title)
        submitted["steps"] = prepared.get("steps")
        submitted["warnings"] = warnings
        return submitted

    # ---- действия: прокси и маршруты --------------------------------------
    def _a_proxy_connect(self, args: dict) -> bool:
        self.app.set_proxy(True)
        self._changed()
        self._toast("подключаю VPN…")
        return True

    def _a_proxy_disconnect(self, args: dict) -> bool:
        self.app.set_proxy(False)
        self._changed()
        self._toast("отключаю VPN…")
        return True

    def _a_proxy_restart(self, args: dict) -> bool:
        ok, error = self._invoke("restart_proxy")
        self._changed()
        if not ok:
            return {"accepted": False, "error": error}
        self._toast("перезапускаю Xray…")
        return True

    def _a_select_server(self, args: dict) -> dict:
        name = str(args.get("name") or args.get("server") or "").strip()
        if not name:
            return {"accepted": False, "error": "не указан сервер"}
        self.app.select_server(name)
        self._changed()
        return True

    def _a_pick_best_server(self, args: dict) -> dict:
        ok, error = self._invoke("pick_best_server")
        self._changed()
        if not ok:
            return {"accepted": False, "error": error}
        return True

    #: Сколько ждать, пока автоподбор подключит сервер. Перебор кандидатов
    #: идёт до ~3×8 с плюс скан подписки — 75 с с запасом.
    CONNECT_BEST_TIMEOUT = 75.0

    def _a_connect_best(self, args: dict) -> dict:
        """Подобрать лучший сервер и дождаться реального подключения.

        ``pick_best_server`` запускает фоновый поток: возврат ``True`` ещё не
        значит, что прокси поднят. Экран показывал «подключено» раньше
        времени, поэтому ждём итог ``app.pick_result`` и только потом
        отвечаем. При ошибке возвращаем текст для карточки, а не успех.
        """
        started = time.time()
        ok, error = self._invoke("pick_best_server")
        if not ok:
            return {"accepted": False, "error": error}
        deadline = time.monotonic() + float(self.CONNECT_BEST_TIMEOUT)
        while time.monotonic() < deadline:
            if self._shutting_down:
                return {"accepted": False, "error": "приложение закрывается"}
            result = getattr(self.app, "pick_result", None)
            result = result if isinstance(result, dict) else {}
            finished = (not result.get("pending")
                        and float(result.get("at") or 0.0) >= started)
            if finished:
                if not result.get("ok"):
                    return {"accepted": False,
                            "error": str(result.get("error")
                                         or "не удалось подключиться")}
                proxy = getattr(self.app, "proxy", None)
                proxy = proxy if isinstance(proxy, dict) else {}
                if not proxy.get("running"):
                    return {"accepted": False,
                            "error": "сервер выбран, но VPN не запустился"}
                self._changed()
                return {"accepted": True, "connected": True,
                        "server": str(proxy.get("server")
                                      or result.get("server") or "")}
            time.sleep(0.2)
        return {"accepted": False,
                "error": "подключение не завершилось — проверьте журнал"}

    # ---- экран VPN: импорт и сохранение серверов ---------------------------
    def _a_vpn_import(self, args: dict) -> dict:
        """Разобрать вставленный текст без сети: URL, ссылки, JSON, base64."""
        return vpn_import.parse_input(args.get("text"))

    def _a_vpn_save(self, args: dict) -> dict:
        """Сохранить подписку и/или свои ссылки в конфиг."""
        update: dict = {}
        subscription_changed = False
        subscription = args.get("subscription")
        if subscription is not None:
            url = str(subscription or "").strip()
            if url and vpn_import.parse_input(url).get("kind") != "subscription":
                return {"accepted": False,
                        "error": "подписка должна быть http(s)-ссылкой"}
            before = str(self._cfg_locked(copy_value=True)
                         .get("xray_subscription") or "").strip()
            subscription_changed = url != before
            update["xray_subscription"] = url
        links = args.get("links")
        if links is not None:
            checked = _vpn_link_list(links)
            # Пустой список — не очистка: очистка отдельным действием
            # ``vpn_clear``. Мусор без единого разобранного сервера тоже не
            # сохраняется, иначе прежний рабочий список молча пропадёт.
            if not checked:
                return {"accepted": False,
                        "error": "пустой список не сохраняется — "
                                 "очистка отдельным действием"}
            parsed = vpn_import.parse_input("\n".join(checked))
            if not parsed.get("servers"):
                return {"accepted": False,
                        "error": vpn_import.NO_SERVERS_ERROR}
            update["xray_links"] = checked
        if not update:
            return {"accepted": False, "error": "нечего сохранять"}
        if not self._store_cfg(update):
            return {"accepted": False, "error": "конфиг не сохранён"}
        if subscription_changed:
            # Новая подписка ещё не загружена: узлы старой показывать нельзя.
            vpn_subscription.clear()
        self._changed()
        cfg = self._cfg_locked(copy_value=True)
        return {"ok": True,
                "subscription": bool(
                    str(cfg.get("xray_subscription") or "").strip()),
                "links_count": _links_count(cfg.get("xray_links"))}

    def _a_vpn_servers(self, args: dict) -> dict:
        """Серверы из своих ссылок и кэша подписки: без сети и без ссылок.

        Узлы подписки приходят из ``xray-subscription.json`` — только имя,
        протокол, адрес и порт. URL подписки и ключи в ответ не попадают.
        """
        cfg = self._cfg_locked(copy_value=True)
        active_link, active_name = _vpn_active(self.app)
        servers: list[dict] = []
        index = 0
        for link in xray.user_links(cfg):
            try:
                server = xray.parse_link(link)
            except (ValueError, KeyError, TypeError):
                # Битая ссылка в конфиге не должна прятать остальные.
                continue
            index += 1
            name = str(server.get("name") or "")
            if active_link:
                active = link == active_link
            else:
                active = (bool(active_name)
                          and name.casefold() == active_name.casefold())
            servers.append({
                "index": index,
                "name": name,
                "protocol": link.split("://", 1)[0].strip().lower(),
                "host": str(server.get("host") or ""),
                "port": server.get("port"),
                "active": bool(active),
                "subscription": False,
            })
        state = vpn_subscription.load()
        for node in state["servers"]:
            index += 1
            name = str(node.get("name") or "")
            servers.append({
                "index": index,
                "name": name,
                "protocol": str(node.get("protocol") or ""),
                "host": str(node.get("host") or ""),
                "port": node.get("port"),
                "active": bool(active_name)
                and bool(name) and name.casefold() == active_name.casefold(),
                "subscription": True,
            })
        busy = getattr(self.app, "busy", None)
        busy = busy if isinstance(busy, dict) else {}
        loading = bool(getattr(self.app, "_servers_loading", False)
                       or busy.get("servers") or busy.get("subscription"))
        return _redact({
            "ok": True,
            "servers": servers,
            "subscription": bool(
                str(cfg.get("xray_subscription") or "").strip()),
            "subscription_state": "loading" if loading else state["state"],
            "subscription_at": state["at"],
            "subscription_error": state["error"],
        })

    def _a_vpn_clear(self, args: dict) -> dict:
        """Убрать подписку и свои ссылки из конфига."""
        if not self._store_cfg({"xray_subscription": "", "xray_links": []}):
            return {"accepted": False, "error": "конфиг не сохранён"}
        vpn_subscription.clear()
        self._changed()
        return {"ok": True, "subscription": False, "links_count": 0}

    def _a_vpn_subscription_refresh(self, args: dict) -> dict:
        """Перекачать подписку и обновить кэш узлов (кнопка «Повторить»)."""
        cfg = self._cfg_locked(copy_value=True)
        if not str(cfg.get("xray_subscription") or "").strip():
            return {"accepted": False, "error": "подписка не задана"}
        ok, error = self._invoke("refresh_servers", False)
        if not ok:
            return {"accepted": False, "error": error}
        self._changed()
        return True

    def _a_zapret_start(self, args: dict) -> dict:
        ok, error = self._invoke("start_zapret")
        self._changed()
        return True if ok else {"accepted": False, "error": error}

    def _a_zapret_stop(self, args: dict) -> dict:
        ok, error = self._invoke("stop_zapret")
        self._changed()
        return True if ok else {"accepted": False, "error": error}

    def _a_zapret_restart(self, args: dict) -> dict:
        ok, error = self._invoke("restart_zapret")
        self._changed()
        return True if ok else {"accepted": False, "error": error}

    def _a_zapret_set(self, args: dict) -> dict:
        enabled = bool(args.get("enabled", args.get("value", True)))
        ok, error = self._invoke("set_zapret", enabled)
        self._changed()
        if not ok:
            return {"accepted": False, "error": error}
        self._toast("zapret включён" if enabled else "zapret выключен")
        return True

    def _a_set_strategy(self, args: dict) -> dict:
        name = str(args.get("name") or args.get("strategy") or "").strip()
        if not name:
            return {"accepted": False, "error": "не указана стратегия"}
        try:
            # Проверка до записи конфига: путь вне папки zapret — отказ,
            # а не попытка запустить чужой .bat.
            actions.resolve_bat(getattr(self.app, "cfg", None) or {}, name)
            self.app.set_strategy(name)
        except (ValueError, FileNotFoundError) as exc:
            return {"accepted": False,
                    "error": str(exc) or "стратегия не принята"}
        self._changed()
        return True

    def _a_tun_set(self, args: dict) -> dict:
        enabled = bool(args.get("enabled", args.get("value", False)))
        ok, error = self._invoke("set_tun_enabled", enabled)
        self._changed()
        if not ok:
            return {"accepted": False, "error": error}
        self._toast("полный туннель включён" if enabled
                    else "полный туннель выключен")
        return True

    def _a_droute_set(self, args: dict) -> dict:
        enabled = bool(args.get("enabled", args.get("value", False)))
        ok, error = self._invoke("set_droute_enabled", enabled)
        self._changed()
        return True if ok else {"accepted": False, "error": error}

    def _a_telegram_mode(self, args: dict) -> dict:
        mode = str(args.get("mode") or "").strip()
        if not mode:
            return {"accepted": False, "error": "не указан режим Telegram"}
        ok, error = self._invoke("set_telegram_mode", mode)
        self._changed()
        return True if ok else {"accepted": False, "error": error}

    def _a_telegram_config(self, args: dict) -> dict:
        """Готовые значения для Telegram: SOCKS5 Xray или ссылка MTProto.

        Синхронное чтение файлов моста; секрет отдаётся в ответе на действие
        намеренно — пользователь копирует его в клиент, — но не через
        ``snapshot``/``get_config`` и не в журнал.
        """
        data = telegram_config.current(dict(self._cfg_of()))
        data["ok"] = True
        return data

    def _a_set_youtube_via_vpn(self, args: dict) -> dict:
        value = bool(args.get("value", args.get("enabled", False)))
        ok, error = self._invoke("set_youtube_via_vpn", value)
        self._changed()
        return True if ok else {"accepted": False, "error": error}

    def _a_set_youtube_ws(self, args: dict) -> dict:
        """Режим YouTube WS (4 варианта) в файле zapret и в конфиге."""
        mode = config.normalise_youtube_ws_mode(args.get("mode"))
        cfg = dict(self._cfg_of())
        zapret = str(cfg.get("zapret_dir") or "").strip()
        # Перезапуск нужен, только если разошлось хоть одно из двух мест:
        # конфиг и utils\youtube_ws.enabled (без файла действует умолчание).
        file_mode = config.youtube_ws_status(zapret)["mode"] if zapret else mode
        if cfg.get("youtube_ws_mode") == mode and file_mode == mode:
            return True
        cfg["youtube_ws_mode"] = mode
        plan = {
            "cfg": cfg,
            "files": {"youtube_ws": mode} if zapret else {},
            "restart": ("zapret",) if zapret else (),
            "warnings": [],
        }
        outcome = self._start_plan(plan, "youtube_ws", "YouTube WS")
        self._changed()
        return outcome

    def _a_set_game_filter(self, args: dict) -> dict:
        """Игровой фильтр: режим и диапазоны портов TCP/UDP."""
        mode = config.normalise_game_filter_mode(args.get("mode"))
        raw_tcp = str(args.get("tcp") or "").strip()
        raw_udp = str(args.get("udp") or "").strip()
        tcp = config.normalise_game_filter(raw_tcp)
        udp = config.normalise_game_filter(raw_udp)
        if raw_tcp and not tcp:
            return {"accepted": False, "error": "TCP: только цифры, запятые и дефисы"}
        if raw_udp and not udp:
            return {"accepted": False, "error": "UDP: только цифры, запятые и дефисы"}
        cfg = dict(self._cfg_of())
        cfg["game_filter_mode"] = mode
        # Пустая строка — осознанный сброс к 1024-65535 (так её понимает
        # config.set_game_filter), поэтому присваиваем всегда, а не только
        # непустое значение: иначе сброс из UI молча не доходил бы.
        cfg["game_filter_tcp"] = tcp
        cfg["game_filter_udp"] = udp
        zapret = str(cfg.get("zapret_dir") or "").strip()
        plan = {
            "cfg": cfg,
            "files": {"game_filter": mode} if zapret else {},
            "restart": ("zapret",) if zapret else (),
            "warnings": [],
        }
        outcome = self._start_plan(plan, "game_filter", "Игровой фильтр")
        self._changed()
        return outcome

    def _a_set_system_proxy(self, args: dict) -> dict:
        value = bool(args.get("value", args.get("enabled", False)))
        cfg = dict(getattr(self.app, "cfg", None) or {})
        cfg["xray_system_proxy"] = value
        if not self._store_cfg(cfg):
            return {"accepted": False, "error": "конфиг не сохранён"}
        proxy = getattr(self.app, "proxy", None) or {}
        if proxy.get("running"):
            try:
                port = int(proxy.get("port") or cfg.get("xray_port")
                           or xray.DEFAULT_PORT)
            except (TypeError, ValueError):
                port = xray.DEFAULT_PORT
            result = xray.set_system_proxy(value, port)
            if isinstance(result, dict) and result.get("ok") is False:
                return {"accepted": False,
                        "error": str(result.get("error") or "системный прокси")}
        self._changed()
        return True

    def _a_set_discord_via(self, args: dict) -> dict:
        """Маршрут Discord: обход DPI (zapret) или VPN (Xray)."""
        value = config.normalise_discord_via(args.get("value"))
        cfg = self._cfg_locked(copy_value=True)
        changed = config.normalise_discord_via(cfg.get("discord_via")) != value
        if changed:
            cfg["discord_via"] = value
            if not self._store_cfg(cfg):
                return {"ok": False, "value": value, "restarted": False,
                        "accepted": False, "error": "конфиг не сохранён"}
        # Перезапуск Xray нужен только при смене значения и живом прокси:
        # в простое новое значение применится при следующем подключении.
        proxy = getattr(self.app, "proxy", None) or {}
        restarted = False
        if changed and proxy.get("running"):
            ok, error = self._invoke("restart_proxy")
            restarted = bool(ok)
            if not ok:
                self._changed()
                return {"ok": False, "value": value, "restarted": False,
                        "accepted": False, "error": error}
        self._changed()
        return {"ok": True, "value": value, "restarted": restarted}

    # ---- действия: сценарии и профили -------------------------------------
    def _cfg_of(self) -> dict:
        """Живой конфиг приложения (пустой dict не подменяем новым)."""
        return self._cfg_locked()

    def _a_scenario_apply(self, args: dict) -> dict:
        scenario_id = str(args.get("id") or args.get("scenario") or "").strip()
        plan = presets.apply_scenario(self._cfg_of(), scenario_id)
        if plan["cfg"] is getattr(self.app, "cfg", None):
            return {"accepted": False,
                    "error": f"неизвестный сценарий: {scenario_id}"}
        outcome = self._start_plan(plan, f"scenario:{scenario_id}",
                                   f"Сценарий: {scenario_id}")
        self._changed()
        if not outcome.get("accepted"):
            self._toast("сценарий не применён", kind="warn")
        else:
            self._toast("сценарий применён")
        return {"accepted": bool(outcome.get("accepted")),
                "job": outcome.get("job"),
                "error": outcome.get("error"),
                "steps": outcome.get("steps"),
                "warnings": outcome.get("warnings")}

    def _a_scenario_preview(self, args: dict) -> dict:
        scenario_id = str(args.get("id") or args.get("scenario") or "").strip()
        plan = presets.apply_scenario(self._cfg_of(), scenario_id)
        if plan["cfg"] is getattr(self.app, "cfg", None):
            return {"accepted": False,
                    "error": f"неизвестный сценарий: {scenario_id}"}
        return {"accepted": True, "job": None, "error": None, "preview": {
            "changed": list(plan["changed"]),
            "files": dict(plan["files"]),
            "restart": list(plan["restart"]),
            "warnings": list(plan["warnings"]),
            "values": dict(plan["cfg"].get("scenario_snapshot") or {}),
        }}

    @staticmethod
    def _profile_data(args: dict) -> dict:
        """Данные профиля из аргументов: вложенный объект или плоские поля."""
        data = args.get("profile")
        if not isinstance(data, dict):
            data = args.get("data")
        if isinstance(data, dict):
            return dict(data)
        return {key: value for key, value in args.items()
                if key not in ("id", "profile_id", "source", "template")}

    @staticmethod
    def _is_custom(profile_id: str, source) -> bool:
        """Пользовательский профиль: явный ``source`` или префикс ``custom-``."""
        source = str(source or "").strip()
        if source == "custom":
            return True
        if source == "builtin":
            return False
        return str(profile_id).startswith(custom_profiles.CUSTOM_PREFIX)

    def _a_profile_apply(self, args: dict) -> dict:
        profile_id = str(args.get("id") or args.get("profile") or "").strip()
        cfg = self._cfg_of()
        if self._is_custom(profile_id, args.get("source")):
            plan = custom_profiles.apply(cfg, profile_id)
        else:
            plan = profiles.apply_profile(cfg, profile_id)
            # Без source id пользовательского профиля узнаём по префиксу;
            # встроенный каталог его не знает — пробуем свою ветку.
            if plan["cfg"] is cfg and custom_profiles.get(cfg, profile_id):
                plan = custom_profiles.apply(cfg, profile_id)
        if plan["cfg"] is cfg:
            return {"accepted": False,
                    "error": f"неизвестный профиль: {profile_id}"}
        outcome = self._start_plan(plan, f"profile:{profile_id}",
                                   f"Профиль: {profile_id}")
        self._changed()
        return {"accepted": bool(outcome.get("accepted")),
                "job": outcome.get("job"),
                "error": outcome.get("error"),
                "steps": outcome.get("steps"),
                "result": {"routes_add": plan.get("routes_add"),
                           "routes_remove": plan.get("routes_remove"),
                           "warnings": outcome.get("warnings")}}

    def _a_profile_remove(self, args: dict) -> dict:
        profile_id = str(args.get("id") or args.get("profile") or "").strip()
        if not profile_id:
            return {"accepted": False, "error": "не указан профиль"}
        cfg = self._cfg_of()
        if self._is_custom(profile_id, args.get("source")):
            plan = custom_profiles.remove(cfg, profile_id)
        else:
            plan = profiles.remove_profile(cfg, profile_id)
        outcome = self._start_plan(plan, f"profile:{profile_id}",
                                   f"Профиль: {profile_id}")
        self._changed()
        return {"accepted": bool(outcome.get("accepted")),
                "job": outcome.get("job"),
                "error": outcome.get("error"),
                "steps": outcome.get("steps"),
                "result": {"routes_remove": plan.get("routes_remove"),
                           "warnings": outcome.get("warnings")}}

    def _a_profile_create(self, args: dict) -> dict:
        result = custom_profiles.create(
            self._cfg_of(), self._profile_data(args))
        if not result.get("ok"):
            return {"accepted": False, "error": result.get("error"),
                    "errors": result.get("errors") or []}
        if not self._store_cfg(
                {"custom_profiles": result["cfg"]["custom_profiles"]}):
            return {"accepted": False, "error": "конфиг не сохранён"}
        self._changed()
        return {"ok": True, "value": result["profile"],
                "clean": result["profile"],
                "warnings": result.get("warnings") or []}

    def _a_profile_update(self, args: dict) -> dict:
        profile_id = str(args.get("id") or args.get("profile") or "").strip()
        if not profile_id:
            return {"accepted": False, "error": "не указан профиль"}
        result = custom_profiles.update(
            self._cfg_of(), profile_id, self._profile_data(args))
        if not result.get("ok"):
            return {"accepted": False, "error": result.get("error"),
                    "errors": result.get("errors") or []}
        record = result["profile"]
        cfg = result["cfg"]
        enabled = record["id"] in (cfg.get("profiles") or [])
        if enabled:
            # Профиль уже включён: маршруты должны следовать новым полям.
            plan = custom_profiles.apply(cfg, record["id"])
            outcome = self._start_plan(plan, f"profile:{record['id']}",
                                       f"Профиль: {record['id']}")
            self._changed()
            return {"accepted": bool(outcome.get("accepted")),
                    "job": outcome.get("job"),
                    "error": outcome.get("error"),
                    "steps": outcome.get("steps"),
                    "value": record,
                    "warnings": outcome.get("warnings")}
        if not self._store_cfg({"custom_profiles": cfg["custom_profiles"]}):
            return {"accepted": False, "error": "конфиг не сохранён"}
        self._changed()
        return {"ok": True, "value": record, "clean": record,
                "warnings": result.get("warnings") or []}

    def _a_profile_delete(self, args: dict) -> dict:
        profile_id = str(args.get("id") or args.get("profile") or "").strip()
        if not profile_id:
            return {"accepted": False, "error": "не указан профиль"}
        plan = custom_profiles.delete(self._cfg_of(), profile_id)
        if not plan.get("ok"):
            return {"accepted": False, "error": plan.get("error"),
                    "errors": plan.get("errors") or []}
        outcome = self._start_plan(plan, f"profile:{profile_id}",
                                   f"Профиль: {profile_id}")
        self._changed()
        return {"accepted": bool(outcome.get("accepted")),
                "job": outcome.get("job"),
                "error": outcome.get("error"),
                "steps": outcome.get("steps"),
                "value": plan.get("profile"),
                "result": {"routes_remove": plan.get("routes_remove"),
                           "warnings": outcome.get("warnings")}}

    def _a_profile_templates(self, args: dict) -> dict:
        return {"ok": True, "templates": profile_templates.list_templates()}

    def _a_profile_from_template(self, args: dict) -> dict:
        template_id = str(
            args.get("template") or args.get("id") or "").strip()
        template = profile_templates.get(template_id)
        if template is None:
            return {"accepted": False,
                    "error": f"неизвестный шаблон: {template_id}"}
        data = {
            "title": template["title"],
            "note": template.get("description", ""),
            "path": template["path"],
            "domains": template["domains"],
            "ports": template["ports"],
            "game_filter": template["game_filter"],
            "tun": template["tun"],
        }
        result = custom_profiles.create(self._cfg_of(), data)
        if not result.get("ok"):
            return {"accepted": False, "error": result.get("error"),
                    "errors": result.get("errors") or []}
        if not self._store_cfg(
                {"custom_profiles": result["cfg"]["custom_profiles"]}):
            return {"accepted": False, "error": "конфиг не сохранён"}
        self._changed()
        return {"ok": True, "value": result["profile"],
                "clean": result["profile"],
                "warnings": result.get("warnings") or []}

    def _a_profile_export(self, args: dict) -> dict:
        profile_id = str(args.get("id") or args.get("profile") or "").strip()
        try:
            text = custom_profiles.export_text(
                self._cfg_of(), profile_id or None)
            count = len(json.loads(text))
        except Exception as exc:  # noqa: BLE001
            return {"accepted": False, "error": f"{type(exc).__name__}: {exc}"}
        return {"ok": True, "text": text, "count": count}

    @staticmethod
    def _downloads_dir() -> Path:
        """Папка «Загрузки»; если её нет — домашняя папка пользователя."""
        home = Path(os.environ.get("USERPROFILE") or Path.home())
        downloads = home / "Downloads"
        return downloads if downloads.is_dir() else home

    def _a_profile_export_file(self, args: dict) -> dict:
        """Тот же JSON, что ``profile_export``, но файлом в «Загрузки».

        Имя — ``bypass-tray-profiles-ГГГГММДД-ЧЧММСС.json``. Запись атомарная:
        сначала временный файл рядом, потом ``os.replace``. Пустой список —
        не файл, а понятная ошибка: сохранять нечего.
        """
        profile_id = str(args.get("id") or args.get("profile") or "").strip()
        try:
            text = custom_profiles.export_text(
                self._cfg_of(), profile_id or None)
            count = len(json.loads(text))
        except Exception as exc:  # noqa: BLE001
            return {"ok": False, "error": f"{type(exc).__name__}: {exc}"}
        if not count:
            return {"ok": False, "error": "своих профилей нет — сохранять нечего"}
        folder = self._downloads_dir()
        name = f"bypass-tray-profiles-{time.strftime('%Y%m%d-%H%M%S')}.json"
        target = folder / name
        tmp = target.with_name(target.name + ".tmp")
        try:
            folder.mkdir(parents=True, exist_ok=True)
            tmp.write_bytes(text.encode("utf-8"))
            os.replace(tmp, target)
        except OSError as exc:
            try:
                tmp.unlink()
            except OSError:
                pass
            return {"ok": False, "error": f"не удалось записать файл: {exc}"}
        return {"ok": True, "path": str(target), "count": count}

    def _a_profile_import(self, args: dict) -> dict:
        text = args.get("text")
        if not isinstance(text, str) or not text.strip():
            return {"accepted": False, "error": "не указан текст импорта"}
        try:
            result = custom_profiles.import_text(self._cfg_of(), text)
        except ValueError as exc:
            return {"accepted": False, "error": str(exc)}
        except Exception as exc:  # noqa: BLE001
            return {"accepted": False, "error": f"{type(exc).__name__}: {exc}"}
        if result["imported"]:
            if not self._store_cfg(
                    {"custom_profiles": result["cfg"]["custom_profiles"]}):
                return {"accepted": False, "error": "конфиг не сохранён"}
            self._changed()
        return {"ok": True, "imported": result["imported"],
                "skipped": result["skipped"], "errors": result["errors"]}

    # ---- действия: фоновые задачи -----------------------------------------
    def _a_install_components(self, args: dict) -> dict:
        def fn(progress) -> dict:
            progress(text="скачиваю компоненты…", percent=0, step="download")
            result = components.install_all(
                lambda stage, text, percent: progress(
                    text=text, percent=percent, step=str(stage)))
            components.remember_install(result)
            items = result.get("components") or {}
            cfg = dict(getattr(self.app, "cfg", None) or {})
            changed = False
            for item, key, field in (
                    (items.get("zapret") or {}, "zapret_dir", "dir"),
                    (items.get("tgws") or {}, "tgws_exe", "exe")):
                if item.get("ok") and item.get(field):
                    cfg[key] = str(item[field])
                    changed = True
            if changed:
                self._store_cfg(cfg)
            progress(text="компоненты готовы", percent=100, step="done")
            if result.get("ok"):
                return {"ok": True, "result": result}
            errors = [str(item.get("error") or "ошибка")
                      for item in items.values() if not item.get("ok")]
            return {"ok": False,
                    "error": "; ".join(errors)[:200] or "компоненты не установлены",
                    "result": result}

        return self._submit("install_components", fn, "Установка компонентов")

    # ---- компоненты: снимок, проверка, установка и обновление --------------
    @staticmethod
    def _component_progress(progress):
        """Прогресс ``components_auto`` (stage, text, percent) → job."""
        def report(stage, text="", percent=0):
            try:
                value = int(percent or 0)
            except (TypeError, ValueError):
                value = 0
            progress(text=str(text or ""), percent=value,
                     step=str(stage or "components"))
        return report

    def _persist_component_paths(self, cfg: dict) -> None:
        """Сохранить найденные установщиком пути, не перетирая прочий конфиг."""
        merged = dict(getattr(self.app, "cfg", None) or {})
        changed = False
        for key in ("zapret_dir", "tgws_exe"):
            value = str((cfg or {}).get(key) or "").strip()
            if value and value != merged.get(key):
                merged[key] = value
                changed = True
        if changed:
            self._store_cfg(merged)

    def _a_components_status(self, args: dict) -> dict:
        """Снимок компонентов без сети: только кэш тегов и диск."""
        cfg = self._cfg_locked(copy_value=True)
        try:
            items = components_auto.status(cfg)
        except Exception as exc:  # noqa: BLE001
            return {"accepted": False,
                    "error": f"{type(exc).__name__}: {exc}"}
        return {"ok": True, "items": items}

    def _a_components_check(self, args: dict) -> dict:
        """Проверка релизов с походом в GitHub — фоновой задачей."""
        def fn(progress) -> dict:
            progress(text="проверяю релизы компонентов…", percent=10,
                     step="components")
            cfg = self._cfg_locked(copy_value=True)
            items = components_auto.check(cfg, force=True)
            progress(text="готово", percent=100, step="done")
            return {"ok": True, "items": items}

        return self._submit("components_check", fn,
                            "Проверка обновлений компонентов")

    def _a_components_update(self, args: dict) -> dict:
        """Обновить один компонент или все (``all``) в фоновой задаче."""
        target = str(args.get("target") or "").strip().lower()
        allowed = tuple(components_auto.IDS) + ("all",)
        if target not in allowed:
            return {"accepted": False,
                    "error": f"неизвестный компонент: {target or '—'}"}

        def fn(progress) -> dict:
            cfg = self._cfg_locked(copy_value=True)
            progress(text="обновляю компоненты…", percent=5, step="components")
            result = components_auto.update(
                cfg, target, on_progress=self._component_progress(progress))
            self._persist_component_paths(cfg)
            progress(text="готово", percent=100, step="done")
            items = list(result.get("results") or [])
            failed = [str(item.get("id") or "") for item in items
                      if not item.get("ok")]
            return {"ok": bool(result.get("ok")),
                    "error": "" if not failed
                    else "не обновились: " + ", ".join(failed),
                    "results": items}

        return self._submit("components_update", fn,
                            "Обновление компонентов")

    def _a_components_ensure(self, args: dict) -> dict:
        """Доустановить отсутствующее в фоновой задаче."""
        def fn(progress) -> dict:
            cfg = self._cfg_locked(copy_value=True)
            progress(text="доустанавливаю компоненты…", percent=5,
                     step="components")
            result = components_auto.ensure(
                cfg, on_progress=self._component_progress(progress))
            self._persist_component_paths(cfg)
            progress(text="готово", percent=100, step="done")
            items = list(result.get("results") or [])
            failed = [str(item.get("id") or "") for item in items
                      if not item.get("ok")]
            return {"ok": bool(result.get("ok")),
                    "error": "" if not failed
                    else "не установились: " + ", ".join(failed),
                    "results": items}

        return self._submit("components_ensure", fn,
                            "Доустановка компонентов")

    def _a_set_auto_update_components(self, args: dict) -> dict:
        """Переключатель «Проверять и обновлять автоматически»."""
        value = config.normalise_auto_update_components(
            args.get("value", args.get("enabled", False)))
        cfg = self._cfg_locked(copy_value=True)
        cfg["auto_update_components"] = value
        if not self._store_cfg(cfg):
            return {"accepted": False, "error": "конфиг не сохранён"}
        self._changed()
        return {"ok": True, "value": value}

    def _a_sweep_strategies(self, args: dict) -> dict:
        def fn(progress) -> dict:
            start = getattr(self.app, "start_sweep", None)
            if not callable(start):
                return {"ok": False, "error": "перебор недоступен"}
            if not start():
                sweep = getattr(self.app, "sweep", None) or {}
                return {"ok": False, "error": str(sweep.get("message")
                                                  or "перебор не запустился")}

            def finished() -> bool:
                sweep = getattr(self.app, "sweep", None) or {}
                return not bool(sweep.get("running"))

            progress(text="перебираю стратегии…", percent=5, step="sweep")
            done = self._wait(finished, progress, timeout=900.0,
                              text="перебираю стратегии…")
            sweep = getattr(self.app, "sweep", None) or {}
            message = str(sweep.get("message") or "")
            hint = str(sweep.get("hint") or "")
            if not done:
                return {"ok": False, "error": "перебор не завершился",
                        "message": message}
            progress(text=message or "перебор завершён", percent=100,
                     step="done")
            return {"ok": True, "message": message, "hint": hint}

        return self._submit("sweep_strategies", fn, "Перебор стратегий")

    def _a_health_check(self, args: dict) -> dict:
        def fn(progress) -> dict:
            progress(text="проверяю сервисы…", percent=5, step="health")
            run = getattr(self.app, "run_health", None)
            if callable(run):
                started = run()
                if started is False:
                    return {"ok": False, "error": "проверка уже идёт"}

                def finished() -> bool:
                    return not bool(getattr(self.app, "health_running", False))

                if not self._wait(finished, progress, timeout=180.0,
                                  text="проверяю сервисы…"):
                    return {"ok": False, "error": "проверка не завершилась"}
                report = getattr(self.app, "health_report", None) or {}
            else:
                report = health.collect(
                    getattr(self.app, "cfg", None) or {},
                    getattr(self.app, "status", None) or None,
                    getattr(self.app, "proxy", None) or None)
                self.app.health_report = report
            report = report if isinstance(report, dict) else {}
            progress(text="проверка завершена", percent=100, step="done")
            return {"ok": True, "verdict": str(report.get("verdict") or ""),
                    "items": len(report.get("items") or []),
                    "level": _level_of(report)}

        return self._submit("health_check", fn, "Проверка сервисов")

    def _a_check_target(self, args: dict) -> dict:
        target = str(args.get("target") or args.get("url") or "").strip()
        if not target:
            return {"accepted": False, "error": "не указана цель"}
        url = target if "://" in target else "https://" + target
        try:
            timeout = float(args.get("timeout") or 6.0)
        except (TypeError, ValueError):
            timeout = 6.0

        def fn(progress) -> dict:
            progress(text=f"проверяю {target}…", percent=10, step="probe")
            result = strategy.probe_url(url, timeout=timeout)
            progress(text="готово", percent=100, step="done")
            ok = bool(result.get("ok"))
            return {"ok": ok, "error": "" if ok else str(result.get("error")
                                                         or "нет ответа"),
                    "result": result}

        return self._submit("check_target", fn, f"Проверка {target}")

    def _a_updates_check(self, args: dict) -> dict:
        check = getattr(self.app, "check_all", None)
        if not callable(check):
            return {"accepted": False, "error": "проверка обновлений недоступна"}
        try:
            ok = check(notify=False)
        except Exception as exc:  # noqa: BLE001
            return {"accepted": False, "error": str(exc)}
        self._changed()
        return True if ok else {"accepted": False, "error": "проверка уже идёт"}

    def _a_update_all(self, args: dict) -> dict:
        def fn(progress) -> dict:
            update = getattr(self.app, "update_all", None)
            if callable(update):
                if update() is False:
                    return {"ok": False, "error": "обновление уже идёт"}

                def finished() -> bool:
                    return not bool(getattr(self.app, "updates_running", False))

                progress(text="обновляю компоненты…", percent=5, step="updates")
                if not self._wait(finished, progress, timeout=1800.0,
                                  text="обновляю компоненты…"):
                    return {"ok": False, "error": "обновление не завершилось"}
                progress(text="готово", percent=100, step="done")
                return {"ok": True}
            from . import updates  # тяжёлый импорт только для запасного пути
            result = updates.update_all(
                getattr(self.app, "cfg", None) or {},
                getattr(self.app, "state", None) or {},
                progress=lambda stage, text, percent: progress(
                    text=text, percent=percent, step=str(stage)))
            return result if isinstance(result, dict) else {"ok": True}

        return self._submit("update_all", fn, "Обновление компонентов")

    def _a_update_zapret(self, args: dict) -> dict:
        def fn(progress) -> dict:
            cfg = self._cfg_locked(copy_value=True)
            progress(text="обновляю zapret до 2.0…", percent=1, step="zapret")
            result = components.update_zapret(cfg, on_progress=progress)
            if result.get("ok"):
                merged = dict(getattr(self.app, "cfg", None) or {})
                if result.get("dir"):
                    merged["zapret_dir"] = str(result["dir"])
                if result.get("strategy"):
                    merged["zapret_bat"] = str(result["strategy"])
                self._store_cfg(merged)
                self._changed()
            return result

        return self._submit("update_zapret", fn, "Обновление zapret")

    def _a_zapret_recheck(self, args: dict) -> dict:
        def fn(progress) -> dict:
            progress(text="проверяю последний релиз zapret…", percent=10,
                     step="zapret")
            release = components.latest_zapret_release(force=True)
            cfg = self._cfg_locked(copy_value=True)
            state = self._zapret_state(cfg, blocking=False)
            progress(text="готово", percent=100, step="done")
            if release is None:
                return {"ok": False, "error": "GitHub не ответил", "result": state}
            return {"ok": True, "result": state}

        return self._submit("zapret_recheck", fn, "Проверка релиза zapret")

    def _a_wizard_install(self, args: dict) -> dict:
        def fn(progress) -> dict:
            handle = self._wizard()
            step = handle.current_step()
            if step not in ("components", "strategy"):
                return {"ok": True, "step": step,
                        "message": "мастер уже дальше установки"}
            if step == "components":
                progress(text="проверяю компоненты…", percent=5,
                         step="components")
                cfg = self._cfg_locked(copy_value=True)
                state = components.installed(cfg)
                core_old = str(state.get("zapret_core") or "")
                current = self._zapret_state(cfg)
                # 2.0 и только последний релиз: старая 1.x и отставший тег —
                # повод обновляться, а не пройти шаг «зелёным».
                need_zapret = (not state.get("zapret")
                               or core_old != zapret_core.CORE_V2
                               or current.get("update_available") is True)
                need_tgws = not state.get("tgws")
                merged = dict(cfg)
                errors: list[str] = []
                core_new = core_old
                if need_zapret:
                    if state.get("zapret"):
                        progress(text="обновляю zapret…", percent=10,
                                 step="zapret")
                        result = components.update_zapret(
                            cfg, on_progress=progress)
                        if result.get("ok"):
                            merged["zapret_dir"] = str(result.get("dir") or "")
                            if result.get("strategy"):
                                merged["zapret_bat"] = str(result["strategy"])
                        else:
                            errors.append(str(result.get("error")
                                              or "zapret не обновился"))
                        core_new = str(result.get("core") or "")
                    else:
                        result = components.install_zapret(
                            lambda percent, done, total: progress(
                                text=f"zapret: {done} из {total} МБ",
                                percent=percent, step="zapret"))
                        if result.get("ok"):
                            merged["zapret_dir"] = str(result.get("dir") or "")
                            components.remember_install(result)
                        else:
                            errors.append(str(result.get("error")
                                              or "zapret не установился"))
                        core_new = str(result.get("core") or "")
                if need_tgws:
                    progress(text="скачиваю tg-ws-proxy…", percent=50,
                             step="tgws")
                    result = components.install_tgws(
                        lambda percent, done, total: progress(
                            text=f"tg-ws-proxy: {done} из {total} МБ",
                            percent=percent, step="tgws"))
                    if result.get("ok"):
                        merged["tgws_exe"] = str(result.get("exe") or "")
                        components.remember_install(
                            {"components": {"tgws": result}})
                    else:
                        errors.append(str(result.get("error")
                                          or "tg-ws-proxy не установился"))
                if merged != cfg:
                    self._store_cfg(merged)
                if errors:
                    text = "; ".join(errors)[:200] or "не установились"
                    handle.fail("components", text)
                    self._save_wizard(handle)
                    return {"ok": False, "error": text,
                            "core_old": core_old, "core_new": core_new}
                handle.advance({"components": "установлены"})
                self._save_wizard(handle)
                progress(text="компоненты готовы", percent=40,
                         step="components")
            else:
                core_old = core_new = ""
            if handle.current_step() == "strategy":
                progress(text="перебираю стратегии…", percent=50,
                         step="strategy")
                start = getattr(self.app, "start_sweep", None)
                if callable(start):
                    if not start():
                        sweep = getattr(self.app, "sweep", None) or {}
                        text = str(sweep.get("message") or "не запустился")
                        handle.fail("strategy", text)
                        self._save_wizard(handle)
                        return {"ok": False, "error": text}

                    def finished() -> bool:
                        sweep = getattr(self.app, "sweep", None) or {}
                        return not bool(sweep.get("running"))

                    if not self._wait(finished, progress, timeout=900.0,
                                      text="перебираю стратегии…"):
                        handle.fail("strategy", "перебор не завершился")
                        self._save_wizard(handle)
                        return {"ok": False, "error": "перебор не завершился"}
                handle.advance({"strategy": "выбрана"})
                self._save_wizard(handle)
                progress(text="стратегия выбрана", percent=75, step="strategy")
            return {"ok": True, "step": handle.current_step(),
                    "core_old": core_old, "core_new": core_new}

        return self._submit("wizard_install", fn, "Мастер: установка")

    def _a_wizard_test(self, args: dict) -> dict:
        """Шаг «Проверка»: пробы только запоминаются, шаг не двигается.

        Успешная или провальная проверка — это результат шага, а не переход:
        дальше пользователь идёт явным «Далее». Так провал не прячется за
        автоматическим «проверка пройдена».
        """
        def fn(progress) -> dict:
            handle = self._wizard()
            if handle.current_step() != "verify":
                return {"ok": False,
                        "error": f"сейчас шаг «{handle.current_step()}»"}
            progress(text="проверяю сервисы…", percent=20, step="verify")
            cfg = getattr(self.app, "cfg", None)
            cfg = cfg if isinstance(cfg, dict) else {}
            started = time.perf_counter()
            report = health.collect(
                cfg, getattr(self.app, "status", None) or None,
                getattr(self.app, "proxy", None) or None)
            progress(text="проверяю YouTube и Discord…", percent=60,
                     step="verify")
            streams = health.probe_streams(cfg, timeout=6.0)
            elapsed_ms = int((time.perf_counter() - started) * 1000)
            self.app.health_report = report
            services = _wizard_verify_services(cfg, report, streams, elapsed_ms)
            states = {row["state"] for row in services}
            verdict = ("fail" if "fail" in states
                       else "warn" if "warn" in states else "ok")
            failed = [row["title"] for row in services
                      if row["state"] == "fail"]
            # Старая отметка failed:verify не должна держать «Далее»
            # заблокированной: проверку только что повторили.
            handle.clear_failure()
            handle.set_result("verify", {"verdict": verdict,
                                         "services": services})
            handle.note("verify", "проверка пройдена" if not failed
                        else "не работают: " + ", ".join(failed))
            self._save_wizard(handle)
            progress(text="проверка завершена", percent=100, step="verify")
            return {"ok": True, "verdict": verdict, "services": services,
                    "streams": streams}

        return self._submit("wizard_test", fn, "Мастер: проверка")

    def _a_wizard_finish(self, args: dict) -> dict:
        handle = self._wizard()
        step = handle.current_step()
        if step != "done" and step not in ("verify", "autostart"):
            return {"accepted": False,
                    "error": f"сначала пройдите шаг «{step}»"}
        autostart = bool(args.get("autostart", True))
        if step == "verify":
            handle.advance({"verify": "пропущено при завершении"})
        if handle.current_step() == "autostart":
            ok, error = self._invoke("set_autostart", autostart)
            if not ok:
                return {"accepted": False, "error": error}
            handle.advance({"autostart": autostart})
        self._save_wizard(handle)
        self._changed()
        self._toast("мастер завершён", kind="ok")
        return {"accepted": True, "result": self.wizard_status()}

    def _a_wizard_skip(self, args: dict) -> dict:
        handle = self._wizard()
        step = str(args.get("step") or "").strip() or None
        try:
            handle.skip(step)
        except ValueError as exc:
            return {"accepted": False, "error": str(exc)}
        self._save_wizard(handle)
        self._changed()
        return {"accepted": True, "result": self.wizard_status()}

    def _a_wizard_next(self, args: dict) -> dict:
        """«Далее» без установки: перейти на следующий шаг мастера.

        Условия перехода: ``transfer``/``telegram``/``profiles`` — всегда;
        ``components`` — установлены zapret (ядро 2.0), tg-ws-proxy и Xray;
        ``vpn`` — сохранены серверы (свои ссылки или подписка) либо шаг
        пропущен; ``strategy``/``verify`` — как раньше. С ``autostart`` (его
        закрывает «Завершить») и с ``done``, а также после ошибки шага — отказ.
        """
        handle = self._wizard()
        raw = str(handle.data.get("step") or "")
        step = handle.current_step()
        if raw.startswith("failed:"):
            return {"accepted": False,
                    "error": f"шаг «{step}» завершился ошибкой — повторите его"}
        if not handle.can_next():
            return {"accepted": False,
                    "error": f"на шаге «{step}» кнопки «Далее» нет"}
        cfg = self._cfg_locked(copy_value=True)
        ready, error = self._wizard_ready(step, cfg)
        if not ready:
            return {"accepted": False, "error": error}
        try:
            handle.next()
        except ValueError as exc:
            return {"accepted": False, "error": str(exc)}
        self._save_wizard(handle)
        self._changed()
        return {"accepted": True, "result": self.wizard_status()}

    def _a_wizard_reset(self, args: dict) -> dict:
        """Сбросить мастер к первому шагу: результаты и заметки стираются."""
        handle = self._wizard()
        handle.reset()
        self._save_wizard(handle)
        self._changed()
        return {"ok": True, "result": self.wizard_status()}

    def _a_wizard_transfer_status(self, args: dict) -> dict:
        """Найдены ли настройки прежней установки и что уже есть сейчас.

        Ничего не копирует: только смотрит файлы. Старые настройки — это
        ``config.json`` в ``%LOCALAPPDATA%\\bypass-tray`` или копия
        ``config.json.bak-*`` рядом с текущим конфигом. Собственный
        ``state.json`` (кэш проверок, который пишется ещё до мастера)
        легаси не считается.
        """
        cfg = self._cfg_locked(copy_value=True)
        legacy = self._legacy_settings_path()
        legacy_summary = None
        legacy_error = ""
        if legacy is not None:
            source, legacy_error = _legacy_source(legacy)
            if source is not None:
                legacy_summary = _legacy_summary(
                    _legacy_import_data(source))
        try:
            servers = len(xray.user_links(cfg))
        except Exception:  # noqa: BLE001
            servers = _links_count(cfg.get("xray_links"))
        current = {
            "servers": servers,
            "subscription": bool(
                str(cfg.get("xray_subscription") or "").strip()),
            "profiles": len(profiles.enabled(cfg)),
            "zapret_dir": (str(cfg.get("zapret_dir") or "").strip() or None),
        }
        return {
            "ok": True,
            "legacy_found": legacy is not None,
            "legacy_path": str(legacy) if legacy is not None else None,
            # Сводка содержимого источника — показывается до применения.
            "legacy": legacy_summary,
            "legacy_error": legacy_error,
            "has_settings": bool(current["servers"] or current["subscription"]
                                 or current["profiles"] or current["zapret_dir"]),
            "current": current,
        }

    def _a_wizard_transfer(self, args: dict) -> dict:
        """Шаг переноса: ``keep`` ничего не меняет, ``import`` копирует найденное,
        ``reset`` — к умолчаниям.

        Импорт читает источник (``_legacy_settings_path``), показывает сводку
        ``imported`` и только потом применяет её; перед записью делается копия
        текущего ``config.json``. Сброс идёт так же, с копией: без неё отказ,
        иначе настройки пропали бы безвозвратно.
        """
        mode = str(args.get("mode") or "").strip().lower()
        if mode not in ("keep", "import", "reset"):
            return {"accepted": False,
                    "error": "режим: keep, import или reset"}
        if mode == "keep":
            return {"ok": True, "mode": "keep", "backup": ""}
        if mode == "import":
            return self._wizard_import(args)
        existed = config.CONFIG_FILE.exists()
        backup = transfer._backup_config()
        if existed and not backup:
            return {"accepted": False,
                    "error": "не удалось сделать резервную копию config.json"}
        cfg = copy.deepcopy(config.DEFAULTS)
        if not self._replace_cfg(cfg):
            return {"accepted": False,
                    "error": (config.last_write_error()
                              or "не удалось сохранить настройки")}
        self._changed()
        return {"ok": True, "mode": "reset", "backup": backup}

    def _wizard_import(self, args: dict) -> dict:
        """Импорт прежних настроек: сводка до записи и бэкап при применении."""
        legacy = self._legacy_settings_path()
        source, error = _legacy_source(legacy)
        if source is None:
            return {"accepted": False, "error": error}
        data = _legacy_import_data(source)
        summary = _legacy_summary(data)
        if bool(args.get("apply", True)) is False:
            return {"ok": True, "mode": "import", "applied": False,
                    "imported": summary, "backup": ""}
        update: dict = {
            "xray_links": list(data["links"]),
            "xray_subscription": data["subscription"],
            "profiles": list(data["profiles"]),
            "profile_routes": dict(data["profile_routes"]),
        }
        if data["has_routes"]:
            update["xray_routes"] = dict(data["routes"])
        if data["zapret_dir"]:
            update["zapret_dir"] = data["zapret_dir"]
        if data["zapret_bat"]:
            update["zapret_bat"] = data["zapret_bat"]
        existed = config.CONFIG_FILE.exists()
        backup = transfer._backup_config()
        if existed and not backup:
            return {"accepted": False,
                    "error": "не удалось сделать резервную копию config.json"}
        if not self._store_cfg(update):
            return {"accepted": False,
                    "error": (config.last_write_error()
                              or "конфиг не сохранён")}
        self._changed()
        return {"ok": True, "mode": "import", "applied": True,
                "imported": summary, "backup": backup}

    def _a_wizard_install_all(self, args: dict) -> dict:
        """Шаг компонентов: доставить отсутствующее и обновить устаревшее."""
        def fn(progress) -> dict:
            cfg = self._cfg_locked(copy_value=True)
            progress(text="проверяю компоненты…", percent=2,
                     step="components")
            ensured = components_auto.ensure(
                cfg, on_progress=self._component_progress(progress))
            self._persist_component_paths(cfg)
            progress(text="обновляю устаревшие…", percent=55,
                     step="components")
            updated = components_auto.update(
                cfg, "all", on_progress=self._component_progress(progress))
            self._persist_component_paths(cfg)
            results = (list(ensured.get("results") or [])
                       + list(updated.get("results") or []))
            installed = [str(item.get("id") or "")
                         for item in ensured.get("results") or []
                         if item.get("ok")
                         and item.get("action") == "installed"]
            refreshed = [str(item.get("id") or "")
                         for item in updated.get("results") or []
                         if item.get("ok")
                         and item.get("action") == "updated"]
            failed = [str(item.get("id") or "") for item in results
                      if not item.get("ok")]
            ok = bool(ensured.get("ok")) and bool(updated.get("ok"))
            progress(text="готово" if ok else "не всё установилось",
                     percent=100, step="done")
            return {"ok": ok, "results": results, "installed": installed,
                    "updated": refreshed,
                    "error": "" if not failed
                    else "не установились: " + ", ".join(failed)}

        return self._submit("wizard_install_all", fn,
                            "Мастер: все компоненты")

    def _a_wizard_vpn_save(self, args: dict) -> dict:
        """Шаг VPN: разобрать вставку и, если она годна, сохранить.

        Разбор и проверки — те же, что у ``vpn_import``/``vpn_save``:
        подписка обязана быть http(s)-ссылкой, ссылки — поддерживаемых схем.
        """
        payload = vpn_import.parse_input(args.get("text"))
        kind = str(payload.get("kind") or "")
        warnings = list(payload.get("warnings") or [])
        links = list(payload.get("links") or [])
        servers = list(payload.get("servers") or [])
        if not payload.get("ok"):
            return {"ok": False, "kind": kind, "links_count": 0,
                    "servers": len(servers), "warnings": warnings,
                    "error": str(payload.get("error")
                                 or "вставка пустая или не распознана")}
        subscription = str(payload.get("subscription") or "").strip()
        update = ({"xray_subscription": subscription} if subscription
                  else {"xray_links": links})
        if not self._store_cfg(update):
            return {"ok": False, "kind": kind, "links_count": 0,
                    "servers": len(servers), "warnings": warnings,
                    "error": "конфиг не сохранён"}
        self._changed()
        return {"ok": True, "kind": kind, "links_count": len(links),
                "servers": len(servers), "warnings": warnings, "error": ""}

    def _a_wizard_back(self, args: dict) -> dict:
        """«Назад»: вернуться на предыдущий шаг, ничего не отменяя."""
        handle = self._wizard()
        try:
            handle.back()
        except ValueError as exc:
            return {"accepted": False, "error": str(exc)}
        self._save_wizard(handle)
        self._changed()
        return {"accepted": True, "result": self.wizard_status()}

    # ---- действия: настройки ----------------------------------------------
    def _a_set_theme(self, args: dict) -> dict:
        mode = config.normalise_theme_mode(
            args.get("mode") or args.get("theme") or "auto")
        cfg = dict(getattr(self.app, "cfg", None) or {})
        cfg["theme_mode"] = mode
        if not self._store_cfg(cfg):
            return {"accepted": False, "error": "конфиг не сохранён"}
        apply = getattr(self.app, "apply_theme", None)
        if callable(apply):
            try:
                apply(mode)
            except Exception:  # noqa: BLE001
                pass
        self._changed()
        return True

    def _a_set_autostart(self, args: dict) -> dict:
        value = bool(args.get("value", args.get("enabled", False)))
        ok, error = self._invoke("set_autostart", value)
        self._changed()
        return True if ok else {"accepted": False, "error": error}

    def _a_set_quiet(self, args: dict) -> dict:
        value = bool(args.get("value", args.get("enabled", False)))
        ok, error = self._invoke("set_quiet", value)
        self._changed()
        return True if ok else {"accepted": False, "error": error}

    def _a_export_settings(self, args: dict) -> dict:
        path = str(args.get("path") or "").strip()
        if not path:
            return {"accepted": False, "error": "не указан путь экспорта"}
        error = _transfer_path_error(path)
        if error:
            return {"accepted": False, "error": error}
        result = transfer.export_settings(
            dict(getattr(self.app, "cfg", None) or {}), Path(path),
            include_secrets=bool(args.get("include_secrets", False)))
        ok = bool(result.get("ok"))
        return {"accepted": ok,
                "error": None if ok else str(result.get("error") or ""),
                "result": result}

    def _a_import_settings(self, args: dict) -> dict:
        path = str(args.get("path") or "").strip()
        if not path:
            return {"accepted": False, "error": "не указан путь импорта"}
        error = _transfer_path_error(path)
        if error:
            return {"accepted": False, "error": error}
        lock = getattr(self.app, "_cfg_lock", None)
        if lock is None:
            return self._import_settings_locked(Path(path))
        with lock:
            return self._import_settings_locked(Path(path))

    def _import_settings_locked(self, path: Path) -> dict:
        """Импорт файла настроек: запись → перечитывание → публикация.

        Вызывается под ``_cfg_lock``. ``transfer.import_settings`` пишет
        ``config.json`` сам; ``app.cfg`` обновляется только после успешной
        записи, при отказе остаётся прежним.
        """
        try:
            result = transfer.import_settings(path)
        except Exception as exc:  # noqa: BLE001 - импорт не должен ронять фасад
            self._log_save_failure()
            return {"accepted": False,
                    "error": (config.last_write_error()
                              or "не удалось сохранить настройки"),
                    "result": {"ok": False,
                               "error": f"{type(exc).__name__}: {exc}"}}
        if not bool(result.get("ok")):
            reason = str(result.get("error") or "").strip()
            if not reason:
                self._log_save_failure()
                reason = "не удалось сохранить настройки"
            return {"accepted": False, "error": reason, "result": result}
        try:
            loaded = config.load_config()
        except Exception:  # noqa: BLE001 - чтение не должно ронять фасад
            return {"accepted": True, "error": None, "result": result}
        self.app.cfg = loaded
        status.invalidate()
        self._changed()
        return {"accepted": True, "error": None, "result": result}

    def _a_relaunch_elevated(self, args: dict) -> dict:
        from . import actions  # только здесь: в чтении модуль не нужен

        try:
            ok = actions.run_elevated([sys.executable, "-m", "bypass_tray"])
        except Exception as exc:  # noqa: BLE001
            return {"accepted": False, "error": str(exc)}
        if not ok:
            return {"accepted": False, "error": "UAC отменён"}
        self._toast("перезапуск с правами администратора…")
        return {"accepted": True}

    # ---- действия: обновление самой программы ------------------------------
    #: Пауза перед штатным выходом: ответ на ``update_app`` должен дойти до
    #: UI, а ``update.ps1`` ждёт именно завершения этого процесса.
    STOP_DELAY = 0.5
    #: Пауза перед выходом после запуска удаления: скрипт ждёт этот PID.
    UNINSTALL_STOP_DELAY = 1.0

    def _stop_soon(self, delay: float | None = None) -> None:
        """Штатный выход (``app.stop``) после ответа — его ждёт update.ps1."""
        if self._shutting_down:
            return
        pause = self.STOP_DELAY if delay is None else max(0.0, float(delay))

        def worker() -> None:
            time.sleep(pause)
            stop = getattr(self.app, "stop", None)
            if not callable(stop):
                return
            try:
                stop()
            except Exception:  # noqa: BLE001 - выход не должен падать
                pass

        threading.Thread(target=worker, daemon=True,
                         name="update-app-stop").start()

    def _a_update_app(self, args: dict) -> dict:
        """Обновить собранную программу и выйти: её ждёт ``update.ps1``.

        Архив с GitHub весит десятки мегабайт и на медленном канале качается
        минутами, поэтому действие — фоновая задача: синхронный вызов держал
        бы мост WebView2 и упирался в клиентский таймаут UI (120 с), показывая
        «нет ответа» при живом обновлении. ``self_update.start`` сам вызывает
        ``app_update.prepare`` (скачивание и проверка ``Обходы.exe``), пишет
        скрипт и запускает его с UAC. В исходниках самообновление недоступно —
        задача вернёт отказ без выхода.
        """

        def fn(progress) -> dict:
            if self._shutting_down:
                return {"ok": False, "error": "приложение закрывается"}
            progress(text="проверяю обновление программы…", percent=1,
                     step="update_app")
            try:
                release = app_update.latest_release()
            except Exception as exc:  # noqa: BLE001 - сеть не должна ронять UI
                return {"ok": False, "error": f"{type(exc).__name__}: {exc}"}
            if not release:
                return {"ok": False,
                        "error": "нет связи с GitHub или релиза сборки"}
            version = str(release.get("version") or "")
            installed = app_update.current_version()
            if not app_update._is_newer(installed, version):
                return {"ok": False,
                        "error": (f"установлена последняя версия ({installed}); "
                                  "обновлять нечего")}

            def report(percent, text) -> None:
                # 100 % оставляем для «скрипт запущен»: prepare сообщает 100
                # сразу после последнего байта, а впереди ещё хеш и UAC.
                progress(text=text, percent=max(1, min(99, int(percent))),
                         step="update_app")

            result = self_update.start(release, on_progress=report)
            if not result.get("ok"):
                return {"ok": False,
                        "error": str(result.get("reason")
                                     or "обновление не запустилось")}
            progress(text=f"обновление {version} скачано, перезапускаю…",
                     percent=100, step="done")
            # update.ps1 ждёт именно этот процесс: выходим после ответа задачи.
            self._stop_soon()
            return {"ok": True, "version": version, "restarting": True,
                    "message": (f"обновление {version} скачано — приложение "
                                "перезапустится")}

        return self._submit("update_app", fn, "Обновление программы")

    def _a_check_app_update(self, args: dict) -> dict:
        """Проверка релиза программы: сеть в фоновой задаче, не в снимке."""

        def fn(progress) -> dict:
            progress(text="проверяю обновление программы…", percent=10,
                     step="app_update")
            block = app_update.check()
            progress(text="готово", percent=100, step="done")
            error = str(block.get("error") or "")
            return {"ok": not error, "error": error, "result": block}

        return self._submit("check_app_update", fn,
                            "Проверка обновления программы")

    # ---- аварийное выключение и удаление -----------------------------------
    def _a_disable_all(self, args: dict) -> dict:
        """Снять все обходы: ``panic`` гасит их и проверяет прямой интернет.

        Отказ в изолированном профиле — до первого системного действия.
        ``panic`` правит флаги ``droute_enabled``/``tun_enabled``/
        ``tgws_manual_off`` прямо в словаре конфига, поэтому файл сохраняем
        сами — и только когда что-то из них действительно поменялось.
        ``ok`` — ничего не упало; пропущенные шаги провалом не считаются.
        """
        if config.is_isolated():
            return {"ok": False, "error": panic.ISOLATED_ERROR,
                    "results": [], "internet_direct": None}
        cfg = self._cfg_locked()
        flags = ("droute_enabled", "tun_enabled", "tgws_manual_off")
        before = {key: bool(cfg.get(key)) for key in flags}
        result = panic.disable_all(cfg)
        if {key: bool(cfg.get(key)) for key in flags} != before:
            self._store_cfg(cfg)
        self._changed()
        results = list(result.get("results") or ())
        failed = [str(item.get("title") or item.get("id") or "")
                  for item in results if panic.step_status(item) == "error"]
        skipped = [str(item.get("title") or item.get("id") or "")
                   for item in results if panic.step_status(item) == "skipped"]
        parts = []
        if failed:
            parts.append("не удалось: " + ", ".join(t for t in failed if t))
        if skipped:
            parts.append("пропущено: " + ", ".join(t for t in skipped if t))
        text = ("аварийное выключение: все обходы сняты" if not parts
                else "аварийное выключение, " + "; ".join(parts))
        if result.get("internet_direct") is False:
            text += "; прямой интернет не отвечает"
        activity.log(text, kind="ok" if result.get("ok") else "warn")
        return {"ok": bool(result.get("ok")), "results": results,
                "internet_direct": result.get("internet_direct")}

    def _a_uninstall(self, args: dict) -> dict:
        """Удаление программы: скрипт с UAC, при успехе — штатный выход.

        Скрипт ждёт завершения этого процесса, поэтому выход ставится
        отдельным потоком после ответа UI: иначе удаление упрётся в занятую
        папку. ``restarting`` всегда ``False`` — программа не вернётся.
        """
        if self._shutting_down:
            return {"ok": False, "restarting": False,
                    "error": "приложение закрывается"}
        include_data = bool(args.get("include_data"))
        try:
            outcome = uninstall.start(include_data)
        except Exception as exc:  # noqa: BLE001 - ответ фасаду, не падение
            return {"ok": False, "restarting": False,
                    "error": f"{type(exc).__name__}: {exc}"}
        if not outcome.get("ok"):
            return {"ok": False, "restarting": False,
                    "error": str(outcome.get("error")
                                 or "удаление не запустилось")}
        self._stop_soon(self.UNINSTALL_STOP_DELAY)
        return {"ok": True, "restarting": False, "error": None}

    # ---- мастер: служебное -------------------------------------------------
    @staticmethod
    def _wizard_ready(step: str, cfg: dict,
                      components_map: dict | None = None) -> tuple[bool, str]:
        """Условие перехода «Далее» с шага; только диск, без сети."""
        if step in ("transfer", "telegram", "profiles", "strategy", "verify"):
            return True, ""
        if step == "vpn":
            if str(cfg.get("xray_subscription") or "").strip():
                return True, ""
            if _links_count(cfg.get("xray_links")):
                return True, ""
            return False, ("нет сохранённых серверов — добавьте их "
                           "или пропустите шаг")
        if step == "components":
            # Та же структура, что отдаёт wizard_status.components: таблица
            # и кнопка «Далее» не могут разойтись.
            comps = components_map if components_map is not None \
                else _wizard_components(cfg)
            missing = [components_auto.TITLES.get(name, name)
                       for name in components_auto.IDS
                       if not (comps.get(name) or {}).get("installed")]
            if missing:
                return False, "не установлены: " + ", ".join(missing)
            core = str((comps.get("zapret") or {}).get("core")
                       or zapret_core.CORE_UNKNOWN)
            if core != zapret_core.CORE_V2:
                return False, ("нужно ядро zapret 2.0 — обновите компоненты")
            return True, ""
        return False, f"на шаге «{step}» кнопки «Далее» нет"

    @staticmethod
    def _legacy_settings_path() -> Path | None:
        """Следы прежних настроек: локальный конфиг или бэкап рядом с текущим.

        Текущий ``state.json`` легаси не считается: приложение пишет его само
        ещё до мастера (кэш проверок), и на свежем конфиге это давало ложное
        «найдены прежние настройки».
        """
        base = os.environ.get("LOCALAPPDATA") or ""
        if base:
            candidate = Path(base) / config.APP_NAME / "config.json"
            try:
                if candidate.is_file():
                    return candidate
            except OSError:
                pass
        try:
            backups = sorted(
                config.CONFIG_FILE.parent.glob("config.json.bak-*"))
        except OSError:
            backups = []
        for candidate in backups:
            try:
                if candidate.is_file():
                    return candidate
            except OSError:
                continue
        return None

    def _wizard(self) -> wizard.Wizard:
        return wizard.Wizard.load(getattr(self.app, "state", None))

    def _save_wizard(self, handle: wizard.Wizard) -> None:
        state = dict(getattr(self.app, "state", None) or {})
        state.update(handle.to_state())
        try:
            config.save_state(state)
        except Exception:  # noqa: BLE001
            pass
        self.app.state = state

    # ---- исправления диагностики ------------------------------------------
    def fix(self, diag_id: str) -> dict:
        """Запустить исправление из ``diagnostics.FIX_ACTIONS``. Не бросает."""
        try:
            action_name = diagnostics.FIX_ACTIONS.get(str(diag_id))
            if action_name is None and str(diag_id) in diagnostics.FIX_ACTIONS.values():
                action_name = str(diag_id)
            if not action_name:
                return {"accepted": False, "job": None,
                        "error": f"неизвестное исправление: {diag_id}"}
            if action_name in ("relaunch_elevated", "install_components"):
                return self.action(action_name)
            if action_name == "check_all":
                return self.action("health_check")
            if action_name == "disable_tun":
                return self.action("tun_set", {"enabled": False})
            if action_name == "reinstall_zapret":
                return self._fix_reinstall_zapret()
            if action_name == "reinstall_service":
                return self._fix_reinstall_service()
            if action_name == "open_settings_vpn":
                self._toast("откройте настройки VPN", kind="info")
                return {"accepted": True, "job": None, "error": None,
                        "result": {"open": "settings_vpn"}}
            return {"accepted": False, "job": None,
                    "error": f"исправление не поддержано: {action_name}"}
        except Exception as exc:  # noqa: BLE001
            return {"accepted": False, "job": None,
                    "error": f"{type(exc).__name__}: {exc}"}

    def _fix_reinstall_zapret(self) -> dict:
        def fn(progress) -> dict:
            progress(text="переустанавливаю zapret…", percent=5, step="zapret")
            result = components.install_zapret(
                lambda percent, done, total: progress(
                    text=f"zapret: {done} из {total} МБ", percent=percent,
                    step="zapret"))
            components.remember_install(result)
            if result.get("ok") and result.get("dir"):
                cfg = dict(getattr(self.app, "cfg", None) or {})
                cfg["zapret_dir"] = str(result["dir"])
                self._store_cfg(cfg)
            ok = bool(result.get("ok"))
            return {"ok": ok,
                    "error": "" if ok else str(result.get("error") or ""),
                    "result": result}

        return self._submit("reinstall_zapret", fn, "Переустановка zapret")

    def _fix_reinstall_service(self) -> dict:
        def fn(progress) -> dict:
            cfg = getattr(self.app, "cfg", None)
            cfg = cfg if isinstance(cfg, dict) else {}
            directory = str(cfg.get("zapret_dir") or "").strip()
            if not directory:
                return {"ok": False, "error": "папка zapret не задана"}
            bat = str(cfg.get("zapret_bat") or "").strip()
            if not bat:
                return {"ok": False, "error": "стратегия не выбрана"}
            bat_path = Path(directory) / bat
            if not bat_path.is_file():
                return {"ok": False, "error": "файл стратегии не найден"}
            progress(text="читаю команду стратегии…", percent=10, step="service")
            command = strategy.extract_command(bat_path)
            if not command:
                return {"ok": False, "error": "команда стратегии пуста"}
            progress(text="устанавливаю службу…", percent=60, step="service")
            ok = bool(strategy.install_service(command, zapret_dir=directory))
            return {"ok": ok,
                    "error": "" if ok else "служба не установлена"}

        return self._submit("reinstall_service", fn, "Переустановка службы")
