"""Безопасность web-панели: заголовки ответа, предел запросов и мост."""

from __future__ import annotations

import http.client
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import bridge, web_window  # noqa: E402


class StaticSecurityTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.root = Path(self.tmp.name) / "web"
        self.root.mkdir(parents=True)
        (self.root / "index.html").write_text(
            "<!doctype html><title>Обходы</title>", encoding="utf-8")
        self.server = web_window.StaticServer(self.root, token="abc123")
        self.server.start()
        self.addCleanup(self.tmp.cleanup)
        self.addCleanup(self.server.stop)

    def request(self, path: str = "/t/abc123/"):
        conn = http.client.HTTPConnection("127.0.0.1", self.server.port,
                                          timeout=5)
        try:
            conn.request("GET", path)
            response = conn.getresponse()
            body = response.read()
            headers = {name.lower(): value
                       for name, value in response.getheaders()}
            return response.status, body, headers
        finally:
            conn.close()

    def test_security_headers_present(self) -> None:
        status, _, headers = self.request()
        self.assertEqual(status, 200)
        self.assertEqual(headers["x-content-type-options"], "nosniff")
        self.assertEqual(headers["referrer-policy"], "no-referrer")
        csp = headers["content-security-policy"]
        self.assertIn("default-src 'self'", csp)
        self.assertIn("img-src 'self' data:", csp)
        self.assertIn("script-src 'self'", csp)

    def test_error_response_also_has_headers(self) -> None:
        status, _, headers = self.request("/t/abc123/no-such.js")
        self.assertEqual(status, 404)
        self.assertEqual(headers["x-content-type-options"], "nosniff")
        self.assertEqual(headers["referrer-policy"], "no-referrer")

    def test_busy_semaphore_returns_503(self) -> None:
        busy = mock.Mock()
        busy.acquire.return_value = False
        with mock.patch.object(web_window, "_REQUEST_SLOTS", busy):
            status, body, headers = self.request()
        self.assertEqual(status, 503)
        self.assertEqual(body, b"busy")
        self.assertEqual(headers["cache-control"], "no-store")
        busy.acquire.assert_called_once_with(blocking=False)


class BridgeSerializeTests(unittest.TestCase):
    class Window:
        def __init__(self) -> None:
            self.scripts: list[str] = []

        def evaluate_js(self, script: str) -> None:
            self.scripts.append(script)

    def test_emit_survives_unserializable_payload(self) -> None:
        window = self.Window()
        web = bridge.WebBridge(window)
        loop: list = []
        loop.append(loop)  # циклическая структура: json.dumps её не возьмёт
        self.assertTrue(web.emit("state", {"loop": loop}))
        self.assertTrue(web.flush())
        self.assertEqual(len(window.scripts), 1)
        self.assertIn("bridge-error", window.scripts[0])
        self.assertIn('"error":"serialize"', window.scripts[0])


if __name__ == "__main__":
    unittest.main()
