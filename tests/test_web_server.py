"""Статический сервер WebPanel: токен в пути, 404, защита от ``..``, MIME."""

from __future__ import annotations

import http.client
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import web_window  # noqa: E402


class StaticServerTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.root = Path(self.tmp.name) / "web"
        (self.root / "css").mkdir(parents=True)
        (self.root / "js").mkdir()
        (self.root / "index.html").write_text(
            "<!doctype html><title>Обходы</title>", encoding="utf-8")
        (self.root / "css" / "tokens.css").write_text(
            ":root{--bg:#121417}", encoding="utf-8")
        (self.root / "js" / "app.js").write_text(
            "export const x = 1;", encoding="utf-8")
        (self.root / "img.svg").write_text(
            "<svg xmlns='http://www.w3.org/2000/svg'></svg>", encoding="utf-8")
        (self.root / "font.woff2").write_bytes(b"\x00\x01")
        (Path(self.tmp.name) / "secret.txt").write_text(
            "не отдавать", encoding="utf-8")
        self.server = web_window.StaticServer(self.root, token="abc123")
        self.server.start()
        self.addCleanup(self.tmp.cleanup)
        self.addCleanup(self.server.stop)

    def request(self, path: str, method: str = "GET"):
        conn = http.client.HTTPConnection("127.0.0.1", self.server.port,
                                          timeout=5)
        try:
            conn.request(method, path)
            response = conn.getresponse()
            body = response.read()
            headers = {name.lower(): value
                       for name, value in response.getheaders()}
            return response.status, body, headers
        finally:
            conn.close()

    def test_binds_loopback_only(self) -> None:
        self.assertEqual(self.server._httpd.server_address[0], "127.0.0.1")

    def test_token_path_serves_index(self) -> None:
        status, body, headers = self.request("/t/abc123/")
        self.assertEqual(status, 200)
        self.assertIn("Обходы".encode("utf-8"), body)
        self.assertEqual(headers["content-type"], "text/html; charset=utf-8")
        self.assertEqual(headers["cache-control"], "no-store")

    def test_explicit_index_and_mime(self) -> None:
        status, _, headers = self.request("/t/abc123/index.html")
        self.assertEqual(status, 200)
        self.assertEqual(headers["content-type"], "text/html; charset=utf-8")
        status, _, headers = self.request("/t/abc123/css/tokens.css")
        self.assertEqual(status, 200)
        self.assertEqual(headers["content-type"], "text/css; charset=utf-8")
        status, _, headers = self.request("/t/abc123/js/app.js")
        self.assertEqual(status, 200)
        self.assertEqual(headers["content-type"],
                         "text/javascript; charset=utf-8")
        status, _, headers = self.request("/t/abc123/img.svg")
        self.assertEqual(headers["content-type"], "image/svg+xml")
        status, _, headers = self.request("/t/abc123/font.woff2")
        self.assertEqual(headers["content-type"], "font/woff2")

    def test_head_has_no_body(self) -> None:
        status, body, headers = self.request("/t/abc123/index.html", "HEAD")
        self.assertEqual(status, 200)
        self.assertEqual(body, b"")
        self.assertGreater(int(headers["content-length"]), 0)

    def test_foreign_paths_are_404(self) -> None:
        for path in ("/", "/index.html", "/t/wrong/index.html",
                     "/t/abc123", "/favicon.ico"):
            with self.subTest(path=path):
                status, _, headers = self.request(path)
                self.assertEqual(status, 404)
                self.assertEqual(headers["cache-control"], "no-store")

    def test_traversal_is_blocked(self) -> None:
        for path in ("/t/abc123/../secret.txt",
                     "/t/abc123/%2e%2e/secret.txt",
                     "/t/abc123/..%2fsecret.txt",
                     "/t/abc123/css/../../secret.txt"):
            with self.subTest(path=path):
                status, body, _ = self.request(path)
                self.assertEqual(status, 404)
                self.assertNotIn("не отдавать".encode("utf-8"), body)

    def test_missing_file_is_404(self) -> None:
        status, _, _ = self.request("/t/abc123/no-such-file.js")
        self.assertEqual(status, 404)

    def test_token_is_random_per_server(self) -> None:
        other = web_window.StaticServer(self.root)
        try:
            self.assertNotEqual(other.token, self.server.token)
            self.assertEqual(len(other.token), 32)
        finally:
            other.stop()


class WebRootTests(unittest.TestCase):
    def test_dev_root_has_index(self) -> None:
        root = web_window.web_root()
        self.assertTrue((root / "index.html").is_file())
        self.assertTrue((root / "css" / "tokens.css").is_file())
        self.assertTrue((root / "js" / "app.js").is_file())


if __name__ == "__main__":
    unittest.main()
