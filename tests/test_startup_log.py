"""Журнал запуска: путь, ротация, перехватчики исключений.

Проверяем то, из-за отсутствия чего пользователь видел «значок моргнул и
исчез»: файл журнала появляется в каталоге настроек, не растёт бесконечно,
и необработанные исключения главного потока, рабочих потоков и Tk попадают
в него, а не в несуществующую консоль.

Запуск: ``python -m unittest discover -s tests -p "test_*.py"``.
"""

from __future__ import annotations

import io
import sys
import tempfile
import threading
import unittest
from contextlib import redirect_stderr
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import config, startup_log  # noqa: E402


class StartupLogTests(unittest.TestCase):
    def setUp(self) -> None:
        # resolve(): set_config_dir нормализует путь, а mkdtemp в коротком
        # TEMP (8.3) вернул бы другое написание того же каталога.
        self.tmp = Path(tempfile.mkdtemp(prefix="bt-startup-log-")).resolve()
        config.set_config_dir(self.tmp)
        self.path = self.tmp / startup_log.LOG_NAME

    def tearDown(self) -> None:
        startup_log.set_verbose(False)
        config.set_config_dir(None)

    def text(self) -> str:
        return self.path.read_text(encoding="utf-8")

    def test_log_path_is_in_config_dir(self) -> None:
        self.assertEqual(startup_log.log_file(), self.path)
        startup_log.write("test", "привет")
        self.assertTrue(self.path.is_file())
        self.assertIn("[test] привет", self.text())

    def test_version_label(self) -> None:
        from bypass_tray import __version__

        self.assertEqual(startup_log.version(), __version__)

    def test_rotation_keeps_two_files(self) -> None:
        startup_log.write("test", "x" * (startup_log.MAX_BYTES + 10))
        startup_log.write("test", "после ротации")
        files = sorted(p.name for p in self.tmp.glob("startup.log*"))
        self.assertEqual(files, ["startup.log", "startup.log.1"])
        self.assertLess(self.path.stat().st_size, startup_log.MAX_BYTES)
        self.assertIn("после ротации", self.text())
        backup = self.tmp / "startup.log.1"
        self.assertIn("x" * 100, backup.read_text(encoding="utf-8"))

    def test_tail_returns_last_lines(self) -> None:
        for index in range(5):
            startup_log.write("test", f"строка {index}")
        tail = startup_log.tail(2)
        self.assertEqual(len(tail), 2)
        self.assertIn("строка 4", tail[-1])

    def test_verbose_mirrors_to_stderr(self) -> None:
        buffer = io.StringIO()
        startup_log.set_verbose(True)
        with redirect_stderr(buffer):
            startup_log.write("test", "громко")
        self.assertIn("громко", buffer.getvalue())

    def test_excepthook_records_traceback(self) -> None:
        originals = self._install_hooks()
        try:
            try:
                raise RuntimeError("бум")
            except RuntimeError:
                sys.excepthook(*sys.exc_info())
        finally:
            self._restore(originals)
        text = self.text()
        self.assertIn("[crash]", text)
        self.assertIn("RuntimeError: бум", text)
        self.assertIn("Traceback", text)

    def test_thread_excepthook_records_thread_name(self) -> None:
        originals = self._install_hooks()
        try:
            class Args:
                exc_type = ValueError
                exc_value = ValueError("поток упал")
                exc_traceback = None
                thread = threading.current_thread()

            threading.excepthook(Args())
        finally:
            self._restore(originals)
        text = self.text()
        self.assertIn(f"[thread:{threading.current_thread().name}]", text)
        self.assertIn("ValueError: поток упал", text)

    def test_thread_system_exit_is_not_an_error(self) -> None:
        originals = self._install_hooks()
        try:
            class Args:
                exc_type = SystemExit
                exc_value = SystemExit(0)
                exc_traceback = None
                thread = None

            threading.excepthook(Args())
        finally:
            self._restore(originals)
        self.assertFalse(self.path.exists() and "SystemExit" in self.text())

    def test_tk_callback_exception_is_recorded(self) -> None:
        originals = self._install_hooks()
        try:
            import tkinter

            tkinter.Tk.report_callback_exception(
                None, KeyError, KeyError("нет ключа"), None)
        finally:
            self._restore(originals)
        text = self.text()
        self.assertIn("[tk]", text)
        self.assertIn("KeyError", text)

    # ---- помощники: хуки глобальные, после теста возвращаем как было ----
    @staticmethod
    def _install_hooks():
        import tkinter

        originals = (sys.excepthook, threading.excepthook,
                     tkinter.Tk.report_callback_exception)
        startup_log.install_hooks()
        return originals

    @staticmethod
    def _restore(originals) -> None:
        import tkinter

        sys.excepthook, threading.excepthook, tk = originals
        tkinter.Tk.report_callback_exception = tk


if __name__ == "__main__":
    unittest.main()
