"""Диагностика: список найденных проблем с готовым действием исправления.

В отличие от ``diagnose`` (один ответ «что не так»), здесь — полный список:
каждая проверка отдельная чистая функция, вход — уже собранные состояния
(``status.collect``, ``xray.status``, ``tun.status``, ``components.installed``,
отчёт здоровья), так что в тестах не нужны ни сеть, ни файлы, ни админ.

Каждый пункт: ``{id, severity, title, detail, fix_action, fix_label, facts}``.
``severity`` — ``error`` (не работает), ``warn`` (починится), ``info``.
``fix_action`` — имя действия API из :data:`FIX_ACTIONS`, ``fix_label`` — текст
кнопки. Секреты не читаются: факты собираются из кодов и состояний.
"""

from __future__ import annotations

import socket
import threading
from pathlib import Path

from . import components, health, status, zapret_core

#: Порядок показа: сначала то, без чего обход не работает.
SEVERITY_RANK = {"error": 0, "warn": 1, "info": 2}

#: id действия → имя действия API (кнопка «исправить»).
FIX_ACTIONS = {
    "relaunch_elevated": "relaunch_elevated",
    "install_components": "install_components",
    "reinstall_zapret": "reinstall_zapret",
    "open_settings_vpn": "open_settings_vpn",
    "reinstall_service": "reinstall_service",
    "disable_tun": "disable_tun",
    "check_all": "check_all",
}

#: Подписи кнопок для действий.
FIX_LABELS = {
    "relaunch_elevated": "Перезапустить от имени администратора",
    "install_components": "Установить компоненты",
    "reinstall_zapret": "Переустановить zapret",
    "open_settings_vpn": "Настроить VPN",
    "reinstall_service": "Переустановить службу",
    "disable_tun": "Выключить TUN",
    "check_all": "Проверить всё",
}


def _item(check_id: str, severity: str, title: str, detail: str,
          fix_action: str | None = None, facts: list[str] | None = None) -> dict:
    return {
        "id": check_id,
        "severity": severity,
        "title": title,
        "detail": detail,
        "fix_action": FIX_ACTIONS.get(fix_action) if fix_action else None,
        "fix_label": FIX_LABELS.get(fix_action, "") if fix_action else "",
        "facts": [str(fact) for fact in (facts or [])],
    }


# ---- отдельные проверки ----------------------------------------------------


def _check_no_admin(admin: bool) -> dict | None:
    if admin:
        return None
    return _item(
        "no_admin", "error", "Нет прав администратора",
        "zapret и полный туннель требуют прав администратора — перезапустите "
        "программу от его имени.",
        "relaunch_elevated", ["admin: no"])


def _check_zapret_missing(components_state: dict | None) -> dict | None:
    state = components_state or {}
    if state.get("zapret"):
        return None
    return _item(
        "zapret_missing", "error", "zapret не установлен",
        "Папка zapret не найдена — установите компоненты обхода.",
        "install_components", ["components.zapret: no"])


def _check_windivert_blocked(cfg: dict, status_state: dict | None,
                             windivert: dict | None) -> dict | None:
    """Служба WinDivert отключена/отсутствует, а winws не запущен."""
    zapret = (status_state or {}).get("zapret") or {}
    if not zapret.get("dir") or zapret.get("running"):
        return None
    states = windivert or {}
    disabled = any(
        (str(info.get("state") or "") == "disabled")
        or (str(info.get("start") or "") == "4")
        for info in states.values() if isinstance(info, dict))
    absent = not states or all(
        str((info or {}).get("state") or "absent") in ("absent", "")
        for info in states.values())
    if not (disabled or absent):
        return None
    detail = ("Служба WinDivert отключена или её нет, а winws не запущен. "
              "Добавьте папку zapret в исключения антивируса и переустановите "
              "zapret.")
    return _item(
        "windivert_blocked", "warn", "WinDivert заблокирован", detail,
        "reinstall_zapret",
        ["windivert: " + ("disabled" if disabled else "absent"),
         "winws: stopped"])


def _check_no_subscription(cfg: dict) -> dict | None:
    links = (cfg or {}).get("xray_links")
    if isinstance(links, str):
        has_links = bool(links.strip())
    elif isinstance(links, (list, tuple)):
        has_links = any(str(item or "").strip() for item in links)
    else:
        has_links = False
    subscription = str((cfg or {}).get("xray_subscription") or "").strip()
    if subscription or has_links:
        return None
    return _item(
        "no_subscription", "warn", "Нет подписки VPN",
        "Не задана подписка и нет своих ссылок — VPN не сможет подключиться.",
        "open_settings_vpn", ["xray_subscription: empty", "xray_links: empty"])


def _check_core_mismatch(status_state: dict | None,
                         dir_core: str) -> dict | None:
    """Служба запускает winws 1.x, а в каталоге уже zapret 2.0."""
    zapret = (status_state or {}).get("zapret") or {}
    core = str(zapret.get("core") or "")
    if core == zapret_core.CORE_V1 and dir_core == zapret_core.CORE_V2:
        return _item(
            "core_mismatch", "warn", "Служба zapret старого поколения",
            "В каталоге zapret 2.0 (winws2.exe), а служба запускает winws 1.x — "
            "переустановите службу.",
            "reinstall_service", ["core: v1", "dir: v2"])
    return None


def _check_tun_zapret_conflict(tun_state: dict | None,
                               status_state: dict | None) -> dict | None:
    tun_running = bool((tun_state or {}).get("running"))
    zapret_running = bool(((status_state or {}).get("zapret") or {}).get("running"))
    if tun_running and zapret_running:
        return _item(
            "tun_zapret_conflict", "error", "TUN и zapret одновременно",
            "Полный туннель и zapret конфликтуют (WinDivert и wintun) — "
            "выключите TUN.",
            "disable_tun", ["tun: running", "zapret: running"])
    return None


def _check_service_dir_missing(image_path: str) -> dict | None:
    """ImagePath службы указывает на несуществующий каталог."""
    text = str(image_path or "").strip()
    if not text:
        return None
    if text.startswith('"'):
        exe = text[1:].split('"', 1)[0]
    else:
        exe = text.split(" ", 1)[0]
    folder = Path(exe).parent
    if str(folder) in ("", "."):
        return None
    try:
        if folder.exists():
            return None
    except OSError:
        return None
    return _item(
        "service_dir_missing", "error", "Папка службы zapret пропала",
        f"Служба указывает на несуществующий каталог: {folder}",
        "reinstall_service", [f"image: {folder}"])


def _check_no_health_data(health_report: dict | None) -> dict | None:
    if isinstance(health_report, dict) and health_report.get("items"):
        return None
    return _item(
        "no_health_data", "info", "Нет данных проверок",
        "Отчёт проверок сервисов пуст — запустите проверку.",
        "check_all", ["health: empty"])


#: Цели для сверки системного DNS: критичные сервисы, чей отказ чаще всего
#: оказывается проблемой сети/DNS, а не обхода.
DNS_CHECK_HOSTS = ("www.youtube.com", "discord.com")


def _system_dns(host: str, timeout: float = 5.0) -> str | None:
    """Резолвит ли цель системный DNS.

    Возвращает IP, ``""`` — не резолвится, ``None`` — не успели за
    ``timeout``: ``getaddrinfo`` таймаутом не прерывается, поэтому резолвим
    в потоке, а диагностика не должна висеть.
    """
    outcome: list[str] = []

    def resolve() -> None:
        try:
            infos = socket.getaddrinfo(host, 443, socket.AF_INET)
        except (socket.gaierror, OSError):
            outcome.append("")
            return
        outcome.append(infos[0][4][0] if infos else "")

    worker = threading.Thread(target=resolve, daemon=True)
    worker.start()
    worker.join(timeout)
    if not outcome:
        return None
    return outcome[0]


def _check_system_dns(health_report: dict | None) -> dict | None:
    """Сверка системного DNS, когда критичные проверки уже упали.

    Пробы и перебор ходят через системный резолвер, а браузер — через свой
    DoH: если системный DNS не резолвит цель, проверки показывают «не
    работает», хотя в браузере всё открывается. Пункт появляется только при
    bad у критичного сервиса — на здоровой системе сеть не дёргаем.
    """
    report = health_report if isinstance(health_report, dict) else {}
    items = report.get("items")
    if not isinstance(items, list):
        return None
    bad = {str(item.get("id") or "") for item in items
           if isinstance(item, dict) and str(item.get("state") or "") == "bad"}
    if not bad & set(health.CRITICAL_IDS):
        return None
    facts: list[str] = []
    unresolved: list[str] = []
    for host in DNS_CHECK_HOSTS:
        resolved = _system_dns(host)
        if resolved is None:
            facts.append(f"{host}: проверка не успела")
        elif resolved:
            facts.append(f"{host}: {resolved} (системный DNS)")
        else:
            facts.append(f"{host}: не резолвится системным DNS")
            unresolved.append(host)
    if not unresolved:
        if any("не успела" in fact for fact in facts):
            return None
        return _item(
            "system_dns_ok", "info", "Системный DNS резолвит цели",
            "Цели резолвятся системным DNS — дело не в нём, смотрите "
            "остальные пункты.", facts=facts)
    return _item(
        "system_dns", "warn", "Системный DNS не резолвит цели",
        "Проверки и перебор ходят через системный DNS, а браузер — через "
        "свой (DoH): при его сбое в браузере работает, а проверки — нет. "
        "Проверьте системный DNS (например, поставьте 1.1.1.1).",
        facts=facts)


# ---- сбор входных данных ---------------------------------------------------


def _windivert_states() -> dict:
    """Состояние служб WinDivert: ``имя → {state, start}``."""
    try:
        from . import actions

        names = actions._windivert_services()
        return {name: {"state": actions.service_state(name),
                       "start": actions._service_start_type(name)}
                for name in names}
    except Exception:  # noqa: BLE001
        return {}


def _service_image_path() -> str:
    try:
        return status.service_image_path()
    except Exception:  # noqa: BLE001
        return ""


def _health_report(cfg: dict, state: dict | None) -> dict:
    """Отчёт здоровья: сначала из переданного состояния, затем с диска."""
    if isinstance(state, dict):
        for key in ("health", "health_report"):
            if key in state:
                value = state.get(key)
                return value if isinstance(value, dict) else {}
    try:
        from . import health

        return health.load_cache(cfg) or {}
    except Exception:  # noqa: BLE001
        return {}


def diagnose(cfg: dict, *, status_state: dict | None = None,
             proxy: dict | None = None, tun_state: dict | None = None,
             components_state: dict | None = None, state: dict | None = None,
             admin: bool | None = None) -> list[dict]:
    """Собрать список проблем по приоритету.

    Все состояния можно передать готовыми (тесты, CLI); недостающие
    собираются здесь. ``proxy`` принимается для совместимости с будущими
    проверками, сейчас не используется. Порядок ответа: ``error`` → ``warn``
    → ``info``, внутри уровня — порядок проверок.
    """
    cfg = cfg if isinstance(cfg, dict) else {}
    if status_state is None:
        try:
            status_state = status.collect(cfg)
        except Exception:  # noqa: BLE001
            status_state = {}
    if components_state is None:
        try:
            components_state = components.installed(cfg)
        except Exception:  # noqa: BLE001
            components_state = {}
    if tun_state is None:
        try:
            from . import tun

            tun_state = tun.status()
        except Exception:  # noqa: BLE001
            tun_state = {}
    if admin is None:
        try:
            admin = status.is_admin()
        except Exception:  # noqa: BLE001
            admin = False

    zapret_state = (status_state or {}).get("zapret") or {}
    dir_core = zapret_core.detect(cfg.get("zapret_dir"))
    windivert = _windivert_states() if zapret_state.get("dir") else {}
    health_report = _health_report(cfg, state)

    found = [
        _check_no_admin(bool(admin)),
        _check_zapret_missing(components_state),
        _check_windivert_blocked(cfg, status_state, windivert),
        _check_no_subscription(cfg),
        _check_core_mismatch(status_state, dir_core),
        _check_tun_zapret_conflict(tun_state, status_state),
        _check_service_dir_missing(_service_image_path()),
        _check_no_health_data(health_report),
        _check_system_dns(health_report),
    ]
    items = [item for item in found if item]
    items.sort(key=lambda item: SEVERITY_RANK.get(item["severity"], 9))
    return items
