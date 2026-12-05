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
import re
import sys
import urllib.error
import urllib.request
from pathlib import Path
from urllib.parse import urlsplit

from . import actions, config, droute, tun, xray

#: Страница проверки: пустой ответ 204 у Google означает «интернет есть».
PROBE_URL = "https://www.gstatic.com/generate_204"
PROBE_OK = (200, 204)
#: Отказ изолированного профиля: единый текст для панели, API и журнала.
ISOLATED_ERROR = "изолированный профиль: системные действия запрещены"
#: Чужой системный прокси: не наш — не трогаем вовсе.
FOREIGN_PROXY_REASON = ("системный прокси настроен другой программой — "
                        "не трогаю")
#: Метка нашего PAC и прокси в реестре.
PROXY_MARKER = "bypass-tray"
#: Локальные адреса, на которых слушает наш прокси.
PROXY_LOCAL_HOSTS = ("127.0.0.1", "localhost", "[::1]")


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


def own_proxy_port(cfg: dict | None = None, port=None) -> int:
    """Порт локального прокси: явный, из конфига или умолчание Xray."""
    if port is not None:
        try:
            return int(port)
        except (TypeError, ValueError):
            pass
    if isinstance(cfg, dict):
        try:
            return int(cfg.get("xray_port") or xray.DEFAULT_PORT)
        except (TypeError, ValueError):
            pass
    try:
        return int(config.load_config().get("xray_port") or xray.DEFAULT_PORT)
    except Exception:  # noqa: BLE001 - битый конфиг не мешает выключению
        return int(xray.DEFAULT_PORT)


def _has_port(text: str, port: int) -> bool:
    """Есть ли в строке именно этот номер порта, а не часть другого числа."""
    return bool(re.search(rf"(?<!\d){int(port)}(?!\d)", text))


#: Локальные хосты без скобок: так их отдаёт ``urlsplit`` для ``[::1]``.
_LOCAL_HOSTS_BARE = frozenset(host.strip("[]").casefold()
                              for host in PROXY_LOCAL_HOSTS)


def _split_proxy_endpoint(entry: str) -> tuple[str, str]:
    """«http=127.0.0.1:10818» → (host, port); без порта второй пустой.

    Хост возвращается целиком и в нижнем регистре: ``[::1]`` сохраняет
    скобки, чтобы совпадать с ``PROXY_LOCAL_HOSTS``.
    """
    value = str(entry or "").strip()
    if "=" in value:
        value = value.split("=", 1)[1].strip()
    if value.startswith("["):
        end = value.find("]")
        if end < 0:
            return value.casefold(), ""
        host = value[:end + 1]
        rest = value[end + 1:]
        port = rest[1:] if rest.startswith(":") else ""
        return host.casefold(), port.strip()
    if ":" not in value:
        return value.casefold(), ""
    host, _sep, port = value.rpartition(":")
    return host.casefold(), port.strip()


def proxy_server_is_ours(server, port: int) -> bool:
    """Наш ли ``ProxyServer``: локальный порт Xray или метка программы.

    Хост сверяется целиком, а не подстрокой: ``127.0.0.1.evil:10818`` и
    ``corp.local/127.0.0.1:10818`` чужие, хотя содержат наш адрес.
    """
    text = str(server or "").strip().lower()
    if not text:
        return False
    if PROXY_MARKER in text:
        return True
    for entry in text.split(";"):
        host, entry_port = _split_proxy_endpoint(entry)
        if host in PROXY_LOCAL_HOSTS and entry_port == str(int(port)):
            return True
    return False


def proxy_pac_is_ours(url, port: int) -> bool:
    """Наш ли PAC: локальный адрес **и** метка или порт Xray.

    Корпоративный PAC с именем вида ``http://pac.local/10818.pac`` чужим и
    остаётся: мало одного числа, нужен локальный хост. Хост берётся из URL
    целиком (``urlsplit``), а не поиском подстроки.
    """
    text = str(url or "").strip().lower()
    if not text:
        return False
    if PROXY_MARKER in text:
        return True
    try:
        parts = urlsplit(text)
    except ValueError:
        return False
    if (parts.hostname or "").casefold() not in _LOCAL_HOSTS_BARE:
        return False
    return _has_port(text, int(port))


def proxy_is_ours(settings: dict | None, port: int | None = None) -> bool:
    """Наши ли текущие настройки прокси — правило владения в одном месте.

    ``settings`` — значения реестра (``ProxyServer``/``AutoConfigURL``).
    Без порта он берётся из конфига (``xray_port``), поэтому деинсталлятор
    и панель судят по одному и тому же правилу.
    """
    settings = settings or {}
    own_port = own_proxy_port(port=port)
    return (proxy_server_is_ours(settings.get("ProxyServer"), own_port)
            or proxy_pac_is_ours(settings.get("AutoConfigURL"), own_port))


def _query_value(key, name: str) -> str:
    import winreg

    try:
        return str(winreg.QueryValueEx(key, name)[0] or "")
    except OSError:
        return ""


def restore_system_proxy(cfg: dict | None = None) -> dict:
    """Возвращает прежние настройки прокси и убирает наш PAC.

    Есть ``proxy_backup.json`` (его пишет ``xray.set_system_proxy`` перед
    первым включением) — возвращаем ProxyEnable/ProxyServer/ProxyOverride
    и удаляем бэкап. Бэкапа нет — трогаем только свои значения: ProxyServer
    с локальным портом Xray или меткой программы, PAC — только если он
    указывает на локальный хост и содержит метку или порт. Чужие настройки
    не меняем вовсе: после отключения обхода они снова нужны пользователю.
    """
    if not sys.platform.startswith("win"):
        return {"ok": False, "message": "только Windows"}
    if config.is_isolated():
        return {"ok": False,
                "message": "изолированный профиль: настройки прокси не меняются"}
    backup = _read_proxy_backup()
    port = own_proxy_port(cfg)
    try:
        import winreg

        with winreg.CreateKeyEx(
                winreg.HKEY_CURRENT_USER, xray._INTERNET_SETTINGS, 0,
                winreg.KEY_SET_VALUE | winreg.KEY_QUERY_VALUE) as key:
            if backup is not None:
                xray._write_proxy_values(key, backup)
            else:
                server = _query_value(key, "ProxyServer")
                pac = _query_value(key, "AutoConfigURL")
                server_ours = proxy_server_is_ours(server, port)
                pac_ours = proxy_pac_is_ours(pac, port)
                if not (server_ours or pac_ours):
                    # Чужой прокси/чужой PAC: это не наша настройка.
                    return {"ok": False, "skipped": True,
                            "reason": FOREIGN_PROXY_REASON,
                            "message": FOREIGN_PROXY_REASON}
                if server_ours:
                    winreg.SetValueEx(key, "ProxyEnable", 0,
                                      winreg.REG_DWORD, 0)
                    try:
                        winreg.DeleteValue(key, "ProxyServer")
                    except OSError:
                        pass
                if pac_ours:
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


def _stop_tun(cfg: dict | None = None) -> dict:
    result = tun.set_enabled(False, restore_proxy=False)
    if cfg is not None:
        # Флаг в конфиге: иначе следующий старт поднимет TUN снова.
        cfg["tun_enabled"] = False
    if result.get("ok"):
        return {"ok": True, "message": "TUN снят"}
    detail = "; ".join(
        str(item) for item in (result.get("failures") or []) if item
    ) or str(result.get("error") or "неизвестная причина")
    return {"ok": False, "message": "TUN не снят: " + detail}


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


def _stop_tgws(cfg: dict | None = None) -> dict:
    if cfg is not None:
        # Ручная фиксация: сторож и авто-логика не поднимут прокси снова.
        cfg["tgws_manual_off"] = True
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


def step_status(item: dict) -> str:
    """Статус шага для UI и API: ``ok``/``error``/``skipped``.

    Пропуск — это не сбой: чужой системный прокси или ручной отказ не
    должны делать итог аварийного выключения провальным.
    """
    if item.get("skipped") or str(item.get("status") or "") == "skipped":
        return "skipped"
    return "ok" if item.get("ok") else "error"


def disable_all(cfg: dict, on_progress=None) -> dict:
    """Гасит все обходы по порядку и проверяет прямой интернет.

    Порядок: proxy → tun → vpn → zapret → droute → tgws. TUN снимается до
    остановки Xray: иначе маршрут 0.0.0.0/0 на секунды ведёт в туннель с
    уже погашенным прокси, и прямой интернет пропадает. Каждый шаг в
    своём try: ошибка попадает строкой в ``results``, остальные шаги
    выполняются. ``results`` возвращается всегда, у каждого пункта
    ``status`` = ok/error/skipped. ``ok`` — ни один шаг не упал и прямой
    интернет не ответил ошибкой (``None`` = проверить не вышло).
    """
    if config.is_isolated():
        # Отказ до первого системного действия: чужая машина не наша.
        return {"ok": False, "error": ISOLATED_ERROR, "results": [],
                "internet_direct": None}
    steps = (
        ("proxy", "Системный прокси", lambda: restore_system_proxy(cfg)),
        ("tun", "TUN", lambda: _stop_tun(cfg)),
        ("vpn", "VPN (Xray)", _stop_vpn),
        ("zapret", "Zapret (WinDivert)", _stop_zapret),
        ("droute", "Droute", lambda: _stop_droute(cfg)),
        ("tgws", "TG-WS-Proxy", lambda: _stop_tgws(cfg)),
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
            "status": step_status(outcome),
            "skipped": bool(outcome.get("skipped")),
            "message": str(outcome.get("message") or outcome.get("reason") or ""),
        }
        results.append(item)
        _notify(on_progress, index, total, item)
    internet = probe_internet()
    ok = (not any(step_status(item) == "error" for item in results)
          and internet is not False)
    return {"ok": ok, "results": results, "internet_direct": internet}
