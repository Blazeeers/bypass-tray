"""Действия: управление zapret (служба или .bat) и tg-ws-proxy."""

from __future__ import annotations

import ctypes
import os
import re
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path

from . import runtime

try:
    import psutil
except ImportError:  # pragma: no cover
    psutil = None

from . import status
from .status import ZAPRET_SERVICE, is_admin, port_open

CREATE_NO_WINDOW = 0x08000000 if sys.platform.startswith("win") else 0
SW_HIDE = 0


def _popen(args: list[str], cwd: str | None = None) -> subprocess.Popen:
    return subprocess.Popen(
        args,
        cwd=cwd,
        stdin=subprocess.DEVNULL,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
        close_fds=True,
        creationflags=CREATE_NO_WINDOW,
    )


# ---- процессы -------------------------------------------------------------


def _pids(prefix: str) -> set[int]:
    if psutil is None:
        return set()
    found: set[int] = set()
    for proc in psutil.process_iter(["name"]):
        if (proc.info.get("name") or "").lower().startswith(prefix.lower()):
            found.add(proc.pid)
    return found


def kill_process(name_prefix: str) -> dict:
    """Завершает процессы по префиксу имени.

    Возвращает ``{"killed": n, "denied": m}`` — отказ по правам не считается
    ошибкой, но вызывающий код обязан о нём сообщить.
    """
    if psutil is None:
        return {"killed": 0, "denied": 0}
    killed = 0
    denied = 0
    access_denied = getattr(psutil, "AccessDenied", Exception)
    for proc in psutil.process_iter(["name"]):
        name = proc.info.get("name") or ""
        if not name.lower().startswith(name_prefix.lower()):
            continue
        try:
            proc.terminate()
            killed += 1
        except access_denied:  # type: ignore[misc]
            denied += 1
        except Exception:  # noqa: BLE001
            pass
    return {"killed": killed, "denied": denied}


def port_pid(port: int) -> int | None:
    """PID процесса, слушающего ``port``; ``None`` — владелец неизвестен."""
    if psutil is None:
        return None
    listen = getattr(psutil, "CONN_LISTEN", "LISTEN")
    try:
        for conn in psutil.net_connections(kind="inet"):
            if getattr(conn, "status", "") != listen or not conn.laddr:
                continue
            if conn.laddr.port == port:
                return conn.pid
    except (psutil.AccessDenied, OSError):  # type: ignore[union-attr]
        return None
    return None


def _pid_name(pid: int) -> str:
    if psutil is None:
        return ""
    try:
        return psutil.Process(pid).name()
    except Exception:  # noqa: BLE001
        return ""


def _descends_from(pid: int, ancestor: int) -> bool:
    """Является ли ``pid`` потомком ``ancestor`` (лаунчер → рабочий процесс)."""
    if psutil is None or pid is None or ancestor is None:
        return False
    try:
        current = psutil.Process(pid)
        for _ in range(5):
            parent = current.ppid()
            if parent == ancestor:
                return True
            if parent <= 1:
                return False
            current = psutil.Process(parent)
    except Exception:  # noqa: BLE001
        return False
    return False


def hide_console_windows(name_prefix: str = "winws") -> int:
    """Скрывает окна консоли процессов с указанным префиксом имени.

    ``general (ALT).bat`` запускает winws через ``start /min``, поэтому окно
    появляется свёрнутым в панели задач; прячем его совсем.
    """
    if not sys.platform.startswith("win"):
        return 0
    pids = _pids(name_prefix)
    if not pids:
        return 0
    from ctypes import wintypes

    user32 = ctypes.windll.user32
    hidden = 0
    callback_type = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)

    def visit(hwnd, _lparam):
        nonlocal hidden
        pid = wintypes.DWORD()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
        if pid.value in pids and user32.IsWindowVisible(hwnd):
            user32.ShowWindow(hwnd, SW_HIDE)
            hidden += 1
        return True

    try:
        user32.EnumWindows(callback_type(visit), 0)
    except Exception:  # noqa: BLE001
        return 0
    return hidden


def _hide_later(name_prefix: str = "winws", attempts: int = 6) -> None:
    """Несколько раз пытается спрятать окно — процесс стартует не мгновенно."""

    def worker() -> None:
        for _ in range(attempts):
            time.sleep(1.0)
            if hide_console_windows(name_prefix):
                return

    threading.Thread(target=worker, daemon=True).start()


def _decode(raw: bytes | None) -> str:
    """Декодирует вывод консольных программ.

    ``sc.exe``/``tasklist`` печатают в OEM-кодировке консоли (cp866 на русской
    Windows), поэтому ``text=True`` падает с UnicodeDecodeError и stdout
    приходит как ``None``.
    """
    if not raw:
        return ""
    for encoding in ("utf-8", "cp866", "cp1251"):
        try:
            return raw.decode(encoding)
        except UnicodeDecodeError:
            continue
    return raw.decode("utf-8", errors="replace")


def _run_capture(args: list[str], timeout: int = 10) -> str:
    try:
        completed = subprocess.run(
            args, capture_output=True, timeout=timeout,
            close_fds=True,
            creationflags=CREATE_NO_WINDOW,
        )
    except (OSError, subprocess.SubprocessError):
        return ""
    return _decode(completed.stdout)


# ---- Discord ---------------------------------------------------------------


def discord_base() -> Path | None:
    """Каталог установки Discord с ``Update.exe`` или ``None``."""
    if not sys.platform.startswith("win"):
        return None
    root = os.environ.get("LOCALAPPDATA")
    base = Path(root) if root else Path.home() / "AppData" / "Local"
    directory = base / "Discord"
    return directory if (directory / "Update.exe").is_file() else None


def discord_pids() -> list[int]:
    """PID основных процессов Discord (без DiscordSystemHelper)."""
    if psutil is None:
        return []
    found: list[int] = []
    try:
        for proc in psutil.process_iter(["name"]):
            name = str((proc.info or {}).get("name") or "").lower()
            if name in ("discord", "discord.exe"):
                found.append(int(proc.pid))
    except Exception:  # noqa: BLE001
        return found
    return found


def discord_uses_proxy(port: int) -> bool:
    """Есть ли у Discord established-соединение с ``127.0.0.1:<port>``."""
    if psutil is None:
        return False
    pids = set(discord_pids())
    if not pids:
        return False
    try:
        connections = psutil.net_connections(kind="tcp")
    except Exception:  # noqa: BLE001
        return False
    try:
        wanted = int(port)
    except (TypeError, ValueError):
        return False
    for conn in connections or []:
        try:
            if conn.pid not in pids:
                continue
            if conn.status != psutil.CONN_ESTABLISHED:
                continue
            for addr in (conn.raddr, conn.laddr):
                if addr and str(addr[0]) == "127.0.0.1" and int(addr[1]) == wanted:
                    return True
        except (AttributeError, TypeError, ValueError, IndexError):
            continue
    return False


def discord_forced_proxy() -> bool:
    """Запущен ли главный Discord с ``--proxy-server=...``.

    Обычный Discord без флага тоже держит одно соединение с локальным
    прокси (системный прокси), поэтому наличие соединения на 10818 — не
    признак принудительного прокси. Смотрим командную строку главного
    процесса: у helper/renderer есть ``--type=``, их пропускаем.
    """
    if psutil is None:
        return False
    try:
        processes = psutil.process_iter(["name", "cmdline"])
    except Exception:  # noqa: BLE001
        return False
    for proc in processes:
        try:
            name = str((proc.info or {}).get("name") or "").lower()
            if name not in ("discord", "discord.exe"):
                continue
            command = proc.cmdline() or []
        except Exception:  # noqa: BLE001
            continue
        args = [str(arg) for arg in command]
        if any(arg.startswith("--type=") for arg in args):
            continue
        if any(arg.startswith("--proxy-server=") for arg in args):
            return True
    return False


def stop_discord(timeout: float = 8.0) -> dict:
    """Завершает все процессы Discord (без запуска обратно)."""
    if not sys.platform.startswith("win") or psutil is None:
        return {"ok": False, "action": "unsupported"}
    pids = discord_pids()
    alive: list = []
    for pid in pids:
        try:
            process = psutil.Process(pid)
            process.terminate()
            alive.append(process)
        except Exception:  # noqa: BLE001
            continue
    deadline = time.time() + max(0.0, float(timeout))
    while alive and time.time() < deadline:
        pending = []
        for process in alive:
            try:
                if process.is_running() and process.status() != "zombie":
                    pending.append(process)
            except Exception:  # noqa: BLE001
                continue
        alive = pending
        if alive:
            time.sleep(0.2)
    for process in alive:
        try:
            process.kill()
        except Exception:  # noqa: BLE001
            pass
    return {"ok": True, "action": "stopped", "stopped": len(pids)}


def restart_discord(via_proxy: bool, port: int) -> dict:
    """Перезапускает Discord, при необходимости через локальный прокси."""
    if not sys.platform.startswith("win"):
        return {"ok": False, "action": "unsupported"}
    base = discord_base()
    if base is None:
        return {"ok": False, "action": "absent"}
    stop_discord()
    command = [str(base / "Update.exe"), "--processStart", "Discord.exe"]
    if via_proxy:
        command += [
            "--process-start-args",
            f"--proxy-server=http://127.0.0.1:{int(port)}",
        ]
    try:
        subprocess.Popen(
            command, cwd=str(base), stdin=subprocess.DEVNULL,
            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
            close_fds=True,
            creationflags=CREATE_NO_WINDOW,
        )
    except OSError as exc:
        return {"ok": False, "action": f"error:{exc}"}
    return {"ok": True, "action": "restarted", "via_proxy": bool(via_proxy)}


# ---- Steam и игра (WARNO) --------------------------------------------------


def _registry_string(key_path: str, value: str) -> str:
    """Строковое значение HKCU; ищем и в 32-битном представлении реестра."""
    if not sys.platform.startswith("win"):
        return ""
    try:
        import winreg
    except ImportError:
        return ""
    views = [0]
    view32 = getattr(winreg, "KEY_WOW64_32KEY", 0)
    if view32:
        views.append(view32)
    for view in views:
        try:
            with winreg.OpenKey(winreg.HKEY_CURRENT_USER, key_path, 0,
                                winreg.KEY_READ | view) as key:
                data, _kind = winreg.QueryValueEx(key, value)
        except OSError:
            continue
        text = str(data or "").strip()
        if text:
            return text
    return ""


def steam_path() -> Path | None:
    """Корень Steam из ``HKCU\\Software\\Valve\\Steam\\SteamPath``."""
    text = _registry_string(r"Software\Valve\Steam", "SteamPath")
    if not text:
        return None
    path = Path(text)
    return path if path.is_dir() else None


def _vdf_paths(text: str) -> list[Path]:
    """Каталоги библиотек из ``libraryfolders.vdf`` (строки ``"path"``)."""
    paths: list[Path] = []
    for raw in re.findall(r'"path"\s+"([^"]+)"', text or ""):
        paths.append(Path(raw.replace("\\\\", "\\")))
    return paths


def steam_libraries() -> list[Path]:
    """Каталоги ``steamapps\\common`` всех библиотек Steam.

    Корень Steam — из реестра, дополнительные библиотеки — из
    ``libraryfolders.vdf``. Нет Steam или файл битый — пустой список, без
    исключений: поиск игры не должен ронять панель.
    """
    root = steam_path()
    if root is None:
        return []
    roots = [root]
    vdf = root / "steamapps" / "libraryfolders.vdf"
    try:
        text = vdf.read_text(encoding="utf-8", errors="replace")
    except OSError:
        text = ""
    if text:
        roots += _vdf_paths(text)
    found: list[Path] = []
    seen: set[str] = set()
    for item in roots:
        common = Path(item) / "steamapps" / "common"
        key = str(common).lower()
        if key in seen:
            continue
        seen.add(key)
        try:
            if common.is_dir():
                found.append(common)
        except OSError:
            continue
    return found


def _safe_glob(directory: Path, pattern: str) -> list[Path]:
    try:
        return sorted(Path(directory).glob(pattern))
    except OSError:
        return []


def game_build_dirs(cfg: dict | None = None) -> list[Path]:
    """Каталоги с живым ``WARNO.exe``: корень игры, затем ``Data\\PC\\<build>``.

    ``cfg["game_exe"]`` — файл или каталог: проверяется первым. Дальше ищем
    во всех библиотеках Steam. Steam запускает ``WARNO.exe`` из корня игры
    (имя вида ``...\\WARNO``): там же лежит код текущего билда, а
    ``Data\\PC\\<build>`` — старые версии со своими exe. Поэтому корень идёт
    первым, старые сборки остаются для на случай запуска из них.
    """
    found: list[Path] = []
    override = str((cfg or {}).get("game_exe") or "").strip()
    if override:
        path = Path(override)
        if path.suffix.lower() == ".exe" and path.is_file():
            found.append(path.parent)
        elif path.is_dir():
            if (path / "WARNO.exe").is_file():
                found.append(path)
            else:
                found += [exe.parent
                          for exe in _safe_glob(path, "**/WARNO.exe")]
    for common in steam_libraries():
        # Корень игры — живой exe Steam; его старые сборки идут сразу за ним.
        for exe in _safe_glob(common, "*/WARNO.exe"):
            game = exe.parent
            found.append(game)
            found += [old.parent for old in _safe_glob(
                game / "Data" / "PC", "*/WARNO.exe")]
        # Игра без корневого exe: остаются только каталоги старых сборок.
        found += [exe.parent for exe in _safe_glob(
            common / "WARNO" / "Data" / "PC", "*/WARNO.exe")]
    unique: list[Path] = []
    seen: set[str] = set()
    for directory in found:
        key = str(directory).lower()
        if key in seen:
            continue
        seen.add(key)
        unique.append(directory)
    return unique


def game_pids() -> list[int]:
    """PID процессов игры WARNO."""
    if psutil is None:
        return []
    names = ("warno", "warno.exe")
    found: list[int] = []
    try:
        for proc in psutil.process_iter(["name"]):
            name = str((proc.info or {}).get("name") or "").lower()
            if name in names:
                found.append(int(proc.pid))
    except Exception:  # noqa: BLE001
        return found
    return found


def stop_game(timeout: float = 8.0) -> dict:
    """Завершает игру (мягко, затем принудительно) — перед заменой DLL."""
    if not sys.platform.startswith("win") or psutil is None:
        return {"ok": False, "action": "unsupported"}
    pids = game_pids()
    alive: list = []
    for pid in pids:
        try:
            process = psutil.Process(pid)
            process.terminate()
            alive.append(process)
        except Exception:  # noqa: BLE001
            continue
    deadline = time.time() + max(0.0, float(timeout))
    while alive and time.time() < deadline:
        pending = []
        for process in alive:
            try:
                if process.is_running() and process.status() != "zombie":
                    pending.append(process)
            except Exception:  # noqa: BLE001
                continue
        alive = pending
        if alive:
            time.sleep(0.2)
    for process in alive:
        try:
            process.kill()
        except Exception:  # noqa: BLE001
            pass
    return {"ok": True, "action": "stopped", "stopped": len(pids)}


def game_uses_proxy(port: int = 10819) -> bool:
    """Есть ли у игры established-соединение с ``127.0.0.1:<port>``."""
    if psutil is None:
        return False
    pids = set(game_pids())
    if not pids:
        return False
    try:
        wanted = int(port)
    except (TypeError, ValueError):
        return False
    try:
        connections = psutil.net_connections(kind="tcp")
    except Exception:  # noqa: BLE001
        return False
    for conn in connections or []:
        try:
            if conn.pid not in pids:
                continue
            if conn.status != psutil.CONN_ESTABLISHED:
                continue
            for addr in (conn.raddr, conn.laddr):
                if addr and str(addr[0]) == "127.0.0.1" and int(addr[1]) == wanted:
                    return True
        except (AttributeError, TypeError, ValueError, IndexError):
            continue
    return False


# ---- запуск с повышением прав --------------------------------------------


def _shell_execute(args: list[str], cwd: str | None = None) -> int:
    """Один вызов ShellExecuteW; возвращает код Win32."""
    if not sys.platform.startswith("win"):
        try:
            _popen(args, cwd)
            return 42
        except OSError:
            return 2
    params = subprocess.list2cmdline(args[1:])
    try:
        return int(ctypes.windll.shell32.ShellExecuteW(
            None, "runas", args[0], params, cwd, 1
        ))
    except Exception:  # noqa: BLE001
        return 0


def _elevate(args: list[str], cwd: str | None = None, attempts: int = 3,
             delay: float = 0.8) -> tuple[bool, int]:
    """UAC-запуск с повтором: код 5 (SE_ERR_ACCESSDENIED) бывает транзиентным.

    Возвращает ``(ok, last_code)``. Успех — только код > 32, но вызывающий
    обязан проверить фактическое состояние: команда могла отработать даже
    при «неудачном» коде.
    """
    last = 0
    rounds = max(1, int(attempts))
    for attempt in range(rounds):
        last = _shell_execute(args, cwd)
        if last > 32:
            return True, last
        if attempt < rounds - 1:
            time.sleep(max(0.0, float(delay)))
    return False, last


def run_elevated(args: list[str], cwd: str | None = None) -> bool:
    """Совместимость: True, если UAC-запуск принят (код > 32)."""
    return _elevate(args, cwd)[0]


#: Доверенные владельцы каталога элевации: администраторы и SYSTEM — те же
#: SID, что сверяет элевированный скрипт ``scheduled_task``.
TRUSTED_BATCH_OWNERS = ("S-1-5-32-544", "S-1-5-18")

#: ``SE_FILE_OBJECT`` и ``OWNER_SECURITY_INFORMATION`` для
#: ``GetNamedSecurityInfoW``.
_SE_FILE_OBJECT = 1
_OWNER_SECURITY_INFORMATION = 0x00000001


def _dir_owner_trusted(directory: Path) -> bool:
    """Владелец каталога — администраторы или SYSTEM.

    Каталог, заранее созданный обычным процессом, принадлежит пользователю:
    в нём .bat можно подменить между записью и чтением элевированным cmd
    (TOCTOU). Владелец не определён — каталог считаем недоверенным.
    """
    try:
        advapi = ctypes.windll.advapi32  # type: ignore[attr-defined]
    except (AttributeError, OSError):
        return False
    sid = ctypes.c_void_p()
    if advapi.GetNamedSecurityInfoW(
            ctypes.c_wchar_p(str(directory)), _SE_FILE_OBJECT,
            _OWNER_SECURITY_INFORMATION, ctypes.byref(sid),
            None, None, None, None) != 0:
        return False
    text = ctypes.c_wchar_p()
    if advapi.ConvertSidToStringSidW(sid, ctypes.byref(text)) == 0:
        return False
    owner = text.value or ""
    # Строку освобождаем; SID не освобождаем: способ его выделения не
    # задокументирован, а LocalFree на нём роняет процесс. Утечка мала,
    # вызов редкий (раз за элевацию).
    ctypes.windll.kernel32.LocalFree(text)
    return owner in TRUSTED_BATCH_OWNERS


def _protected_batch_dir() -> Path | None:
    """``%ProgramData%\\bypass-tray`` с доверенным владельцем или ``None``.

    Как в ``scheduled_task.xml_dir``: каталог создаёт только элевированный
    процесс (владелец — администраторы или SYSTEM), и обычный процесс того
    же пользователя не может подменить в нём .bat до чтения elevated-cmd.
    Свой mkdir не делаем: он оставил бы пользователю каталог с недоверенным
    владельцем, и ``scheduled_task`` отказался бы регистрировать задачу.
    """
    base = os.environ.get("PROGRAMDATA")
    if not sys.platform.startswith("win") or not base:
        return None
    directory = Path(base) / "bypass-tray"
    if not directory.is_dir() or not _dir_owner_trusted(directory):
        return None
    return directory


def _batch_dir() -> Path:
    """Папка для временных .bat: доверенный ProgramData, иначе прежняя.

    Элевированный cmd читает .bat после UAC-клика, поэтому файл кладётся в
    ``%ProgramData%\\bypass-tray``, если каталог уже существует и его
    владелец доверенный (TOCTOU закрыт). Нет такого каталога (первый запуск
    до элевированной регистрации, не-Windows) — прежний каталог: риск
    ограничен тем же согласием на UAC.
    """
    protected = _protected_batch_dir()
    if protected is not None:
        return protected
    try:
        directory = runtime.data_dir()
        directory.mkdir(parents=True, exist_ok=True)
        return directory
    except OSError:
        return Path(tempfile.gettempdir())


#: Сколько живёт временный .bat, пока его не заберёт elevated-процесс.
BATCH_STALE_SECONDS = 120


def _cleanup_stale_batches(directory: Path) -> None:
    """Удаляет старые ``bypass-tray-elev-*.bat``; ошибки игнорируются."""
    now = time.time()
    try:
        files = list(Path(directory).glob("bypass-tray-elev-*.bat"))
    except OSError:
        return
    for path in files:
        try:
            if now - path.stat().st_mtime <= BATCH_STALE_SECONDS:
                continue
            path.unlink()
        except OSError:
            pass


def _elevate_batch(lines: list[str], attempts: int = 3,
                   delay: float = 0.8) -> tuple[bool, int]:
    """Элевирует временный .bat со списком команд (по одной в строке).

    ``ShellExecuteW`` с длинной ``cmd /c "…&…"`` на этой машине иногда
    возвращает 5 и ничего не делает; элевация самого .bat надёжна.
    Файл НЕ удаляем сразу: ShellExecute асинхронный и elevated-cmd ещё не
    прочитал его — от подмены между записью и этим чтением защищает
    каталог с контролем владельца (``_batch_dir``). Старые файлы
    вычищаются при следующем вызове.
    """
    path: Path | None = None
    try:
        directory = _batch_dir()
        _cleanup_stale_batches(directory)
        fd, name = tempfile.mkstemp(prefix="bypass-tray-elev-", suffix=".bat",
                                    dir=str(directory))
        path = Path(name)
        with os.fdopen(fd, "w", encoding="utf-8", newline="") as handle:
            handle.write("@echo off\r\n")
            for line in lines:
                handle.write(str(line).replace("\r", " ").replace("\n", " ")
                             + "\r\n")
        return _elevate([str(path)], cwd=str(path.parent),
                        attempts=attempts, delay=delay)
    except (OSError, ValueError):
        # Запись не удалась — файл ещё не запускался, его можно убрать.
        if path is not None:
            try:
                path.unlink(missing_ok=True)
            except OSError:
                pass
        return False, 0


# ---- zapret ---------------------------------------------------------------


def service_state(name: str = ZAPRET_SERVICE) -> str:
    """Состояние службы zapret: running / stopped / absent."""
    if not sys.platform.startswith("win"):
        return "absent"
    out = _run_capture(["sc.exe", "query", name])
    if "RUNNING" in out:
        return "running"
    if "STOPPED" in out:
        return "stopped"
    if "PENDING" in out:
        return "pending"
    return "absent"


def _service_start_lines(name: str, action: str, drivers: list[str],
                         start_types: dict[str, str]) -> list[str]:
    """Команды .bat для запуска/перезапуска службы и драйверов."""
    parts: list[str] = []
    for item in drivers:
        if start_types.get(item) == "4":
            parts.append(f"sc.exe config {item} start= demand")
        parts.append(f"sc.exe start {item}")
    if action == "restart":
        parts.append(f"sc.exe stop {name}")
    parts.append(f"sc.exe start {name}")
    for item in drivers:
        if start_types.get(item) == "4":
            parts.append(f"sc.exe config {item} start= disabled")
    return parts


def control_service(action: str, name: str = ZAPRET_SERVICE) -> str:
    """Останавливает/запускает службу zapret (с UAC при необходимости).

    ``action`` — ``start`` | ``stop`` | ``restart``.
    """
    commands = {"start": ["start"], "stop": ["stop"], "restart": ["stop", "start"]}
    steps = commands.get(action)
    if not steps:
        raise ValueError(f"Неизвестное действие: {action}")
    if action in ("start", "restart") and sys.platform.startswith("win"):
        if not is_admin():
            # Один UAC: драйвер (может быть DISABLED) и служба вместе.
            names = _windivert_services()
            states = {item: service_state(item) for item in names}
            pending = [item for item, state in states.items()
                       if state != "running"]
            originals = {item: _service_start_type(item) for item in pending}
            parts = _service_start_lines(name, action, pending, originals)
            code = 0
            # Код ShellExecute бывает транзиентным; решает фактическое состояние.
            for _attempt in range(2):
                _ok, code = _elevate_batch(parts)
                if _wait_service_state(name, "running", 8.0) == "running":
                    return "running"
            raise PermissionError(
                "Нужны права администратора: подтвердите запрос UAC, чтобы "
                f"запустить службу {name} и драйвер WinDivert (код {code}).")
        # Служба zapret не стартует без загруженного WinDivert (может быть
        # DISABLED после ручной остановки) — поднимаем драйвер заранее.
        _ensure_windivert()
    for step in steps:
        if is_admin():
            _run_capture(["sc.exe", step, name], timeout=30)
            continue
        target = "stopped" if step == "stop" else "running"
        code = 0
        for _attempt in range(2):
            _ok, code = _elevate_batch([f"sc.exe {step} {name}"])
            if target == "stopped":
                state = _wait_services_stopped([name], 8.0).get(name, "")
                if state in ("stopped", "absent"):
                    break
            elif _wait_service_state(name, "running", 8.0) == "running":
                break
        else:
            raise PermissionError(
                "Нужны права администратора: подтвердите запрос UAC, чтобы "
                f"выполнить «sc {step} {name}» (код {code}).")
    return service_state(name)


#: Имя копии сценария без проверки обновлений: ``~bt_<stem>.bat``.
SANITIZED_PREFIX = "~bt_"

#: ``call service.bat check_updates`` подтягивает версию с GitHub и, если она
#: новее локальной, делает ``start "" "<релиз>"`` — открывает браузер. Прочие
#: ``call service.bat ...`` нужны: они задают ``GameFilterTCP/UDP`` и списки.
_CHECK_UPDATES_RE = re.compile(
    r"(?mi)^[ \t]*call[ \t]+\"?service\.bat\"?[ \t]+check_updates\b[^\r\n]*"
)


def _strip_check_updates(text: str) -> tuple[str, int]:
    """Вырезает вызовы ``check_updates`` из текста сценария (``rem`` вместо них)."""
    return _CHECK_UPDATES_RE.subn("rem", text)


def _ascii_stem(stem: str) -> str:
    """Стем для имени копии: не-ASCII (кириллица) заменяется на ``_``."""
    return "".join(char if char.isascii() else "_" for char in stem) or "bat"


def sanitized_bat(path: Path) -> Path:
    """Копия сценария без ``call service.bat check_updates``.

    Иначе каждый запуск ``general*.bat`` проверяет версию на GitHub и при
    расхождении открывает страницу релизов в браузере: «Тест стратегий»
    запускает 22 сценария подряд и открывал 22 вкладки.

    Копия кладётся рядом с оригиналом: ``%~dp0`` у неё тот же каталог, поэтому
    относительные ``bin``/``lists`` продолжают работать. Если замен не было,
    файл не читается или копию не удалось записать — возвращается исходный путь.
    """
    path = Path(path)
    if not path.is_file():
        return path
    try:
        text = path.read_text(encoding="utf-8", errors="replace")
    except OSError:
        return path
    stripped, replaced = _strip_check_updates(text)
    if not replaced:
        return path
    target = path.parent / f"{SANITIZED_PREFIX}{_ascii_stem(path.stem)}.bat"
    try:
        target.write_text(stripped, encoding="utf-8")
    except OSError:
        return path
    return target


def cleanup_sanitized(zapret_dir: Path, keep: Path | None = None) -> int:
    """Удаляет оставшиеся копии ``~bt_*.bat``, кроме ``keep``.

    Копии одноразовые: при следующем запуске сценарий пересобирается. Больше
    ничего в папке zapret не трогается, ошибки удаления игнорируются.
    """
    keep_name = Path(keep).name.lower() if keep else ""
    removed = 0
    try:
        candidates = list(Path(zapret_dir).glob(f"{SANITIZED_PREFIX}*.bat"))
    except OSError:
        return 0
    for old in candidates:
        if old.name.lower() == keep_name:
            continue
        try:
            old.unlink()
        except OSError:
            continue
        removed += 1
    return removed


#: Службы-драйверы WinDivert. Имена в системе встречаются в разном регистре,
#: поэтому и сравнение, и остановка идут без учёта регистра.
WINDIVERT_KNOWN = ("WinDivert", "windivert")
_WINDIVERT_RE = re.compile(r"(?i)^windivert")
#: Сколько ждать перехода службы в STOPPED после команды.
WINDIVERT_WAIT = 5.0


def _windivert_services() -> list[str]:
    """Имена служб WinDivert: известные плюс всё, что нашлось в ``sc``.

    Ошибки ``sc.exe`` не фатальны: при отсутствии службы возвращается пустой
    список, и остановка считается уже выполненной.
    """
    found: dict[str, str] = {}
    for kind in ("driver", "service"):
        out = _run_capture(["sc.exe", "query", "type=", kind], timeout=10)
        for line in out.splitlines():
            if ":" not in line:
                continue
            value = line.split(":", 1)[1].strip()
            if value and _WINDIVERT_RE.match(value):
                # Регистр сохраняем: в системе встречаются оба написания, и
                # остановить нужно каждое найденное имя.
                found.setdefault(value, value)
    for name in WINDIVERT_KNOWN:
        found.setdefault(name, name)
    return sorted(found.values(), key=str.lower)


def _wait_services_stopped(names: list[str], timeout: float) -> dict[str, str]:
    """Опрашивает состояния служб, пока все не станут STOPPED/absent."""
    deadline = time.time() + max(0.0, timeout)
    states: dict[str, str] = {}
    while True:
        states = {name: service_state(name) for name in names}
        if all(state in ("stopped", "absent") for state in states.values()):
            return states
        if time.time() >= deadline:
            return states
        time.sleep(0.25)


def _wait_service_state(name: str, target: str, timeout: float) -> str:
    """Ждёт целевого состояния службы; возвращает последнее наблюдённое."""
    deadline = time.time() + max(0.0, timeout)
    state = service_state(name)
    while state != target and time.time() < deadline:
        time.sleep(0.25)
        state = service_state(name)
    return state


def _wait_process_gone(name: str, timeout: float) -> None:
    deadline = time.time() + max(0.0, timeout)
    while _pids(name) and time.time() < deadline:
        time.sleep(0.25)


def stop_windivert() -> dict:
    """Останавливает все службы-драйверы WinDivert. Идемпотентно.

    ``state``: ``stopped`` | ``not_running`` | ``absent`` | ``denied`` |
    ``failed``. Нет службы или она уже STOPPED — не ошибка.
    """
    names = _windivert_services()
    states = {name: service_state(name) for name in names}
    running = [name for name, state in states.items() if state == "running"]
    if not running:
        return {"state": "not_running" if any(
            state == "stopped" for state in states.values()) else "absent",
            "services": states}
    if is_admin():
        for name in running:
            _run_capture(["sc.exe", "stop", name], timeout=15)
        states = _wait_services_stopped(running, WINDIVERT_WAIT)
    else:
        # Без кавычек: list2cmdline экранирует внутренние " как \", и cmd.exe
        # получает имя службы вместе с кавычками (ошибка 1060). Имена
        # WinDivert безопасны — они пришли из ^windivert.
        commands = [f"sc.exe stop {name}" for name in running]
        code = 0
        for _attempt in range(2):
            _ok, code = _elevate_batch(commands)
            states = _wait_services_stopped(running, WINDIVERT_WAIT)
            if all(state in ("stopped", "absent")
                   for state in states.values()):
                return {"state": "stopped", "services": states}
        raise PermissionError(
            "Нужны права администратора: подтвердите запрос UAC, чтобы "
            f"остановить драйверы WinDivert (код {code}).")
    ok = all(state in ("stopped", "absent") for state in states.values())
    return {"state": "stopped" if ok else "failed", "services": states}


def _stop_all_lines(stop_service: bool, drivers: list[str]) -> list[str]:
    """Команды для .bat: служба → winws → драйверы, по одной в строке."""
    parts: list[str] = []
    if stop_service:
        parts.append(f"sc.exe stop {ZAPRET_SERVICE}")
    parts.append("taskkill /f /im winws.exe")
    # zapret 2.0 работает на winws2.exe; старое имя оставлено для v1.
    parts.append("taskkill /f /im winws2.exe")
    if drivers:
        # Дать winws завершиться и отпустить драйвер до его остановки.
        parts.append("ping -n 2 127.0.0.1 >nul")
        parts.extend(f"sc.exe stop {name}" for name in drivers)
    return parts


def _stop_all_command(stop_service: bool, drivers: list[str]) -> str:
    """Совместимость: те же команды одной строкой через ``&``."""
    return " & ".join(_stop_all_lines(stop_service, drivers))


#: Коды ``START_TYPE`` из ``sc qc`` и имена для ``sc config start=``.
_START_TYPE_NAMES = {"0": "boot", "1": "system", "2": "auto",
                     "3": "demand", "4": "disabled"}


def _service_start_type(name: str) -> str:
    """Код типа запуска службы (``4`` — DISABLED); пусто — не распознан."""
    out = _run_capture(["sc.exe", "qc", name], timeout=10)
    match = re.search(
        r"(?im)(?:START_TYPE|\u0422\u0418\u041f_\u0417\u0410\u041f\u0423\u0421\u041a\u0410)"
        r"\s*:\s*([0-9]+)", out)
    if match:
        return match.group(1)
    # Локализованный вывод: код мог не найтись, но DISABLED узнаётся по слову.
    if re.search(r"(?i)\bDISABLED\b", out):
        return "4"
    return ""


def _ensure_windivert(timeout: float = 3.0) -> str:
    """Поднимает драйвер WinDivert, снимая DISABLED при необходимости.

    Службы-драйверы бывают в состоянии ``START_TYPE : 4 DISABLED``: обычный
    ``sc start`` даёт 1058. Поэтому тип запоминается, временно ставится
    ``demand``, драйвер стартует, затем исходный тип возвращается (уже
    загруженному драйверу это не мешает). Ошибки не роняют старт zapret.
    """
    if not sys.platform.startswith("win"):
        return "absent"
    names = _windivert_services()
    if not names:
        return "absent"
    states = {name: service_state(name) for name in names}
    pending = [name for name, state in states.items() if state != "running"]
    if not pending:
        return "running"

    originals = {name: _service_start_type(name) for name in pending}
    commands: list[list[str]] = []
    for name in pending:
        if originals.get(name) == "4":
            commands.append(["sc.exe", "config", name, "start=", "demand"])
        commands.append(["sc.exe", "start", name])
    # Возврат DISABLED — уже после старта, best-effort.
    for name in pending:
        if originals.get(name) == "4":
            commands.append(["sc.exe", "config", name, "start=", "disabled"])
    if not is_admin():
        _elevate_batch([subprocess.list2cmdline(args) for args in commands])
    else:
        for args in commands:
            _run_capture(args, timeout=10)

    deadline = time.time() + max(0.0, timeout)
    while time.time() < deadline:
        states = {name: service_state(name) for name in names}
        if any(state == "running" for state in states.values()):
            return "running"
        time.sleep(0.25)
    return service_state("WinDivert")


def resolve_bat(cfg: dict, name: str) -> Path:
    """Путь сценария zapret: имя из статуса или путь внутри папки zapret.

    Имена сценариев приходят из UI и конфига, поэтому абсолютные пути и
    ``..`` отбрасываются: служба и ``cmd /c`` не должны запускать файл из
    чужого каталога. Штатный случай — имя из ``status.collect()["zapret"]
    ["bats"]``, то есть реально существующий ``general*.bat``.
    """
    raw_dir = str((cfg or {}).get("zapret_dir") or "").strip()
    if not raw_dir:
        raise FileNotFoundError("Не задана папка zapret")
    text = str(name or "").strip()
    if not text:
        raise FileNotFoundError("Не указан сценарий zapret")
    root = Path(raw_dir).resolve()
    try:
        known = status.collect(cfg).get("zapret", {}).get("bats") or []
    except (OSError, ValueError, KeyError):
        # Статус — подсказка, а не граница безопасности: без него решает
        # проверка вложенности ниже. AttributeError не ловится намеренно:
        # это признак ошибки в коде, а не сбой опроса (так отсутствующий
        # `status` в модуле годами глотал NameError).
        known = []
    if text in known:
        return root / text
    candidate = Path(text)
    if candidate.is_absolute() or candidate.drive:
        raise ValueError(f"Сценарий вне папки zapret: {text}")
    if any(part == ".." for part in candidate.parts):
        raise ValueError(f"Сценарий вне папки zapret: {text}")
    target = (root / candidate).resolve()
    if not target.is_relative_to(root):
        raise ValueError(f"Сценарий вне папки zapret: {text}")
    return target


def start_zapret(cfg: dict, bat: str | None = None) -> dict:
    """Запускает выбранный ``general*.bat`` (для установки без службы)."""
    raw_dir = str(cfg.get("zapret_dir") or "").strip()
    if not raw_dir:
        raise FileNotFoundError("Не задана папка zapret")
    zapret_dir = Path(raw_dir)
    bat_name = bat or cfg.get("zapret_bat") or "general (ALT).bat"
    path = resolve_bat(cfg, str(bat_name))
    if not path.is_file():
        raise FileNotFoundError(f"Не найден сценарий стратегии: {path}")
    # Запускаем копию без проверки обновлений: она и открывает браузер.
    launch = sanitized_bat(path)
    cleanup_sanitized(zapret_dir, keep=launch)

    killed = kill_process("winws")
    if killed["killed"] == 0 and killed["denied"] > 0:
        raise PermissionError(
            "winws.exe запущен службой zapret и не может быть остановлен без прав "
            "администратора. Используйте «Остановить службу»."
        )
    # Драйвер поднимаем ДО winws: если он DISABLED, winws сам его не запустит.
    windivert = _ensure_windivert()
    _popen(["cmd", "/c", str(launch)], cwd=str(zapret_dir))
    _hide_later("winws")
    # winws стартует из .bat не мгновенно; короткий poll для честного отчёта.
    deadline = time.time() + 2.5
    while not _pids("winws") and time.time() < deadline:
        time.sleep(0.25)
    return {**killed, "windivert": windivert, "winws": bool(_pids("winws"))}


def stop_zapret(cfg: dict | None = None) -> dict:
    """Останавливает zapret и драйверы WinDivert.

    Порядок важен: служба zapret → winws → драйверы. Драйвер нельзя
    остановить, пока winws держит его открытым. Без прав администратора всё
    уходит одной elevated-командой, чтобы был один запрос UAC.
    """
    service = service_state()
    service_exists = service in ("running", "stopped")
    drivers = _windivert_services()
    running_drivers = [name for name in drivers
                       if service_state(name) == "running"]

    if not is_admin():
        commands = _stop_all_lines(service == "running", running_drivers)
        code = 0
        states: dict[str, str] = {}
        stopped = False
        for _attempt in range(2):
            _ok, code = _elevate_batch(commands)
            # Код ShellExecute бывает 5/1223, но команда могла выполниться:
            # успех определяем только по фактическому состоянию.
            _wait_services_stopped([ZAPRET_SERVICE], 3.0)
            _wait_process_gone("winws", 2.0)
            if running_drivers:
                states = _wait_services_stopped(running_drivers, WINDIVERT_WAIT)
            else:
                states = {name: service_state(name) for name in drivers}
            stopped = (
                service_state(ZAPRET_SERVICE) in ("stopped", "absent")
                and not _pids("winws")
                and all(state in ("stopped", "absent")
                        for state in states.values())
            )
            if stopped:
                break
        if not stopped:
            raise PermissionError(
                "Нужны права администратора: подтвердите запрос UAC, чтобы "
                f"остановить zapret и драйверы WinDivert (код {code}).")
        if running_drivers:
            windivert = "stopped"
        else:
            windivert = "not_running" if any(
                state == "stopped" for state in states.values()) else "absent"
        return {"service": service_exists, **kill_process("winws"),
                "windivert": windivert}

    if service_exists:
        control_service("stop")
    killed = kill_process("winws")
    # Дать winws завершиться, иначе драйвер останется занятым.
    _wait_process_gone("winws", 3.0)
    wind = stop_windivert()
    return {"service": service_exists, **killed, "windivert": wind["state"]}


def restart_zapret(cfg: dict | None = None) -> dict:
    """Перезапускает обход: службу целиком либо заново выбранный .bat."""
    if service_state() in ("running", "stopped"):
        control_service("restart")
        return {"service": True}
    start_zapret(cfg or {})
    return {"service": False}


def open_service_bat(cfg: dict) -> bool:
    """Открывает ``service.bat`` от администратора — смена стратегии службы."""
    raw_dir = str(cfg.get("zapret_dir") or "").strip()
    if not raw_dir:
        raise FileNotFoundError("Не задана папка zapret")
    zapret_dir = Path(raw_dir)
    path = zapret_dir / "service.bat"
    if not path.is_file():
        raise FileNotFoundError(f"Не найден service.bat: {path}")
    return run_elevated(["cmd", "/c", str(path)], cwd=str(zapret_dir))


# ---- tg-ws-proxy ----------------------------------------------------------


def tgws_running() -> bool:
    return bool(_pids("TgWsProxy") or _pids("tg-ws-proxy"))


#: Сколько ждать открытия порта после запуска tg-ws-proxy.
TGWS_PORT_WAIT = 4.0
#: Шаг опроса порта: Popen отвечает за процесс, а порт открывается не сразу.
TGWS_PORT_STEP = 0.25


def tgws_port(cfg: dict) -> int:
    try:
        return int(cfg.get("tgws_port") or 1443)
    except (TypeError, ValueError):
        return 1443


def start_tgws(cfg: dict, timeout: float | None = None) -> bool:
    """Запускает tg-ws-proxy и дожидается открытия порта.

    ``True`` — только если порт слушает именно запущенный нами процесс.
    Открытый порт сам по себе ничего не значит: чужой сервис на 1443 или
    упавший сразу после старта прокси раньше давали ложный «успех».
    ``timeout`` — предел ожидания порта; по умолчанию ``TGWS_PORT_WAIT``.
    ``RuntimeError`` — порт занял другой процесс (текст пригоден для тоста).
    """
    if tgws_running():
        return False
    exe = cfg.get("tgws_exe") or ""
    if not exe or not Path(exe).is_file():
        raise FileNotFoundError(f"Не найден tg-ws-proxy: {exe or '(путь не задан)'}")
    port = tgws_port(cfg)
    process = _popen([exe], cwd=str(Path(exe).parent))
    poll = getattr(process, "poll", None)
    pid = getattr(process, "pid", None)
    wait = TGWS_PORT_WAIT if timeout is None else float(timeout)
    deadline = time.monotonic() + max(0.0, wait)
    while True:
        alive = poll is None or poll() is None
        if port_open(port):
            owner = port_pid(port)
            if owner is None:
                # Владельца не видно (права/psutil): достаточно, что процесс жив.
                if alive:
                    return True
            elif pid is not None and (owner == pid or _descends_from(owner, pid)):
                # TgWsProxy_windows.exe — лаунчер: порт держит его потомок.
                return True
            else:
                name = _pid_name(owner) or "неизвестный"
                raise RuntimeError(
                    f"порт {port} занят другим процессом ({name} pid {owner})")
        if not alive:
            # Процесс умер: ждать нечего, порт уже не откроется.
            return False
        if time.monotonic() >= deadline:
            return False
        time.sleep(TGWS_PORT_STEP)


def stop_tgws() -> dict:
    """Гасит tg-ws-proxy под обоими именами, которые ищет ``tgws_running``."""
    first = kill_process("TgWsProxy")
    second = kill_process("tg-ws-proxy")
    return {
        "killed": int(first.get("killed") or 0) + int(second.get("killed") or 0),
        "denied": int(first.get("denied") or 0) + int(second.get("denied") or 0),
    }
