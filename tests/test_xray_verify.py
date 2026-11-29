"""Глубокая проверка туннеля: 128 КБ через прокси и отбор кандидатов.

Ловит «мёртвые после 16 КБ» серверы: TCP открыт и первые байты идут, но
передача обрывается. Сеть подменяется, реальных запросов нет. Запуск:
``python -m unittest discover -s tests -p "test_*.py"``.
"""

from __future__ import annotations

import sys
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import xray  # noqa: E402

UUID = "11111111-1111-1111-1111-111111111111"
LINK_A = f"vless://{UUID}@a.example.com:443#A"
LINK_B = f"vless://{UUID}@b.example.com:443#B"
ROWS = [
    {"name": "A", "host": "a.example.com", "port": 443,
     "latency": 10, "link": LINK_A},
    {"name": "B", "host": "b.example.com", "port": 443,
     "latency": 20, "link": LINK_B},
]


class FakeResponse:
    """Ответ, отдающий заранее заданные куски и затем ошибку/EOF."""

    def __init__(self, status: int, chunks: list[bytes],
                 error: BaseException | None = None):
        self.status = status
        self._chunks = list(chunks)
        self._error = error
        self.reads = 0

    def read(self, amount: int) -> bytes:
        self.reads += 1
        if self._chunks:
            return self._chunks.pop(0)
        if self._error is not None:
            raise self._error
        return b""


class FakeConnection:
    """Подмена ``http.client.HTTPSConnection``: запоминает туннель и запрос."""

    response: FakeResponse | None = None
    instances: list["FakeConnection"] = []

    def __init__(self, host, port, timeout=None, context=None):
        self.host = host
        self.port = port
        self.timeout = timeout
        self.tunnel = None
        self.requested = None
        self.closed = False
        FakeConnection.instances.append(self)

    def set_tunnel(self, host, port):
        self.tunnel = (host, port)

    def request(self, method, path, headers=None):
        self.requested = (method, path, headers)

    def getresponse(self):
        return FakeConnection.response

    def close(self):
        self.closed = True


class VerifyTests(unittest.TestCase):
    def verify(self, response: FakeResponse, **kwargs) -> dict:
        FakeConnection.response = response
        FakeConnection.instances = []
        with mock.patch.object(xray, "is_running", return_value=True), \
                mock.patch.object(xray, "status",
                                  return_value={"port": 10818}), \
                mock.patch("http.client.HTTPSConnection", FakeConnection):
            return xray.verify(**kwargs)

    def test_full_transfer_is_ok(self) -> None:
        result = self.verify(FakeResponse(200, [
            b"x" * xray.VERIFY_CHUNK,
            b"x" * xray.VERIFY_CHUNK,
            b"x" * xray.VERIFY_CHUNK,
        ]))
        self.assertTrue(result["ok"], result)
        self.assertGreaterEqual(result["bytes"], xray.VERIFY_MIN_BYTES)
        self.assertEqual(result["status"], 200)
        connection = FakeConnection.instances[0]
        self.assertEqual(connection.tunnel, (xray.VERIFY_HOST, 443))
        self.assertEqual(connection.requested[0], "GET")
        self.assertEqual(connection.requested[1], xray.VERIFY_PATH)

    def test_interrupted_after_16k_is_failure(self) -> None:
        result = self.verify(FakeResponse(
            200, [b"x" * 16384], error=TimeoutError("обрыв")))
        self.assertFalse(result["ok"], result)
        self.assertEqual(result["bytes"], 16384)
        self.assertEqual(result["error"], "transfer interrupted")

    def test_server_error_is_failure(self) -> None:
        result = self.verify(FakeResponse(502, []))
        self.assertFalse(result["ok"], result)
        self.assertEqual(result["status"], 502)
        self.assertIn("502", result["error"])

    def test_short_body_is_failure(self) -> None:
        result = self.verify(FakeResponse(200, [b"x" * 16384]))
        self.assertFalse(result["ok"], result)
        self.assertEqual(result["bytes"], 16384)
        self.assertEqual(result["error"], "transfer interrupted")

    def test_not_connected(self) -> None:
        with mock.patch.object(xray, "is_running", return_value=False):
            result = xray.verify()
        self.assertFalse(result["ok"])
        self.assertEqual(result["error"], "не подключён")


class ApplyVerifiedTests(unittest.TestCase):
    def test_deep_verify_failure_marks_server_dead(self) -> None:
        with mock.patch.object(xray, "switch_to",
                               return_value={"ok": True, "port": 10818}), \
                mock.patch.object(xray, "verify",
                                  return_value={"ok": False,
                                                "error": "transfer interrupted"}), \
                mock.patch.object(xray.time, "sleep"):
            result = xray._apply_verified({"name": "A", "host": "a.example.com"})
        self.assertFalse(result["ok"])
        self.assertIn("не прошёл", result["error"])

    def test_deep_verify_success_marks_server_alive(self) -> None:
        with mock.patch.object(xray, "switch_to",
                               return_value={"ok": True, "port": 10818}), \
                mock.patch.object(xray, "verify",
                                  return_value={"ok": True, "bytes": 131072}):
            result = xray._apply_verified({"name": "A", "host": "a.example.com"})
        self.assertTrue(result["ok"], result)


class SwitchCandidatesTests(unittest.TestCase):
    def test_second_candidate_chosen_after_deep_failure(self) -> None:
        seen: list[str] = []

        def apply(server, cfg=None, **kwargs):
            seen.append(server["host"])
            if server["host"] == "a.example.com":
                return {"ok": False, "error": "transfer interrupted"}
            return {"ok": True, "host": server["host"]}

        with mock.patch.object(xray, "_apply_verified", side_effect=apply):
            result, attempted, used = xray._switch_candidates(
                [dict(row) for row in ROWS], set(), None, 3)
        self.assertTrue(result["ok"], result)
        self.assertEqual(seen, ["a.example.com", "b.example.com"])
        self.assertEqual(used, 2)
        self.assertIn("b.example.com", attempted)

    def test_all_candidates_fail(self) -> None:
        with mock.patch.object(xray, "cached_servers",
                               return_value=[dict(row) for row in ROWS]), \
                mock.patch.object(xray, "_apply_verified",
                                  return_value={"ok": False,
                                                "error": "transfer interrupted"}):
            result = xray._switch_server(exclude=set(), cfg={}, rescan=False)
        self.assertFalse(result["ok"])
        self.assertEqual(result["error"],
                         "нет сервера, проходящего проверку передачи")


if __name__ == "__main__":
    unittest.main()
