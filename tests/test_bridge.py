"""Тесты моста WebView2: очередь, единственный эмиттер, redact, реестр."""

from __future__ import annotations

import sys
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import bridge  # noqa: E402


class FakeWindow:
    def __init__(self, fail: bool = False, fail_first: int = 0) -> None:
        self.scripts: list[str] = []
        self.fail = fail
        self.fail_first = fail_first

    def evaluate_js(self, script: str) -> None:
        if self.fail_first > 0:
            self.fail_first -= 1
            raise RuntimeError("страница ещё грузится")
        if self.fail:
            raise RuntimeError("окно закрыто")
        self.scripts.append(script)


class FakeKey:
    def __init__(self, version: str) -> None:
        self.version = version

    def Close(self) -> None:
        pass


class FakeRegistry:
    """Мини-реестр: OpenKey отдаёт ключ с версией или падает."""

    HKEY_LOCAL_MACHINE = 1
    HKEY_CURRENT_USER = 2

    def __init__(self, version: str | None) -> None:
        self.version = version
        self.paths: list[str] = []

    def OpenKey(self, root, path):
        self.paths.append(path)
        if self.version is None:
            raise FileNotFoundError(path)
        return FakeKey(self.version)

    def QueryValueEx(self, key, name):
        if name == "pv":
            return (key.version, 1)
        raise FileNotFoundError(name)


class EmitTests(unittest.TestCase):
    def test_emit_reaches_window(self) -> None:
        window = FakeWindow()
        web = bridge.WebBridge(window)
        self.assertTrue(web.emit("toast", {"text": "привет"}))
        self.assertTrue(web.flush())
        self.assertEqual(len(window.scripts), 1)
        script = window.scripts[0]
        self.assertTrue(script.startswith("window.__bypassEmit("))
        self.assertIn('"event": "toast"', script)
        self.assertIn("привет", script)

    def test_state_throttled_by_signature(self) -> None:
        window = FakeWindow()
        web = bridge.WebBridge(window)
        self.assertTrue(web.emit("state", {"a": 1}))
        self.assertFalse(web.emit("state", {"a": 1}))
        self.assertTrue(web.emit("state", {"a": 2}))
        self.assertTrue(web.flush())
        self.assertEqual(len(window.scripts), 2)

    def test_non_state_events_not_throttled(self) -> None:
        window = FakeWindow()
        web = bridge.WebBridge(window)
        self.assertTrue(web.emit("job", {"id": "j-1"}))
        self.assertTrue(web.emit("job", {"id": "j-1"}))
        self.assertTrue(web.flush())
        self.assertEqual(len(window.scripts), 2)

    def test_evaluate_js_error_is_swallowed(self) -> None:
        web = bridge.WebBridge(FakeWindow(fail=True))
        self.assertTrue(web.emit("toast", {"text": "x"}))
        self.assertTrue(web.flush())
        self.assertEqual(web._pending, 0)

    def test_detach_drops_window(self) -> None:
        window = FakeWindow()
        web = bridge.WebBridge(window)
        web.detach()
        web.emit("toast", {"text": "x"})
        self.assertTrue(web.flush())
        self.assertEqual(window.scripts, [])

    def test_redact_before_emit(self) -> None:
        window = FakeWindow()
        web = bridge.WebBridge(window)
        with mock.patch.object(bridge.secrets, "redact_obj",
                               side_effect=lambda obj: {"token": "***"}):
            web.emit("toast", {"token": "секрет"})
        self.assertTrue(web.flush())
        script = window.scripts[0]
        self.assertIn("***", script)
        self.assertNotIn("секрет", script)


class EvalJsTests(unittest.TestCase):
    """Готовый скрипт из трея: та же очередь, повтор, отказ без окна.

    Регресс: прямой ``evaluate_js`` из потока трея вешал цикл окна, а мост
    должен либо доставить скрипт, либо честно сказать «не принято».
    """

    def test_script_reaches_window(self) -> None:
        window = FakeWindow()
        web = bridge.WebBridge(window)
        self.assertTrue(web.eval_js("window.__bypassGoto('settings');"))
        self.assertTrue(web.flush())
        self.assertEqual(window.scripts, ["window.__bypassGoto('settings');"])
        self.assertEqual(web._pending, 0)

    def test_empty_script_refused(self) -> None:
        web = bridge.WebBridge(FakeWindow())
        self.assertFalse(web.eval_js("   "))
        self.assertEqual(web._pending, 0)

    def test_refused_without_window(self) -> None:
        web = bridge.WebBridge(FakeWindow())
        web.detach()
        self.assertFalse(web.eval_js("1+1"))
        self.assertEqual(web._pending, 0)

    def test_retry_until_page_ready(self) -> None:
        window = FakeWindow(fail_first=2)
        web = bridge.WebBridge(window)
        self.assertTrue(web.eval_js("1+1", attempts=5, delay=0.01))
        self.assertTrue(web.flush(3.0))
        self.assertEqual(window.scripts, ["1+1"])

    def test_gives_up_after_attempts(self) -> None:
        window = FakeWindow(fail=True)
        web = bridge.WebBridge(window)
        self.assertTrue(web.eval_js("1+1", attempts=3, delay=0.01))
        self.assertTrue(web.flush(3.0))
        self.assertEqual(window.scripts, [])
        self.assertEqual(web._pending, 0)


class RegistryTests(unittest.TestCase):
    def test_detects_version(self) -> None:
        registry = FakeRegistry("120.0.2210.91")
        with mock.patch.object(bridge, "winreg", registry):
            self.assertEqual(bridge.detect_webview2(),
                             {"present": True, "version": "120.0.2210.91"})
            self.assertTrue(bridge.webview_runtime_present())
        self.assertIn("WOW6432Node", registry.paths[0])

    def test_missing_runtime(self) -> None:
        registry = FakeRegistry(None)
        with mock.patch.object(bridge, "winreg", registry):
            self.assertEqual(bridge.detect_webview2(),
                             {"present": False, "version": ""})
            self.assertFalse(bridge.webview_runtime_present())
        self.assertEqual(len(registry.paths), 2 * len(bridge.WEBVIEW2_KEYS))

    def test_present_without_version(self) -> None:
        registry = FakeRegistry(None)
        key = FakeKey("")
        registry.OpenKey = lambda root, path: key
        registry.QueryValueEx = lambda _key, _name: (_ for _ in ()).throw(
            FileNotFoundError(_name))
        with mock.patch.object(bridge, "winreg", registry):
            self.assertEqual(bridge.detect_webview2(),
                             {"present": True, "version": ""})

    def test_no_winreg(self) -> None:
        with mock.patch.object(bridge, "winreg", None):
            self.assertEqual(bridge.detect_webview2(),
                             {"present": False, "version": ""})
            self.assertFalse(bridge.webview_runtime_present())


if __name__ == "__main__":
    unittest.main()
