"""Готовая настройка Telegram: что ввести в клиенте для каждого маршрута.

Трей не открывает Telegram, а показывает пользователю точные значения:
для режима ``xray`` — локальный SOCKS5 без авторизации, для ``tgws`` —
ссылку ``tg://proxy`` с секретом MTProto. Секрет читается из конфига
tg-ws-proxy (``config.json``) или, если там пусто, из его журнала
``proxy.log``; в журнал действий приложения он не попадает.
"""

from __future__ import annotations

import json
import os
import re
from pathlib import Path
from urllib.parse import urlencode

from . import config
from .status import port_open

#: Локальный адрес Xray inbound ``mixed``: он слушает только петлю.
XRAY_HOST = "127.0.0.1"
#: Порт MTProto-моста, если ни конфиг, ни cfg его не задали.
TGWS_PORT = 1443

#: hex-секрет MTProto: 32 символа, у fake-TLS — с префиксом ``dd``.
_SECRET_RE = re.compile(r"^(?:dd)?[0-9a-f]{32}$")
#: Секрет fake-TLS в ссылке, которую tg-ws-proxy печатает в proxy.log.
_LOG_SECRET_RE = re.compile(
    r"tg://proxy\?[^\s\"']*secret=(dd[0-9a-f]{32})", re.I)


def _port(value, fallback: int) -> int:
    try:
        number = int(value)
    except (TypeError, ValueError):
        return fallback
    return number if 1 <= number <= 65535 else fallback


def _xray_port(cfg: dict) -> int:
    return _port((cfg or {}).get("xray_port"), 10818)


def normalise_secret(value) -> str | None:
    """Секрет в виде, который ждёт Telegram: fake-TLS ``dd`` + 32 hex.

    Голые 32 hex из ``config.json`` получают префикс ``dd``; уже готовый
    секрет (34 символа) возвращается как есть. Всё остальное — ``None``:
    подставлять в ссылку нераспознанное значение хуже, чем не дать ссылку.
    """
    text = str(value or "").strip().lower()
    if not _SECRET_RE.fullmatch(text):
        return None
    return text if len(text) == 34 else f"dd{text}"


def _tgws_dirs(cfg: dict) -> list[Path]:
    """Где искать файлы tg-ws-proxy: папка exe, затем ``%APPDATA%``."""
    dirs: list[Path] = []
    exe = str((cfg or {}).get("tgws_exe") or "").strip()
    if exe:
        dirs.append(Path(exe).parent)
    appdata = os.environ.get("APPDATA")
    if appdata:
        root = Path(appdata)
        dirs.extend([root / "TgWsProxy", root / "tg-ws-proxy"])
    unique: list[Path] = []
    for directory in dirs:
        if directory not in unique:
            unique.append(directory)
    return unique


def _read_json(path: Path) -> dict:
    try:
        data = json.loads(path.read_text(encoding="utf-8", errors="replace"))
    except (OSError, ValueError):
        return {}
    return data if isinstance(data, dict) else {}


def _secret_from_log(directory: Path) -> str | None:
    """Последний секрет из ``proxy.log``: exe печатает там готовую ссылку."""
    try:
        text = (directory / "proxy.log").read_text(
            encoding="utf-8", errors="replace")
    except OSError:
        return None
    matches = _LOG_SECRET_RE.findall(text)
    return matches[-1].lower() if matches else None


def _listen_host(value) -> str:
    host = str(value or "").strip()
    # 0.0.0.0 и :: — адрес прослушивания, а не адрес для подключения.
    return XRAY_HOST if host in ("", "0.0.0.0", "::", "[::]") else host


def xray_proxy(cfg: dict) -> dict:
    """Inbound ``mixed`` Xray: локальный SOCKS5/HTTP без логина и пароля."""
    port = _xray_port(cfg)
    return {
        "host": XRAY_HOST,
        "port": port,
        "username": None,
        "password": None,
        "running": port_open(port),
    }


def tgws_proxy(cfg: dict) -> dict:
    """MTProto-мост: адрес, секрет и готовая ссылка ``tg://proxy``."""
    cfg = cfg or {}
    port = _port(cfg.get("tgws_port"), TGWS_PORT)
    host = XRAY_HOST
    secret: str | None = None
    for directory in _tgws_dirs(cfg):
        data = _read_json(directory / "config.json")
        if not data:
            continue
        host = _listen_host(data.get("host")) if data.get("host") else host
        port = _port(data.get("port"), port)
        secret = normalise_secret(data.get("secret"))
        if secret:
            break
    if secret is None:
        for directory in _tgws_dirs(cfg):
            secret = _secret_from_log(directory)
            if secret:
                break
    link = None
    if secret:
        # urlencode: секрет и адрес попадают в ссылку без ручной склейки,
        # а ключи идут в порядке, который понимает Telegram.
        query = urlencode({"server": host, "port": port, "secret": secret})
        link = f"tg://proxy?{query}"
    return {
        "host": host,
        "port": port,
        "secret": secret,
        "link": link,
        "running": port_open(port),
    }


def _instructions(mode: str, xray: dict, tgws: dict) -> list[str]:
    """Нумерованные шаги для выбранного режима — их показывает карточка."""
    if mode == "tgws":
        return [
            f"Запустите мост tg-ws-proxy: он слушает порт {tgws['port']}.",
            "Нажмите «Открыть» на ссылке ниже — Telegram покажет окно "
            "MTProto-прокси.",
            "Подтвердите подключение.",
            "Если секрет нужен вручную — скопируйте его кнопкой и вставьте "
            "в поле «Секрет».",
        ]
    return [
        "Откройте Telegram → Настройки → Продвинутые настройки → "
        "Тип соединения.",
        "Включите «Прокси» и выберите тип SOCKS5.",
        f"Сервер {xray['host']}, порт {xray['port']}.",
        "Логин и пароль оставьте пустыми: Xray работает без авторизации.",
        "Сохраните — трафик Telegram пойдёт через локальный Xray.",
    ]


def current(cfg: dict) -> dict:
    """Полная картина Telegram: оба маршрута, активный и подсказки.

    ``active`` повторяет ``mode``: карточка отмечает выбранный маршрут.
    Секрет живёт только в ``tgws``; в журнал и снимок он не пишется.
    """
    cfg = cfg or {}
    mode = config.normalise_telegram_mode(cfg.get("telegram_mode"))
    xray = xray_proxy(cfg)
    tgws = tgws_proxy(cfg)
    notes: list[str] = []
    if mode == "xray" and not xray["running"]:
        notes.append("сначала подключите VPN: локальный SOCKS5 "
                     f"{xray['host']}:{xray['port']} не слушает")
    if mode == "tgws":
        if not tgws["running"]:
            notes.append(f"мост не запущен: порт {tgws['port']} закрыт — "
                         "включите tg-ws-proxy")
        if not tgws["secret"]:
            notes.append("секрет MTProto не найден: config.json и proxy.log "
                         "tg-ws-proxy пусты")
    return {
        "mode": mode,
        "xray": xray,
        "tgws": tgws,
        "active": mode,
        "notes": notes,
        "instructions": _instructions(mode, xray, tgws),
    }
