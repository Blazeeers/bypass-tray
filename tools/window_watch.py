"""Наблюдатель окон: не всплывает ли Tk во время GUI-тестов.

Опрашивает ``EnumWindows`` + ``IsWindowVisible`` каждые 200 мс и пишет в лог
только изменения: новые видимые окна верхнего уровня. Скрытые (``withdraw``)
окна не видны, поэтому любая строка с классом ``Tk``/``TkTopLevel`` в логе —
это мелькнувшее на экране окно теста.

Запуск: ``python tools/window_watch.py --log tools/out/window-watch.log --seconds 120``
Остановить раньше срока — создать ``--stop-file`` или завершить процесс.
"""

from __future__ import annotations

import argparse
import ctypes
import ctypes.wintypes as wintypes
import time
from pathlib import Path

POLL_SECONDS = 0.2
TK_CLASSES = {"tk", "tktoplevel"}


def _visible_windows() -> list[tuple[int, str, str]]:
    """Все видимые окна верхнего уровня: (hwnd, класс, заголовок)."""
    user32 = ctypes.windll.user32
    found: list[tuple[int, str, str]] = []

    @ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
    def _enum(hwnd, _lparam):
        if not user32.IsWindowVisible(hwnd):
            return True
        buf = ctypes.create_unicode_buffer(256)
        user32.GetClassNameW(hwnd, buf, 256)
        name = buf.value
        title_buf = ctypes.create_unicode_buffer(256)
        user32.GetWindowTextW(hwnd, title_buf, 256)
        found.append((int(hwnd), name, title_buf.value))
        return True

    user32.EnumWindows(_enum, 0)
    return found


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--log", required=True, help="файл лога")
    parser.add_argument("--seconds", type=float, default=120.0,
                        help="сколько секунд следить")
    parser.add_argument("--stop-file", default="",
                        help="выйти, как только появится этот файл")
    args = parser.parse_args()

    log_path = Path(args.log)
    log_path.parent.mkdir(parents=True, exist_ok=True)
    stop_path = Path(args.stop_file) if args.stop_file else None
    deadline = time.monotonic() + args.seconds

    seen: set[tuple[int, str]] = set()
    # Окна, уже висевшие на экране до прогона (открытое приложение, трей,
    # браузер), — не заслуга тестов. Запоминаем их без заголовков и считаем
    # только то, что появилось во время прогона.
    baseline = {(hwnd, cls) for hwnd, cls, _title in _visible_windows()}
    seen.update(baseline)
    polls = 0
    new_windows = 0
    tk_visible = 0
    with log_path.open("w", encoding="utf-8") as log:
        log.write(f"start {time.strftime('%Y-%m-%d %H:%M:%S')} "
                  f"pid={ctypes.windll.kernel32.GetCurrentProcessId()} "
                  f"baseline_windows={len(baseline)}\n")
        while time.monotonic() < deadline:
            if stop_path is not None and stop_path.exists():
                break
            polls += 1
            for hwnd, cls, title in _visible_windows():
                key = (hwnd, cls)
                if key in seen:
                    continue
                seen.add(key)
                new_windows += 1
                log.write(f"{time.strftime('%H:%M:%S')} visible "
                          f"hwnd={hwnd:#x} class={cls!r} title={title!r}\n")
                if cls.strip().lower() in TK_CLASSES:
                    tk_visible += 1
                    log.write("SUSPICIOUS: видимое окно Tk\n")
                log.flush()
            time.sleep(POLL_SECONDS)
        log.write(f"done polls={polls} windows_seen={new_windows} "
                  f"tk_visible={tk_visible}\n")
    return 1 if tk_visible else 0


if __name__ == "__main__":
    raise SystemExit(main())
