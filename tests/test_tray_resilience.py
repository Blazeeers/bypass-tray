"""Иконка трея упала: повторы, журнал и окно как последний шанс.

Раньше исключение в цикле ``pystray`` глоталось: значок исчезал, окно было
спрятано — управлять приложением становилось нечем. Теперь ``_tray_worker``
поднимает иконку до трёх раз, пишет traceback в startup.log, а при полном
провале открывает окно.

Запуск: ``python -m unittest discover -s tests -p "test_*.py"``.
"""

from __future__ import annotations

import inspect
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import app as app_module  # noqa: E402
from bypass_tray import config, startup_log  # noqa: E402
from bypass_tray.app import TRAY_RUN_ATTEMPTS, TrayApp  # noqa: E402


class DeadIcon:
    """Иконка, чей ``run()`` падает сразу — как сломанный pystray."""

    def __init__(self) -> None:
        self.calls = 0

    def run(self) -> None:
        self.calls += 1
        raise RuntimeError("иконка не поднялась")


class FakePanel:
    def __init__(self) -> None:
        self.opens = 0

    def open(self) -> None:
        self.opens += 1


class TrayWorkerTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        config.set_config_dir(Path(self.tmp.name))
        self.addCleanup(self.tmp.cleanup)
        self.addCleanup(config.set_config_dir, None)
        # Только то, что нужно _tray_worker: ни панели, ни конфига.
        self.app = object.__new__(TrayApp)
        self.icon = DeadIcon()
        self.panel = FakePanel()
        self.app._icon = self.icon
        self.app.panel = self.panel
        self.app._shutting_down = False

    def test_three_attempts_then_window(self) -> None:
        # Пауза между попытками не нужна: проверяем число попыток, не время.
        with mock.patch.object(app_module, "TRAY_RETRY_DELAY", 0):
            self.app._tray_worker()
        self.assertEqual(self.icon.calls, TRAY_RUN_ATTEMPTS)
        self.assertGreaterEqual(self.panel.opens, 1)
        text = "\n".join(startup_log.tail(60))
        self.assertIn("Traceback", text)
        self.assertIn("иконка упала", text)
        self.assertIn("RuntimeError: иконка не поднялась", text)
        self.assertIn("открываю окно", text)

    def test_shutting_down_stops_retries(self) -> None:
        self.app._shutting_down = True
        with mock.patch.object(app_module, "TRAY_RETRY_DELAY", 0):
            self.app._tray_worker()
        self.assertEqual(self.icon.calls, 0)
        self.assertEqual(self.panel.opens, 0)

    def test_no_silent_swallow_in_worker(self) -> None:
        # Падение иконки обязано быть видно: ни «except: pass», ни запуска
        # в отвязанном потоке без присмотра.
        source = inspect.getsource(TrayApp._tray_worker)
        self.assertNotIn("except: pass", source)
        self.assertNotIn("except Exception: pass", source)
        self.assertNotIn("run_detached", source)


if __name__ == "__main__":
    unittest.main()
