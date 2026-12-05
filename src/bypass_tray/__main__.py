"""Запуск: python -m bypass_tray [--status | --sweep-strategies]

`--sweep-strategies` — служебный режим: перебор стратегий zapret. Требует прав
администратора и запускается приложением отдельным процессом с UAC.
"""

from __future__ import annotations

import argparse
import hashlib
import io
import json
import os
import sys
import time
from pathlib import Path

#: Имя мьютекса singleton по умолчанию. Без ``--config-dir`` оно не меняется:
#: именно его держит работающий трей.
DEFAULT_MUTEX = "Local\\Blazeeers.BypassTray.v2"

#: Файл-дубль отчёта ``--diagnose`` рядом с config.json. Туда же уходит вывод,
#: если stdout непригоден: у собранного без консоли .exe он открыт на devnull.
DIAGNOSE_FILE = "diagnose.txt"

#: True на время ``--diagnose``: каждая строка пишется и в файл, и в stdout.
_MIRROR_TO_FILE = False


def _diagnose_path() -> Path:
    from . import config

    return config.config_dir() / DIAGNOSE_FILE


def _append_diagnose(text: str) -> None:
    """Дописывает текст в diagnose.txt; сбой записи не валит процесс."""
    try:
        with _diagnose_path().open("a", encoding="utf-8") as stream:
            stream.write(text)
    except OSError:
        pass


def _emit(text: str) -> None:
    """Печатает строку и никогда не падает из-за печати.

    ``sys.stdout`` у .exe без консоли равен ``None`` (после ensure_streams —
    файл os.devnull), и ``write`` даёт ``OSError [Errno 22]``. Тогда строка
    уходит в diagnose.txt. При ``--diagnose`` она пишется туда всегда.
    """
    written = False
    stream = sys.stdout
    if stream is not None:
        try:
            stream.write(text)
            stream.flush()
            written = True
        except Exception:  # noqa: BLE001 - печать не должна валить процесс
            written = False
    if not written or _MIRROR_TO_FILE:
        _append_diagnose(text)


def _configure_cli_stdout() -> None:
    """UTF-8 для перенаправленного stdout.

    Без этого русская Windows подставляет cp1251 и кириллица в файле/пайпе
    превращается в «?». ``errors="replace"`` — чтобы неожиданный символ не
    ронял печать.
    """
    stream = sys.stdout
    if stream is None:
        return
    reconfigure = getattr(stream, "reconfigure", None)
    if reconfigure is not None:
        try:
            reconfigure(encoding="utf-8", errors="replace")
            return
        except (AttributeError, ValueError):
            pass
    buffer = getattr(stream, "buffer", None)
    if buffer is None:
        return
    try:
        sys.stdout = io.TextIOWrapper(buffer, encoding="utf-8",
                                      errors="replace")
    except (AttributeError, ValueError):
        pass


def _begin_diagnose() -> None:
    """Начало ``--diagnose``: файл отчёта очищается, вывод дублируется в него."""
    global _MIRROR_TO_FILE

    _MIRROR_TO_FILE = True
    try:
        _diagnose_path().write_text("", encoding="utf-8")
    except OSError:
        pass


def _print_json(payload: dict, emit=None) -> None:
    """Печатает JSON для диагностики.

    ``emit`` подменяет вывод (``--diagnose`` пишет ещё и в diagnose.txt);
    по умолчанию — безопасный :func:`_emit`, переживающий мёртвый stdout.
    """
    _configure_cli_stdout()
    from .secrets import redact_obj

    payload = redact_obj(payload)
    text = json.dumps(payload, ensure_ascii=False, indent=2) + "\n"
    (emit or _emit)(text)


def enable_autostart() -> bool:
    """Кладёт ярлык на run.bat в автозапуск (обёртка над autostart.enable)."""
    from . import autostart

    return autostart.enable()


def run_setup(autostart: bool = True,
              mutex_name: str = DEFAULT_MUTEX) -> int:
    """Установка в один шаг: компоненты, пути, автозапуск, запуск виджета."""
    from . import components, config

    print("=" * 62)
    print("bypass-tray: установка")
    print("=" * 62)

    cfg = config.load_config()
    print("\nСкачиваю компоненты обхода из официальных релизов…")
    result = components.install_all(
        lambda stage, text, percent: print(f"  {text}", flush=True))
    state = result.get("components") or {}

    zapret = state.get("zapret") or {}
    tgws = state.get("tgws") or {}
    if zapret.get("ok"):
        cfg["zapret_dir"] = zapret["dir"]
        print(f"  zapret {zapret.get('version')}: {zapret['dir']}")
    else:
        print(f"  zapret: не установлен ({zapret.get('error')})")
    if tgws.get("ok"):
        cfg["tgws_exe"] = tgws["exe"]
        print(f"  tg-ws-proxy {tgws.get('version')}: {tgws['exe']}")
    else:
        print(f"  tg-ws-proxy: не установлен ({tgws.get('error')})")
    config.save_config(cfg)

    # Без записанных версий check_all не может понять, что устарело.
    components.remember_install(result)

    if autostart:
        ok = enable_autostart()
        print("\nАвтозапуск: " + ("включён" if ok else "не удалось включить"))

    print("\nЗапускаю виджет — он появится в трее.")
    print("Ссылку на подписку VPN укажите в «Настройки» → «VPN».")
    print("=" * 62)

    return _run_tray(mutex_name=mutex_name)


def _acquire_single_instance(kernel32=None, user32=None,
                             name: str = DEFAULT_MUTEX
                             ) -> tuple[object | None, bool]:
    """Мьютекс — вспомогательный признак; окончательно решает PID-файл.

    ``first=False`` значит лишь, что объект с таким именем существует. Это
    может быть и настоящий второй экземпляр, и «залипший» handle, унаследованный
    дочерним процессом. Поэтому main() сверяет PID-файл, а MessageBox здесь не
    показывается — второй экземпляр выходит тихо.
    """
    if sys.platform != "win32":
        return None, True
    try:
        import ctypes
        from ctypes import wintypes

        if kernel32 is None:
            # use_last_error=True: иначе GetLastError() может вернуть чужой
            # код от предыдущего вызова WinAPI.
            kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
            injected = False
        else:
            injected = True
        kernel32.CreateMutexW.restype = ctypes.c_void_p
        kernel32.CreateMutexW.argtypes = [
            wintypes.LPVOID, wintypes.BOOL, wintypes.LPCWSTR]
        kernel32.SetLastError(0)
        # lpMutexAttributes=NULL: handle не наследуется дочерними процессами
        # (в том числе парой «venv-лаунчер → базовый pythonw»).
        # Имя v2: у старого имени мог остаться унаследованный handle от
        # предыдущих версий («залипший» мьютекс), новый объект стартует чисто.
        # Свой каталог настроек (``--config-dir``) — своё имя, см. _mutex_name.
        handle = kernel32.CreateMutexW(None, False, name)
        if not handle:
            # Провал создания — не признак занятости: не блокируем запуск.
            return None, True
        error = (kernel32.GetLastError() if injected
                 else ctypes.get_last_error())
        if error == 183:  # ERROR_ALREADY_EXISTS
            kernel32.CloseHandle(ctypes.c_void_p(handle))
            return None, False
        return handle, True
    except Exception:  # noqa: BLE001
        return None, True


def _release_single_instance(handle) -> None:
    if not handle or sys.platform != "win32":
        return
    try:
        import ctypes

        ctypes.windll.kernel32.CloseHandle(ctypes.c_void_p(handle))
    except Exception:  # noqa: BLE001
        pass


def _mutex_name(config_dir: Path | None) -> str:
    """Имя мьютекса singleton: свой каталог настроек — своё имя.

    Без своего каталога имя не меняется — иначе второй экземпляр перестал бы
    замечать работающий трей. С ``--config-dir`` суффикс из пути даёт
    отдельный экземпляр рядом с рабочим (для проверок и отладки).
    """
    if config_dir is None:
        return DEFAULT_MUTEX
    # Один каталог — одно имя, как бы он ни был записан: регистр букв в
    # Windows не различает, относительный путь и ``..`` ведут туда же.
    normalised = os.path.normcase(os.path.realpath(str(config_dir)))
    digest = hashlib.sha256(normalised.encode("utf-8")).hexdigest()[:12]
    return f"{DEFAULT_MUTEX}.{digest}"


def _apply_config_dir(raw: str) -> str:
    """Переключает каталог настроек и возвращает имя мьютекса экземпляра.

    Пустая строка — штатный каталог (%APPDATA%\\bypass-tray) и штатный
    мьютекс. Свой каталог включает изоляцию: экземпляр не трогает службу
    zapret, системный прокси, маршруты и лечение надзирателем — это
    состояние настоящего трея. ``set_config_dir`` работает и в сборке
    PyInstaller: это подмена внутри процесса, привязанная только к пути.
    """
    from . import config

    if not raw:
        config.set_isolated(False)
        return DEFAULT_MUTEX
    config.set_config_dir(Path(raw).expanduser())
    config.set_isolated(True)
    return _mutex_name(config.config_dir())


def _tray_pid_path() -> Path:
    from . import config

    return config.config_dir() / "tray.pid"


def _read_tray_pid() -> int | None:
    try:
        return int(_tray_pid_path().read_text(encoding="utf-8").strip())
    except (OSError, ValueError):
        return None


def _tray_pid_alive(pid: int | None) -> bool:
    """PID-файл указывает на живой процесс именно трея."""
    if not pid:
        return False
    try:
        import psutil

        cmdline = " ".join(psutil.Process(pid).cmdline() or []).lower()
        # В исходниках — «-m bypass_tray», в PyInstaller-сборке — имя exe
        # («Обходы.exe»). Имя exe проверяем только для сборки, иначе под него
        # попадёт любой чужой pythonw с тем же PID.
        exe = Path(sys.executable).name.lower()
        frozen = bool(getattr(sys, "frozen", False))
        return "bypass_tray" in cmdline or (frozen and bool(exe) and exe in cmdline)
    except Exception:  # noqa: BLE001
        return False


def _write_tray_pid(pid: int) -> None:
    from . import config

    config.atomic_write(_tray_pid_path(), str(pid))


def _clear_tray_pid(pid: int) -> None:
    path = _tray_pid_path()
    try:
        if path.read_text(encoding="utf-8").strip() == str(pid):
            path.unlink()
    except OSError:
        pass


def _run_tray(ui_engine: str | None = None,
              mutex_name: str = DEFAULT_MUTEX) -> int:
    """Запускает GUI-трей, не давая стартовать второму живому экземпляру."""
    from . import runtime, startup_log
    from .app import TrayApp

    pid = _read_tray_pid()
    if _tray_pid_alive(pid):
        # Работающий трей уже есть: будим его, чтобы он показал окно.
        _ask_first_instance_to_show()
        return 0
    mutex, first = _acquire_single_instance(name=mutex_name)
    if not first:
        # Настоящий второй экземпляр (или честный ERROR_ALREADY_EXISTS):
        # просим показать окно и выходим тихо, без MessageBox.
        _ask_first_instance_to_show()
        return 0
    startup_log.write("main", f"интерфейс: {ui_engine or 'из конфига'}")
    _write_tray_pid(os.getpid())
    try:
        TrayApp(ui_engine=ui_engine).start()
    finally:
        _clear_tray_pid(os.getpid())
        _release_single_instance(mutex)
    return 0


def _ask_first_instance_to_show() -> None:
    """Второй экземпляр: событие «показать окно», обычный выход при сбое."""
    from . import runtime, startup_log

    if runtime.signal_show_event():
        startup_log.write("main", "второй экземпляр: прошу показать окно")
    else:
        startup_log.write("main", "второй экземпляр: событие показа не создано")


def _set_app_user_model_id() -> None:
    """Свой AppUserModelID: иконка и группа панели задач Windows."""
    if sys.platform != "win32":
        return
    try:
        import ctypes

        ctypes.windll.shell32.SetCurrentProcessExplicitAppUserModelID(
            "Blazeeers.BypassTray")
    except Exception:  # noqa: BLE001
        pass


def _winws_processes() -> list[str]:
    """Имена запущенных ядер zapret: ``winws.exe`` и/или ``winws2.exe``."""
    try:
        import psutil
    except ImportError:
        return []
    found: set[str] = set()
    try:
        for proc in psutil.process_iter(["name"]):
            name = str(proc.info.get("name") or "").lower()
            if name in ("winws.exe", "winws2.exe"):
                found.add(name)
    except Exception:  # noqa: BLE001 - защищённые процессы psutil не отдаёт
        return sorted(found)
    return sorted(found)


def startup_report() -> list[str]:
    """Строки ``--diagnose``: всё, что нужно, чтобы понять сбой запуска."""
    from . import actions, config, startup_log, status, web_window

    lines = [f"версия: {startup_log.version()}",
             f"конфиг: {config.config_dir()}"]
    available, reason = web_window.webview_available()
    lines.append("WebView2: " + ("есть" if available else f"нет — {reason}"))
    lines.append("администратор: " + ("да" if status.is_admin() else "нет"))
    lines.append("служба zapret: " + actions.service_state())
    cores = _winws_processes()
    lines.append("winws: " + (", ".join(cores) if cores else "не запущен"))
    cfg = config.load_config()
    try:
        port = int(cfg.get("xray_port") or 10818)
    except (TypeError, ValueError):
        port = 10818
    listener = "открыт" if status.port_open(port) else "закрыт"
    lines.append(f"порт {port}: {listener}")
    lines.append("startup.log: " + str(startup_log.log_file()))
    tail = startup_log.tail(20)
    lines.extend(tail if tail else ["(журнал пуст)"])
    return lines


def _print_startup_report() -> None:
    for line in startup_report():
        _emit(line + "\n")


def _print_diagnosis_json() -> None:
    """Диагноз по последнему отчёту проверки — прежний вывод ``--diagnose``."""
    from . import config, diagnose, health, history, xray

    cfg = config.load_config()
    try:
        result = diagnose.diagnose(
            health.load_cache(cfg) or {}, xray.status(), cfg,
            history.summary())
    except Exception as exc:  # noqa: BLE001
        result = {"code": "error", "level": "warn",
                  "title": "Диагноз не удался", "action": None,
                  "facts": [f"error: {type(exc).__name__}"]}
    _emit("--- диагноз по последнему отчёту ---\n")
    _print_json(result, emit=_emit)


def _build_parser() -> argparse.ArgumentParser:
    """Аргументы командной строки.

    Отдельной функцией — чтобы тесты проверяли разбор, не поднимая трей.
    """
    parser = argparse.ArgumentParser(prog="bypass-tray")
    parser.add_argument("--status", action="store_true",
                        help="напечатать текущий статус в JSON и выйти (для тестов)")
    parser.add_argument("--sweep-strategies", action="store_true",
                        help="перебрать general*.bat и поставить лучшую (нужен админ)")
    parser.add_argument("--out", default="",
                        help="куда записать отчёт о переборе (JSON)")
    parser.add_argument("--report", default="",
                        help="дополнительный файл с ходом перебора")
    parser.add_argument("--bats", default="",
                        help="список стратегий через ';' (по умолчанию — все general*.bat)")
    parser.add_argument("--setup", action="store_true",
                        help="установить zapret и tg-ws-proxy, включить автозапуск и запустить виджет")
    parser.add_argument("--export", default="", metavar="PATH",
                        help="экспорт настроек в JSON; серверы (секреты) — только с --with-secrets")
    parser.add_argument("--with-secrets", action="store_true",
                        help="при --export включить в файл серверы (ключи доступа)")
    parser.add_argument("--import", dest="import_path", default="", metavar="PATH",
                        help="импорт настроек из JSON с резервной копией текущего конфига")
    parser.add_argument("--no-autostart", action="store_true",
                        help="при --setup не прописывать автозапуск")
    parser.add_argument("--health", action="store_true",
                        help="напечатать JSON проверки сервисов и выйти")
    parser.add_argument("--check", default="", metavar="TARGET",
                        help="разовая проверка адреса (URL или host:port): "
                             "JSON и код 0/1")
    parser.add_argument("--diagnose", action="store_true",
                        help="показать версию, конфиг, WebView2, права, службу "
                             "zapret, winws, порт и хвост startup.log, и выйти")
    parser.add_argument("--verbose", action="store_true",
                        help="то же плюс сообщения о старте в консоль")
    parser.add_argument("--autostart", action="store_true",
                        help="запуск из автозапуска: окно при старте не показывать")
    parser.add_argument("--hidden", action="store_true",
                        help="не показывать окно при старте")
    parser.add_argument("--history", action="store_true",
                        help="напечатать стабильность за сутки из истории здоровья и выйти")
    parser.add_argument("--route-audit", action="store_true",
                        help="напечатать JSON аудита маршрутов доменов и выйти")
    parser.add_argument("--apply", action="store_true",
                        help="при --route-audit применить найденные маршруты")
    parser.add_argument("--routes-plan", action="store_true",
                        help="напечатать JSON сухого прогона маршрутов и выйти")
    parser.add_argument("--routes-rollback", action="store_true",
                        help="откатить последнее изменение маршрутов и напечатать JSON")
    parser.add_argument("--updates", action="store_true",
                        help="напечатать JSON проверки обновлений и выйти")
    parser.add_argument("--config-dir", default="", metavar="PATH",
                        help="каталог настроек вместо %%APPDATA%%\\bypass-tray; "
                             "свой каталог — свой экземпляр трея (свой мьютекс)")
    ui_group = parser.add_mutually_exclusive_group()
    ui_group.add_argument("--ui-web", action="store_true",
                          help="интерфейс WebView2 (перекрывает ui_engine из конфига)")
    ui_group.add_argument("--ui-tk", action="store_true",
                          help="интерфейс Tkinter (перекрывает ui_engine из конфига)")
    return parser


def main() -> int:
    # Журнал запуска ставим до всех импортов: падение импорта тоже должно
    # остаться в startup.log, а не исчезнуть вместе с процессом.
    from . import startup_log

    startup_log.install_hooks(verbose="--verbose" in sys.argv)
    startup_log.write(
        "main", f"запуск {startup_log.version()}: {' '.join(sys.argv)}")
    # console=False: sys.stdout/stderr = None, и первый print() упал бы.
    from . import runtime

    runtime.ensure_streams()
    # DPI-awareness пока НЕ включаем: панель сверстана в пиксельных константах
    # (WINDOW_W, PAD, BODY_RATIO), и при 125-200% интерфейс стал бы мельче и
    # теснее, чем растянутый Windows'ом. Нужна отдельная задача со scaling.
    # runtime.enable_dpi_awareness()
    _set_app_user_model_id()
    args = _build_parser().parse_args()

    # CLI-режимы печатают отчёт в перенаправленный stdout: фиксируем UTF-8,
    # иначе локальная cp1251 заменит кириллицу на «?».
    if args.diagnose or args.status or args.export or args.verbose:
        _configure_cli_stdout()

    from . import config

    # Свой каталог настроек — свой мьютекс: иначе второй экземпляр молча
    # выходит, как только работает основной трей. До остальных импортов:
    # часть модулей лежит в pathlib-вычислениях на момент импорта.
    mutex_name = _apply_config_dir(args.config_dir)

    if args.diagnose:
        _begin_diagnose()
    if args.verbose:
        _print_startup_report()
    if args.diagnose:
        _print_startup_report()
        _print_diagnosis_json()
        return 0

    from . import status

    if args.setup:
        return run_setup(autostart=not args.no_autostart, mutex_name=mutex_name)


    if args.export:
        from . import transfer

        try:
            result = transfer.export_settings(
                config.load_config(), args.export,
                include_secrets=args.with_secrets)
        except Exception as exc:  # noqa: BLE001
            result = {"ok": False, "error": f"{type(exc).__name__}: {exc}"}
        _print_json(result)
        return 0 if result.get("ok") else 1

    if args.import_path:
        from . import transfer

        try:
            result = transfer.import_settings(args.import_path)
        except Exception as exc:  # noqa: BLE001
            result = {"ok": False, "error": f"{type(exc).__name__}: {exc}"}
        _print_json(result)
        return 0 if result.get("ok") else 1

    if args.check:
        from . import health

        try:
            result = health.check_target(args.check, config.load_config())
        except Exception as exc:  # noqa: BLE001
            result = {"id": "check", "title": args.check, "ok": False,
                      "state": "bad", "ms": 0,
                      "detail": f"{type(exc).__name__}: {exc}"}
        _print_json(result)
        return 0 if result.get("ok") else 1

    if args.health:
        from . import health, xray

        cfg = config.load_config()
        state = config.load_state()
        try:
            result = health.collect(
                cfg, status.collect(cfg), xray.status(),
                zapret_off=bool((state or {}).get("zapret_user_off")))
        except Exception as exc:  # noqa: BLE001
            result = {"checked": time.time(), "items": [], "verdict": "warn",
                      "error": f"{type(exc).__name__}: {exc}"}
        _print_json(result)
        return 0

    if args.history:
        from . import history

        _print_json(history.summary())
        return 0

    if args.routes_plan:
        from . import routes

        cfg = config.load_config()
        try:
            result = routes.plan(cfg)
        except Exception as exc:  # noqa: BLE001
            result = {"at": time.time(), "changes": 0,
                      "error": f"{type(exc).__name__}: {exc}"}
        _print_json(result)
        return 0

    if args.routes_rollback:
        from . import routes

        cfg = config.load_config()
        try:
            result = routes.rollback_last(cfg)
        except Exception as exc:  # noqa: BLE001
            result = {"ok": False, "error": f"{type(exc).__name__}: {exc}"}
        _print_json(result)
        return 0 if result.get("ok") else 1

    if args.route_audit:
        from . import routes

        cfg = config.load_config()
        try:
            result = routes.audit(cfg)
            if args.apply:
                routes.apply_audit(result, cfg)
        except Exception as exc:  # noqa: BLE001
            result = {"at": time.time(), "proxy": False, "items": [], "broken": [],
                      "error": f"{type(exc).__name__}: {exc}"}
        _print_json(result)
        return 0

    if args.updates:
        from . import updates

        cfg = config.load_config()
        state = config.load_state()
        try:
            result = updates.check_all(cfg, state)
        except Exception as exc:  # noqa: BLE001
            result = {"checked": time.time(), "components": {}, "outdated": [],
                      "error": f"{type(exc).__name__}: {exc}"}
        config.save_state(state)
        _print_json(result)
        return 0

    if args.status:
        try:
            result = status.collect(config.load_config())
        except Exception as exc:  # noqa: BLE001
            result = {"error": f"{type(exc).__name__}: {exc}"}
        _print_json(result)
        # Ненулевой код — сигнал скриптам, что статус собрать не удалось.
        return 1 if result.get("error") else 0

    if args.sweep_strategies:
        from . import strategy

        cfg = config.load_config()
        zapret_raw = str(cfg.get("zapret_dir") or "").strip()
        if not zapret_raw:
            print("Папка zapret не задана в конфиге.", flush=True)
            return 2
        zapret_dir = Path(zapret_raw)
        out = Path(args.out) if args.out else Path(config.config_dir() / "sweep-result.json")
        names = [n for n in args.bats.split(";") if n] or None
        report_path = Path(args.report) if args.report else None
        progress_state: dict = {}

        def write_progress() -> None:
            if report_path is None:
                return
            try:
                report_path.write_text(
                    json.dumps(progress_state, ensure_ascii=False), encoding="utf-8"
                )
            except OSError:
                pass

        def log(message: str) -> None:
            print(message, flush=True)
            progress_state["message"] = message
            progress_state["at"] = time.time()
            write_progress()

        def progress(payload: dict) -> None:
            progress_state.update(payload)
            progress_state["at"] = time.time()
            write_progress()

        if not zapret_dir.is_dir():
            print(f"Папка zapret не найдена: {zapret_dir}", flush=True)
            return 2
        if not strategy.actions.is_admin():
            print("Требуются права администратора.", flush=True)
            return 3

        report = strategy.sweep(
            zapret_dir,
            names or strategy.default_bats(zapret_dir),
            log=log,
            progress=progress,
        )
        if report.get("skipped"):
            # Чужой перебор уже идёт: своего результата нет. Ни отчёт, ни
            # прогресс не пишем — оба файла принадлежат живому перебору.
            print(report.get("error") or "Перебор уже идёт", flush=True)
            return 0
        strategy.write_report(report, out)
        progress_state["message"] = "Готово"
        progress_state["done"] = True
        write_progress()
        return 0

    engine = _ui_engine_from_args(args)
    if engine == "web":
        # WebView2 ждёт DPI-осведомлённый процесс до webview.start(): иначе
        # при масштабе 125–200% окно отрисуется мыльным.
        runtime.enable_dpi_awareness()
    return _run_tray(engine, mutex_name)


def _ui_engine_from_args(args) -> str:
    """Движок UI для запуска трея: флаг командной строки важнее конфига."""
    from . import config

    if getattr(args, "ui_web", False):
        return "web"
    if getattr(args, "ui_tk", False):
        return "tk"
    return config.normalise_ui_engine(config.load_config().get("ui_engine"))


if __name__ == "__main__":
    sys.exit(main())
