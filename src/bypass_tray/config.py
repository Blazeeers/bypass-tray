"""Конфиг и состояние приложения."""

from __future__ import annotations

import json
import os
import re
import shutil
import sys
import threading
import time
import urllib.parse
from pathlib import Path

APP_NAME = "bypass-tray"

#: Каталог данных, подменяемый в тестах через ``set_config_dir``.
_OVERRIDE_DIR: Path | None = None

#: Изолированный профиль: экземпляр со своим каталогом настроек
#: (``--config-dir``). В нём запрещено всё, что меняет общее состояние
#: машины, — служба zapret, системный прокси, лечение надзирателем,
#: авто-перебор стратегий. Файлы и настройки живут только в своём каталоге;
#: скачивание компонентов в него разрешено. Флаг ставит
#: ``__main__._apply_config_dir`` (``--config-dir``) через ``set_isolated``
#: или переменная ``BYPASS_TRAY_ISOLATED=1``.
_ISOLATED = False


def standard_dir() -> Path:
    """Штатный каталог данных: ``%APPDATA%\\bypass-tray`` (или ``~/.config``)."""
    base = os.environ.get("APPDATA") if is_windows() else None
    root = Path(base) if base else Path.home() / ".config"
    return root / APP_NAME


def is_isolated() -> bool:
    """Изолированный профиль: явный флаг или переменная окружения.

    Каталог настроек сам по себе изоляцию не включает — его подменяют и
    тесты. Переменная читается каждый раз, чтобы запуск с
    ``BYPASS_TRAY_ISOLATED=1`` включал защиту даже без ``--config-dir``.
    """
    if _ISOLATED:
        return True
    raw = os.environ.get("BYPASS_TRAY_ISOLATED", "").strip().lower()
    return raw in ("1", "true", "yes", "on")


def set_isolated(flag: bool) -> None:
    """Включает/выключает изоляцию напрямую — для тестов и аварийного выхода."""
    global _ISOLATED
    _ISOLATED = bool(flag)


def is_windows() -> bool:
    return sys.platform.startswith("win")


def config_dir() -> Path:
    if _OVERRIDE_DIR is not None:
        _OVERRIDE_DIR.mkdir(parents=True, exist_ok=True)
        return _OVERRIDE_DIR
    base = os.environ.get("APPDATA") if is_windows() else None
    root = Path(base) if base else Path.home() / ".config"
    directory = root / APP_NAME
    directory.mkdir(parents=True, exist_ok=True)
    return directory


def set_config_dir(path: Path | None) -> None:
    """Подменяет каталог данных (для тестов). ``None`` — вернуть обычный.

    Модульные ``CONFIG_FILE``/``STATE_FILE`` пересчитываются, а остальные
    модули берут путь каждый раз через ``config_dir()``, поэтому переезд
    действует на всё приложение сразу.

    Изоляцию не включает: свой каталог настроек сам по себе — ещё не
    ``--config-dir`` (тесты подменяют его постоянно). Флаг ставит
    ``__main__._apply_config_dir`` через ``set_isolated`` или переменная
    ``BYPASS_TRAY_ISOLATED=1``.
    """
    global _OVERRIDE_DIR, CONFIG_FILE, STATE_FILE
    _OVERRIDE_DIR = Path(path).resolve() if path is not None else None
    root = config_dir()
    CONFIG_FILE = root / "config.json"
    STATE_FILE = root / "state.json"


#: Запись одного файла из нескольких потоков не должна пересекаться.
_WRITE_LOCK = threading.Lock()
_LAST_WRITE_ERROR = ""
#: Конфиг существует, но чтение не удалось: save_config в этом состоянии
#: молча не перезаписывает пользовательские настройки умолчаниями.
_READ_ERROR = False
_READ_ERROR_MESSAGE = ""
#: О неудачном чтении сообщаем в журнал не чаще раза в 10 минут.
_READ_LOG_AT = 0.0
_READ_LOG_EVERY = 600.0


def atomic_write(path: Path, text: str) -> bool:
    """Пишет текст атомарно; False — если запись не удалась после 3 попыток."""
    global _LAST_WRITE_ERROR
    tmp = path.with_name(
        f"{path.name}.tmp-{os.getpid()}-{threading.get_ident()}")
    last_error = ""
    with _WRITE_LOCK:
        for attempt in range(3):
            try:
                tmp.write_text(text, encoding="utf-8")
                os.replace(tmp, path)
                return True
            except OSError as exc:
                last_error = f"{type(exc).__name__}: {exc}"
                if attempt < 2:
                    time.sleep(0.15 * (attempt + 1))
        _remove_quietly(tmp)
        _LAST_WRITE_ERROR = f"{path.name}: {last_error or 'write failed'}"
        return False


def last_write_error() -> str:
    return _LAST_WRITE_ERROR


def read_error() -> str:
    return _READ_ERROR_MESSAGE


def _remove_quietly(path: Path) -> None:
    try:
        path.unlink(missing_ok=True)
    except OSError:
        pass


def _backup_broken(path: Path) -> None:
    """Переименовывает нечитаемый файл, чтобы не потерять его содержимое."""
    stamp = time.strftime("%Y%m%d-%H%M%S", time.localtime())
    try:
        os.replace(path, path.with_name(f"{path.name}.bak-{stamp}"))
    except OSError:
        pass


def _backup_copy(path: Path) -> None:
    """Копия читаемого файла перед перезаписью: ``*.bak-<время>``.

    В отличие от ``_backup_broken`` файл остаётся на месте: его содержимое
    нормализуется или мигрирует, и прежний вариант нужен для разбора.
    """
    if not path.exists():
        return
    stamp = time.strftime("%Y%m%d-%H%M%S", time.localtime())
    target = path.with_name(f"{path.name}.bak-{stamp}")
    number = 1
    while target.exists():
        target = path.with_name(f"{path.name}.bak-{stamp}-{number}")
        number += 1
    try:
        shutil.copy2(path, target)
    except OSError:
        pass


CONFIG_FILE = config_dir() / "config.json"
STATE_FILE = config_dir() / "state.json"

#: Виды проверок сервисов. ``builtin`` — встроенная проба по имени ``probe``;
#: ``https``/``tcp`` — своя проверка адреса или порта.
HEALTH_KINDS = ("builtin", "https", "tcp")
#: Откуда ходить проверке: ``auto`` — напрямую, при отказе через прокси.
HEALTH_VIA = ("auto", "proxy", "direct")
HEALTH_LEVELS = ("critical", "minor")
#: Встроенные пробы, которые допустимы в поле ``probe``.
HEALTH_BUILTIN_PROBES = ("zapret", "youtube", "discord", "deepseek",
                         "telegram", "tgwsproxy", "vpn", "tun")
#: Встроенные проверки, отказ которых считается критичным.
HEALTH_CRITICAL_BUILTINS = ("zapret", "youtube", "discord", "deepseek", "vpn")
#: Предел своих проверок: больше — уже не дашборд, а мониторинг.
HEALTH_MAX_CUSTOM = 10
HEALTH_TIMEOUT_DEFAULT = 5.0
HEALTH_TIMEOUT_MIN = 1.0
HEALTH_TIMEOUT_MAX = 15.0

#: Что в ``health_items`` отброшено и почему — по последнему чтению конфига.
_HEALTH_ITEMS_REPORT: list[str] = []
_HEALTH_LOG_AT = 0.0


def _default_health_items() -> list[dict]:
    """Встроенные проверки в порядке дашборда.

    Возвращает новые словари: ``DEFAULTS`` не должен делиться изменяемыми
    записями с конфигом, иначе правка настроек задним числом меняла бы
    умолчания.
    """
    def record(item_id: str, title: str, level: str) -> dict:
        return {
            "id": item_id,
            "title": title,
            "kind": "builtin",
            "probe": item_id,
            "target": "",
            "expect": {},
            "via": "auto",
            "level": level,
            "check": True,
            "show": True,
            "timeout": 5,
        }

    return [
        record("zapret", "zapret · обход DPI", "critical"),
        record("youtube", "YouTube", "critical"),
        record("discord", "Discord", "critical"),
        record("deepseek", "DeepSeek API", "critical"),
        record("telegram", "Telegram", "minor"),
        record("tgwsproxy", "tg-ws-proxy", "minor"),
        record("vpn", "VPN", "critical"),
    ]


def _health_text(value, limit: int) -> str:
    text = str(value or "").strip()
    return text[:limit]


def _health_bool(value, default: bool = True) -> bool:
    if isinstance(value, bool):
        return value
    if isinstance(value, (int, float)):
        return bool(value)
    return default


def _health_timeout(value) -> int:
    try:
        seconds = float(value)
    except (TypeError, ValueError):
        seconds = HEALTH_TIMEOUT_DEFAULT
    seconds = min(HEALTH_TIMEOUT_MAX, max(HEALTH_TIMEOUT_MIN, seconds))
    return int(round(seconds))


def _health_via(value) -> str:
    via = str(value or "").strip().lower()
    return via if via in HEALTH_VIA else "auto"


def _health_level(item_id: str, value, kind: str) -> str:
    level = str(value or "").strip().lower()
    if level in HEALTH_LEVELS:
        return level
    if kind == "builtin":
        return "critical" if item_id in HEALTH_CRITICAL_BUILTINS else "minor"
    # Своя проверка по умолчанию второстепенная: один упавший сайт ещё не
    # повод красить весь обход в красный.
    return "minor"


def _valid_https_target(target: str) -> bool:
    try:
        parts = urllib.parse.urlsplit(target)
    except ValueError:
        return False
    return parts.scheme in ("http", "https") and bool(parts.hostname)


def _valid_tcp_target(target: str) -> bool:
    host, separator, port = target.rpartition(":")
    if not separator or not host:
        return False
    try:
        number = int(port)
    except ValueError:
        return False
    return 1 <= number <= 65535


def _normalise_expect(value) -> dict:
    """Ожидание ответа: код (``any``/``2xx``/число) и подстрока тела."""
    expect = {"status": "any", "contains": ""}
    if not isinstance(value, dict):
        return expect
    status = value.get("status")
    if isinstance(status, bool):
        status = None
    elif isinstance(status, int):
        status = status if 100 <= status <= 599 else None
    elif isinstance(status, str):
        text = status.strip().lower()
        if text in ("any", "2xx"):
            status = text
        elif text.isdigit() and 100 <= int(text) <= 599:
            status = int(text)
        else:
            status = None
    else:
        status = None
    expect["status"] = status if status is not None else "any"
    contains = value.get("contains")
    if isinstance(contains, str):
        expect["contains"] = contains[:200]
    return expect


def normalise_health_items(value) -> tuple[list[dict], list[str]]:
    """Проверки сервисов из конфига: годные записи и отчёт об отброшенном.

    Мусор (нет ``id``/``title``, неизвестный ``kind``, битый ``target``,
    повтор ``id``) отбрасывается, а не роняет чтение конфига: испорченный
    вручную ``config.json`` не должен оставить пользователя без проверок.
    Своих проверок не больше ``HEALTH_MAX_CUSTOM``.
    """
    if not isinstance(value, (list, tuple)):
        problems = [] if value is None else ["health_items: ожидался список"]
        return _default_health_items(), problems
    items: list[dict] = []
    problems: list[str] = []
    seen: set[str] = set()
    custom = 0
    for index, raw in enumerate(value, start=1):
        if not isinstance(raw, dict):
            problems.append(f"#{index}: не запись")
            continue
        item_id = _health_text(raw.get("id"), 64)
        title = _health_text(raw.get("title"), 80)
        if not item_id or not title:
            problems.append(f"#{index}: нет id или title")
            continue
        if item_id in seen:
            problems.append(f"#{index}: повтор id {item_id}")
            continue
        kind = str(raw.get("kind") or "").strip().lower()
        if kind not in HEALTH_KINDS:
            problems.append(f"#{index} ({item_id}): неизвестный kind")
            continue
        probe = _health_text(raw.get("probe"), 32) if kind == "builtin" else ""
        target = _health_text(raw.get("target"), 300) if kind != "builtin" else ""
        if kind == "builtin":
            if probe not in HEALTH_BUILTIN_PROBES:
                problems.append(f"#{index} ({item_id}): неизвестная проба {probe or '—'}")
                continue
        elif kind == "https":
            if not _valid_https_target(target):
                problems.append(f"#{index} ({item_id}): битый адрес https")
                continue
        elif not _valid_tcp_target(target):
            problems.append(f"#{index} ({item_id}): битый адрес tcp")
            continue
        if kind != "builtin":
            custom += 1
            if custom > HEALTH_MAX_CUSTOM:
                problems.append(f"#{index} ({item_id}): больше "
                                f"{HEALTH_MAX_CUSTOM} своих проверок")
                continue
        # Видимость и участие в проверке — одно поле: на панели одна
        # колонка «Показывать». Старый конфиг мог хранить их порознь (и даже
        # show=false/check=true), поэтому приводим к согласованности здесь:
        # иначе остались бы записи «скрыта, но проверяется».
        flag = _health_bool(raw.get("show"), True)
        if "show" not in raw and "check" in raw:
            # Запись, где задан только ``check``: это и было намерение.
            flag = _health_bool(raw.get("check"), True)
        items.append({
            "id": item_id,
            "title": title,
            "kind": kind,
            "probe": probe,
            "target": target,
            "expect": _normalise_expect(raw.get("expect")) if kind == "https" else {},
            "via": _health_via(raw.get("via")),
            "level": _health_level(item_id, raw.get("level"), kind),
            "check": flag,
            "show": flag,
            "timeout": _health_timeout(raw.get("timeout")),
        })
        seen.add(item_id)
    if not items:
        problems.append("health_items: ни одной годной записи — взяты встроенные")
        return _default_health_items(), problems
    return items, problems


def health_items_report() -> list[str]:
    """Что отброшено при последнем чтении ``health_items``."""
    return list(_HEALTH_ITEMS_REPORT)


def _log_health_items(problems: list[str]) -> None:
    """Пишет в журнал одну строку об отброшенных записях (не чаще 10 минут)."""
    global _HEALTH_LOG_AT
    now = time.time()
    if now - _HEALTH_LOG_AT < _READ_LOG_EVERY:
        return
    _HEALTH_LOG_AT = now
    detail = "; ".join(problems[:3])
    if len(problems) > 3:
        detail += f" и ещё {len(problems) - 3}"
    try:
        from . import activity  # локальный импорт: activity импортирует config

        activity.log(
            f"проверки сервисов: отброшено записей — {len(problems)} ({detail})",
            kind="warn")
    except (ImportError, TypeError, ValueError):
        pass

DEFAULTS: dict = {
    "zapret_dir": "",
    "zapret_bat": "general (ALT).bat",
    # --- настройки zapret 2.0 (utils\youtube_ws.enabled и game_filter.enabled) ---
    # YouTube WS: disabled / ws-fake / ws-disorder / ws-disorder2.
    "youtube_ws_mode": "ws-disorder",
    # Игровой фильтр: disabled / all / tcp / udp и полосы портов.
    "game_filter_mode": "disabled",
    "game_filter_tcp": "",
    "game_filter_udp": "",
    "tgws_exe": "",
    "tgws_port": 1443,
    # Куда вести Telegram: "xray" — SOCKS5 локального Xray, "tgws" — MTProto
    # tg-ws-proxy. Клиент выбирает прокси сам; ключ задаёт серверную сторону.
    "telegram_mode": "xray",
    # Ручная остановка tg-ws-proxy (кнопка «Остановить» или аварийное
    # выключение). Переживает перезапуск: сторож и авто-логика не поднимают
    # прокси, пока пользователь не включит его сам.
    "tgws_manual_off": False,
    "refresh_seconds": 5,
    "update_check_hours": 24,
    # Тема панели: auto — по системной теме Windows, либо принудительно
    # light / dark. Прежний ключ ``theme`` мигрирует сюда при чтении.
    "theme_mode": "auto",
    # --- собственный клиент Xray ---
    # Подписка: отдаёт список серверов vless://. Укажите свою — в репозитории
    # её нет намеренно, это персональный ключ доступа.
    "xray_subscription": "",
    # Свои ссылки vless/vmess/trojan/ss — без подписки. Список строк; одна
    # строка тоже принимается (разбирается при чтении).
    "xray_links": [],
    # Пусто = <проект>\bin\xray.exe; иначе путь к своему ядру.
    "xray_exe": "",
    # Локальный порт прокси (SOCKS и HTTP на одном порту).
    "xray_port": 10818,
    # Локальный порт API Xray (StatsService): из него берутся настоящие
    # цифры трафика. Слушает только 127.0.0.1.
    "xray_stats_port": 10085,
    # Прописывать прокси в систему, чтобы им пользовались браузеры.
    "xray_system_proxy": True,
    # Куда вести трафик: "blocked" — через VPN только заблокированное,
    # "all" — всё, кроме РФ и локальной сети. РФ и private идут напрямую
    # в обоих режимах.
    "routing_mode": "blocked",
    # Дополнительные домены, которые тоже вести через прокси.
    # Устарело: мигрирует в xray_routes при первом чтении конфига.
    "xray_extra_domains": [],
    # Домены, которые идут МИМО прокси (исключения системного прокси).
    # Устарело и мигрирует в xray_routes; значения по умолчанию оставлены,
    # чтобы новые установки сохранили прежнее поведение для Steam.
    "xray_direct_domains": [
        "*.steampowered.com",
        "*.steamstatic.com",
        "*.steamcommunity.com",
        "*.steamcontent.com",
        "*.valvesoftware.com",
    ],
    # Уводить YouTube/Discord в прокси, когда zapret не работает.
    "xray_stream_fallback": True,
    # --- поведение виджета в фоне ---
    # Тихая иконка: без уведомлений о каждом автоматическом действии.
    "quiet_icon": True,
    # Надзиратель сам поднимает то, что можно поднять без UAC.
    "guard_enabled": True,
    # Проверять и обновлять компоненты (zapret, tg-ws-proxy, ядро Xray)
    # автоматически, раз в час и только в фоне.
    "auto_update_components": True,
    # Как часто надзиратель проверяет состояние (минуты).
    "guard_minutes": 10,
    # Как часто проверять доступность сервисов (минуты).
    "health_minutes": 10,
    # Как часто перепроверять маршруты доменов (минуты).
    "route_audit_minutes": 60,
    # Подключать прокси при старте виджета.
    "autoconnect": False,
    # Принудительно вести YouTube/Discord через VPN (если видео застревает).
    "youtube_via_vpn": False,
    # Куда вести домены Discord: "zapret" (обход DPI, голос UDP напрямую)
    # или "vpn" (через Xray). По умолчанию zapret: голос через прокси рвётся.
    "discord_via": "zapret",
    # Перезапускать клиент Discord с --proxy-server (устарело: теперь Droute
    # ходит через отдельный SOCKS-inbound Xray). По умолчанию выключено.
    "discord_switch_on_zapret": False,
    # Встроенная поддержка Droute (SOCKS5-проксификатор Discord, TCP+UDP).
    "droute_enabled": False,
    "droute_branch": "stable",
    # Локальный SOCKS5-inbound для Droute (Discord, TCP+UDP).
    "droute_socks_port": 10819,
    # Игровой режим WARNO: пара Droute ставится в каталоги игры, и весь
    # inbound droute идёт в туннель (TCP+UDP) даже при включённом zapret.
    "droute_game_enabled": False,
    # Путь к игре: файл WARNO.exe или каталог. Пусто — поиск по библиотекам
    # Steam (steamapps\common\WARNO\Data\PC\*\WARNO.exe).
    "game_exe": "",
    # --- полный туннель (TUN) ---
    # Весь трафик через адаптер tun2socks → SOCKS5 Xray. Требует прав
    # администратора и выключает zapret: WinDivert и wintun конфликтуют.
    "tun_enabled": False,
    # Движок: имя компонента («tun2socks» — bin\tun2socks.exe) или путь.
    "tun_engine": "tun2socks",
    # DNS TUN-адаптера: ставится через netsh, иначе запросы утекают мимо.
    "tun_dns": "1.1.1.1",
    # Подсети, которым нельзя идти в TUN (в дополнение к адресу сервера).
    "tun_bypass_subnets": [],
    # Сколько часов журнала показывать в панели.
    "activity_hours": 3,
    # Встроенный список заблокированных доменов Re:filter (data/geosite-refilter.dat).
    "blocked_list_enabled": True,
    # Проверки сервисов: порядок списка — порядок на дашборде. Старый конфиг
    # без ключа получает этот набор при чтении (с копией файла рядом).
    "health_items": _default_health_items(),
    # --- мастер и сценарии (Фазы 2–3) ---
    # Движок интерфейса: web (WebView2) или tk (Tkinter). По умолчанию web;
    # Tk остаётся запасным и доступен флагом --ui-tk или значением "tk".
    "ui_engine": "web",
    # Применённый сценарий для новичков и снимок его значений: по снимку
    # панель отличает «пользователь поменял сам» от настроек сценария.
    "scenario_id": "",
    "scenario_snapshot": {},
    # Включённые профили (steam, discord, …) и их маршруты. Маршруты хранятся
    # отдельно от xray_routes: при выключении профиля удаляются только его
    # собственные записи, пользовательские правила не трогаются.
    "profiles": [],
    "profile_routes": {},
}

#: Режимы маршрутизации Xray. Всё остальное при чтении конфига сводится к
#: ``blocked``: неизвестное значение не должно ломать запуск.
ROUTING_MODES = ("blocked", "all")

#: Режимы темы панели. ``auto`` — по системной настройке Windows; всё, что
#: не распознано, тоже становится ``auto``.
THEME_MODES = ("auto", "light", "dark")

#: Маршрут Telegram: через Xray (SOCKS5) или через tg-ws-proxy (MTProto).
TELEGRAM_MODES = ("xray", "tgws")

#: Движки интерфейса: Tkinter и WebView2.
UI_ENGINES = ("tk", "web")

#: Маршрут Discord: через zapret (обход DPI) или через Xray/VPN.
DISCORD_VIA_MODES = ("zapret", "vpn")


def normalise_ui_engine(value) -> str:
    """Движок интерфейса из конфига; неизвестное — ``web``."""
    mode = str(value).strip().lower() if isinstance(value, str) else ""
    return mode if mode in UI_ENGINES else "web"


def normalise_theme_mode(value) -> str:
    """Значение ``theme_mode`` из конфига; неизвестное — ``auto``."""
    mode = str(value).strip().lower() if isinstance(value, str) else ""
    return mode if mode in THEME_MODES else "auto"


def theme_mode_of(cfg: dict) -> str:
    """Режим темы из конфига: ``theme_mode``, затем прежний ключ ``theme``.

    Старое имя нужно контроллерам и тестам, которые ещё не прошли
    ``load_config``: без него панель молча уехала бы в ``auto``.
    """
    cfg = cfg or {}
    value = cfg.get("theme_mode")
    if value is None:
        value = cfg.get("theme")
    return normalise_theme_mode(value)


def normalise_routing_mode(value) -> str:
    """Значение ``routing_mode`` из конфига; неизвестное — ``blocked``."""
    mode = str(value).strip().lower() if isinstance(value, str) else ""
    return mode if mode in ROUTING_MODES else "blocked"


def normalise_telegram_mode(value) -> str:
    """Маршрут Telegram; без ключа и при мусоре — ``xray``."""
    mode = str(value).strip().lower() if isinstance(value, str) else ""
    return mode if mode in TELEGRAM_MODES else "xray"


def normalise_discord_via(value) -> str:
    """Маршрут Discord; без ключа и при мусоре — ``zapret``."""
    mode = str(value).strip().lower() if isinstance(value, str) else ""
    return mode if mode in DISCORD_VIA_MODES else "zapret"


#: Режимы YouTube WS из service.bat 2.0 (utils\youtube_ws.enabled). Без файла
#: service.bat сам включает ``ws-disorder``.
YOUTUBE_WS_MODES = ("disabled", "ws-fake", "ws-disorder", "ws-disorder2")
YOUTUBE_WS_DEFAULT = "ws-disorder"

#: Режимы игрового фильтра (utils\game_filter.enabled): mode=disabled|all|tcp|udp.
GAME_FILTER_MODES = ("disabled", "all", "tcp", "udp")
GAME_FILTER_RANGE_DEFAULT = "1024-65535"

#: Полоса портов — только цифры, запятые и дефисы (как в service.bat 2.0).
_GAME_FILTER_RANGE_RE = re.compile(r"^[0-9,-]+$")
#: Число порта без ведущих нулей — как шаблон ``[1-9][0-9]*`` в service.bat.
_GAME_FILTER_NUMBER_RE = re.compile(r"[1-9][0-9]*")


def normalise_youtube_ws_mode(value) -> str:
    """Режим YouTube WS; неизвестное значение — ``ws-disorder``."""
    mode = str(value).strip().lower() if isinstance(value, str) else ""
    return mode if mode in YOUTUBE_WS_MODES else YOUTUBE_WS_DEFAULT


def normalise_game_filter_mode(value) -> str:
    """Режим игрового фильтра; мусор — ``disabled``."""
    mode = str(value).strip().lower() if isinstance(value, str) else ""
    return mode if mode in GAME_FILTER_MODES else "disabled"


def normalise_game_filter(value) -> str:
    """Полоса портов игрового фильтра: цифры, запятые, дефисы.

    Пробелы вырезаются — service.bat делает то же перед проверкой. Всё
    остальное даёт пустую строку: значение уходит в аргументы winws2, где
    мусор опаснее отсутствия настройки.
    """
    if not isinstance(value, str):
        return ""
    text = value.replace(" ", "").strip()
    if not text or not _GAME_FILTER_RANGE_RE.match(text):
        return ""
    for item in text.split(","):
        bounds = item.split("-")
        # service.bat принимает только ``[1-9][0-9]*``: ``0100`` для него мусор.
        if len(bounds) > 2 or not all(
                _GAME_FILTER_NUMBER_RE.fullmatch(part) for part in bounds):
            return ""
        numbers = [int(part) for part in bounds]
        if any(number > 65535 for number in numbers):
            return ""
        if len(numbers) == 2 and numbers[0] > numbers[1]:
            return ""
    return text


def _zapret_utils_dir(zapret_dir) -> Path | None:
    """Каталог ``utils`` установки zapret; ``None`` — путь не задан."""
    if not zapret_dir:
        return None
    try:
        return Path(zapret_dir) / "utils"
    except (TypeError, ValueError):
        return None


def youtube_ws_status(zapret_dir) -> dict:
    """Состояние YouTube WS по факту формата service.bat 2.0.

    Файл ``utils\\youtube_ws.enabled`` — одна строка ``mode=<режим>``; если
    файла нет, service.bat считает режим ``ws-disorder``.
    """
    directory = _zapret_utils_dir(zapret_dir)
    path = directory / "youtube_ws.enabled" if directory is not None else None
    mode = YOUTUBE_WS_DEFAULT
    present = False
    if path is not None:
        try:
            text = path.read_text(encoding="utf-8", errors="replace")
            present = True
        except OSError:
            text = ""
        for line in text.splitlines():
            name, sep, value = line.partition("=")
            if sep and name.strip().lower() == "mode":
                mode = value
                break
    return {
        "mode": normalise_youtube_ws_mode(mode),
        "file": str(path) if path is not None else "",
        "present": present,
    }


def set_youtube_ws(zapret_dir, mode) -> bool:
    """Пишет ``utils\\youtube_ws.enabled`` в формате service.bat 2.0."""
    directory = _zapret_utils_dir(zapret_dir)
    if directory is None:
        return False
    try:
        directory.mkdir(parents=True, exist_ok=True)
    except OSError:
        return False
    value = normalise_youtube_ws_mode(mode)
    # atomic_write идёт через text-mode: "\n" превратится в CRLF, как у файлов
    # service.bat (cmd читает родные строки).
    return atomic_write(directory / "youtube_ws.enabled", f"mode={value}\n")


def game_filter_status(zapret_dir) -> dict:
    """Состояние игрового фильтра из ``utils\\game_filter.enabled``.

    Формат service.bat 2.0: строки ``mode=``, ``tcp=``, ``udp=``; без файла
    режим выключен, полосы — ``1024-65535``.
    """
    directory = _zapret_utils_dir(zapret_dir)
    path = directory / "game_filter.enabled" if directory is not None else None
    mode = "disabled"
    tcp = ""
    udp = ""
    present = False
    if path is not None:
        try:
            text = path.read_text(encoding="utf-8", errors="replace")
            present = True
        except OSError:
            text = ""
        for line in text.splitlines():
            name, sep, value = line.partition("=")
            key = name.strip().lower()
            value = value.strip()
            if key == "mode":
                mode = value
            elif key == "all":
                # Голая строка «all» у service.bat включает оба протокола.
                mode = "all"
            elif key == "tcp":
                if value:
                    tcp = value
                else:
                    mode = "tcp"
            elif key == "udp":
                if value:
                    udp = value
                else:
                    mode = "udp"
    return {
        "mode": normalise_game_filter_mode(mode),
        "tcp": normalise_game_filter(tcp) or GAME_FILTER_RANGE_DEFAULT,
        "udp": normalise_game_filter(udp) or GAME_FILTER_RANGE_DEFAULT,
        "file": str(path) if path is not None else "",
        "present": present,
    }


def set_game_filter(zapret_dir, mode, tcp=None, udp=None) -> bool:
    """Пишет ``utils\\game_filter.enabled`` в формате service.bat 2.0.

    Негодная полоса портов заменяется прежней из файла (или умолчанием
    1024-65535), чтобы запись никогда не ломала запуск winws2.
    """
    directory = _zapret_utils_dir(zapret_dir)
    if directory is None:
        return False
    try:
        directory.mkdir(parents=True, exist_ok=True)
    except OSError:
        return False
    previous = game_filter_status(zapret_dir)

    def port_range(value, prior: str) -> str:
        # ``None`` — «не менять»; пустая строка — явный сброс к умолчанию;
        # мусор оставляет прежнюю полосу, чтобы запись не ломала winws2.
        if value is None:
            return normalise_game_filter(prior) or GAME_FILTER_RANGE_DEFAULT
        text = str(value).strip()
        if not text:
            return GAME_FILTER_RANGE_DEFAULT
        return (normalise_game_filter(text)
                or normalise_game_filter(prior)
                or GAME_FILTER_RANGE_DEFAULT)

    tcp_text = port_range(tcp, previous["tcp"])
    udp_text = port_range(udp, previous["udp"])
    text = (f"mode={normalise_game_filter_mode(mode)}\n"
            f"tcp={tcp_text}\n"
            f"udp={udp_text}\n")
    return atomic_write(directory / "game_filter.enabled", text)


def normalise_tun_enabled(value) -> bool:
    """Включён ли TUN. Мусор (строки, None) — выключен, а не True."""
    if isinstance(value, bool):
        return value
    if isinstance(value, (int, float)):
        return bool(value)
    return False


def normalise_auto_update_components(value) -> bool:
    """Автообновление компонентов. Мусор выключает, а не включает."""
    if isinstance(value, bool):
        return value
    if isinstance(value, (int, float)):
        return bool(value)
    if isinstance(value, str):
        # Ручной config.json пишут и строками: "true"/"1" должны включать,
        # а не молча выключать фоновую установку.
        return value.strip().lower() in ("1", "true")
    return False


def normalise_tgws_manual_off(value) -> bool:
    """Флаг ручной остановки tg-ws-proxy: строки "1"/"true" тоже считаем."""
    if isinstance(value, bool):
        return value
    if isinstance(value, (int, float)):
        return bool(value)
    if isinstance(value, str):
        return value.strip().lower() in ("1", "true", "yes", "on")
    return False


def normalise_tun_engine(value) -> str:
    """Движок TUN: имя компонента или путь; пусто — «tun2socks»."""
    text = value.strip() if isinstance(value, str) else ""
    return text[:300] or "tun2socks"


def normalise_tun_dns(value) -> str:
    """DNS TUN-адаптера; пусто и мусор — 1.1.1.1."""
    text = value.strip() if isinstance(value, str) else ""
    return text[:64] or "1.1.1.1"


def normalise_tun_bypass(value) -> list[str]:
    """Подсети-исключения: список непустых строк без повторов.

    Одна строка тоже принимается: в ручном config.json её пишут как есть.
    """
    if isinstance(value, str):
        items = [value]
    elif isinstance(value, (list, tuple)):
        items = list(value)
    else:
        return []
    result: list[str] = []
    for raw in items:
        if not isinstance(raw, str):
            continue
        text = raw.strip()[:64]
        if text and text not in result:
            result.append(text)
    return result


def _home(*parts: str) -> Path:
    return Path(os.environ.get("USERPROFILE") or Path.home()).joinpath(*parts)


def _drives() -> list[Path]:
    """Корни существующих дисков (A:\\ … Z:\\)."""
    return [
        Path(f"{letter}:/")
        for letter in "CDEFGHIJKLMNOPQRSTUVWXYZ"
        if Path(f"{letter}:/").is_dir()
    ]


def _is_zapret_dir(path: Path) -> bool:
    """Папка zapret: ядро `bin\\winws(.2).exe` или хотя бы `general*.bat`."""
    try:
        if not path.is_dir():
            return False
    except OSError:
        return False
    if (path / "bin" / "winws.exe").is_file():
        return True
    if (path / "bin" / "winws2.exe").is_file():
        return True
    try:
        return next(path.glob("general*.bat"), None) is not None
    except OSError:
        return False


def _search_dirs(root: Path, depth: int, want) -> Path | None:
    """Ограниченный по глубине поиск каталога под `root`."""
    try:
        entries = [p for p in root.iterdir() if p.is_dir()]
    except OSError:
        return None
    for entry in entries:
        try:
            if want(entry):
                return entry
        except OSError:
            continue
    if depth <= 0:
        return None
    for entry in entries:
        found = _search_dirs(entry, depth - 1, want)
        if found is not None:
            return found
    return None


def autodetect_zapret() -> str:
    """Ищет папку zapret по типовым местам, затем по всем дискам.

    Признак папки — наличие `general*.bat` либо `bin\\winws.exe`.
    """
    candidates = [
        _home("zapret-discord-youtube"),
        Path("C:/zapret-discord-youtube"),
        _home("Desktop", "zapret-discord-youtube"),
        _home("Downloads", "zapret-discord-youtube"),
    ]
    for candidate in candidates:
        if candidate.is_dir():
            return str(candidate)
    for drive in _drives():
        for name in ("zapret-discord-youtube", "Zapret", "zapret"):
            candidate = drive / name
            if candidate.is_dir():
                return str(candidate)
        # Вложенные раскладки вроде `G:\Перенос с ПК\Zapret`.
        found = _search_dirs(drive, 2, _is_zapret_dir)
        if found is not None:
            return str(found)
    return ""


def autodetect_tgws() -> str:
    names = ("TgWsProxy_windows.exe", "TgWsProxy.exe", "tg-ws-proxy.exe")
    folders = [
        _home("Downloads"),
        _home("Desktop"),
        _home("AppData", "Local", "Programs", "tg-ws-proxy"),
        _home("tg-ws-proxy"),
    ]
    folders += [drive / name for drive in _drives() for name in ("tg-ws-proxy", "TgWsProxy")]
    for folder in folders:
        for name in names:
            path = folder / name
            if path.is_file():
                return str(path)
    return ""


def tgws_already_used(cfg: dict) -> bool:
    """Работал ли tg-ws-proxy сам по себе — признак для миграции режима.

    Нужен только старому конфигу без ``telegram_mode``: если MTProto-прокси
    уже запущен или настроен и слушает, молча гасить его при первом старте
    новой версии нельзя.
    """
    try:
        from . import actions  # локально: actions импортирует status, а тот config

        if actions.tgws_running():
            return True
        return bool(str((cfg or {}).get("tgws_exe") or "").strip()) \
            and actions.port_open(actions.tgws_port(cfg))
    except Exception:  # noqa: BLE001
        return False


def _migrate_routes(cfg: dict) -> None:
    """Однократно переносит старые списки доменов в ``xray_routes``.

    direct берётся из ``xray_direct_domains``, proxy — из
    ``xray_extra_domains``; при конфликте побеждает direct. Старые ключи
    очищаются, чтобы правила больше не дублировались.
    """
    from . import routes  # локальный импорт: routes сам импортирует config

    mapping: dict[str, str] = {}
    for raw in cfg.get("xray_direct_domains") or []:
        ok, _reason = routes.is_valid_domain(raw)
        name = routes.normalize_user_domain(raw)
        if ok and name:
            mapping.setdefault(name, "direct")
    for raw in cfg.get("xray_extra_domains") or []:
        ok, _reason = routes.is_valid_domain(raw)
        name = routes.normalize_user_domain(raw)
        if ok and name and name not in mapping:
            mapping[name] = "proxy"
    cfg["xray_routes"] = mapping
    cfg["xray_direct_domains"] = []
    cfg["xray_extra_domains"] = []


def _normalise_links(value) -> list[str] | str:
    """Свои ссылки из конфига: список строк, одна строка или пустой список.

    Одна строка (склеенные ссылки/base64) остаётся строкой — её разбирает
    ``xray.links_from_text``. В списке нестроковые элементы отбрасываются,
    поэтому испорченный вручную config.json не роняет ни чтение, ни запуск.
    """
    if isinstance(value, str):
        return value
    if isinstance(value, (list, tuple)):
        return [item for item in value if isinstance(item, str)]
    return []


def load_config() -> dict:
    """Читает конфиг, дозаполняя пути компонентов.

    Битый JSON переименовывается в ``config.json.bak-<время>`` и **не**
    перезаписывается: иначе второй экземпляр, прочитавший половину файла,
    стёр бы подписку и настройки. Свежие умолчания без записи оставляем и в
    случае, когда файл есть, но недоступен для чтения.
    """
    global _READ_ERROR, _READ_ERROR_MESSAGE
    cfg = dict(DEFAULTS)
    existed = CONFIG_FILE.exists()
    raw = None
    last_error = ""
    for attempt in range(3):
        try:
            raw = CONFIG_FILE.read_text(encoding="utf-8")
            break
        except OSError as exc:
            last_error = f"{type(exc).__name__}: {exc}"
            if attempt < 2:
                time.sleep(0.05 * (attempt + 1))
    if raw is None:
        if existed:
            _READ_ERROR = True
            _READ_ERROR_MESSAGE = last_error or "config.json не читается"
            return cfg
        _READ_ERROR = False
        _READ_ERROR_MESSAGE = ""
    else:
        _READ_ERROR = False
        _READ_ERROR_MESSAGE = ""
    if raw is not None:
        try:
            data = json.loads(raw)
        except ValueError:
            _backup_broken(CONFIG_FILE)
            return cfg
        if not isinstance(data, dict):
            _backup_broken(CONFIG_FILE)
            return cfg
        cfg.update(data)
    elif existed:
        return cfg
    else:
        data = None
    # Пишем файл только когда это действительно нужно: первый запуск,
    # миграция старых списков или найденные пути компонентов. Иначе чтение
    # конфига не должно трогать файл и его mtime.
    cfg["xray_links"] = _normalise_links(cfg.get("xray_links"))
    # Старые config.json читаются как раньше: без ключа режим — "blocked",
    # неизвестное значение тоже сводится к нему (без записи файла).
    cfg["routing_mode"] = normalise_routing_mode(cfg.get("routing_mode"))
    # Как и routing_mode: отсутствие ключа — "xray" без перезаписи файла,
    # неизвестное значение сводится к "xray" и сохраняется нормализованным.
    cfg["telegram_mode"] = normalise_telegram_mode(cfg.get("telegram_mode"))
    # Маршрут Discord: без ключа — zapret, мусор тоже сводится к нему.
    cfg["discord_via"] = normalise_discord_via(cfg.get("discord_via"))
    # Настройки zapret 2.0 (utils\*.enabled): мусор сводится к умолчаниям без
    # перезаписи файла — как у telegram_mode, ключи лягут при первом сохранении.
    cfg["youtube_ws_mode"] = normalise_youtube_ws_mode(cfg.get("youtube_ws_mode"))
    cfg["game_filter_mode"] = normalise_game_filter_mode(cfg.get("game_filter_mode"))
    cfg["game_filter_tcp"] = normalise_game_filter(cfg.get("game_filter_tcp"))
    cfg["game_filter_udp"] = normalise_game_filter(cfg.get("game_filter_udp"))
    # TUN: типы приводятся здесь, чтобы ручной config.json с мусором не
    # включал туннель и не ломал аргументы netsh.
    cfg["tun_enabled"] = normalise_tun_enabled(cfg.get("tun_enabled"))
    cfg["tun_engine"] = normalise_tun_engine(cfg.get("tun_engine"))
    cfg["tun_dns"] = normalise_tun_dns(cfg.get("tun_dns"))
    cfg["tun_bypass_subnets"] = normalise_tun_bypass(
        cfg.get("tun_bypass_subnets"))
    # Флаг ручной остановки tg-ws-proxy: переживает перезапуск, иначе сторож
    # поднял бы прокси, который пользователь только что погасил.
    cfg["tgws_manual_off"] = normalise_tgws_manual_off(
        cfg.get("tgws_manual_off"))
    # Автообновление компонентов: отсутствие ключа — умолчание True, мусор
    # в правленом вручную конфиге выключает, а не включает фоновую установку.
    cfg["auto_update_components"] = normalise_auto_update_components(
        cfg.get("auto_update_components"))
    # Старый конфиг без ключа: если tg-ws-proxy уже работает сам по себе,
    # сохраняем привычный маршрут — иначе первое обновление погасило бы 1443.
    # Тесты подменяют каталог данных и миграцию не запускают: опрос процессов
    # на чужой машине делает их недетерминированными.
    telegram_migrated = False
    if (isinstance(data, dict) and "telegram_mode" not in data
            and _OVERRIDE_DIR is None and tgws_already_used(cfg)):
        cfg["telegram_mode"] = "tgws"
        telegram_migrated = True
    # Прежний ключ ``theme`` (до появления ``theme_mode``) продолжает
    # работать: если нового ключа в файле нет, значение берётся из старого и
    # файл переписывается с новым именем.
    legacy_theme = False
    if isinstance(data, dict) and "theme_mode" not in data:
        stored_theme = data.get("theme")
        if stored_theme is not None:
            cfg["theme_mode"] = stored_theme
            legacy_theme = True
    cfg["theme_mode"] = normalise_theme_mode(cfg.get("theme_mode"))
    cfg.pop("theme", None)
    normalised = False
    if isinstance(data, dict):
        # Мусорное значение (``"routing_mode": 123``) или отброшенные
        # не-строки в списке: файл будет переписан нормализованным, поэтому
        # перед этим нужна копия — как у нечитаемого JSON.
        normalised = (
            ("routing_mode" in data
             and data.get("routing_mode") != cfg["routing_mode"])
            or ("telegram_mode" in data
                and data.get("telegram_mode") != cfg["telegram_mode"])
            or ("discord_via" in data
                and data.get("discord_via") != cfg["discord_via"])
            or ("xray_links" in data
                and data.get("xray_links") != cfg["xray_links"])
            or ("theme_mode" in data
                and data.get("theme_mode") != cfg["theme_mode"])
            or legacy_theme)
    changed = raw is None or telegram_migrated
    migrated = False
    if "xray_routes" not in cfg:
        _migrate_routes(cfg)
        changed = True
        migrated = True
    # Проверки сервисов: старый конфиг получает встроенный набор в прежнем
    # порядке. Отсутствие ключа не переписывает файл — чтение не должно менять
    # mtime (правило проекта); ключ ляжет на диск при первом сохранении.
    # Испорченный список, наоборот, нормализуется с копией файла рядом.
    health_problems: list[str] = []
    if isinstance(data, dict) and "health_items" not in data:
        cfg["health_items"] = _default_health_items()
    else:
        cfg["health_items"], health_problems = normalise_health_items(
            cfg.get("health_items"))
        if isinstance(data, dict):
            stored = data.get("health_items")
            if stored is not None and stored != cfg["health_items"]:
                # Список реально изменился: файл переписывается нормализованным,
                # а прежние байты сохраняются рядом (``.bak-<время>``).
                normalised = True
                changed = True
    global _HEALTH_ITEMS_REPORT
    _HEALTH_ITEMS_REPORT = list(health_problems)
    if health_problems:
        _log_health_items(health_problems)
    # Новые ключи Фаз 2–3 приводятся к типу без перезаписи файла: отсутствие
    # ключа у старого конфига и мусор в правленом вручную не должны ронять
    # панель. Значения-умолчания копируются, чтобы не делить изменяемые
    # объекты с ``DEFAULTS``.
    cfg["ui_engine"] = normalise_ui_engine(cfg.get("ui_engine"))
    cfg["scenario_id"] = str(cfg.get("scenario_id") or "").strip()
    snapshot = cfg.get("scenario_snapshot")
    cfg["scenario_snapshot"] = dict(snapshot) if isinstance(snapshot, dict) else {}
    raw_profiles = cfg.get("profiles")
    if isinstance(raw_profiles, str):
        raw_profiles = [raw_profiles]
    normalised_profiles: list[str] = []
    if isinstance(raw_profiles, (list, tuple)):
        for item in raw_profiles:
            profile_id = item.strip() if isinstance(item, str) else ""
            if profile_id and profile_id not in normalised_profiles:
                normalised_profiles.append(profile_id)
    cfg["profiles"] = normalised_profiles
    profile_routes = cfg.get("profile_routes")
    cfg["profile_routes"] = dict(profile_routes) if isinstance(profile_routes, dict) else {}
    if legacy_theme:
        # Переименование ключа — тоже миграция: файл пишется с ``theme_mode``.
        changed = True
        migrated = True
    if not cfg.get("zapret_dir"):
        found = autodetect_zapret()
        if found != cfg.get("zapret_dir"):
            cfg["zapret_dir"] = found
            changed = True
    if not cfg.get("tgws_exe"):
        found = autodetect_tgws()
        if found != cfg.get("tgws_exe"):
            cfg["tgws_exe"] = found
            changed = True
    if changed:
        if raw is not None and (migrated or normalised):
            # Перезапись не по воле пользователя: прежние байты сохраняем
            # рядом, чтобы нормализацию можно было проверить и отменить.
            _backup_copy(CONFIG_FILE)
        save_config(cfg)
    return cfg


def _refresh_read_state() -> dict | None:
    """Повторно читает config.json, чтобы снять latch после неудачного старта.

    Приложение читает конфиг один раз (``App.__init__``), поэтому запрет
    записи, залипший на первом чтении (файл держал антивирус или OneDrive),
    иначе жил бы до перезапуска и молча терял все настройки. ``None`` — файл
    по-прежнему не читается; иначе его содержимое с диска (пустой словарь,
    если файла уже нет — терять тогда нечего).
    """
    global _READ_ERROR, _READ_ERROR_MESSAGE
    if not _READ_ERROR:
        return {}
    last_error = ""
    for attempt in range(2):
        try:
            data = json.loads(CONFIG_FILE.read_text(encoding="utf-8"))
        except FileNotFoundError:
            _READ_ERROR = False
            _READ_ERROR_MESSAGE = ""
            return {}
        except (OSError, ValueError) as exc:
            last_error = f"{type(exc).__name__}: {exc}"
            if attempt == 0:
                time.sleep(0.1)
            continue
        if not isinstance(data, dict):
            last_error = "config.json: ожидался объект JSON"
            break
        _READ_ERROR = False
        _READ_ERROR_MESSAGE = ""
        return data
    _READ_ERROR_MESSAGE = last_error or _READ_ERROR_MESSAGE
    return None


def _keep_untouched(cfg: dict, disk: dict) -> dict:
    """Копия ``cfg``, где ключи, оставшиеся умолчаниями, взяты с диска.

    Сохранение после неудачного первого чтения пишет словарь, собранный из
    ``DEFAULTS``: без этой подстановки подписка, ``zapret_bat`` и
    ``autoconnect``, которых пользователь в этой сессии не касался, были бы
    стёрты умолчаниями.
    """
    merged = dict(cfg)
    for key, value in disk.items():
        if merged.get(key) == DEFAULTS.get(key):
            merged[key] = value
    return merged


def _log_read_error() -> None:
    """Пишет причину отказа в журнал действий (не чаще раза в 10 минут)."""
    global _READ_LOG_AT
    now = time.time()
    if now - _READ_LOG_AT < _READ_LOG_EVERY:
        return
    _READ_LOG_AT = now
    detail = _READ_ERROR_MESSAGE or "файл недоступен"
    try:
        from . import activity  # локальный импорт: activity импортирует config

        activity.log(f"настройки не сохраняются: config.json не читается ({detail})",
                     kind="warn")
    except (ImportError, TypeError, ValueError):
        pass


def save_config(cfg: dict) -> bool:
    global _LAST_WRITE_ERROR
    recovered = False
    if _READ_ERROR:
        disk = _refresh_read_state()
        if disk is None:
            _LAST_WRITE_ERROR = ("config.json не читается — запись отменена: "
                                 + (_READ_ERROR_MESSAGE or "файл недоступен"))
            _log_read_error()
            return False
        # Файл снова читается: сохраняем накопленное, не затирая того, что в
        # этой сессии осталось умолчаниями.
        cfg = _keep_untouched(cfg, disk)
        recovered = True
    written = atomic_write(
        CONFIG_FILE, json.dumps(cfg, ensure_ascii=False, indent=2))
    if written and recovered:
        try:
            from . import activity

            activity.log("config.json снова читается — сохранение возобновлено",
                         kind="info")
        except (ImportError, TypeError, ValueError):
            pass
    return written


def load_state() -> dict:
    try:
        data = json.loads(STATE_FILE.read_text(encoding="utf-8"))
    except OSError:
        return {}
    except ValueError:
        _backup_broken(STATE_FILE)
        return {}
    return data if isinstance(data, dict) else {}


def save_state(state: dict) -> bool:
    return atomic_write(
        STATE_FILE, json.dumps(state, ensure_ascii=False, indent=2))
