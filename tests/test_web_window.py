"""Тесты фабрики панели: Tk, WebView2 и откат при отсутствии движка."""

from __future__ import annotations

import sys
import time
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import web_window  # noqa: E402
from tests.helpers import enable_test_mode  # noqa: E402

enable_test_mode()


class FactoryTests(unittest.TestCase):
    def setUp(self) -> None:
        enable_test_mode()

    def test_tk_engine_returns_tk_panel(self) -> None:
        sentinel = object()
        with mock.patch.object(web_window, "_make_tk",
                               return_value=sentinel) as make_tk:
            panel = web_window.make_panel("app", "tk")
        self.assertIs(panel, sentinel)
        make_tk.assert_called_once_with("app")

    def test_unknown_engine_is_treated_as_web(self) -> None:
        class App:
            cfg = {"theme_mode": "auto"}

        with mock.patch.object(web_window, "webview_available",
                               return_value=(True, "")):
            panel = web_window.make_panel(App(), "неизвестно")
        self.assertIsInstance(panel, web_window.WebPanel)

    def test_web_without_runtime_falls_back_with_reason(self) -> None:
        sentinel = type("Panel", (), {})()
        with mock.patch.object(web_window, "webview_available",
                               return_value=(False, "нет WebView2")), \
                mock.patch.object(web_window, "_make_tk",
                                  return_value=sentinel):
            panel = web_window.make_panel("app", "web")
        self.assertIs(panel, sentinel)
        self.assertEqual(panel.web_fallback_reason, "нет WebView2")

    def test_web_with_runtime_returns_web_panel(self) -> None:
        class App:
            cfg = {"theme_mode": "dark"}

        with mock.patch.object(web_window, "webview_available",
                               return_value=(True, "")):
            panel = web_window.make_panel(App(), "web")
        self.assertIsInstance(panel, web_window.WebPanel)
        self.assertEqual(panel.theme_mode(), "dark")


class WebPanelTests(unittest.TestCase):
    def setUp(self) -> None:
        enable_test_mode()

    def panel(self) -> web_window.WebPanel:
        class App:
            cfg = {"theme_mode": "auto"}

        return web_window.WebPanel(App())

    def test_public_surface(self) -> None:
        panel = self.panel()
        for name in ("open", "close", "show_settings", "theme_mode",
                     "set_theme_mode", "ask_yesno"):
            with self.subTest(name=name):
                self.assertTrue(callable(getattr(panel, name)))

    def test_set_theme_mode(self) -> None:
        panel = self.panel()
        panel.set_theme_mode("light")
        self.assertEqual(panel.theme_mode(), "light")
        panel.set_theme_mode("мусор")
        self.assertEqual(panel.theme_mode(), "auto")

    def test_ask_yesno_does_not_block(self) -> None:
        # Окна нет — диалог показать некуда: безопасный отказ вместо
        # молчаливого согласия (и запись причины в журнал).
        panel = self.panel()
        with mock.patch.object(web_window.activity, "log") as log:
            self.assertFalse(panel.ask_yesno("Тест", "Продолжить?"))
        log.assert_called_once()

    def test_close_without_window(self) -> None:
        self.panel().close()


class WebClosingTests(unittest.TestCase):
    def setUp(self) -> None:
        enable_test_mode()

    def panel(self, app, window=None):
        panel = web_window.WebPanel(app)
        if window is not None:
            panel._window = window
        return panel

    @staticmethod
    def window(hwnd: int = 0x1234):
        window = mock.Mock()
        window.native.Handle.ToInt64.return_value = hwnd
        return window

    @staticmethod
    def wait_for(predicate, timeout: float = 2.0) -> bool:
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            if predicate():
                return True
            time.sleep(0.01)
        return predicate()

    def test_closing_hides_window_instead_of_stopping_app(self) -> None:
        class App:
            cfg = {"theme_mode": "auto"}
            _shutting_down = False

            def stop(self):  # pragma: no cover - не должен вызываться
                raise AssertionError("крестик окна не завершает приложение")

        window = self.window(0x1234)
        panel = self.panel(App(), window)
        with mock.patch.object(panel, "_send_hide_hint") as hint, \
                mock.patch("ctypes.windll.user32.ShowWindow") as show_window:
            self.assertFalse(panel._on_closing())
            self.assertTrue(self.wait_for(lambda: hint.call_count == 1))
        show_window.assert_called_once_with(0x1234, web_window.SW_HIDE)
        window.hide.assert_not_called()
        self.assertEqual(panel.last_error, "")

    def test_closing_shows_hint_only_once(self) -> None:
        class App:
            cfg = {"theme_mode": "auto"}
            _shutting_down = False

        panel = self.panel(App(), self.window(0x2222))
        with mock.patch.object(panel, "_send_hide_hint") as hint, \
                mock.patch("ctypes.windll.user32.ShowWindow") as show_window:
            self.assertFalse(panel._on_closing())
            self.assertFalse(panel._on_closing())
            self.assertTrue(self.wait_for(lambda: hint.call_count >= 1))
            time.sleep(0.1)
        self.assertEqual(hint.call_count, 1)
        self.assertEqual(show_window.call_count, 2)
        self.assertEqual(show_window.call_args.args,
                         (0x2222, web_window.SW_HIDE))

    def test_hide_hint_text(self) -> None:
        class App:
            cfg = {"theme_mode": "auto"}

        panel = self.panel(App(), self.window())
        with mock.patch.object(panel, "_evaluate") as evaluate:
            panel._send_hide_hint()
        script = evaluate.call_args.args[0]
        self.assertIn("__bypassEmit('toast'", script)
        self.assertIn("Свёрнуто в трей", script)

    def test_closing_while_shutting_down_allows_close(self) -> None:
        class App:
            cfg = {"theme_mode": "auto"}
            _shutting_down = True

        window = self.window()
        panel = self.panel(App(), window)
        with mock.patch("ctypes.windll.user32.ShowWindow") as show_window:
            self.assertTrue(panel._on_closing())
        window.hide.assert_not_called()
        show_window.assert_not_called()

    def test_closing_without_window_allows_close(self) -> None:
        class App:
            cfg = {"theme_mode": "auto"}

        panel = self.panel(App())
        with mock.patch("ctypes.windll.user32.ShowWindow") as show_window:
            self.assertTrue(panel._on_closing())
        show_window.assert_not_called()

    def test_closing_without_hwnd_cancels_and_reports(self) -> None:
        class App:
            cfg = {"theme_mode": "auto"}
            _shutting_down = False

        window = mock.Mock()
        window.native = None
        panel = self.panel(App(), window)
        with mock.patch.object(web_window, "_find_window_hwnd",
                               return_value=0), \
                mock.patch("ctypes.windll.user32.ShowWindow") as show_window:
            self.assertFalse(panel._on_closing())
        show_window.assert_not_called()
        self.assertIn("найти окно", panel.last_error)

    def test_open_after_native_hide_uses_win32(self) -> None:
        class App:
            cfg = {"theme_mode": "auto"}

        window = self.window(0x3333)
        panel = self.panel(App(), window)
        panel._hidden_natively = True
        with mock.patch.object(web_window.runtime, "is_test_mode",
                               return_value=False), \
                mock.patch("ctypes.windll.user32.ShowWindow") as show_window, \
                mock.patch("ctypes.windll.user32.SetForegroundWindow") as fg:
            panel.open()
        show_window.assert_called_once_with(0x3333, web_window.SW_SHOW)
        fg.assert_called_once_with(0x3333)
        window.show.assert_not_called()
        self.assertEqual(panel.last_error, "")

    def test_first_open_uses_pywebview_show(self) -> None:
        class App:
            cfg = {"theme_mode": "auto"}

        window = self.window()
        panel = self.panel(App(), window)
        with mock.patch.object(web_window.runtime, "is_test_mode",
                               return_value=False), \
                mock.patch("ctypes.windll.user32.ShowWindow") as show_window:
            panel.open()
        window.show.assert_called_once_with()
        show_window.assert_not_called()


class TrayAppPanelTests(unittest.TestCase):
    def setUp(self) -> None:
        enable_test_mode()

    def test_tk_engine_builds_tk_panel_without_window(self) -> None:
        """TrayApp() в режиме tk не должен поднимать окно и webview."""
        from bypass_tray import app as app_module

        with mock.patch.object(app_module.config, "load_config",
                               return_value={"ui_engine": "tk"}), \
                mock.patch.object(app_module.health, "load_cache",
                                  return_value=None):
            tray = app_module.TrayApp()
        self.assertEqual(tray.ui_engine, "tk")
        self.assertFalse(getattr(tray.panel, "is_web", False))
        self.assertEqual(type(tray.panel).__name__, "Panel")


class AvailabilityTests(unittest.TestCase):
    def setUp(self) -> None:
        enable_test_mode()

    def test_missing_runtime(self) -> None:
        with mock.patch.object(web_window.bridge, "webview_runtime_present",
                               return_value=False):
            available, reason = web_window.webview_available()
        self.assertFalse(available)
        self.assertIn("WebView2", reason)

    def test_missing_pywebview(self) -> None:
        with mock.patch.object(web_window.bridge, "webview_runtime_present",
                               return_value=True), \
                mock.patch.object(web_window.importlib.util, "find_spec",
                                  return_value=None):
            available, reason = web_window.webview_available()
        self.assertFalse(available)
        self.assertIn("pywebview", reason)

    def test_available(self) -> None:
        with mock.patch.object(web_window.bridge, "webview_runtime_present",
                               return_value=True), \
                mock.patch.object(web_window.importlib.util, "find_spec",
                                  return_value=object()):
            self.assertEqual(web_window.webview_available(), (True, ""))


if __name__ == "__main__":
    unittest.main()
