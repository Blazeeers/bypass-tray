"""Журнал запуска: ``%APPDATA%\\bypass-tray\\startup.log``.

Окно могло не появиться, а исключение в daemon-потоке — исчезнуть вместе с
процессом. Поэтому журнал ставится первым делом в ``main()``, до импорта
тяжёлых модулей, и перехватывает непойманные исключения главного потока,
фоновых потоков и обработчиков Tk.

Ротация — по размеру: ``startup.log`` и один предыдущий ``startup.log.1``
(всего 2 файла). Журнал не должен ронять приложение: сбой записи только
подавляется молча (или пишется в stderr при ``--verbose``).
"""

from __future__ import annotations

import os
import sys
import threading
import time
import traceback
from pathlib import Path

LOG_NAME = "startup.log"

#: Предел одного файла перед ротацией и сколько файлов оставлять всего.
MAX_BYTES = 256 * 1024
BACKUP_COUNT = 2

_LOCK = threading.Lock()
_VERBOSE = False


def version() -> str:
    """Версия приложения — без импорта тяжёлых модулей."""
    from . import __version__

    return __version__


def log_file() -> Path:
    """Путь журнала: рядом с ``config.json``, каталог берётся в момент вызова."""
    from . import config

    return config.config_dir() / LOG_NAME


def set_verbose(enabled: bool = True) -> None:
    """Дублировать записи журнала в stderr (режим ``--verbose``)."""
    global _VERBOSE
    _VERBOSE = bool(enabled)


def _rotate(path: Path) -> None:
    """Отодвигает текущий файл в ``.1``, сохраняя не больше ``BACKUP_COUNT``.

    Сбой ротации не мешает записи: если файл занят читателем, дописываем
    в текущий, а не теряем строку.
    """
    backup = path.with_name(path.name + ".1")
    try:
        backup.unlink(missing_ok=True)
        os.replace(path, backup)
    except OSError:
        return


def write(tag: str, text: str) -> None:
    """Дописывает строку журнала; ``tag`` — источник (``main``, ``tray``, …)."""
    line = (f"{time.strftime('%Y-%m-%d %H:%M:%S')} [{tag}] "
            f"{str(text).rstrip()}\n")
    path = log_file()
    with _LOCK:
        try:
            if path.is_file() and path.stat().st_size >= MAX_BYTES:
                _rotate(path)
            with path.open("a", encoding="utf-8") as stream:
                stream.write(line)
        except OSError:
            # Журнал — диагностика, а не условие запуска: падать нельзя.
            if _VERBOSE:
                _echo("startup.log: запись не удалась\n")
    if _VERBOSE:
        _echo(line)


def _echo(text: str) -> None:
    """Строка в консоль; при console=False ``stderr`` может отсутствовать."""
    stream = sys.stderr
    if stream is None:
        return
    try:
        stream.write(text)
        stream.flush()
    except (OSError, ValueError):
        return


def tail(count: int = 20) -> list[str]:
    """Последние ``count`` строк журнала; нет файла — пустой список."""
    path = log_file()
    try:
        text = path.read_text(encoding="utf-8", errors="replace")
    except OSError:
        return []
    lines = text.splitlines()
    return lines[-count:] if count > 0 else []


def _exception_text(exc_type, exc, tb) -> str:
    return "".join(traceback.format_exception(exc_type, exc, tb)).strip()


def _excepthook(exc_type, exc, tb) -> None:
    write("crash", _exception_text(exc_type, exc, tb))


def _thread_excepthook(args) -> None:
    # SystemExit в потоке — штатное завершение, а не сбой.
    if args.exc_type is SystemExit:
        return
    name = args.thread.name if args.thread is not None else "?"
    write(f"thread:{name}",
          _exception_text(args.exc_type, args.exc_value, args.exc_traceback))


def _tk_exception(self, exc, value, tb) -> None:
    write("tk", _exception_text(exc, value, tb))


def install_hooks(verbose: bool = False) -> None:
    """Ставит перехватчики исключений. Вызывать первым делом в ``main()``."""
    set_verbose(verbose)
    sys.excepthook = _excepthook
    if hasattr(threading, "excepthook"):
        threading.excepthook = _thread_excepthook
    try:
        import tkinter
    except ImportError:
        return
    except Exception:  # noqa: BLE001 - среда без рабочего Tk: хука нет
        return
    try:
        tkinter.Tk.report_callback_exception = _tk_exception
    except AttributeError:
        return
