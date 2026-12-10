"""Полный туннель (TUN): порядок старта, откат, маршруты, DNS-правило Xray.

Живая система не трогается: процесс, netsh, адаптер и шлюз подменяются,
файлы состояния — во временном каталоге. Запуск:
``python -m unittest discover -s tests -p "test_*.py"``.
"""

from __future__ import annotations

import contextlib
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import config, tun, xray  # noqa: E402

GATEWAY = {"gateway": "192.168.1.1", "interface_alias": "WIFI",
           "interface_index": 12}


class FakeProcess:
    def __init__(self, pid: int = 4242):
        self.pid = pid


class TunTestBase(unittest.TestCase):
    """Подменяет всё, что касается системы; пишет вызовы в ``self.calls``."""

    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        config.set_config_dir(Path(self.tmp.name))
        self.calls: list[tuple] = []
        self.stack = contextlib.ExitStack()
        self.patch("is_admin", lambda: True)
        self.patch("_physical_gateway", lambda: dict(GATEWAY))
        self._spawn_impl = tun._spawn
        self.patch("_show_dns", self._record("show_dns", []))
        self.patch("_proxy_snapshot", self._record(
            "proxy_snapshot", {"enabled": False}))
        self.patch("_spawn", self._record("spawn", FakeProcess()))
        self.patch("_wait_adapter", lambda alias, timeout=None: True)
        self.patch("_adapter_exists", lambda alias: True)
        self.patch("_process_alive", lambda pid: True)
        self.patch("_set_address", self._record("set_address"))
        self.patch("_add_route", self._record("add_route"))
        self.patch("_del_route", self._record("del_route"))
        self.patch("_route_exists", lambda cidr, alias: False)
        self.patch("_set_dns", self._record("set_dns"))
        self.patch("_restore_dns", self._record("restore_dns"))
        self.patch("_delete_adapter", self._record("delete_adapter"))
        self.patch("_restore_proxy", self._record("restore_proxy"))
        self.patch("_anti_loop_routes", lambda cfg: ["198.51.100.7/32"])
        self.patch("_terminate", self._record("terminate"))
        self.patch("_engine_files", lambda cfg=None: (
            Path("tun2socks.exe"), Path("wintun.dll")))

    def tearDown(self) -> None:
        self.stack.close()
        config.set_config_dir(None)
        self.tmp.cleanup()

    def patch(self, name: str, value) -> None:
        self.stack.enter_context(mock.patch.object(tun, name, value))

    def _record(self, name: str, result=None):
        def wrapper(*args, **kwargs):
            self.calls.append((name, *args))
            return result
        return wrapper

    def names(self) -> list[str]:
        return [call[0] for call in self.calls]


class StartTests(TunTestBase):
    def test_start_order_and_state(self) -> None:
        result = tun.start(dict(config.DEFAULTS))
        self.assertTrue(result.get("ok"), result)
        names = self.names()
        # Снимок -> процесс -> адрес -> антипетля -> приватные -> маршрут -> DNS.
        self.assertLess(names.index("show_dns"), names.index("spawn"))
        self.assertLess(names.index("spawn"), names.index("set_address"))
        self.assertLess(names.index("set_address"),
                        names.index("add_route"))
        routes = [call for call in self.calls if call[0] == "add_route"]
        # Обходные маршруты (антипетля /32 + приватные подсети) ставятся ДО
        # default route 0.0.0.0/0 — план 5.5: иначе между default route и
        # обходами трафик к серверу мог бы уйти в собственный туннель.
        self.assertEqual(routes[0][1], "198.51.100.7/32")
        private = {call[1] for call in routes[1:5]}
        self.assertEqual(private, {"10.0.0.0/8", "172.16.0.0/12",
                                   "192.168.0.0/16", "169.254.0.0/16"})
        self.assertEqual(routes[5][1], "0.0.0.0/0")
        self.assertEqual(routes[5][2], tun.ADAPTER_NAME)
        self.assertEqual(routes[5][3], tun.TUN_ADDRESS)
        self.assertLess(names.index("add_route"), names.index("set_dns"))
        stored = tun._load_state()
        self.assertTrue(stored.get("enabled"))
        self.assertEqual(stored.get("pid"), 4242)
        self.assertEqual(len(stored.get("routes") or []), 6)

    def test_start_twice_is_noop(self) -> None:
        self.assertTrue(tun.start(dict(config.DEFAULTS)).get("ok"))
        self.calls.clear()
        result = tun.start(dict(config.DEFAULTS))
        self.assertTrue(result.get("ok"))
        self.assertTrue(result.get("already"))
        self.assertNotIn("spawn", self.names())

    def test_start_requires_admin(self) -> None:
        self.patch("is_admin", lambda: False)
        result = tun.start(dict(config.DEFAULTS))
        self.assertFalse(result.get("ok"))
        self.assertIn("администратора", str(result.get("error")))
        self.assertNotIn("spawn", self.names())

    def test_start_without_gateway_fails(self) -> None:
        self.patch("_physical_gateway", lambda: {})
        result = tun.start(dict(config.DEFAULTS))
        self.assertFalse(result.get("ok"))
        self.assertNotIn("spawn", self.names())

    def test_anti_loop_route_uses_physical_gateway(self) -> None:
        self.assertTrue(tun.start(dict(config.DEFAULTS)).get("ok"))
        anti = [call for call in self.calls
                if call[0] == "add_route" and call[1].endswith("/32")]
        self.assertEqual(anti, [("add_route", "198.51.100.7/32",
                                  "WIFI", "192.168.1.1")])

    def test_spawn_command_flags(self) -> None:
        argv: list[list[str]] = []

        class Handle:
            def close(self) -> None:
                pass

        def fake_popen(args, **kwargs):
            argv.append(list(args))
            return FakeProcess()

        with mock.patch.object(tun.subprocess, "Popen", fake_popen), \
                mock.patch.object(tun, "open", mock.mock_open(), create=True):
            self._spawn_impl(Path("tun2socks.exe"), dict(GATEWAY),
                             {"xray_port": 10818})
        self.assertEqual(argv[0][1:3], ["--device", "tun://bypass-tray"])
        self.assertEqual(argv[0][3:5],
                         ["--proxy", "socks5://127.0.0.1:10818"])
        # --interface не передаём: привязка к физ. адаптеру ломает коннект
        # к локальному прокси (loopback). MTU понижен под TLS через TUN.
        self.assertNotIn("--interface", argv[0])
        self.assertEqual(argv[0][argv[0].index("--mtu") + 1], "1280")


class RollbackTests(TunTestBase):
    def test_spawn_failure_leaves_no_state(self) -> None:
        def boom(*args, **kwargs):
            raise OSError("не запустился")
        self.patch("_spawn", boom)
        result = tun.start(dict(config.DEFAULTS))
        self.assertFalse(result.get("ok"))
        self.assertFalse(tun.state_path().exists())
        self.assertFalse([call for call in self.calls
                          if call[0] == "add_route"])

    def test_route_failure_rolls_back(self) -> None:
        def boom(cidr, alias, gateway, metric=1):
            self.calls.append(("add_route", cidr))
            raise RuntimeError("netsh отказал")
        self.patch("_add_route", boom)
        result = tun.start(dict(config.DEFAULTS))
        self.assertFalse(result.get("ok"))
        self.assertIn("terminate", self.names())
        self.assertIn("delete_adapter", self.names())
        self.assertFalse(tun.state_path().exists())

    def test_dns_failure_removes_routes_and_restores_dns(self) -> None:
        def boom(alias, server):
            self.calls.append(("set_dns", alias, server))
            raise RuntimeError("netsh dns отказал")
        self.patch("_set_dns", boom)
        result = tun.start(dict(config.DEFAULTS))
        self.assertFalse(result.get("ok"))
        deleted = [call for call in self.calls if call[0] == "del_route"]
        # Восстановление снимает маршруты в обратном порядке добавления:
        # сначала default, затем приватные подсети, в конце антипетля.
        self.assertEqual([call[1] for call in deleted],
                         ["0.0.0.0/0", "169.254.0.0/16", "192.168.0.0/16",
                          "172.16.0.0/12", "10.0.0.0/8", "198.51.100.7/32"])
        self.assertIn("restore_dns", self.names())
        self.assertIn("terminate", self.names())
        self.assertFalse(tun.state_path().exists())


class StopTests(TunTestBase):
    def test_stop_without_state_is_noop(self) -> None:
        result = tun.stop()
        self.assertTrue(result.get("ok"))
        self.assertTrue(result.get("already"))
        self.assertEqual(self.names(), [])

    def test_stop_removes_only_own_routes(self) -> None:
        routes = [
            {"cidr": "0.0.0.0/0", "alias": tun.ADAPTER_NAME,
             "gateway": tun.TUN_ADDRESS},
            {"cidr": "198.51.100.7/32", "alias": "WIFI",
             "gateway": "192.168.1.1"},
        ]
        tun._save_state({"enabled": True, "pid": 4242,
                         "adapter": tun.ADAPTER_NAME, "routes": routes,
                         "dns_snapshot": [], "proxy_snapshot": {}})
        result = tun.stop()
        self.assertTrue(result.get("ok"))
        deleted = [call for call in self.calls if call[0] == "del_route"]
        self.assertEqual(deleted, [
            ("del_route", "198.51.100.7/32", "WIFI", "192.168.1.1"),
            ("del_route", "0.0.0.0/0", tun.ADAPTER_NAME, tun.TUN_ADDRESS),
        ])
        self.assertIn("restore_dns", self.names())
        self.assertIn("delete_adapter", self.names())
        self.assertIn("restore_proxy", self.names())
        self.assertFalse(tun.state_path().exists())


class WatchdogTests(TunTestBase):
    def test_dead_process_stops_tunnel(self) -> None:
        tun._save_state({"enabled": True, "pid": 4242,
                         "adapter": tun.ADAPTER_NAME,
                         "routes": [], "dns_snapshot": []})
        self.patch("_process_alive", lambda pid: False)
        stopped: list[str] = []

        def fake_stop():
            stopped.append("stop")
            return {"ok": True}

        self.patch("stop", fake_stop)
        event = tun.watchdog()
        self.assertIsNotNone(event)
        self.assertEqual(stopped, ["stop"])
        self.assertIn("упал", str(event.get("text")))

    def test_alive_process_returns_none(self) -> None:
        tun._save_state({"enabled": True, "pid": 4242,
                         "adapter": tun.ADAPTER_NAME, "routes": []})
        self.assertIsNone(tun.watchdog())


class StatusTests(TunTestBase):
    def test_status_without_state(self) -> None:
        value = tun.status()
        self.assertFalse(value.get("enabled"))
        self.assertFalse(value.get("running"))
        self.assertIsNone(value.get("pid"))
        self.assertTrue(value.get("admin"))

    def test_status_after_start(self) -> None:
        tun.start(dict(config.DEFAULTS))
        value = tun.status()
        self.assertTrue(value.get("enabled"))
        self.assertTrue(value.get("running"))
        self.assertEqual(value.get("pid"), 4242)
        self.assertEqual(value.get("adapter"), tun.ADAPTER_NAME)


class ConfigTests(unittest.TestCase):
    def test_defaults(self) -> None:
        self.assertIs(config.DEFAULTS["tun_enabled"], False)
        self.assertEqual(config.DEFAULTS["tun_engine"], "tun2socks")
        self.assertEqual(config.DEFAULTS["tun_dns"], "1.1.1.1")
        self.assertEqual(config.DEFAULTS["tun_bypass_subnets"], [])

    def test_normalisers(self) -> None:
        self.assertFalse(config.normalise_tun_enabled("true"))
        self.assertTrue(config.normalise_tun_enabled(1))
        self.assertEqual(config.normalise_tun_engine(""), "tun2socks")
        self.assertEqual(config.normalise_tun_dns(None), "1.1.1.1")
        self.assertEqual(config.normalise_tun_bypass("10.0.0.0/8"),
                         ["10.0.0.0/8"])
        self.assertEqual(
            config.normalise_tun_bypass(["a", "a", 3, " "]), ["a"])


SERVER = {
    "name": "test",
    "host": "example.com",
    "port": 443,
    "outbound": {"tag": "proxy", "protocol": "vless",
                 "settings": {"vnext": []}},
}


class XrayTunRuleTests(unittest.TestCase):
    def test_full_tunnel_default_outbound_is_proxy(self) -> None:
        # Под TUN default-выход обязан быть proxy, иначе direct-выход Xray
        # снова попадёт в перехват и зациклится.
        built = xray.build_config(SERVER, 10899, tun_enabled=True)
        self.assertEqual(built["outbounds"][0].get("tag"), "proxy")

    def test_normal_mode_default_outbound_is_direct(self) -> None:
        built = xray.build_config(SERVER, 10899)
        self.assertEqual(built["outbounds"][0].get("tag"), "direct")

    def test_full_tunnel_direct_only_private(self) -> None:
        built = xray.build_config(SERVER, 10899, tun_enabled=True)
        direct = [r for r in built["routing"]["rules"]
                  if r.get("outboundTag") == "direct"]
        domains = [d for r in direct for d in (r.get("domain") or [])]
        ips = [i for r in direct for i in (r.get("ip") or [])]
        self.assertIn("geosite:private", domains)
        self.assertIn("geoip:private", ips)
        # Российские ресурсы в полном туннеле идут через VPN, не напрямую.
        self.assertNotIn("geosite:category-ru", domains)
        self.assertNotIn("geoip:ru", ips)

    def test_normal_mode_keeps_ru_direct(self) -> None:
        built = xray.build_config(SERVER, 10899)
        domains = [d for r in built["routing"]["rules"]
                   if r.get("outboundTag") == "direct"
                   for d in (r.get("domain") or [])]
        self.assertIn("geosite:category-ru", domains)

    def test_full_tunnel_domain_strategy_asis(self) -> None:
        built = xray.build_config(SERVER, 10899, tun_enabled=True)
        self.assertEqual(built["routing"]["domainStrategy"], "AsIs")
        built2 = xray.build_config(SERVER, 10899)
        self.assertEqual(built2["routing"]["domainStrategy"], "IPIfNonMatch")

    def test_droute_rule_present_with_tun(self) -> None:
        built = xray.build_config(SERVER, 10899, tun_enabled=True)
        inbound = [r for r in built["routing"]["rules"] if r.get("inboundTag")]
        # Первым — служебный API, сразу за ним droute.
        self.assertEqual(inbound[0].get("inboundTag"), ["api"])
        self.assertEqual(inbound[1].get("inboundTag"), ["droute"])

    def test_no_tun_no_dns_rule(self) -> None:
        built = xray.build_config(SERVER, 10899)
        rules = built["routing"]["rules"]
        self.assertFalse([rule for rule in rules
                          if rule.get("port") == "53"])
        self.assertNotIn("dns",
                         [out.get("tag") for out in built["outbounds"]])

    def _verify_rule(self, built: dict) -> dict:
        rules = built["routing"]["rules"]
        found = [rule for rule in rules
                 if rule.get("outboundTag") == "proxy"
                 and any(xray.VERIFY_HOST in str(domain)
                         for domain in (rule.get("domain") or []))]
        self.assertTrue(found, rules)
        return found[0]

    def test_verify_host_goes_through_proxy_in_normal_mode(self) -> None:
        built = xray.build_config(SERVER, 10899)
        verify_rule = self._verify_rule(built)
        rules = built["routing"]["rules"]
        self.assertEqual(verify_rule.get("outboundTag"), "proxy")
        # Служебный API первый, droute — первый среди прокси-маршрутов.
        inbound = [rule for rule in rules if rule.get("inboundTag")]
        self.assertEqual(inbound[0].get("inboundTag"), ["api"])
        self.assertEqual(inbound[1].get("inboundTag"), ["droute"])
        self.assertEqual(rules.index(inbound[1]), 1)
        # Проверка идёт в proxy раньше РФ-правил: иначе host мог бы уйти
        # в direct по общему списку.
        ru_index = next(index for index, rule in enumerate(rules)
                        if "geosite:category-ru"
                        in (rule.get("domain") or []))
        self.assertLess(rules.index(verify_rule), ru_index)

    def test_verify_host_goes_through_proxy_in_tun_mode(self) -> None:
        built = xray.build_config(SERVER, 10899, tun_enabled=True)
        verify_rule = self._verify_rule(built)
        self.assertEqual(verify_rule.get("outboundTag"), "proxy")
        self.assertEqual(built["outbounds"][0].get("tag"), "proxy")

    def test_tun_dns_rule_first_and_dns_outbound(self) -> None:
        built = xray.build_config(SERVER, 10899, tun_enabled=True)
        rules = built["routing"]["rules"]
        # Первым стоит правило API, dns-правило — сразу за ним.
        self.assertEqual(rules[1].get("port"), "53")
        self.assertEqual(rules[1].get("outboundTag"), "dns")
        tags = [out.get("tag") for out in built["outbounds"]]
        self.assertIn("dns", tags)
        # droute остался первым среди прокси-маршрутов после API.
        inbound = [rule for rule in rules if rule.get("inboundTag")]
        self.assertEqual(inbound[0].get("inboundTag"), ["api"])
        self.assertEqual(inbound[1].get("inboundTag"), ["droute"])

    def test_normal_mode_has_no_tun_dns(self) -> None:
        built = xray.build_config(SERVER, 10899)
        rules = built["routing"]["rules"]
        self.assertFalse([rule for rule in rules if rule.get("port") == "53"])
        self.assertNotIn("dns", [out.get("tag") for out in built["outbounds"]])
        self.assertEqual(built["outbounds"][0].get("tag"), "direct")
        self.assertTrue(any(
            "geosite:category-ru" in (rule.get("domain") or [])
            and rule.get("outboundTag") == "direct" for rule in rules))

    def test_bot_api_telegram_proxied_before_direct(self) -> None:
        built = xray.build_config(SERVER, 10899,
                                  direct_domains=["api.telegram.org"])
        rules = built["routing"]["rules"]
        proxy_index = next(
            index for index, rule in enumerate(rules)
            if rule.get("outboundTag") == "proxy"
            and "domain:api.telegram.org" in (rule.get("domain") or []))
        direct_index = next(
            index for index, rule in enumerate(rules)
            if rule.get("outboundTag") == "direct"
            and "domain:api.telegram.org" in (rule.get("domain") or []))
        self.assertLess(proxy_index, direct_index)
        ru_index = next(index for index, rule in enumerate(rules)
                        if "geosite:category-ru"
                        in (rule.get("domain") or []))
        self.assertLess(proxy_index, ru_index)


if __name__ == "__main__":
    unittest.main()
