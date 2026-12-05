"""Конфиг Xray несёт StatsService: stats, api, inbound api и правило routing.

Порт статистики не должен совпадать с портом прокси и droute: иначе ядро
не стартует. Проверяются и значения по умолчанию.
"""

from __future__ import annotations

import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import config, xray  # noqa: E402

SERVER = {
    "name": "test",
    "host": "example.com",
    "port": 443,
    "outbound": {"tag": "proxy", "protocol": "vless",
                 "settings": {"vnext": []}},
}


def _built(**kwargs) -> dict:
    return xray.build_config(SERVER, 10818, droute_port=10819, **kwargs)


class StatsSectionTests(unittest.TestCase):
    def test_stats_and_policy_present(self) -> None:
        built = _built()
        self.assertEqual(built["stats"], {})
        self.assertIs(built["policy"]["levels"]["0"]["statsUserUplink"], True)
        self.assertIs(built["policy"]["levels"]["0"]["statsUserDownlink"], True)
        self.assertIs(built["policy"]["system"]["statsInboundUplink"], True)
        self.assertIs(built["policy"]["system"]["statsInboundDownlink"], True)

    def test_api_service(self) -> None:
        built = _built()
        self.assertEqual(built["api"]["tag"], "api")
        self.assertIn("StatsService", built["api"]["services"])

    def test_api_inbound_listen_loopback(self) -> None:
        built = _built()
        inbound = next(item for item in built["inbounds"]
                       if item.get("tag") == "api")
        self.assertEqual(inbound["listen"], "127.0.0.1")
        self.assertEqual(inbound["protocol"], "dokodemo-door")
        self.assertEqual(inbound["settings"], {"address": "127.0.0.1"})
        self.assertEqual(inbound["port"], config.DEFAULTS["xray_stats_port"])

    def test_api_routing_rule_is_first(self) -> None:
        built = _built()
        self.assertEqual(built["routing"]["rules"][0], {
            "type": "field", "inboundTag": ["api"], "outboundTag": "api",
        })

    def test_stats_port_does_not_clash(self) -> None:
        built = _built()
        inbound = next(item for item in built["inbounds"]
                       if item.get("tag") == "api")
        self.assertNotIn(inbound["port"], (10818, 10819))
        self.assertEqual(config.DEFAULTS["xray_stats_port"], 10085)

    def test_custom_stats_port(self) -> None:
        built = _built(xray_stats_port=12001)
        inbound = next(item for item in built["inbounds"]
                       if item.get("tag") == "api")
        self.assertEqual(inbound["port"], 12001)

    def test_bad_stats_port_falls_back(self) -> None:
        built = _built(xray_stats_port="не число")
        inbound = next(item for item in built["inbounds"]
                       if item.get("tag") == "api")
        self.assertEqual(inbound["port"], 10085)


if __name__ == "__main__":
    unittest.main()
