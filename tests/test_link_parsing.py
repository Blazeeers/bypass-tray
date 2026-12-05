"""Разбор ссылок Xray: vless/vmess/trojan/ss и JSON-конфиги.

Сеть не используется. Запуск:
    python -m unittest tests.test_link_parsing -v
"""

from __future__ import annotations

import base64
import json
import sys
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import xray  # noqa: E402

UUID = "11111111-2222-3333-4444-555555555555"


def b64(text: str) -> str:
    return base64.b64encode(text.encode("utf-8")).decode("ascii")


def vless_ws() -> str:
    return (f"vless://{UUID}@de.example.com:443?type=ws&security=tls"
            "&sni=cdn.example.com&path=%2Fws%2Fv1&host=cdn.example.com"
            "&fp=chrome&alpn=h2%2Chttp%2F1.1#DE%20WS")


def vless_tcp() -> str:
    return (f"vless://{UUID}@nl.example.com:8443?type=tcp&security=tls"
            "&sni=nl.example.com&flow=xtls-rprx-vision&fp=chrome#NL")


def vmess_ws() -> str:
    payload = {
        "v": "2", "ps": "VM", "add": "vm.example.com", "port": "2053",
        "id": UUID, "aid": "0", "scy": "auto", "net": "ws",
        "type": "none", "host": "cdn.example.com", "path": "/ray",
        "tls": "tls", "sni": "cdn.example.com",
        "alpn": "h2, http/1.1", "fp": "chrome",
    }
    return "vmess://" + b64(json.dumps(payload, ensure_ascii=False))


def trojan_grpc() -> str:
    return ("trojan://secret@tj.example.com:443?security=tls"
            "&sni=tj.example.com&type=grpc&serviceName=grpcsvc"
            "&alpn=h2%2Chttp%2F1.1&fp=chrome#TJ")


def ss_plain() -> str:
    return "ss://" + b64("aes-256-gcm:sspass") + "@ss.example.com:8388#SS"


def ss_plugin() -> str:
    return ("ss://" + b64("aes-256-gcm:sspass")
            + "@ss4.example.com:8388/?plugin=obfs-local%3Bobfs%3Dhttp"
              "%3Bobfs-host%3Dbing.com#SS%20obfs")


def ss_whole_trailing_slash() -> str:
    """Целиком base64, оканчивающийся на «/» (неканонические хвостовые биты).

    У unpadded base64 последний символ с незначащими битами можно заменить на
    «/» — декодер получит те же байты. Старое ``rstrip("/")`` съедало этот
    символ и ломало тело.
    """
    inner = "aes-256-gcm:sspass@ss7a.example.com:8388/"
    encoded = b64(inner).rstrip("=")
    assert encoded.endswith("8"), encoded
    return "ss://" + encoded[:-1] + "/"


def proxy_node(server: dict) -> dict:
    return (server["outbound"]["settings"].get("vnext")
            or server["outbound"]["settings"].get("servers") or [{}])[0]


class VlessTests(unittest.TestCase):
    def test_ws_keeps_host_and_alpn(self) -> None:
        server = xray.parse_link(vless_ws())
        built = xray.build_config(server, 10818)
        row = next(item for item in built["outbounds"]
                   if item.get("tag") == "proxy")
        stream = row["streamSettings"]
        self.assertEqual(stream["wsSettings"]["headers"]["Host"],
                         "cdn.example.com")
        self.assertEqual(stream["tlsSettings"]["alpn"],
                         ["h2", "http/1.1"])

    def test_flow_is_dropped_without_tcp(self) -> None:
        link = (f"vless://{UUID}@wsw.example.com:443?type=ws&security=tls"
                "&path=%2Fws&host=wsw.example.com"
                "&flow=xtls-rprx-vision#WS")
        with mock.patch.object(xray, "_warn_once") as warned:
            server = xray.parse_link(link)
        user = proxy_node(server)["users"][0]
        self.assertEqual(user["flow"], "")
        self.assertTrue(warned.called)

    def test_flow_kept_on_tcp(self) -> None:
        user = proxy_node(xray.parse_link(vless_tcp()))["users"][0]
        self.assertEqual(user["flow"], "xtls-rprx-vision")

    def test_bad_port_message(self) -> None:
        with self.assertRaises(ValueError) as caught:
            xray.parse_link(f"vless://{UUID}@h.example.com:abc?type=tcp#x")
        self.assertIn("неверный порт в ссылке vless", str(caught.exception))


class AlpnTests(unittest.TestCase):
    def test_trojan_tls_alpn(self) -> None:
        stream = xray.parse_link(trojan_grpc())["outbound"]["streamSettings"]
        self.assertEqual(stream["tlsSettings"]["alpn"], ["h2", "http/1.1"])

    def test_vmess_tls_alpn(self) -> None:
        stream = xray.parse_link(vmess_ws())["outbound"]["streamSettings"]
        # Пробелы в «h2, http/1.1» обрезаются.
        self.assertEqual(stream["tlsSettings"]["alpn"], ["h2", "http/1.1"])


class ShadowsocksTests(unittest.TestCase):
    def test_plugin_obfs_local(self) -> None:
        node = proxy_node(xray.parse_link(ss_plugin()))
        self.assertEqual(node["plugin"], "obfs")
        self.assertEqual(node["pluginOpts"], "obfs=http;host=bing.com")

    def test_unknown_plugin_raises(self) -> None:
        link = ("ss://" + b64("aes-256-gcm:sspass")
                + "@ss.example.com:8388/?plugin=kcptun#X")
        with self.assertRaises(ValueError) as caught:
            xray.parse_link(link)
        self.assertIn("неподдерживаемый плагин Shadowsocks: kcptun",
                      str(caught.exception))

    def test_whole_base64_ending_with_slash(self) -> None:
        link = ss_whole_trailing_slash()
        self.assertTrue(link.endswith("/"))
        server = xray.parse_link(link)
        node = proxy_node(server)
        self.assertEqual(server["host"], "ss7a.example.com")
        self.assertEqual(server["port"], 8388)
        self.assertEqual(node["method"], "aes-256-gcm")


class JsonConfigTests(unittest.TestCase):
    def test_outbounds_become_links(self) -> None:
        body = json.dumps({
            "outbounds": [{
                "tag": "proxy", "protocol": "vless",
                "settings": {"vnext": [{
                    "address": "json.example.com", "port": 443,
                    "users": [{"id": UUID, "encryption": "none",
                               "flow": "xtls-rprx-vision"}]}]},
                "streamSettings": {"network": "tcp", "security": "tls",
                                   "tlsSettings": {
                                       "serverName": "json.example.com"}},
            }, {"tag": "direct", "protocol": "freedom"}],
        })
        links = xray.links_from_text(body)
        self.assertEqual(len(links), 1)
        server = xray.parse_link(links[0])
        self.assertEqual(server["outbound"]["protocol"], "vless")
        self.assertEqual(server["host"], "json.example.com")
        self.assertEqual(server["port"], 443)
        json.dumps(xray.build_config(server, 10818))

    def test_servers_become_links(self) -> None:
        body = json.dumps({"servers": [
            {"name": "JSON SS", "protocol": "shadowsocks",
             "address": "jsonss.example.com", "port": 8388,
             "method": "aes-256-gcm", "password": "jsonpass"},
            {"name": "JSON SS 2", "protocol": "shadowsocks",
             "address": "jsonss2.example.com", "port": 8389,
             "method": "chacha20-ietf-poly1305", "password": "pass2"},
        ]})
        links = xray.links_from_text(body)
        self.assertEqual(len(links), 2)
        hosts = [xray.parse_link(link)["host"] for link in links]
        self.assertEqual(hosts, ["jsonss.example.com", "jsonss2.example.com"])
        json.dumps(xray.build_config(xray.parse_link(links[0]), 10818))


class HealthyExamplesTests(unittest.TestCase):
    def test_all_protocols(self) -> None:
        cases = [
            (vless_ws(), "vless", 443, "ws"),
            (vmess_ws(), "vmess", 2053, "ws"),
            (trojan_grpc(), "trojan", 443, "grpc"),
            (ss_plain(), "shadowsocks", 8388, None),
        ]
        for link, protocol, port, network in cases:
            with self.subTest(protocol=protocol):
                server = xray.parse_link(link)
                self.assertEqual(server["outbound"]["protocol"], protocol)
                self.assertEqual(server["port"], port)
                stream = server["outbound"].get("streamSettings") or {}
                self.assertEqual(stream.get("network"), network)


if __name__ == "__main__":
    unittest.main()
