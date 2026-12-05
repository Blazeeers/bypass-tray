"""Аварийный выключатель: снять все обходы и вернуть прямой интернет.

Порядок продуман: сначала возвращается системный прокси (пока бэкап ещё
лежит на диске), затем гасятся VPN (Xray), TUN, zapret, Droute и
tg-ws-proxy. Каждый шаг изолирован: падение одного попадает строкой в
отчёт, остальные выполняются. В конце — проба прямого интернета без
прокси.

Модуль ничего не делает при импорте и не трогает сеть сам по себе:
вызывающий получает список шагов и решает, что делать с результатом.
"""

from __future__ import annotations

import json
import sys
import urllib.error
import urllib.request
from pathlib import Path

from . import actions, config, droute, tun, xray

#: Страница проверки: пустой ответ 204 у Google означает «интернет есть».
PROBE_URL = "https://www.gstatic.com/generate_204"
PROBE_OK = (200, 204)


# ---- системный прокси ------------------------------------------------------


def _read_proxy_backup() -> dict | None:
    """Бэкап прежних настроек прокси; ``None`` — файла нет или он битый."""
    try:
        path = xray.proxy_backup_path()
    except Exception:  # noqa: BLE001 - бэкап не критичен для выключения
        return None
    try:
        data = json.loads(Path(path).read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return None
    return data if isinstance(data, dict) else None


def _drop_proxy_backup() -> None:
    try:
        path = xray.proxy_backup_path()
    except Exception:  # noqa: BLE001
        return
    try:
        Path(path).unlink(missing_ok=True)
    except OSError:
        pass


def _refresh_wininet() -> None:
    """Сообщает Windows об изменении прокси (если модуль Xray это умеет)."""
    refresh = getattr(xray, "_refresh_wininet", None)
    if refresh is not None:
        refresh()


def _is_own_pac(url: str) -> bool:
    """Наш PAC — локальный: его раздаёт сам клиент с 127.0.0.1/localhost.

    Чужой PAC (корпоративный прокси-сервер) не трогаем: после отключения
    обхода он снова нужен пользователю.
    """
    text = str(url or "").strip().lower()
    if not text:
        return False
    return any(marker in text for marker in
               ("127.0.0.1", "localhost", "[::1]", "bypass-tray"))


def _query_value(key, name: str) -> str:
    import winreg

    try:
        return str(winreg.QueryValueEx(key, name)[0] or "")
    except OSError:
        return ""


def restore_system_proxy() -> dict:
    """Возвращает прежние настройки прокси и убирает наш PAC.

    Есть ``proxy_backup.json`` (его пишет ``xray.set_system_proxy`` перед
    первым включением) — возвращаем ProxyEnable/ProxyServer/ProxyOverride
    и удаляем бэкап. Бэкапа нет — выключаем прокси и убираем ProxyServer.
    ``AutoConfigURL`` снимаем только если он наш (локальный), чужой PAC
    остаётся.
    """
    if not sys.platform.startswith("win"):
        return {"ok": False, "message": "только Windows"}
    if config.is_isolated():
        return {"ok": False,
                "message": "изолированный профиль: настройки прокси не меняются"}
    backup = _read_proxy_backup()
    try:
        import winreg

        with winreg.CreateKeyEx(
                winreg.HKEY_CURRENT_USER, xray._INTERNET_SETTINGS, 0,
                winreg.KEY_SET_VALUE | winreg.KEY_QUERY_VALUE) as key:
            if backup is not None:
                xray._write_proxy_values(key, backup)
            else:
                winreg.SetValueEx(key, "ProxyEnable", 0, winreg.REG_DWORD, 0)
                try:
                    winreg.DeleteValue(key, "ProxyServer")
                except OSError:
                    pass
                pac = _query_value(key, "AutoConfigURL")
                if pac and _is_own_pac(pac):
                    try:
                        winreg.DeleteValue(key, "AutoConfigURL")
                    except OSError:
                        pass
    except OSError as exc:
        return {"ok": False, "message": f"реестр прокси: {exc}"}
    if backup is not None:
        _drop_proxy_backup()
    _refresh_wininet()
    if backup is not None:
        return {"ok": True, "message": "настройки прокси возвращены из бэкапа"}
    return {"ok": True, "message": "системный прокси выключен"}


# ---- гашение обходов -------------------------------------------------------


def _stop_vpn() -> dict:
    result = xray.stop(restore_proxy=False)
    return {"ok": bool(result.get("ok", True)),
            "message": "Xray остановлен"}


def _stop_tun() -> dict:
    result = tun.set_enabled(False, restore_proxy=False)
    return {"ok": bool(result.get("ok", True)),
            "message": "TUN снят"}


def _stop_zapret() -> dict:
    state = actions.control_service("stop")
    ok = str(state or "") in ("stopped", "absent")
    return {"ok": ok, "message": f"служба zapret: {state or 'неизвестно'}"}


def _stop_droute(cfg: dict) -> dict:
    """Гасит Droute без сети: процесс, настройки реестра, флаг в памяти.

    Файл конфига не пишется — сохранение оставляем вызывающему.
    """
    cfg["droute_enabled"] = False
    killed = {"killed": 0, "denied": 0}
    if actions._pids("droute"):
        killed = actions.kill_process("droute")
    restored: dict = {}
    backup = None
    try:
        backup = config.load_state().get("droute_game_backup") or None
    except Exception:  # noqa: BLE001 - состояние может быть битым
        backup = None
    restore = getattr(droute, "restore_settings", None)
    if restore is not None:
        restored = restore(backup)
    denied = int(killed.get("denied") or 0)
    ok = denied == 0 and bool(restored.get("ok", True))
    text = f"процессов остановлено: {int(killed.get('killed') or 0)}"
    if denied:
        text += f", отказов: {denied}"
    return {"ok": ok, "message": text}


def _stop_tgws() -> dict:
    result = actions.stop_tgws()
    killed = int(result.get("killed") or 0)
    denied = int(result.get("denied") or 0)
    text = f"процессов остановлено: {killed}"
    if denied:
        text += f", отказов: {denied}"
    return {"ok": denied == 0, "message": text}


# ---- проверка связи --------------------------------------------------------


def probe_internet(timeout: float = 5.0) -> bool | None:
    """Прямой (без прокси) запрос к gstatic: True/False/None.

    ``True`` — ответ 200/204, ``False`` — сервер ответил ошибкой HTTP,
    ``None`` — сеть/таймаут/DNS недоступны (не доказывает отсутствие
    интернета, поэтому и не считается провалом).
    """
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    try:
        with opener.open(PROBE_URL, timeout=timeout) as response:
            code = int(response.getcode() or 0)
    except urllib.error.HTTPError:
        return False
    except Exception:  # noqa: BLE001 - нет сети — это None, а не False
        return None
    return code in PROBE_OK


# ---- аварийное выключение --------------------------------------------------


def _notify(callback, done: int, total: int, item: dict) -> None:
    """Отдаёт прогресс, не позволяя обработчику сорвать выключение."""
    if callback is None:
        return
    try:
        callback(done, total, item)
    except Exception:  # noqa: BLE001
        pass


def disable_all(cfg: dict, on_progress=None) -> dict:
    """Гасит все обходы по порядку и проверяет прямой интернет.

    Порядок: proxy → vpn → tun → zapret → droute → tgws. Каждый шаг в
    своём try: ошибка попадает строкой в ``results``, остальные шаги
    выполняются. ``ok`` — все шаги удались И ``internet_direct`` не False
    (``None`` = проверить не вышло, это не провал).
    """
    steps = (
        ("proxy", "Системный прокси", restore_system_proxy),
        ("vpn", "VPN (Xray)", _stop_vpn),
        ("tun", "TUN", _stop_tun),
        ("zapret", "Zapret (WinDivert)", _stop_zapret),
        ("droute", "Droute", lambda: _stop_droute(cfg)),
        ("tgws", "TG-WS-Proxy", _stop_tgws),
    )
    results: list[dict] = []
    total = len(steps)
    for index, (step_id, title, run) in enumerate(steps, start=1):
        try:
            outcome = run() or {}
        except Exception as exc:  # noqa: BLE001 - один шаг не роняет остальные
            outcome = {"ok": False,
                       "message": f"{type(exc).__name__}: {exc}"}
        item = {
            "id": step_id,
            "title": title,
            "ok": bool(outcome.get("ok")),
            "message": str(outcome.get("message") or ""),
        }
        results.append(item)
        _notify(on_progress, index, total, item)
    internet = probe_internet()
    ok = all(item["ok"] for item in results) and internet is not False
    return {"ok": ok, "results": results, "internet_direct": internet}
