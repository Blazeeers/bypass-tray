"""Настройки Telegram для клиента: SOCKS5 Xray и MTProto tg-ws-proxy.

Запуск: ``python -m unittest discover -s tests -p "test_*.py"``.
"""

from __future__ import annotations

import json
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import (  # noqa: E402
    activity, api, config, telegram_config,
)

#: 32 hex из ``config.json`` и ожидаемый fake-TLS секрет (``dd`` + hex).
HEX32 = "0123456789abcdef0123456789abcdef"
SECRET = "dd" + HEX32
#: Секрет из журнала моста — другой, чтобы отличить источники.
LOG_HEX = "abcdefabcdefabcdefabcdefabcdef12"
LOG_SECRET = "dd" + LOG_HEX


class XrayTests(unittest.TestCase):
    def test_noauth_loopback(self) -> None:
        with mock.patch.object(telegram_config, "port_open",
                               return_value=True) as opened:
            block = telegram_config.xray_proxy({"xray_port": 10818})
        self.assertEqual(block["host"], "127.0.0.1")
        self.assertEqual(block["port"], 10818)
        self.assertIsNone(block["username"])
        self.assertIsNone(block["password"])
        self.assertIs(block["running"], True)
        opened.assert_called_once_with(10818)

    def test_bad_port_falls_back(self) -> None:
        with mock.patch.object(telegram_config, "port_open", return_value=False):
            block = telegram_config.xray_proxy({"xray_port": "мусор"})
        self.assertEqual(block["port"], 10818)
        self.assertIs(block["running"], False)


class TgwsFileTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.appdata = Path(self.tmp.name)
        self.dir = self.appdata / "TgWsProxy"
        self.dir.mkdir()
        patcher = mock.patch.dict(os.environ, {"APPDATA": str(self.appdata)})
        patcher.start()
        self.addCleanup(patcher.stop)

    def test_secret_from_config(self) -> None:
        (self.dir / "config.json").write_text(json.dumps({
            "secret": HEX32,
            "host": "127.0.0.1",
            "port": 1443,
        }), encoding="utf-8")
        with mock.patch.object(telegram_config, "port_open", return_value=True):
            block = telegram_config.tgws_proxy({"tgws_port": 1443})
        self.assertEqual(block["secret"], SECRET)
        self.assertEqual(block["host"], "127.0.0.1")
        self.assertEqual(block["port"], 1443)
        self.assertEqual(block["link"],
                         f"tg://proxy?server=127.0.0.1&port=1443&secret={SECRET}")
        self.assertIs(block["running"], True)

    def test_ready_secret_is_kept(self) -> None:
        (self.dir / "config.json").write_text(json.dumps({
            "secret": SECRET, "port": 1555,
        }), encoding="utf-8")
        with mock.patch.object(telegram_config, "port_open", return_value=False):
            block = telegram_config.tgws_proxy({})
        self.assertEqual(block["secret"], SECRET)
        self.assertEqual(block["port"], 1555)
        # 0.0.0.0 — адрес прослушивания; для клиента это петля.
        self.assertEqual(block["host"], "127.0.0.1")

    def test_secret_from_log_when_config_missing(self) -> None:
        (self.dir / "proxy.log").write_text(
            "start\n"
            f"proxy link: tg://proxy?server=127.0.0.1&port=1443&secret={LOG_SECRET}\n",
            encoding="utf-8")
        with mock.patch.object(telegram_config, "port_open", return_value=False):
            block = telegram_config.tgws_proxy({"tgws_port": 1443})
        self.assertEqual(block["secret"], LOG_SECRET)
        self.assertIn(f"secret={LOG_SECRET}", block["link"])

    def test_no_files_gives_null(self) -> None:
        with mock.patch.object(telegram_config, "port_open", return_value=False):
            block = telegram_config.tgws_proxy({"tgws_port": 1443})
        self.assertIsNone(block["secret"])
        self.assertIsNone(block["link"])
        self.assertIs(block["running"], False)

    def test_broken_config_is_ignored(self) -> None:
        (self.dir / "config.json").write_text("{not json", encoding="utf-8")
        with mock.patch.object(telegram_config, "port_open", return_value=False):
            block = telegram_config.tgws_proxy({"tgws_port": 1443})
        self.assertIsNone(block["secret"])
        self.assertIsNone(block["link"])


class CurrentTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.appdata = Path(self.tmp.name)
        patcher = mock.patch.dict(os.environ, {"APPDATA": str(self.appdata)})
        patcher.start()
        self.addCleanup(patcher.stop)
        self.dir = self.appdata / "TgWsProxy"
        self.dir.mkdir()
        (self.dir / "config.json").write_text(json.dumps({
            "secret": HEX32, "host": "127.0.0.1", "port": 1443,
        }), encoding="utf-8")

    def run_current(self, cfg: dict, open_ports: set[int]) -> dict:
        def open_port(port: int) -> bool:
            return port in open_ports

        with mock.patch.object(telegram_config, "port_open",
                               side_effect=open_port):
            return telegram_config.current(cfg)

    def test_active_mode_is_tgws(self) -> None:
        data = self.run_current({"telegram_mode": "tgws", "xray_port": 10818,
                                 "tgws_port": 1443}, {10818, 1443})
        self.assertEqual(data["mode"], "tgws")
        self.assertEqual(data["active"], "tgws")
        self.assertEqual(data["notes"], [])
        self.assertTrue(any("мост" in step for step in data["instructions"]))
        self.assertEqual(set(data), {"mode", "xray", "tgws", "active",
                                     "notes", "instructions"})

    def test_xray_off_asks_to_connect_vpn(self) -> None:
        data = self.run_current({"telegram_mode": "xray"}, {1443})
        self.assertEqual(data["mode"], "xray")
        self.assertTrue(any("сначала подключите VPN" in note
                            for note in data["notes"]))
        self.assertIn("SOCKS5", " ".join(data["instructions"]))

    def test_tgws_stopped_and_secret_missing_are_notes(self) -> None:
        (self.dir / "config.json").unlink()
        data = self.run_current({"telegram_mode": "tgws"}, set())
        self.assertIsNone(data["tgws"]["secret"])
        joined = " ".join(data["notes"])
        self.assertIn("мост не запущен", joined)
        self.assertIn("секрет", joined)


class _FakeApp:
    def __init__(self) -> None:
        self.cfg = {"ui_engine": "web", "auto_update_components": True,
                    "telegram_mode": "tgws", "xray_port": 10818,
                    "tgws_port": 1443}
        self.status = {}
        self.proxy = {}
        self.busy = {}
        self.state = {}
        self.servers = []
        self.health_report = {}
        self.updates_report = {}
        self.sweep = {}
        self.updated_at = 0.0


class ApiTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        config.set_config_dir(Path(self.tmp.name) / "data")
        self.addCleanup(config.set_config_dir, None)
        appdata = Path(self.tmp.name) / "appdata"
        directory = appdata / "TgWsProxy"
        directory.mkdir(parents=True)
        (directory / "config.json").write_text(json.dumps({
            "secret": HEX32, "host": "127.0.0.1", "port": 1443,
        }), encoding="utf-8")
        patcher = mock.patch.dict(os.environ, {"APPDATA": str(appdata)})
        patcher.start()
        self.addCleanup(patcher.stop)

    def test_action_returns_secret_and_passes_normalise(self) -> None:
        instance = api.Api(_FakeApp())
        with mock.patch.object(telegram_config, "port_open", return_value=True):
            with mock.patch.object(activity, "log") as log:
                result = instance.action("telegram_config")
        self.assertIs(result["accepted"], True)
        self.assertEqual(result["mode"], "tgws")
        self.assertEqual(result["tgws"]["secret"], SECRET)
        self.assertEqual(result["active"], "tgws")
        self.assertIsInstance(result["instructions"], list)
        for call in log.call_args_list:
            self.assertNotIn(SECRET, " ".join(str(item) for item in call.args))

    def test_secret_absent_from_snapshot_and_config(self) -> None:
        instance = api.Api(_FakeApp())
        with mock.patch.object(telegram_config, "port_open", return_value=True), \
                mock.patch.object(api.tun, "status", return_value={}), \
                mock.patch.object(api.status, "is_admin", return_value=False), \
                mock.patch.object(api.components, "latest_zapret_release",
                                  return_value=None), \
                mock.patch.object(api.components, "zapret_state",
                                  return_value={}), \
                mock.patch.object(api.traffic.xraystats, "query",
                                  return_value=None):
            snapshot = instance.snapshot()
            cfg = instance.get_config()
        self.assertNotIn(SECRET, json.dumps(snapshot))
        self.assertNotIn(SECRET, json.dumps(cfg))
        self.assertNotIn(HEX32, json.dumps(snapshot))

    def test_normalise_passes_telegram_keys(self) -> None:
        payload = {
            "ok": True, "mode": "tgws", "active": "tgws",
            "xray": {"host": "127.0.0.1", "port": 10818},
            "tgws": {"host": "127.0.0.1", "port": 1443, "secret": SECRET},
            "notes": ["нет моста"], "instructions": ["шаг"],
        }
        out = api.Api._normalise(payload)
        self.assertTrue(out["accepted"])
        for key in ("mode", "active", "xray", "tgws", "notes", "instructions"):
            self.assertEqual(out[key], payload[key])


if __name__ == "__main__":
    unittest.main()
