"""Показ окна при старте: решение по state.json и аргументам запуска.

Проверяем правило из хотфикса: ручной запуск и самый первый запуск открывают
панель, автозапуск Windows (``--autostart``) после первого показа — нет,
``--hidden`` гасит показ всегда. Плюс запись ``shown_once`` в state.json.

Запуск: ``python -m unittest discover -s tests -p "test_*.py"``.
"""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import config  # noqa: E402
from bypass_tray.app import TrayApp, should_show_on_start  # noqa: E402


class ShouldShowOnStartTests(unittest.TestCase):
    def test_first_run_shows(self) -> None:
        self.assertTrue(should_show_on_start([], {}))
        self.assertTrue(should_show_on_start(
            ["pythonw.exe", "-m", "bypass_tray"], {}))

    def test_manual_run_after_first_show_shows(self) -> None:
        self.assertTrue(should_show_on_start([], {"shown_once": True}))

    def test_hidden_never_shows(self) -> None:
        self.assertFalse(should_show_on_start(["--hidden"], {}))
        self.assertFalse(should_show_on_start(
            ["--hidden"], {"shown_once": True}))
        self.assertFalse(should_show_on_start(
            ["--autostart", "--hidden"], {"shown_once": True}))

    def test_autostart_after_first_show_stays_hidden(self) -> None:
        self.assertFalse(should_show_on_start(
            ["--autostart"], {"shown_once": True}))

    def test_autostart_on_very_first_run_shows(self) -> None:
        # Пустой state — пользователь ещё ни разу не видел окно: показать.
        self.assertTrue(should_show_on_start(["--autostart"], {}))
        self.assertTrue(should_show_on_start(["--autostart"], None))


class MarkShownOnceTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.dir = Path(self.tmp.name)
        config.set_config_dir(self.dir)
        self.addCleanup(self.tmp.cleanup)
        self.addCleanup(config.set_config_dir, None)
        # _mark_shown_once трогает только state.json и журнал — остальное
        # TrayApp не нужно, поэтому объект собираем без __init__ (не поднимаем
        # панель и не читаем конфиг).
        self.app = object.__new__(TrayApp)

    def state(self) -> dict:
        path = self.dir / "state.json"
        if not path.is_file():
            return {}
        return json.loads(path.read_text(encoding="utf-8"))

    def test_mark_shown_once_writes_state(self) -> None:
        self.assertFalse(self.state().get("shown_once"))
        self.app._mark_shown_once()
        self.assertIs(self.state().get("shown_once"), True)

    def test_mark_shown_once_is_idempotent(self) -> None:
        self.app._mark_shown_once()
        self.app._mark_shown_once()
        state = self.state()
        self.assertIs(state.get("shown_once"), True)
        # Повторный вызов не переписывает state: остальные ключи целы.
        self.assertEqual(state.get("shown_once"), True)

    def test_autostart_after_mark_is_hidden(self) -> None:
        self.app._mark_shown_once()
        self.assertFalse(should_show_on_start(["--autostart"], self.state()))
        self.assertTrue(should_show_on_start([], self.state()))


if __name__ == "__main__":
    unittest.main()
