"""Среда выполнения: исходники или собранный ``.exe`` (PyInstaller).

Приложение одинаково работает и из исходников (`python -m bypass_tray`), и из
собранного одним файлом `bypass-tray.exe`. Различия собраны здесь:

* :func:`is_frozen` — запущено ли из ``.exe``;
* :func:`data_dir` — постоянная папка приложения в профиле пользователя
  (скачанные компоненты, ядро Xray) — она переживает перезапуск, в отличие от
  временной распаковки ``_MEIPASS``;
* :func:`module_argv` — как запустить это же приложение отдельным процессом
  (для сторожа Happ и перебора стратегий): в ``.exe`` это сам файл, в исходниках —
  ``python -m bypass_tray``.
"""

from __future__ import annotations

import os
import sys
from pathlib import Path

APP_NAME = "bypass-tray"

#: Событие «покажи окно»: второй экземпляр сигналит им первому, у которого
#: окно спрятано в трей. Имя фиксировано на пользователя, как и мьютекс.
SHOW_EVENT_NAME = "Local\\Blazeeers.BypassTray.show"

#: Коды ``WaitForSingleObject``.
_WAIT_OBJECT_0 = 0x00000000
_WAIT_FAILED = 0xFFFFFFFF


def is_frozen() -> bool:
    """True, когда запущено из собранного PyInstaller-файла."""
    return bool(getattr(sys, "frozen", False))


def is_test_mode() -> bool:
    """True в тестовом прогоне: окна не показываются на экране.

    Тесты строят настоящие панели в Tk, но показывать их пользователю нельзя:
    иначе при каждом прогоне поверх трея мелькает окно «Обходы». Режим
    включается переменной ``BYPASS_TRAY_TEST=1`` (тесты и помощники) либо
    самим запуском ``python -m unittest``: в ``sys.argv[0]`` тогда стоит
    ``unittest/__main__.py``. В собранном приложении оба признака ложны.
    """
    value = os.environ.get("BYPASS_TRAY_TEST", "").strip().lower()
    if value in ("1", "true", "yes", "on"):
        return True
    if os.environ.get("PYTEST_CURRENT_TEST"):
        return True
    return any("unittest" in str(arg) for arg in getattr(sys, "argv", ()))


def executable() -> str:
    """Путь к текущему исполняемому файлу (python или bypass-tray.exe)."""
    return sys.executable


def data_dir() -> Path:
    """Постоянная папка приложения в профиле пользователя.

    На Windows — ``%LOCALAPPDATA%\\bypass-tray`` (права администратора не
    нужны). Здесь лежат скачанные zapret, tg-ws-proxy и ядро Xray.
    """
    if sys.platform.startswith("win"):
        base = os.environ.get("LOCALAPPDATA")
        if not base:
            base = str(Path(os.environ.get("USERPROFILE") or Path.home())
                       / "AppData" / "Local")
        root = Path(base)
    else:  # pragma: no cover - приложение рассчитано на Windows
        root = Path(os.environ.get("XDG_DATA_HOME") or (Path.home() / ".local" / "share"))
    directory = root / APP_NAME
    directory.mkdir(parents=True, exist_ok=True)
    return directory


def module_argv(*args: str) -> list[str]:
    """Команда для запуска этого же приложения отдельным процессом.

    В собранном ``.exe`` запускается сам файл с аргументами; в исходниках —
    ``python -m bypass_tray``.
    """
    if is_frozen():
        return [executable(), *args]
    return [executable(), "-m", "bypass_tray", *args]


def project_dir() -> Path | None:
    """Корень исходников, если запущено из них; иначе ``None``."""
    if is_frozen():
        return None
    return Path(__file__).resolve().parents[2]


def ensure_streams() -> None:
    """Гарантирует наличие ``stdout``/``stderr``.

    У собранного без консоли ``.exe`` (PyInstaller, ``console=False``) потоки
    равны ``None``, и любой ``print()`` падал бы. Перенаправляем в «никуда»:
    сообщения всё равно идут в логи/файлы, а дочерние режимы (перебор стратегий,
    сторож) продолжают работать.
    """
    if sys.stdout is None:
        sys.stdout = open(os.devnull, "w", encoding="utf-8")  # noqa: SIM115
    if sys.stderr is None:
        sys.stderr = open(os.devnull, "w", encoding="utf-8")  # noqa: SIM115


def create_show_event(name: str = SHOW_EVENT_NAME) -> int | None:
    """Создаёт (или открывает существующее) событие показа окна.

    ``None`` — событие создать не удалось: вызывающий пишет причину в журнал
    и продолжает обычный запуск без него.
    """
    if not sys.platform.startswith("win"):
        return None
    try:
        import ctypes
        from ctypes import wintypes

        kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel32.CreateEventW.restype = ctypes.c_void_p
        kernel32.CreateEventW.argtypes = [
            wintypes.LPVOID, wintypes.BOOL, wintypes.BOOL, wintypes.LPCWSTR]
        handle = kernel32.CreateEventW(None, False, False, name)
        return int(handle) if handle else None
    except Exception:  # noqa: BLE001 - WinAPI недоступен: работаем без события
        return None


def close_show_event(handle) -> None:
    if not handle or not sys.platform.startswith("win"):
        return
    try:
        import ctypes

        ctypes.windll.kernel32.CloseHandle(ctypes.c_void_p(int(handle)))
    except Exception:  # noqa: BLE001 - закрытие при выходе не должно падать
        return


def signal_show_event(name: str = SHOW_EVENT_NAME) -> bool:
    """Будит первый экземпляр: показать окно. ``False`` — события нет."""
    handle = create_show_event(name)
    if handle is None:
        return False
    try:
        import ctypes

        return bool(ctypes.windll.kernel32.SetEvent(ctypes.c_void_p(handle)))
    except Exception:  # noqa: BLE001
        return False
    finally:
        close_show_event(handle)


def wait_show_event(handle, interval_ms: int = 1000,
                    should_stop=None) -> bool:
    """Ждёт событие показа окна; ``True`` — его подали.

    Ждём кусками по ``interval_ms``, а не вечно: вызывающий поток должен
    уметь выйти по ``should_stop``, когда приложение закрывается.
    """
    if not handle or not sys.platform.startswith("win"):
        return False
    try:
        import ctypes
        from ctypes import wintypes

        kernel32 = ctypes.windll.kernel32
        kernel32.WaitForSingleObject.restype = wintypes.DWORD
        kernel32.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
        while True:
            if should_stop is not None and should_stop():
                return False
            result = kernel32.WaitForSingleObject(
                wintypes.HANDLE(int(handle)), int(interval_ms))
            if result == _WAIT_OBJECT_0:
                return True
            if result == _WAIT_FAILED:
                return False
    except Exception:  # noqa: BLE001
        return False


def enable_dpi_awareness() -> bool:
    """Делает процесс DPI-осведомлённым, чтобы панель не размывалась.

    Без этого Windows при масштабе 125–200% растягивает готовую картинку
    окна, и интерфейс вместе со значками выглядит мыльным. Контекст ``-4`` —
    per-monitor v2. Если осведомлённость уже задана (повторный вызов,
    манифест) или Windows старше 10 1703, вызов просто не удаётся: это не
    ошибка, работаем дальше.
    """
    if not sys.platform.startswith("win"):
        return False
    try:
        import ctypes

        user32 = ctypes.windll.user32
        # Типы задаются явно: без argtypes ctypes передаст 32-битный int,
        # а API ждёт значение размером с HANDLE.
        user32.SetProcessDpiAwarenessContext.argtypes = [ctypes.c_void_p]
        user32.SetProcessDpiAwarenessContext.restype = ctypes.c_bool
        return bool(user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4)))
    except Exception:  # noqa: BLE001
        return False
