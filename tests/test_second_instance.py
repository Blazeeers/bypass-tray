"""Второй экземпляр будит первый: именованное событие WinAPI без утечек.

Работающий трей держит хэндл события ``SHOW_EVENT_NAME``; второй экземпляр
открывает то же событие, ставит его и закрывает свой хэндл. Первый просыпается
в потоке-наблюдателе и открывает окно. Проверяем, что событие ставится и
дожидается, а хэндлы не копятся.

Запуск: ``python -m unittest discover -s tests -p "test_*.py"``.
"""

from __future__ import annotations

import os
import sys
import unittest
import uuid
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import runtime  # noqa: E402

#: ``EVENT_MODIFY_STATE`` — минимально нужный доступ для ``OpenEventW``.
_EVENT_MODIFY_STATE = 0x0002


def _handle_count() -> int:
    """Сколько хэндлов открыто у текущего процесса."""
    import ctypes
    from ctypes import wintypes

    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel32.GetCurrentProcess.restype = ctypes.c_void_p
    kernel32.GetProcessHandleCount.argtypes = [
        ctypes.c_void_p, ctypes.POINTER(wintypes.DWORD)]
    count = wintypes.DWORD(0)
    kernel32.GetProcessHandleCount(kernel32.GetCurrentProcess(),
                                   ctypes.byref(count))
    return int(count.value)


def _event_exists(name: str) -> bool:
    """Существует ли объект события с таким именем (открывается ли он)."""
    import ctypes
    from ctypes import wintypes

    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel32.OpenEventW.restype = ctypes.c_void_p
    kernel32.OpenEventW.argtypes = [
        wintypes.DWORD, wintypes.BOOL, wintypes.LPCWSTR]
    handle = kernel32.OpenEventW(_EVENT_MODIFY_STATE, False, name)
    if not handle:
        return False
    kernel32.CloseHandle(ctypes.c_void_p(handle))
    return True


@unittest.skipUnless(sys.platform.startswith("win"), "событие — WinAPI")
class ShowEventTests(unittest.TestCase):
    def setUp(self) -> None:
        # Своё имя на каждый тест: чужие хэндлы (работающий трей, другие
        # тесты) не должны влиять на существование объекта.
        self.name = (f"Local\\Blazeeers.BypassTray.test.{os.getpid()}."
                     f"{uuid.uuid4().hex[:8]}")

    def _create(self) -> int:
        handle = runtime.create_show_event(self.name)
        self.assertIsNotNone(handle)
        self.addCleanup(runtime.close_show_event, handle)
        return int(handle)

    def test_signal_wakes_waiter(self) -> None:
        handle = self._create()
        self.assertTrue(runtime.signal_show_event(self.name))
        self.assertTrue(runtime.wait_show_event(
            handle, 100, should_stop=lambda: False))
        # Событие авто-сбросное: второй раз ждать нечего, но и не висим —
        # should_stop выводит из цикла.
        self.assertFalse(runtime.wait_show_event(
            handle, 100, should_stop=lambda: True))

    def test_close_releases_event_object(self) -> None:
        handle = self._create()
        self.assertTrue(_event_exists(self.name))
        runtime.close_show_event(handle)
        self.assertFalse(_event_exists(self.name))

    def test_signal_and_wait_do_not_leak_handles(self) -> None:
        handle = self._create()
        before = _handle_count()
        for _ in range(20):
            self.assertTrue(runtime.signal_show_event(self.name))
            self.assertTrue(runtime.wait_show_event(
                handle, 100, should_stop=lambda: False))
        after = _handle_count()
        self.assertLessEqual(after - before, 2)


if __name__ == "__main__":
    unittest.main()
