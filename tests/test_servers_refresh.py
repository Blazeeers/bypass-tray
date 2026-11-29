"""Обновление списка серверов из подписки и суточный авто-перезапуск.

Сеть не трогается: ``fetch_subscription`` и ``probe_server`` подменяются,
каталог данных — временный. Запуск:
``python -m unittest discover -s tests -p "test_*.py"``.
"""

from __future__ import annotations

import json
import sys
import tempfile
import time
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import app, config, xray  # noqa: E402

UUID = "11111111-1111-1111-1111-111111111111"
LINK_A = f"vless://{UUID}@a.example.com:443#A"
LINK_B = f"vless://{UUID}@b.example.com:443#B"
CFG = {"xray_subscription": "https://sub.example/list"}


class RefreshServersTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        config.set_config_dir(Path(self.tmp.name))

    def tearDown(self) -> None:
        config.set_config_dir(None)
        self.tmp.cleanup()

    def refresh(self, links=None, latencies=None, error=None) -> dict:
        if error is not None:
            fetch = mock.Mock(side_effect=error)
        else:
            fetch = mock.Mock(return_value=list(links or []))

        def probe(server, timeout=5.0):
            table = latencies or {}
            return int(table.get(server["host"], -1))

        with mock.patch.object(xray, "fetch_subscription", fetch), \
                mock.patch.object(xray, "probe_server", side_effect=probe):
            return xray.refresh_servers(dict(CFG))

    def test_writes_file_with_at(self) -> None:
        before = time.time()
        result = self.refresh([LINK_A, LINK_B],
                              {"a.example.com": 10, "b.example.com": 40})
        self.assertTrue(result["ok"], result)
        self.assertEqual(result["count"], 2)
        data = json.loads(xray.servers_path().read_text(encoding="utf-8"))
        self.assertGreaterEqual(float(data["at"]), before)
        self.assertEqual([row["host"] for row in data["servers"]],
                         ["a.example.com", "b.example.com"])
        self.assertEqual(len(xray.cached_servers()), 2)

    def test_active_server_kept(self) -> None:
        xray._save_state(xray.parse_link(LINK_A), 10818)
        active_before = xray.saved_server()
        result = self.refresh([LINK_A, LINK_B],
                              {"a.example.com": 10, "b.example.com": 40})
        self.assertTrue(result["ok"], result)
        active_after = xray.saved_server()
        self.assertEqual(active_after["link"], active_before["link"])
        self.assertIn(LINK_A, [row["link"] for row in xray.cached_servers()])

    def test_download_error_keeps_old_file(self) -> None:
        old = {"at": 111.0, "servers": [
            {"name": "old", "host": "old.example.com", "port": 443,
             "latency": 5, "link": "vless://old"}]}
        xray.servers_path().write_text(
            json.dumps(old, ensure_ascii=False), encoding="utf-8")
        before = xray.servers_path().read_bytes()
        result = self.refresh(error=OSError("нет сети"))
        self.assertFalse(result["ok"], result)
        self.assertIn("подписка", result["error"])
        self.assertEqual(xray.servers_path().read_bytes(), before)

    def test_no_alive_keeps_old_file(self) -> None:
        old = {"at": 111.0, "servers": []}
        xray.servers_path().write_text(json.dumps(old), encoding="utf-8")
        before = xray.servers_path().read_bytes()
        result = self.refresh([LINK_A], {"a.example.com": -1})
        self.assertFalse(result["ok"], result)
        self.assertEqual(xray.servers_path().read_bytes(), before)

    def test_russian_server_not_saved(self) -> None:
        ru = f"vless://{UUID}@ru-yt.watchnode.shop:443#RU"
        result = self.refresh([ru, LINK_B],
                              {"ru-yt.watchnode.shop": 1,
                               "b.example.com": 40})
        self.assertTrue(result["ok"], result)
        self.assertEqual([row["host"] for row in xray.cached_servers()],
                         ["b.example.com"])


class AutoRefreshTests(unittest.TestCase):
    def tray(self, state=None) -> app.TrayApp:
        instance = app.TrayApp.__new__(app.TrayApp)
        instance.state = dict(state or {})
        instance.busy = {}
        instance._servers_loading = False
        instance.refresh_servers = mock.MagicMock(return_value=True)
        return instance

    def test_due_after_24h(self) -> None:
        instance = self.tray()
        now = time.time()
        with mock.patch.object(xray, "servers_at",
                               return_value=now - 25 * 3600):
            instance._maybe_refresh_servers()
        instance.refresh_servers.assert_called_once_with(notify=False)

    def test_fresh_list_is_skipped(self) -> None:
        instance = self.tray()
        now = time.time()
        with mock.patch.object(xray, "servers_at",
                               return_value=now - 3600):
            instance._maybe_refresh_servers()
        instance.refresh_servers.assert_not_called()

    def test_retry_not_more_than_hourly(self) -> None:
        now = time.time()
        instance = self.tray({"servers_last_try": now - 600})
        with mock.patch.object(xray, "servers_at",
                               return_value=now - 25 * 3600):
            instance._maybe_refresh_servers()
        instance.refresh_servers.assert_not_called()

        instance = self.tray({"servers_last_try": now - 2 * 3600})
        with mock.patch.object(xray, "servers_at",
                               return_value=now - 25 * 3600):
            instance._maybe_refresh_servers()
        instance.refresh_servers.assert_called_once_with(notify=False)

    def test_no_file_is_due(self) -> None:
        instance = self.tray()
        with mock.patch.object(xray, "servers_at", return_value=0.0):
            instance._maybe_refresh_servers()
        instance.refresh_servers.assert_called_once_with(notify=False)


if __name__ == "__main__":
    unittest.main()
