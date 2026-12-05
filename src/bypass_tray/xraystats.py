"""Настоящие счётчики трафика из самого Xray (StatsService).

На Windows ``psutil.Process.io_counters()`` (GetProcessIoCounters) не считает
байты сокетов — замерено 04.12.2026: при 30 МБ через прокси счётчик процесса
не рос. Поэтому скорость VPN берётся из inbound-статистики ядра: команда
``xray api statsquery`` возвращает JSON с накопительными значениями
(``inbound>>>tag>>>traffic>>>uplink/downlink``), которые Xray обновляет сам.

``query()`` никогда не падает: нет ядра, API закрыт, таймаут или мусор в
ответе — ``None``. Кэш на ``CACHE_TTL`` секунд, чтобы опрос панели раз в
полсекунды не плодил процессы.
"""

from __future__ import annotations

import json
import socket
import subprocess
import time
from pathlib import Path

#: Порт API по умолчанию совпадает с ``config.DEFAULTS["xray_stats_port"]``.
DEFAULT_PORT = 10085

#: Кэш ответа: опрос чаще раза в секунду не нужен.
CACHE_TTL = 1.0

#: Кэш фактического порта из сгенерированного конфига.
PORT_TTL = 5.0

_create_no_window = getattr(subprocess, "CREATE_NO_WINDOW", 0)

_cache: dict[int, tuple[float, dict | None]] = {}
_port_cache: tuple[float, int] | None = None


def _binary() -> Path | None:
    """Путь к xray.exe: свой из конфига либо штатный ``bin``; нет — None."""
    try:
        from .xray import xray_path

        path = xray_path()
        return path if path.is_file() else None
    except Exception:  # noqa: BLE001 - нет ядра/конфига — просто нет статистики
        return None


def stats_port() -> int:
    """Фактический порт API из сгенерированного конфига (там может быть не 10085).

    Порт берётся из inbound с тегом ``api``: ``_start`` умеет сдвигать его,
    если дефолтный занят чужим процессом. Конфиг читается с кэшем
    ``PORT_TTL``; ошибка чтения — ``DEFAULT_PORT``.
    """
    global _port_cache
    now = time.monotonic()
    if _port_cache is not None and now - _port_cache[0] < PORT_TTL:
        return _port_cache[1]
    port = DEFAULT_PORT
    try:
        from . import config

        path = config.config_dir() / "xray-config.json"
        data = json.loads(path.read_text(encoding="utf-8"))
        for item in data.get("inbounds") or []:
            if isinstance(item, dict) and item.get("tag") == "api":
                value = int(item.get("port") or 0)
                if value:
                    port = value
                    break
    except Exception:  # noqa: BLE001 - конфига нет/битый — дефолт
        port = DEFAULT_PORT
    _port_cache = (now, port)
    return port


def parse(text: str | None) -> dict | None:
    """Разбирает JSON-ответ statsquery и суммирует байты по путям.

    Складываются все ``inbound>>>…>>>traffic>>>uplink/downlink`` (кроме
    служебного inbound ``api``, иначе наш же опрос надувал бы цифры) и
    ``user>>>…>>>traffic>>>…``. Нет значения — считаем нулём. Не JSON или
    нет поля ``stat`` — ``None``.
    """
    try:
        data = json.loads((text or "").strip())
    except (TypeError, ValueError):
        return None
    if not isinstance(data, dict):
        return None
    stats = data.get("stat")
    if not isinstance(stats, list):
        return None
    uplink = 0
    downlink = 0
    for item in stats:
        if not isinstance(item, dict):
            continue
        name = str(item.get("name") or "")
        if ">>>traffic>>>" not in name:
            continue
        inbound = name.startswith("inbound>>>")
        user = name.startswith("user>>>")
        if not (inbound or user):
            continue
        if inbound and ">>>api>>>" in name:
            continue
        try:
            value = int(item.get("value") or 0)
        except (TypeError, ValueError):
            value = 0
        if name.endswith(">>>uplink"):
            uplink += value
        elif name.endswith(">>>downlink"):
            downlink += value
    return {"uplink": uplink, "downlink": downlink}


def _api_open(port: int, timeout: float = 0.2) -> bool:
    """Слушает ли API на loopback: без этого не плодим процесс ради ошибки."""
    try:
        with socket.create_connection(("127.0.0.1", int(port)), timeout=timeout):
            return True
    except OSError:
        return False


def _run(port: int, timeout: float) -> dict | None:
    exe = _binary()
    if exe is None or not _api_open(port):
        return None
    command = [
        str(exe), "api", "statsquery",
        f"--server=127.0.0.1:{int(port)}",
        "-pattern", "",
    ]
    try:
        completed = subprocess.run(
            command, capture_output=True, text=True, timeout=timeout,
            cwd=str(exe.parent), encoding="utf-8", errors="replace",
            creationflags=_create_no_window,
        )
    except (OSError, subprocess.SubprocessError):
        return None
    if completed.returncode != 0:
        return None
    return parse(completed.stdout)


def query(port: int | None = None, timeout: float = 1.5) -> dict | None:
    """Накопительные байты VPN ``{"uplink", "downlink"}`` или ``None``.

    Любая ошибка (нет бинарника, API не слушает, таймаут, не JSON) — ``None``,
    исключения наружу не выходят. Ответ кэшируется на ``CACHE_TTL``.
    """
    if port is None:
        port = stats_port()
    try:
        port = int(port)
    except (TypeError, ValueError):
        return None
    now = time.monotonic()
    cached = _cache.get(port)
    if cached is not None and now - cached[0] < CACHE_TTL:
        return None if cached[1] is None else dict(cached[1])
    result = _run(port, timeout)
    _cache[port] = (now, result)
    return None if result is None else dict(result)


def reset_cache() -> None:
    """Сброс кэшей — для тестов и сразу после перезапуска ядра."""
    global _port_cache
    _cache.clear()
    _port_cache = None
