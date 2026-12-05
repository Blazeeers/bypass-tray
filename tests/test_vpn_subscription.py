"""Кэш узлов подписки: четыре состояния экрана и отсутствие URL в ответах.

Сеть не используется, каталог данных — временный. Запуск:
``python -m unittest tests.test_vpn_subscription -v``.
"""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import api, config, vpn_subscription  # noqa: E402

UUID = "11111111-2222-3333-4444-555555555555"
LINK = (f"vless://{UUID}@de.example.com:443?type=tcp&security=tls"
        f"&sni=de.example.com#DE")
LINK_TJ = ("trojan://secret@tj.example.com:443?security=tls"
           "&sni=tj.example.com#TJ")
URL = "https://sub.example.com/api/private-token"


class FakeApp:
    def __init__(self, cfg: dict | None = None) -> None:
        self.cfg = dict(cfg if cfg is not None else config.DEFAULTS)
        self.status = {}
        self.proxy = {"running": False, "server": ""}
        self.busy: dict = {}
        self.state: dict = {}
        self.servers: list = []
        self.health_report: dict = {}
        self.updates_report: dict = {}
        self.sweep: dict = {}
        self.updated_at = 0.0
        self._servers_loading = False


class SubscriptionStateTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        config.set_config_dir(Path(self.tmp.name))

    def tearDown(self) -> None:
        config.set_config_dir(None)
        self.tmp.cleanup()

    def instance(self, cfg: dict | None = None) -> tuple[api.Api, FakeApp]:
        app = FakeApp(cfg or {"xray_subscription": URL})
        return api.Api(app), app

    def test_saved_nodes_have_subscription_flag(self) -> None:
        vpn_subscription.save_links([LINK, LINK_TJ])
        instance, _app = self.instance()
        with mock.patch.object(api.xray, "saved_server", return_value=None):
            result = instance.action("vpn_servers", {})
        self.assertTrue(result["accepted"], result)
        self.assertEqual(result["subscription_state"], "saved")
        self.assertGreater(result["subscription_at"], 0)
        self.assertEqual(result["subscription_error"], "")
        nodes = [row for row in result["servers"] if row["subscription"]]
        self.assertEqual(len(nodes), 2)
        self.assertEqual([row["name"] for row in nodes], ["DE", "TJ"])
        self.assertEqual(nodes[0]["protocol"], "vless")
        self.assertEqual(nodes[0]["host"], "de.example.com")
        self.assertEqual(nodes[0]["port"], 443)

    def test_empty_when_no_cache(self) -> None:
        instance, _app = self.instance()
        with mock.patch.object(api.xray, "saved_server", return_value=None):
            result = instance.action("vpn_servers", {})
        self.assertEqual(result["subscription_state"], "empty")
        self.assertEqual(result["servers"], [])

    def test_failed_keeps_error_and_previous_nodes(self) -> None:
        vpn_subscription.save_links([LINK])
        vpn_subscription.save_failed("OSError")
        instance, _app = self.instance()
        with mock.patch.object(api.xray, "saved_server", return_value=None):
            result = instance.action("vpn_servers", {})
        self.assertEqual(result["subscription_state"], "failed")
        self.assertEqual(result["subscription_error"], "OSError")
        # Последние известные узлы остаются, чтобы список не мигал пустым.
        self.assertEqual(len(result["servers"]), 1)

    def test_loading_while_refresh_is_running(self) -> None:
        vpn_subscription.save_links([LINK])
        instance, app = self.instance()
        app._servers_loading = True
        with mock.patch.object(api.xray, "saved_server", return_value=None):
            result = instance.action("vpn_servers", {})
        self.assertEqual(result["subscription_state"], "loading")

    def test_url_and_links_never_reach_ui(self) -> None:
        vpn_subscription.save_links([LINK, LINK_TJ])
        instance, _app = self.instance()
        with mock.patch.object(api.xray, "saved_server", return_value=None):
            payload = instance.action("vpn_servers", {})
        text = json.dumps(payload, ensure_ascii=False)
        self.assertNotIn(URL, text)
        self.assertNotIn("vless://", text)
        self.assertNotIn("trojan://", text)
        self.assertNotIn("secret", text)

    def test_snapshot_has_no_subscription_url(self) -> None:
        vpn_subscription.save_links([LINK])
        instance, _app = self.instance()
        release = {"tag": "2.0.0", "asset": "", "url": "",
                   "checked_at": 1.0, "stale": False}
        with mock.patch.object(api.tun, "status", return_value={}), \
                mock.patch.object(api.status, "is_admin", return_value=False), \
                mock.patch.object(api.components, "latest_zapret_release",
                                  return_value=release):
            payload = instance.snapshot()
        text = json.dumps(payload, ensure_ascii=False, default=str)
        self.assertNotIn(URL, text)
        self.assertNotIn("vless://", text)


if __name__ == "__main__":
    unittest.main()
