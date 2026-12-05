"""Кэш узлов подписки для экрана VPN.

В кэше только имя, протокол, адрес и порт: ни ссылки, ни URL подписки.
Ссылка содержит персональный ключ, а URL — токен, поэтому в файл и снимок
экрана они не попадают. Запись best-effort: сбой кэша не должен ронять
подключение или обновление списка.
"""

from __future__ import annotations

import json
import time

from . import activity, config

#: Имя файла в каталоге данных приложения.
FILENAME = "xray-subscription.json"

#: Состояния, которые понимает экран VPN.
STATES = ("saved", "loading", "failed", "empty")


def path():
    """Путь кэша в текущем каталоге данных (тесты подменяют каталог)."""
    return config.config_dir() / FILENAME


def _entry(name: str, protocol: str, host: str, port) -> dict:
    try:
        number = int(port) if port is not None else None
    except (TypeError, ValueError):
        number = None
    return {"name": name, "protocol": protocol, "host": host, "port": number}


def _empty(state: str = "empty", at: float = 0.0, error: str = "",
           servers: list[dict] | None = None) -> dict:
    return {
        "state": state if state in STATES else "empty",
        "at": float(at or 0.0),
        "error": str(error or ""),
        "servers": list(servers or []),
    }


def _write(state: str, servers: list[dict], error: str = "",
           at: float | None = None) -> dict:
    data = _empty(state, time.time() if at is None else at, error, servers)
    try:
        config.atomic_write(path(), json.dumps(
            data, ensure_ascii=False, indent=2))
    except Exception as exc:  # noqa: BLE001 - кэш не должен ломать VPN
        activity.log(f"кэш подписки не записан: {type(exc).__name__}", kind="warn")
    return data


def load() -> dict:
    """Прочитать кэш; битый или отсутствующий файл — пустое состояние."""
    try:
        data = json.loads(path().read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return _empty()
    if not isinstance(data, dict):
        return _empty()
    servers: list[dict] = []
    for item in data.get("servers") or []:
        if not isinstance(item, dict):
            continue
        servers.append(_entry(
            str(item.get("name") or ""),
            str(item.get("protocol") or ""),
            str(item.get("host") or ""),
            item.get("port"),
        ))
    state = str(data.get("state") or "")
    if state not in STATES:
        state = "saved" if servers else "empty"
    try:
        at = float(data.get("at") or 0.0)
    except (TypeError, ValueError):
        at = 0.0
    return _empty(state, at, str(data.get("error") or ""), servers)


def nodes() -> list[dict]:
    """Только узлы подписки — без состояния и служебных полей."""
    return load()["servers"]


def save_links(links) -> dict:
    """Разобрать скачанные ссылки и сохранить кэш узлов.

    Ссылки разбираются ``xray.parse_link``; битые пропускаются. Если не
    разобрался ни один — состояние ``empty``, прежние узлы заменяются пустым
    списком: подписка действительно пуста, а не сломалась сеть.
    """
    from . import xray

    servers: list[dict] = []
    for link in links or []:
        try:
            parsed = xray.parse_link(link)
        except (ValueError, KeyError, TypeError):
            continue
        servers.append(_entry(
            str(parsed.get("name") or ""),
            str(link).split("://", 1)[0].strip().lower(),
            str(parsed.get("host") or ""),
            parsed.get("port"),
        ))
    return _write("saved" if servers else "empty", servers)


def save_failed(error: str) -> dict:
    """Отметить неудачную загрузку, сохранив прежние узлы как последние известные."""
    previous = load()
    return _write("failed", previous["servers"], str(error or "ошибка загрузки"))


def summary(loading: bool = False) -> dict:
    """Состояние для экрана: без узлов и без URL подписки."""
    data = load()
    state = "loading" if loading else data["state"]
    return {
        "state": state,
        "at": data["at"],
        "error": "" if loading else data["error"],
        "count": len(data["servers"]),
    }


def clear() -> None:
    """Убрать кэш: после очистки списка старые узлы не должны показываться."""
    try:
        path().unlink(missing_ok=True)
    except OSError:
        pass
