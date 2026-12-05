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
    def __init__(self, fail: bool = False) -> None:
        self.scripts: list[str] = []
        self.fail = fail

    def evaluate_js(self, script: str) -> None:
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
