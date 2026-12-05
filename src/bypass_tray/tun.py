"""Полный туннель (TUN): tun2socks + wintun.

Схема: адаптер ``bypass-tray`` → tun2socks → SOCKS5 локального Xray
(``127.0.0.1:<xray_port>``) → сервер. Сплит маршрутизации остаётся в Xray,
поэтому через туннель идёт ровно то, что Xray решил вести через прокси.

Порядок команд и адреса взяты из официальной инструкции tun2socks для
Windows (wiki «Examples», v2.7.0), дословно:

* ``tun2socks --device wintun --proxy socks5://host:port --interface "WIFI"``
  (в нашей сборке драйвер называется ``tun``: ``--device tun://bypass-tray``);
* ``netsh interface ipv4 set address name="wintun" source=static
  addr=192.168.123.1 mask=255.255.255.0``;
* ``netsh interface ipv4 set dnsservers name="wintun" static address=8.8.8.8
  register=none validate=no``;
* ``netsh interface ipv4 add route 0.0.0.0/0 "wintun" 192.168.123.1 metric=1``.

Всё, что меняет живую систему (процесс, netsh, реестр), вынесено в тонкие
функции: юнит-тесты подменяют их и ничего не трогают.
"""

from __future__ import annotations

import json
import socket
import subprocess
import time
from pathlib import Path

from . import actions, activity, config, xray
from .status import is_admin

try:
    import psutil
except ImportError:  # pragma: no cover - psutil есть в зависимостях
    psutil = None

#: Имя адаптера и драйвер tun2socks (``-device tun://bypass-tray``).
ADAPTER_NAME = "bypass-tray"
DEVICE_URI = f"tun://{ADAPTER_NAME}"

#: Адрес TUN-адаптера — как в примере инструкции для Windows.
TUN_ADDRESS = "192.168.123.1"
TUN_MASK = "255.255.255.0"

#: Сколько ждать появления адаптера после старта tun2socks.
ADAPTER_WAIT = 10.0
#: Сколько ждать остановки процесса при снятии туннеля.
STOP_WAIT = 5.0

#: Что записываем в состояние и добавляем в маршруты.
DEFAULT_METRIC = 1


# ---- расположение файлов ---------------------------------------------------


def state_path() -> Path:
    return config.config_dir() / "tun-state.json"


def log_path() -> Path:
    return config.config_dir() / "tun2socks.log"


def _engine_files(cfg: dict | None = None) -> tuple[Path, Path]:
    """Пути к tun2socks.exe и wintun.dll; FileNotFoundError — чего нет.

    ``tun_engine`` — либо имя компонента («tun2socks», путь по умолчанию),
    либо полный путь к своему exe. wintun.dll ищется рядом с exe.
    """
    value = str((cfg or {}).get("tun_engine") or "").strip()
    if value and value.lower() != "tun2socks":
        exe = Path(value)
    else:
        exe = xray.bin_dir() / "tun2socks.exe"
    dll = exe.parent / "wintun.dll"
    if not exe.is_file():
        raise FileNotFoundError(f"не найден tun2socks.exe: {exe}")
    if not dll.is_file():
        raise FileNotFoundError(f"не найден wintun.dll: {dll}")
    return exe, dll


# ---- состояние -------------------------------------------------------------


def _load_state() -> dict:
    try:
        data = json.loads(state_path().read_text(encoding="utf-8"))
    except OSError:
        return {}
    except ValueError:
        return {}
    return data if isinstance(data, dict) else {}


def _save_state(state: dict) -> None:
    config.atomic_write(
        state_path(), json.dumps(state, ensure_ascii=False, indent=2))


def _drop_state() -> None:
    try:
        state_path().unlink(missing_ok=True)
    except OSError:
        pass


def status() -> dict:
    """Состояние туннеля для панели и надзирателя.

    ``enabled`` — есть запись состояния, ``running`` — процесс tun2socks
    действительно жив. Расхождение (enabled, но not running) — повод для
    ``watchdog`` снять маршруты и вернуть DNS.
    """
    state = _load_state()
    pid = 0
    try:
        pid = int(state.get("pid") or 0)
    except (TypeError, ValueError):
        pid = 0
    enabled = bool(state.get("enabled"))
    running = enabled and _process_alive(pid)
    return {
        "enabled": enabled,
        "running": running,
        "pid": pid or None,
        "adapter": str(state.get("adapter") or (ADAPTER_NAME if enabled else "")),
        "address": str(state.get("address") or ""),
        "routes": list(state.get("routes") or []),
        "admin": is_admin(),
    }


def adapter_present() -> bool:
    """Есть ли сейчас адаптер TUN (проверка живой системы, подменяемая)."""
    return _adapter_exists(ADAPTER_NAME)


def has_default_route() -> bool:
    """Есть ли маршрут 0.0.0.0/0 через TUN-адаптер (живая проверка)."""
    code, out = _powershell(
        f"Get-NetRoute -InterfaceAlias '{ADAPTER_NAME}' "
        "-DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue | "
        "Measure-Object | Select-Object -ExpandProperty Count")
    return code == 0 and out.strip().isdigit() and int(out.strip()) > 0


# ---- тонкие обёртки над системой ------------------------------------------


def _run(args: list[str], timeout: int = 15) -> tuple[int, str]:
    """Запуск консольной команды без окна; ``(код, вывод)``.

    Вывод декодируется как у ``actions``: netsh/powershell печатают в
    OEM-кодировке консоли (cp866 на русской Windows).
    """
    try:
        completed = subprocess.run(
            args, capture_output=True, timeout=timeout, close_fds=True,
            creationflags=actions.CREATE_NO_WINDOW)
    except (OSError, subprocess.SubprocessError) as exc:
        return 1, f"{type(exc).__name__}: {exc}"
    return int(completed.returncode), actions._decode(completed.stdout)


def _powershell(script: str, timeout: int = 15) -> tuple[int, str]:
    return _run(["powershell.exe", "-NoProfile", "-NonInteractive",
                 "-Command", script], timeout=timeout)


def _physical_gateway() -> dict:
    """Шлюз по умолчанию: ``{gateway, interface_alias, interface_index}``.

    ``Get-NetRoute`` перечисляет все маршруты 0.0.0.0/0 по возрастанию
    метрики; берём первый с настоящим IPv4-шлюзом (не 0.0.0.0) и не наш
    TUN-адаптер. Пустой словарь — шлюз не найден.
    """
    script = (
        "Get-NetRoute -DestinationPrefix '0.0.0.0/0' "
        "-ErrorAction SilentlyContinue | Sort-Object RouteMetric | "
        "ForEach-Object { $_.NextHop + '|' + $_.InterfaceAlias + '|' + "
        "$_.InterfaceIndex }")
    code, out = _powershell(script)
    if code != 0:
        return {}
    for line in out.splitlines():
        parts = [part.strip() for part in line.split("|")]
        if len(parts) != 3:
            continue
        gateway, alias, index = parts
        if not _is_ipv4(gateway) or gateway == "0.0.0.0":
            continue
        if alias.lower() == ADAPTER_NAME.lower():
            continue
        try:
            number = int(index)
        except ValueError:
            number = 0
        return {"gateway": gateway, "interface_alias": alias,
                "interface_index": number}
    return {}


def _is_ipv4(value: str) -> bool:
    parts = str(value or "").split(".")
    if len(parts) != 4:
        return False
    for part in parts:
        if not part.isdigit() or not 0 <= int(part) <= 255:
            return False
    return True


def _adapter_exists(alias: str) -> bool:
    code, out = _powershell(
        f"(Get-NetAdapter -Name '{alias}' -ErrorAction SilentlyContinue | "
        "Measure-Object).Count")
    return code == 0 and out.strip() == "1"


def _wait_adapter(alias: str, timeout: float = ADAPTER_WAIT) -> bool:
    deadline = time.time() + max(0.0, timeout)
    while time.time() < deadline:
        if _adapter_exists(alias):
            return True
        time.sleep(0.4)
    return _adapter_exists(alias)


def _set_address(alias: str, address: str, mask: str) -> None:
    """Адрес TUN-адаптера — команда из инструкции (name= обязательно)."""
    code, out = _run(["netsh", "interface", "ipv4", "set", "address",
                      f"name={alias}", "source=static",
                      f"addr={address}", f"mask={mask}"])
    if code != 0:
        raise RuntimeError(f"не задать адрес {alias}: {out.strip()}")


def _disable_netbios(alias: str) -> None:
    """Best-effort: выключает NetBIOS на TUN-адаптере (меньше UDP-мусора).

    Ключ NetBT есть не у каждого адаптера; любая ошибка здесь не должна
    валить включение туннеля.
    """
    script = (
        "$a=Get-NetAdapter -Name '" + alias + "' -ErrorAction SilentlyContinue;"
        "if($a){$g=$a.InterfaceGuid.Trim('{}');"
        "$k='HKLM:\\SYSTEM\\CurrentControlSet\\Services\\NetBT\\Parameters"
        "\\Interfaces\\Tcpip_'+$g;"
        "if(Test-Path $k){New-ItemProperty -Path $k -Name NetbiosOptions "
        "-Value 2 -PropertyType DWord -Force | Out-Null}}"
    )
    try:
        _powershell(script, timeout=10)
    except Exception:  # noqa: BLE001
        pass


def _add_route(cidr: str, alias: str, gateway: str,
               metric: int = DEFAULT_METRIC) -> None:
    code, out = _run(["netsh", "interface", "ipv4", "add", "route", cidr,
                      alias, gateway, f"metric={metric}"])
    if code != 0:
        raise RuntimeError(f"не добавить маршрут {cidr}: {out.strip()}")


def _del_route(cidr: str, alias: str, gateway: str) -> None:
    _run(["netsh", "interface", "ipv4", "delete", "route", cidr,
          alias, gateway])


def _set_dns(alias: str, server: str) -> None:
    """DNS адаптера — команда из инструкции (register/validate как там)."""
    code, out = _run(["netsh", "interface", "ipv4", "set", "dnsservers",
                      f"name={alias}", "static", f"address={server}",
                      "register=none", "validate=no"])
    if code != 0:
        raise RuntimeError(f"не задать DNS {alias}: {out.strip()}")


def _show_dns(alias: str) -> list[str]:
    """Текущие IPv4-DNS адаптера; пусто — их нет или адаптера нет."""
    code, out = _powershell(
        f"(Get-DnsClientServerAddress -InterfaceAlias '{alias}' "
        "-AddressFamily IPv4 -ErrorAction SilentlyContinue).ServerAddresses")
    if code != 0:
        return []
    return [item.strip() for item in out.splitlines() if item.strip()]


def _restore_dns(alias: str, servers: list[str]) -> None:
    """Возвращает DNS адаптера: список или DHCP, если серверов не было."""
    if servers:
        first, rest = servers[0], servers[1:]
        _run(["netsh", "interface", "ipv4", "set", "dnsservers",
              f"name={alias}", "static", f"address={first}",
              "register=none", "validate=no"])
        for index, server in enumerate(rest, start=2):
            _run(["netsh", "interface", "ipv4", "add", "dnsservers",
                  f"name={alias}", f"address={server}", f"index={index}"])
        return
    _run(["netsh", "interface", "ipv4", "set", "dnsservers",
          f"name={alias}", "source=dhcp"])


def _delete_adapter(alias: str) -> None:
    """Убирает оставшийся адаптер (wintun переживает смерть процесса)."""
    _powershell(
        f"Get-NetAdapter -Name '{alias}' -ErrorAction SilentlyContinue | "
        "Remove-NetAdapter -Confirm:$false")


def _proxy_snapshot() -> dict:
    """Что было с системным прокси до включения TUN."""
    try:
        return {"enabled": bool(xray.system_proxy_enabled()),
                "server": str(xray.system_proxy_server() or "")}
    except Exception:  # noqa: BLE001
        return {}


def _restore_proxy(snapshot: dict) -> None:
    """Возвращает системный прокси, если он был включён до TUN."""
    if not snapshot or not snapshot.get("enabled"):
        return
    try:
        if xray.system_proxy_enabled():
            return
        port = xray.DEFAULT_PORT
        server = str(snapshot.get("server") or "")
        if ":" in server:
            tail = server.rsplit(":", 1)[1].strip()
            if tail.isdigit():
                port = int(tail)
        xray.set_system_proxy(True, port)
    except Exception as exc:  # noqa: BLE001
        activity.log(f"TUN: системный прокси не восстановлен: {exc}",
                     kind="warn")


def _resolve_server_ips(host: str) -> list[str]:
    """IPv4 адреса VPN-сервера: системный DNS → dns.hosts Xray → nslookup.

    Без надёжного IP сервера анти-петля не встанет, и выход Xray к серверу
    снова уйдёт в TUN — туннель замкнётся.
    """
    ips: list[str] = []
    try:
        for item in socket.getaddrinfo(host, None, socket.AF_INET):
            ip = str(item[4][0])
            if _is_ipv4(ip) and ip not in ips:
                ips.append(ip)
    except OSError:
        pass
    if ips:
        return ips
    # fallback 1: bootstrap-IP из dns.hosts сгенерированного конфига Xray.
    try:
        import json
        path = config.config_dir() / "xray-config.json"
        with open(path, "r", encoding="utf-8") as fh:
            data = json.load(fh)
        hosts = ((data.get("dns") or {}).get("hosts") or {})
        val = hosts.get(host)
        for item in (val if isinstance(val, list) else [val]):
            ip = str(item or "")
            if _is_ipv4(ip) and ip not in ips:
                ips.append(ip)
    except Exception:  # noqa: BLE001
        pass
    if ips:
        return ips
    # fallback 2: nslookup через публичный DNS.
    try:
        import re
        out = subprocess.run(["nslookup", host, "8.8.8.8"],
                             capture_output=True, text=True, timeout=15).stdout
        for ip in re.findall(r"\b(?:\d{1,3}\.){3}\d{1,3}\b", out):
            if _is_ipv4(ip) and ip not in ips:
                ips.append(ip)
    except Exception:  # noqa: BLE001
        pass
    return ips


def _anti_loop_routes(cfg: dict) -> list[str]:
    """Подсети, которым нельзя идти в TUN: адрес сервера и обходы.

    Иначе Xray, подключаясь к серверу, сам уйдёт в туннель и получится
    петля. Адрес сервера берётся из сохранённого состояния Xray; домен
    резолвится до старта TUN (системный DNS ещё прямой).
    """
    targets: list[str] = []
    host = ""
    try:
        host = str((xray.saved_server() or {}).get("host") or "").strip()
    except Exception:  # noqa: BLE001
        host = ""
    if host:
        if _is_ipv4(host):
            targets.append(f"{host}/32")
        else:
            ips = _resolve_server_ips(host)
            for ip in ips[:4]:
                cidr = f"{ip}/32"
                if cidr not in targets:
                    targets.append(cidr)
    for raw in cfg.get("tun_bypass_subnets") or []:
        text = str(raw or "").strip()
        if not text:
            continue
        if "/" not in text and _is_ipv4(text):
            text = f"{text}/32"
        if text not in targets:
            targets.append(text)
    return targets


def refresh_anti_loop(server: dict | None = None,
                      cfg: dict | None = None) -> dict:
    """Пересчитывает /32-антипетлю под новый сервер при живом TUN.

    Старые анти-маршруты (физический интерфейс, /32) снимаются, добавляются
    /32 для IP нового сервера и сохранённых обходов. Без этого Xray после
    смены сервера пошёл бы к нему через собственный туннель — петля.
    """
    state = _load_state()
    if not state.get("enabled"):
        return {"ok": True, "already": True, "ips": []}
    cfg = cfg if cfg is not None else config.load_config()
    gateway = state.get("gateway")
    gateway = gateway if isinstance(gateway, dict) else {}
    alias = str(gateway.get("interface_alias") or "")
    gw = str(gateway.get("gateway") or "")
    if not alias or not gw:
        detected = _physical_gateway()
        alias = str(detected.get("interface_alias") or "")
        gw = str(detected.get("gateway") or "")
    if not alias or not gw:
        return {"ok": False, "error": "нет физического шлюза"}
    host = str((server or {}).get("host") or "").strip()
    ips: list[str] = []
    if host:
        ips = [host] if _is_ipv4(host) else _resolve_server_ips(host)[:4]
        if not ips:
            return {"ok": False, "error": "не разрешить адрес сервера"}
    routes = list(state.get("routes") or [])
    targets = [f"{ip}/32" for ip in ips]
    for raw in cfg.get("tun_bypass_subnets") or []:
        text = str(raw or "").strip()
        if not text:
            continue
        if "/" not in text and _is_ipv4(text):
            text = f"{text}/32"
        if text not in targets:
            targets.append(text)
    # Сначала добавляем новые /32, потом снимаем устаревшие: без окна, когда
    # антипетли нет вовсе.
    existing = {str(route.get("cidr") or "") for route in routes}
    for cidr in targets:
        if cidr in existing:
            continue
        try:
            _add_route(cidr, alias, gw)
        except Exception as exc:  # noqa: BLE001
            return {"ok": False, "error": str(exc), "ips": ips}
    kept: list[dict] = []
    for route in routes:
        cidr = str(route.get("cidr") or "")
        route_alias = str(route.get("alias") or "")
        if (cidr.endswith("/32") and route_alias != ADAPTER_NAME
                and cidr not in targets):
            try:
                _del_route(cidr, route_alias, str(route.get("gateway") or gw))
            except Exception:  # noqa: BLE001
                pass
            continue
        kept.append(route)
    known = {str(route.get("cidr") or "") for route in kept}
    for cidr in targets:
        if cidr not in known:
            kept.append({"cidr": cidr, "alias": alias, "gateway": gw})
    state["routes"] = kept
    _save_state(state)
    return {"ok": True, "ips": ips}


# ---- процесс ---------------------------------------------------------------


def _process_alive(pid: int) -> bool:
    if not pid:
        return False
    if psutil is None:
        return False
    try:
        proc = psutil.Process(pid)
        return proc.is_running() and proc.status() != psutil.STATUS_ZOMBIE
    except Exception:  # noqa: BLE001
        return False


def _spawn(exe: Path, gateway: dict, cfg: dict) -> subprocess.Popen:
    """Запускает tun2socks: TUN → SOCKS5 Xray, привязка к физ. интерфейсу."""
    try:
        port = int(cfg.get("xray_port") or xray.DEFAULT_PORT)
    except (TypeError, ValueError):
        port = xray.DEFAULT_PORT
    args = [str(exe), "--device", DEVICE_URI,
            "--proxy", f"socks5://127.0.0.1:{port}",
            "--mtu", "1280",
            "--loglevel", "warn"]
    # ВАЖНО: не передаём --interface — прокси локальный (127.0.0.1), привязка к
    # физическому адаптеру ломает коннект к loopback (WSAEADDRINUSE в tun2socks).
    handle = None
    try:
        log_path().parent.mkdir(parents=True, exist_ok=True)
        handle = open(log_path(), "ab")
        process = subprocess.Popen(
            args, cwd=str(exe.parent),
            stdin=subprocess.DEVNULL, stdout=handle, stderr=subprocess.STDOUT,
            close_fds=True, creationflags=actions.CREATE_NO_WINDOW)
    finally:
        if handle is not None:
            handle.close()
    activity.log(f"TUN: tun2socks запущен (pid {process.pid}, порт {port})",
                 kind="ok")
    return process


def _terminate(pid: int) -> None:
    """Гасит процесс tun2socks: psutil, затем taskkill как запасной путь."""
    if not pid:
        return
    stopped = False
    if psutil is not None:
        try:
            proc = psutil.Process(pid)
            proc.terminate()
            try:
                proc.wait(timeout=STOP_WAIT)
            except psutil.TimeoutExpired:
                proc.kill()
                proc.wait(timeout=STOP_WAIT)
            stopped = True
        except Exception:  # noqa: BLE001
            stopped = False
    if not stopped:
        _run(["taskkill", "/f", "/pid", str(pid)])


# ---- старт и стоп ----------------------------------------------------------


def start(cfg: dict | None = None) -> dict:
    """Поднимает TUN. Идемпотентно; при сбое — полный откат.

    Порядок: проверка → снимок → процесс → адрес адаптера → маршрут
    0.0.0.0/0 → /32 на адрес сервера через физ. шлюз (антипетля) → DNS.
    Любая ошибка снимает всё, что успели добавить.
    """
    cfg = dict(cfg or {})
    current = status()
    if current.get("running"):
        return {"ok": True, "already": True, **current}
    if current.get("enabled"):
        # Запись есть, процесса нет: сначала честно убираем хвосты.
        stop()
    if not is_admin():
        return {"ok": False, "error": (
            "TUN меняет маршруты и DNS — нужны права администратора. "
            "Запустите bypass-tray от имени администратора.")}
    try:
        exe, _dll = _engine_files(cfg)
    except FileNotFoundError as exc:
        return {"ok": False, "error": str(exc)}
    gateway = _physical_gateway()
    if not gateway.get("gateway"):
        return {"ok": False, "error": "не найден физический шлюз по умолчанию"}

    state: dict = {
        "enabled": False,
        "pid": 0,
        "adapter": ADAPTER_NAME,
        "address": TUN_ADDRESS,
        "routes": [],
        "dns_snapshot": [],
        "proxy_snapshot": _proxy_snapshot(),
        "gateway": gateway,
        "started": time.time(),
    }
    try:
        state["dns_snapshot"] = _show_dns(ADAPTER_NAME)
        process = _spawn(exe, gateway, cfg)
        state["pid"] = int(process.pid)
        state["enabled"] = True
        _save_state(state)
        if not _wait_adapter(ADAPTER_NAME):
            raise RuntimeError("адаптер TUN не появился за "
                               f"{int(ADAPTER_WAIT)} с")
        _set_address(ADAPTER_NAME, TUN_ADDRESS, TUN_MASK)
        _disable_netbios(ADAPTER_NAME)
        route = {"cidr": "0.0.0.0/0", "alias": ADAPTER_NAME,
                 "gateway": TUN_ADDRESS}
        _add_route(route["cidr"], route["alias"], route["gateway"])
        state["routes"].append(route)
        _save_state(state)
        for cidr in _anti_loop_routes(cfg):
            anti = {"cidr": cidr,
                    "alias": str(gateway.get("interface_alias") or ""),
                    "gateway": str(gateway.get("gateway") or "")}
            _add_route(anti["cidr"], anti["alias"], anti["gateway"])
            state["routes"].append(anti)
            _save_state(state)
        # Приватные подсети (LAN, link-local) — мимо туннеля, напрямую через
        # физический шлюз: иначе локальная сеть уедет в VPN и отвалится.
        for cidr in ("10.0.0.0/8", "172.16.0.0/12",
                     "192.168.0.0/16", "169.254.0.0/16"):
            priv = {"cidr": cidr,
                    "alias": str(gateway.get("interface_alias") or ""),
                    "gateway": str(gateway.get("gateway") or "")}
            _add_route(priv["cidr"], priv["alias"], priv["gateway"])
            state["routes"].append(priv)
            _save_state(state)
        _set_dns(ADAPTER_NAME, str(cfg.get("tun_dns") or "1.1.1.1"))
        _save_state(state)
    except Exception as exc:  # noqa: BLE001
        _cleanup(state, restore_proxy=False)
        activity.log(f"TUN не включился: {exc}", kind="warn")
        return {"ok": False, "error": str(exc)}
    activity.log("TUN включён: трафик идёт через tun2socks", kind="ok")
    return {"ok": True, **status()}


def stop() -> dict:
    """Снимает TUN. Без состояния — no-op."""
    state = _load_state()
    if not state:
        return {"ok": True, "already": True, "adapter": ""}
    _cleanup(state, restore_proxy=True)
    activity.log("TUN выключен: маршруты и DNS восстановлены", kind="ok")
    return {"ok": True, "adapter": str(state.get("adapter") or "")}


def set_enabled(enabled: bool, restore_proxy: bool = True) -> dict:
    """Включает/снимает TUN одним вызовом — для аварийного выключателя.

    При выключении снимок системного прокси возвращается только когда
    ``restore_proxy`` истинно. Паника возвращает прокси сама (из бэкапа),
    поэтому двойное восстановление из снимка TUN ей не нужно.
    """
    if enabled:
        return start()
    if restore_proxy:
        return stop()
    state = _load_state()
    if not state:
        return {"ok": True, "already": True, "adapter": ""}
    _cleanup(state, restore_proxy=False)
    activity.log("TUN выключен: маршруты и DNS восстановлены", kind="ok")
    return {"ok": True, "adapter": str(state.get("adapter") or "")}


def _cleanup(state: dict, restore_proxy: bool) -> None:
    """Снимает всё, что записано в состоянии; шаги не роняют друг друга."""
    pid = 0
    try:
        pid = int(state.get("pid") or 0)
    except (TypeError, ValueError):
        pid = 0
    if _process_alive(pid):
        _terminate(pid)
    alias = str(state.get("adapter") or ADAPTER_NAME)
    routes = list(state.get("routes") or [])
    for route in reversed(routes):
        if not isinstance(route, dict):
            continue
        try:
            _del_route(str(route.get("cidr") or ""),
                       str(route.get("alias") or ""),
                       str(route.get("gateway") or ""))
        except Exception:  # noqa: BLE001
            pass
    try:
        if _adapter_exists(alias):
            try:
                _restore_dns(alias, list(state.get("dns_snapshot") or []))
            finally:
                _delete_adapter(alias)
    except Exception:  # noqa: BLE001
        pass
    if restore_proxy:
        _restore_proxy(state.get("proxy_snapshot") or {})
    _drop_state()


def watchdog() -> dict | None:
    """Если TUN включён, а tun2socks умер — снимаем маршруты и DNS.

    Возвращает событие для надзирателя/журнала или ``None``, когда всё
    в порядке. Падение процесса оставило бы всю сеть без маршрута.
    """
    state = _load_state()
    if not state.get("enabled"):
        return None
    pid = 0
    try:
        pid = int(state.get("pid") or 0)
    except (TypeError, ValueError):
        pid = 0
    if _process_alive(pid):
        return None
    stop()
    activity.log("TUN: tun2socks упал — маршруты сняты, DNS восстановлен",
                 kind="warn")
    return {"kind": "warn",
            "text": "TUN: tun2socks упал — маршруты сняты, DNS восстановлен"}
