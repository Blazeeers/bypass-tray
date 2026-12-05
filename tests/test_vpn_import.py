"""Импорт VPN: классификация вставки, ссылки, серверы, пределы.

Сеть не используется. Запуск:
    python -m unittest tests.test_vpn_import -v
"""

from __future__ import annotations

import base64
import json
import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import vpn_import  # noqa: E402

UUID = "11111111-2222-3333-4444-555555555555"


def b64(text: str) -> str:
    return base64.b64encode(text.encode("utf-8")).decode("ascii")


def vless(host: str = "de.example.com", name: str = "DE") -> str:
    return (f"vless://{UUID}@{host}:443?type=ws&security=tls"
            f"&sni={host}&path=%2Fws&fp=chrome#{name}")


def trojan() -> str:
    return ("trojan://secret@tj.example.com:443?security=tls"
            "&sni=tj.example.com&type=grpc&serviceName=svc#TJ")


def ss() -> str:
    return "ss://" + b64("aes-256-gcm:sspass") + "@ss.example.com:8388#SS"


def vmess() -> str:
    payload = {
        "v": "2", "ps": "VM", "add": "vm.example.com", "port": "2053",
        "id": UUID, "aid": "0", "scy": "auto", "net": "ws",
        "type": "none", "host": "cdn.example.com", "path": "/ray",
        "tls": "tls", "sni": "cdn.example.com", "fp": "chrome",
    }
    return "vmess://" + b64(json.dumps(payload, ensure_ascii=False))


def outbounds_json() -> str:
    return json.dumps({
        "outbounds": [
            {"protocol": "vless", "tag": "DE",
             "settings": {"vnext": [{"address": "de.example.com", "port": 443,
                                     "users": [{"id": UUID}]}]}},
            {"protocol": "trojan", "tag": "TJ",
             "settings": {"servers": [{"address": "tj.example.com",
                                       "port": 443, "password": "secret"}]}},
            {"protocol": "shadowsocks", "tag": "SS",
             "settings": {"servers": [{"address": "ss.example.com",
                                       "port": 8388,
                                       "method": "aes-256-gcm",
                                       "password": "sspass"}]}},
            {"protocol": "vmess", "tag": "VM",
             "settings": {"vnext": [{"address": "vm.example.com",
                                     "port": 2053,
                                     "users": [{"id": UUID}]}]}},
            {"protocol": "freedom", "tag": "direct"},
        ]
    })


class ParseInputTests(unittest.TestCase):
    def test_url_is_subscription(self) -> None:
        url = "https://sub.example.com/api/v1/abc?token=1"
        result = vpn_import.parse_input(url)
        self.assertTrue(result["ok"])
        self.assertEqual(result["kind"], "subscription")
        self.assertEqual(result["subscription"], url)
        self.assertEqual(result["links"], [])
        self.assertEqual(result["error"], "")

    def test_five_links_and_junk_line(self) -> None:
        links = [vless(), trojan(), ss(), vmess(), vless("nl.example.com", "NL")]
        text = "\n".join([
            links[0], links[1], "это не ссылка", links[2], links[3], links[4],
        ])
        result = vpn_import.parse_input(text)
        self.assertTrue(result["ok"])
        self.assertEqual(result["kind"], "links")
        self.assertEqual(result["links"], links)  # байт-в-байт, как ввели
        self.assertEqual(len(result["servers"]), 5)
        self.assertEqual([s["protocol"] for s in result["servers"]],
                         ["vless", "trojan", "ss", "vmess", "vless"])
        self.assertTrue(any("строка 3" in w for w in result["warnings"]),
                        result["warnings"])
        self.assertEqual(result["error"], "")

    def test_json_outbounds_become_servers(self) -> None:
        result = vpn_import.parse_input(outbounds_json())
        self.assertTrue(result["ok"])
        self.assertEqual(result["kind"], "json")
        self.assertEqual(len(result["servers"]), 4)
        protocols = {s["protocol"] for s in result["servers"]}
        self.assertEqual(protocols, {"vless", "trojan", "ss", "vmess"})
        self.assertEqual(len(result["links"]), 4)

    def test_base64_subscription(self) -> None:
        body = b64("\n".join([vless(), trojan()]))
        result = vpn_import.parse_input(body)
        self.assertTrue(result["ok"])
        self.assertEqual(result["kind"], "links")
        self.assertEqual(len(result["links"]), 2)
        self.assertEqual(len(result["servers"]), 2)
        self.assertEqual(result["error"], "")

    def test_empty_input_is_not_error(self) -> None:
        result = vpn_import.parse_input("   \r\n\ufeff ")
        self.assertEqual(result["kind"], "empty")
        self.assertEqual(result["error"], "")
        self.assertFalse(result["ok"])
        self.assertEqual(result["links"], [])

    def test_garbage_is_error(self) -> None:
        result = vpn_import.parse_input("просто какой-то текст")
        self.assertFalse(result["ok"])
        self.assertEqual(result["kind"], "links")
        self.assertEqual(result["error"], vpn_import.NO_SERVERS_ERROR)
        self.assertEqual(result["links"], [])
        self.assertTrue(any("строка 1" in w for w in result["warnings"]))

    def test_one_valid_link_plus_garbage_keeps_valid(self) -> None:
        link = vless()
        result = vpn_import.parse_input(f"{link}\nмусор вместо ссылки")
        self.assertTrue(result["ok"])
        self.assertEqual(result["links"], [link])
        self.assertEqual(len(result["servers"]), 1)
        self.assertTrue(any("строка 2" in w for w in result["warnings"]),
                        result["warnings"])

    def test_links_without_parsed_servers_is_refusal(self) -> None:
        # Ссылка распознана по схеме, но сервер из неё не собрался:
        # сохранять пустой список нельзя — прежние серверы должны остаться.
        bad = f"vless://{UUID}@de.example.com:99999?type=tcp#BadPort"
        result = vpn_import.parse_input(bad)
        self.assertFalse(result["ok"])
        self.assertEqual(result["links"], [bad])
        self.assertEqual(result["servers"], [])
        self.assertEqual(result["error"], vpn_import.NO_SERVERS_ERROR)

    def test_limit_500_links(self) -> None:
        text = "\n".join(vless(f"h{i}.example.com", f"S{i}")
                         for i in range(501))
        result = vpn_import.parse_input(text)
        self.assertEqual(len(result["links"]), 500)
        self.assertEqual(len(result["servers"]), 500)
        self.assertTrue(any("500" in w and "501" in w
                            for w in result["warnings"]),
                        result["warnings"])

    def test_unsupported_plugin_is_warning_not_crash(self) -> None:
        bad = ("ss://" + b64("aes-256-gcm:sspass")
               + "@ss.example.com:8388/?plugin=unknown-plugin%3Bobfs%3Dhttp#Bad")
        result = vpn_import.parse_input(bad)
        self.assertEqual(len(result["links"]), 1)
        self.assertEqual(result["servers"], [])
        self.assertTrue(any("плагин" in w for w in result["warnings"]),
                        result["warnings"])
        self.assertFalse(result["ok"])
        self.assertEqual(result["error"], vpn_import.NO_SERVERS_ERROR)

    def test_bad_port_is_warning(self) -> None:
        bad = f"vless://{UUID}@de.example.com:99999?type=tcp#BadPort"
        result = vpn_import.parse_input(bad)
        self.assertEqual(len(result["links"]), 1)
        self.assertEqual(result["servers"], [])
        self.assertTrue(any("порт" in w for w in result["warnings"]),
                        result["warnings"])

    def test_input_limit_truncates(self) -> None:
        filler = "x" * (vpn_import.MAX_INPUT_BYTES + 100)
        result = vpn_import.parse_input(filler)
        self.assertTrue(any("512 КБ" in w for w in result["warnings"]),
                        result["warnings"])


class DecodeSubscriptionTests(unittest.TestCase):
    def test_plain_text_with_bom_and_crlf(self) -> None:
        links = [vless(), trojan()]
        text = "\ufeff" + links[0] + "\r\n" + links[1] + "\r\n"
        self.assertEqual(vpn_import.decode_subscription(text), links)

    def test_base64_without_padding(self) -> None:
        links = [vless(), trojan()]
        body = b64("\n".join(links)).rstrip("=")
        self.assertEqual(vpn_import.decode_subscription(body), links)


if __name__ == "__main__":
    unittest.main()
