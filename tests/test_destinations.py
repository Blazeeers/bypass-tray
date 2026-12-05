"""Второй уровень схемы: ``snapshot()["destinations"]`` из готового health-отчёта.

``path`` каждого узла считается из фактов — флагов конфига и живого статуса
процессов, — поэтому схема переезжает вместе с настройками, а не врёт
статичной линией.
"""

from __future__ import annotations

import sys
import time
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import api, config  # noqa: E402


class FakeApp:
    """Минимальный app: только поля, которые читает ``snapshot``."""

    def __init__(self, telegram_mode: str = "xray", report: dict | None = None,
                 proxy: dict | None = None, status: dict | None = None,
                 **cfg_overrides) -> None:
        cfg = dict(config.DEFAULTS)
        cfg.update({"telegram_mode": telegram_mode, "ui_engine": "web"})
        cfg.update(cfg_overrides)
        self.cfg = cfg
        self.status = {"zapret": {"running": True}} if status is None else status
        self.proxy = {"running": True, "port": 10818} if proxy is None else proxy
        self.busy = {}
        self.state = {}
        self.servers = []
        self.health_report = {} if report is None else report
        self.updates_report = {}
        self.sweep = {}
        self.updated_at = 0.0


def _report(*items: tuple[str, str], age: float = 0.0) -> dict:
    """Отчёт с ``checked``: по умолчанию снят только что (``age`` — насколько стар)."""
    return {
        "checked": time.time() - age,
        "verdict": "ok",
        "items": [{"id": item_id, "title": item_id, "state": state,
                   "detail": "", "ms": 0}
                  for item_id, state in items],
    }


def _destinations(app: FakeApp, report: dict | None = None) -> dict[str, dict]:
    with mock.patch.object(api.blocked, "info",
                           return_value={"enabled": True, "installed": True,
                                         "count": 81061}), \
            mock.patch.object(api.routes, "proxy_domains", return_value=[]):
        nodes = api.Api(app)._destinations(
            app.cfg, app.health_report if report is None else report,
            {}, app.status)
    return {str(node["id"]): node for node in nodes}


def _profile(profile_id: str, path: str = "direct", enabled: bool = True,
             tun: bool = False, title: str | None = None) -> dict:
    """Элемент ``custom_profiles.list_all``: только поля, которые читает схема."""
    return {"id": profile_id, "title": title or profile_id.title(),
            "path": path, "enabled": enabled, "tun": tun}


def _destinations_with_profiles(app: FakeApp, items: list[dict]) -> dict[str, dict]:
    with mock.patch.object(api.blocked, "info",
                           return_value={"enabled": True, "installed": True,
                                         "count": 81061}), \
            mock.patch.object(api.routes, "proxy_domains", return_value=[]), \
            mock.patch.object(api.custom_profiles, "list_all",
                              return_value=list(items)):
        nodes = api.Api(app)._destinations(app.cfg, app.health_report, {},
                                           app.status)
    return {str(node["id"]): node for node in nodes}


class StructureTests(unittest.TestCase):
    def test_nodes_from_health_report(self) -> None:
        app = FakeApp(report=_report(("youtube", "ok"), ("discord", "bad"),
                                     ("telegram", "ok"), ("tgwsproxy", "off")))
        nodes = _destinations(app)

        self.assertEqual(list(nodes), ["youtube", "discord", "blocked",
                                       "telegram", "other"])
        base_keys = {"id", "title", "path", "status", "detail", "rule", "flags"}
        probe_keys = {"probe", "probe_at", "probe_age", "probe_path"}
        for node in nodes.values():
            with self.subTest(node=node["id"]):
                # ``probe`` и время пробы — у узлов с живой пробой
                # (YouTube, Discord, Telegram); остальные несут базовый набор.
                extra = (probe_keys if node["id"] in
                         ("youtube", "discord", "telegram") else set())
                self.assertEqual(set(node), base_keys | extra)
        self.assertIs(nodes["youtube"]["probe"], True)
        self.assertIs(nodes["discord"]["probe"], True)
        self.assertIs(nodes["telegram"]["probe"], True)
        # Отчёта health без живой пробы мало: времени пробы нет.
        self.assertIsNone(nodes["youtube"]["probe_at"])
        self.assertIsNone(nodes["youtube"]["probe_age"])
        self.assertIsNone(nodes["youtube"]["probe_path"])

        self.assertEqual(nodes["youtube"]["status"], "ok")
        self.assertEqual(nodes["youtube"]["detail"], "видео открывается")
        self.assertEqual(nodes["discord"]["status"], "fail")
        self.assertEqual(nodes["discord"]["detail"], "не открывается")
        self.assertEqual(nodes["blocked"]["path"], "vpn")
        self.assertEqual(nodes["blocked"]["status"], "ok")
        self.assertEqual(nodes["blocked"]["detail"], "81061 доменов через VPN")
        self.assertEqual(nodes["other"], {"id": "other",
                                          "title": "Остальные сайты",
                                          "path": "direct",
                                          "status": "ok",
                                          "detail": "напрямую",
                                          "rule": "direct",
                                          "flags": {}})

    def test_unknown_without_report(self) -> None:
        nodes = _destinations(FakeApp(report={}), report={})

        for item_id in ("youtube", "discord", "telegram"):
            with self.subTest(item_id=item_id):
                self.assertEqual(nodes[item_id]["status"], "unknown")
        self.assertEqual(nodes["youtube"]["detail"], "не проверено")
        # «Остальные сайты» напрямую работают без всяких проб.
        self.assertEqual(nodes["other"]["status"], "ok")

    def test_fallback_domain_count(self) -> None:
        app = FakeApp(report=_report())
        with mock.patch.object(api.blocked, "info",
                               return_value={"enabled": False,
                                             "installed": False,
                                             "count": 0}), \
                mock.patch.object(api.routes, "proxy_domains",
                                  return_value=["a.example", "b.example",
                                                "c.example"]):
            nodes = api.Api(app)._destinations(app.cfg, app.health_report, {},
                                               app.status)
        by_id = {node["id"]: node for node in nodes}
        self.assertEqual(by_id["blocked"]["detail"], "3 доменов через VPN")


class PathTests(unittest.TestCase):
    """``path`` — из фактических флагов, приоритет от специфичного к общему."""

    def test_youtube_via_vpn_beats_zapret(self) -> None:
        app = FakeApp(report=_report(), youtube_via_vpn=True,
                      status={"zapret": {"running": True}})
        node = _destinations(app)["youtube"]

        self.assertEqual(node["path"], "vpn")
        self.assertEqual(node["rule"], "youtube_via_vpn")
        self.assertIs(node["flags"]["youtube_via_vpn"], True)

    def test_youtube_without_vpn_flag_goes_zapret(self) -> None:
        app = FakeApp(report=_report(), youtube_via_vpn=False,
                      status={"zapret": {"running": True}})
        node = _destinations(app)["youtube"]

        self.assertEqual(node["path"], "zapret")
        self.assertEqual(node["rule"], "zapret")

    def test_youtube_direct_when_nothing_runs(self) -> None:
        app = FakeApp(report=_report(), youtube_via_vpn=False,
                      status={"zapret": {"running": False}})
        node = _destinations(app)["youtube"]

        self.assertEqual(node["path"], "direct")

    def test_discord_droute_goes_vpn(self) -> None:
        # Явный выбор discord_via="vpn": droute уводит Discord в туннель,
        # даже при запущенном zapret.
        app = FakeApp(report=_report(), droute_enabled=True,
                      discord_via="vpn",
                      status={"zapret": {"running": True}})
        node = _destinations(app)["discord"]

        self.assertEqual(node["path"], "vpn")
        self.assertEqual(node["rule"], "droute_enabled")

    def test_discord_default_zapret_beats_droute(self) -> None:
        # discord_via="zapret" (по умолчанию) сильнее droute и старых оверрайдов.
        app = FakeApp(report=_report(), droute_enabled=True,
                      discord_via="zapret",
                      status={"zapret": {"running": True}})
        node = _destinations(app)["discord"]

        self.assertEqual(node["path"], "zapret")
        self.assertEqual(node["rule"], "discord_via")

    def test_blocked_direct_when_proxy_off(self) -> None:
        app = FakeApp(report=_report(), proxy={"running": False, "port": 10818})
        node = _destinations(app)["blocked"]

        self.assertEqual(node["path"], "direct")
        self.assertEqual(node["status"], "fail")
        self.assertIn("напрямую", node["detail"])

    def test_telegram_tgws_service_down(self) -> None:
        app = FakeApp(telegram_mode="tgws",
                      report=_report(("tgwsproxy", "ok")),
                      status={"tgwsproxy": {"running": False,
                                            "listening": False}})
        node = _destinations(app)["telegram"]

        self.assertEqual(node["path"], "tgws")
        self.assertEqual(node["status"], "fail")
        self.assertIn("служба не запущена", node["detail"])

    def test_telegram_tgws_service_up(self) -> None:
        app = FakeApp(telegram_mode="tgws",
                      report=_report(("tgwsproxy", "ok")),
                      status={"tgwsproxy": {"running": True, "listening": True}})
        node = _destinations(app)["telegram"]

        self.assertEqual(node["path"], "tgws")
        self.assertEqual(node["status"], "ok")
        self.assertEqual(node["detail"], "через tg-ws-proxy · порт 1443 слушает")

    def test_telegram_xray_goes_vpn(self) -> None:
        # Свежий health-отчёт — законное доказательство пути: статус из него.
        app = FakeApp(telegram_mode="xray", report=_report(("telegram", "ok")),
                      proxy={"running": True, "port": 10818})
        node = _destinations(app)["telegram"]

        self.assertEqual(node["path"], "vpn")
        self.assertNotEqual(node["status"], "fail")
        self.assertEqual(node["status"], "ok")
        self.assertIn("через VPN", node["detail"])

    def test_telegram_xray_without_evidence_is_unknown(self) -> None:
        # Прокси жив, но пробы нет и отчёт пуст: не «fail», а «не знаем».
        app = FakeApp(telegram_mode="xray", report={},
                      proxy={"running": True, "port": 10818})
        node = _destinations(app)["telegram"]

        self.assertEqual(node["path"], "vpn")
        self.assertEqual(node["status"], "unknown")
        self.assertIn("через VPN", node["detail"])

    def test_stale_report_is_unknown_not_fail(self) -> None:
        # health.json с прошлого запуска (`vpn: off`) — не приговор живому прокси.
        app = FakeApp(telegram_mode="xray",
                      report=_report(("vpn", "off"), ("telegram", "off"),
                                     age=900),
                      proxy={"running": True, "port": 10818})
        node = _destinations(app)["telegram"]

        self.assertEqual(node["status"], "unknown")
        self.assertNotEqual(node["status"], "fail")


class ProfileDestinationTests(unittest.TestCase):
    """Включённые профили — отдельными блоками в колонке адресатов."""

    def test_enabled_profile_gets_node(self) -> None:
        app = FakeApp(report=_report())
        nodes = _destinations_with_profiles(
            app, [_profile("steam", path="direct", title="Steam")])

        node = nodes["profile:steam"]
        self.assertEqual(node["path"], "direct")
        self.assertEqual(node["title"], "Steam")
        self.assertEqual(node["profile"], "steam")
        self.assertEqual(node["status"], "ok")

    def test_disabled_profile_absent(self) -> None:
        app = FakeApp(report=_report())
        nodes = _destinations_with_profiles(
            app, [_profile("steam", enabled=False)])

        self.assertNotIn("profile:steam", nodes)

    def test_nine_profiles_collapse_to_more(self) -> None:
        # Больше восьми блоков — схема нечитаема: хвост сводится в «и ещё N».
        app = FakeApp(report=_report())
        items = [_profile(f"p{index}") for index in range(9)]
        nodes = _destinations_with_profiles(app, items)

        self.assertNotIn("profile:p8", nodes)
        more = nodes["profile:more"]
        self.assertEqual(more["title"], "и ещё 1")
        self.assertEqual(more["detail"], "включённые профили")
        # Пометка — не профиль: пустое поле, поэтому карточка без data-owner.
        self.assertEqual(more["profile"], "")
        self.assertEqual(len([key for key in nodes if key.startswith("profile:")]), 9)

    def test_services_with_card_not_duplicated(self) -> None:
        app = FakeApp(report=_report())
        items = [_profile("youtube", path="vpn"), _profile("discord"),
                 _profile("telegram", path="vpn"), _profile("steam")]
        nodes = _destinations_with_profiles(app, items)

        for ident in ("youtube", "discord", "telegram"):
            with self.subTest(ident=ident):
                self.assertNotIn(f"profile:{ident}", nodes)
                self.assertIn(ident, nodes)
        self.assertIn("profile:steam", nodes)

    def test_profile_paths_map_to_branches(self) -> None:
        # Отдельной ветки TUN у адресатов нет: ``tun`` и ``proxy`` идут в VPN.
        app = FakeApp(report=_report())
        items = [_profile("proxy-profile", path="proxy"),
                 _profile("tun-profile", path="tun"),
                 _profile("tun-needed", path="tun", tun=True)]
        nodes = _destinations_with_profiles(app, items)

        for ident in ("proxy-profile", "tun-profile", "tun-needed"):
            with self.subTest(ident=ident):
                self.assertEqual(nodes[f"profile:{ident}"]["path"], "vpn")
        # Включён, но требует TUN, а туннель выключен — сейчас не работает.
        self.assertEqual(nodes["profile:tun-needed"]["status"], "unknown")
        self.assertEqual(nodes["profile:tun-profile"]["status"], "ok")


class TelegramTgwsProbeTests(unittest.TestCase):
    """В режиме tgws карточка Telegram даёт кнопку и живую пробу Bot API."""

    def _probe_then_node(self, item: dict | None) -> dict:
        app = FakeApp(telegram_mode="tgws",
                      report=_report(("tgwsproxy", "ok")),
                      status={"tgwsproxy": {"running": True,
                                            "listening": True}})
        facade = api.Api(app, live=api.LiveChecks(spawn=lambda run: run()))
        with mock.patch.object(api.blocked, "info",
                               return_value={"enabled": True,
                                             "installed": True,
                                             "count": 81061}), \
                mock.patch.object(api.routes, "proxy_domains",
                                  return_value=[]), \
                mock.patch.object(api.health, "_check_telegram",
                                  return_value=item):
            if item is not None:
                facade.probe_destinations(["telegram"], force=True)
            nodes = facade._destinations(app.cfg, app.health_report, {},
                                         app.status)
        return {node["id"]: node for node in nodes}["telegram"]

    def test_live_probe_ok_keeps_service_fact(self) -> None:
        node = self._probe_then_node({"state": "ok",
                                      "detail": "Bot API отвечает"})

        self.assertEqual(node["status"], "ok")
        # Проба — по существу, но факт службы («порт слушает») не подменён.
        self.assertIn("Bot API отвечает", node["detail"])
        self.assertIn("порт 1443 слушает", node["detail"])
        self.assertIs(node["probe"], True)
        self.assertIsNotNone(node["probe_at"])

    def test_no_probe_keeps_service_ok_and_gives_button(self) -> None:
        node = self._probe_then_node(None)

        # Служба работает — статус ok, а не unknown; кнопка пробы есть.
        self.assertEqual(node["status"], "ok")
        self.assertEqual(node["detail"], "через tg-ws-proxy · порт 1443 слушает")
        self.assertIs(node["probe"], True)
        self.assertIsNone(node["probe_at"])


class TelegramXrayProbeTests(unittest.TestCase):
    """В режиме xray карточка Telegram тоже даёт кнопку и время пробы."""

    def _node(self, with_probe: bool) -> dict:
        app = FakeApp(telegram_mode="xray", report={},
                      proxy={"running": True, "port": 10818})
        facade = api.Api(app, live=api.LiveChecks(spawn=lambda run: run()))
        with mock.patch.object(api.blocked, "info",
                               return_value={"enabled": True,
                                             "installed": True,
                                             "count": 81061}), \
                mock.patch.object(api.routes, "proxy_domains",
                                  return_value=[]), \
                mock.patch.object(api.health, "_check_telegram",
                                  return_value={"state": "ok",
                                                "detail": "Bot API отвечает"}):
            if with_probe:
                facade.probe_destinations(["telegram"], force=True)
            nodes = facade._destinations(app.cfg, app.health_report, {},
                                         app.status)
        return {node["id"]: node for node in nodes}["telegram"]

    def test_probe_fields_after_probe(self) -> None:
        node = self._node(True)

        self.assertIs(node["probe"], True)
        self.assertIsNotNone(node["probe_at"])
        self.assertIsNotNone(node["probe_age"])
        self.assertEqual(node["probe_path"], "vpn")
        self.assertEqual(node["status"], "ok")
        self.assertIn("Bot API отвечает", node["detail"])

    def test_no_probe_fields_without_probe(self) -> None:
        node = self._node(False)

        self.assertIs(node["probe"], True)
        self.assertIsNone(node["probe_at"])
        self.assertIsNone(node["probe_age"])
        self.assertIsNone(node["probe_path"])
        self.assertEqual(node["detail"], "через VPN · не проверено")


class LiveProbeTests(unittest.TestCase):
    """Живая проба Telegram через ``LiveChecks``: статус — по её результату."""

    def _second_pass(self, item: dict) -> dict:
        app = FakeApp(telegram_mode="xray", report={},
                      proxy={"running": True, "port": 10818})
        live = api.LiveChecks(spawn=lambda run: run())
        facade = api.Api(app, live=live)
        with mock.patch.object(api.blocked, "info",
                               return_value={"enabled": True,
                                             "installed": True,
                                             "count": 81061}), \
                mock.patch.object(api.routes, "proxy_domains",
                                  return_value=[]), \
                mock.patch.object(api.health, "_check_telegram",
                                  return_value=item):
            # Первый вызов только запускает (синхронную) пробу; второй читает кэш.
            facade._destinations(app.cfg, {}, {}, app.status)
            nodes = facade._destinations(app.cfg, {}, {}, app.status)
        return {node["id"]: node for node in nodes}["telegram"]

    def test_live_probe_ok(self) -> None:
        node = self._second_pass({"state": "ok", "detail": "Bot API через прокси"})

        self.assertEqual(node["path"], "vpn")
        self.assertEqual(node["status"], "ok")
        self.assertIn("Bot API", node["detail"])

    def test_live_probe_fail(self) -> None:
        node = self._second_pass({"state": "bad", "detail": "Bot API недоступен"})

        self.assertEqual(node["status"], "fail")
        self.assertIn("Bot API недоступен", node["detail"])



class LiveOverrideTests(unittest.TestCase):
    """Живая проба с кнопки сильнее устаревшего ``health.json``."""

    def _probe_then_node(self, item: str, retry: dict,
                         **cfg_overrides) -> dict:
        app = FakeApp(report=_report(("youtube", "unknown"),
                                     ("discord", "unknown"), age=900),
                      **cfg_overrides)
        live = api.LiveChecks(spawn=lambda run: run())
        facade = api.Api(app, live=live)
        with mock.patch.object(api.blocked, "info",
                               return_value={"enabled": True,
                                             "installed": True,
                                             "count": 81061}), \
                mock.patch.object(api.routes, "proxy_domains",
                                  return_value=[]), \
                mock.patch.object(api.health, "_http_retry",
                                  return_value=retry):
            facade.probe_destinations([item], force=True)
            nodes = facade._destinations(app.cfg, app.health_report, {},
                                         app.status)
        return {node["id"]: node for node in nodes}[item]

    def test_live_ok_beats_stale_health(self) -> None:
        node = self._probe_then_node("youtube", {"ok": True, "status": 200})

        self.assertEqual(node["path"], "zapret")
        self.assertEqual(node["status"], "ok")
        self.assertEqual(node["detail"], "напрямую · страница отвечает, 200")

    def test_live_fail_beats_fresh_health(self) -> None:
        app = FakeApp(report=_report(("discord", "ok")),
                      status={"zapret": {"running": True}})
        facade = api.Api(app, live=api.LiveChecks(spawn=lambda run: run()))
        with mock.patch.object(api.blocked, "info",
                               return_value={"enabled": True,
                                             "installed": True,
                                             "count": 81061}), \
                mock.patch.object(api.routes, "proxy_domains",
                                  return_value=[]), \
                mock.patch.object(api.health, "_http_retry",
                                  return_value={"ok": False, "error": "timeout"}):
            facade.probe_destinations(["discord"], force=True)
            nodes = facade._destinations(app.cfg, app.health_report, {},
                                         app.status)
        node = {item["id"]: item for item in nodes}["discord"]
        self.assertEqual(node["status"], "fail")
        self.assertIn("нет ответа", node["detail"])


class ProbeFreshnessTests(unittest.TestCase):
    """Время пробы уходит в снимок: карточка пишет «проверено N мин назад»."""

    def _node_after_probe(self) -> tuple[dict, float]:
        app = FakeApp(report={}, status={"zapret": {"running": True}})
        facade = api.Api(app, live=api.LiveChecks(spawn=lambda run: run()))
        with mock.patch.object(api.blocked, "info",
                               return_value={"enabled": True,
                                             "installed": True,
                                             "count": 81061}), \
                mock.patch.object(api.routes, "proxy_domains",
                                  return_value=[]), \
                mock.patch.object(api.health, "_http_retry",
                                  return_value={"ok": True, "status": 200}):
            before = time.time()
            facade.probe_destinations(["youtube"], force=True)
            nodes = facade._destinations(app.cfg, {}, {}, app.status)
        return {item["id"]: item for item in nodes}["youtube"], before

    def test_live_result_carries_probe_time(self) -> None:
        node, before = self._node_after_probe()

        self.assertEqual(node["status"], "ok")
        self.assertIsNotNone(node["probe_at"])
        self.assertAlmostEqual(float(node["probe_at"]), before, delta=5.0)
        self.assertGreaterEqual(node["probe_age"], 0.0)
        self.assertLess(node["probe_age"], 5.0)

    def test_dest_fresh_is_ten_minutes(self) -> None:
        self.assertEqual(api.Api.DEST_FRESH, 600.0)


class ProbePathTests(unittest.TestCase):
    """Проба идёт тем же путём, что нарисован на схеме."""

    def _probe(self, item: str, **cfg_overrides):
        app = FakeApp(report={}, **cfg_overrides)
        facade = api.Api(app, live=api.LiveChecks(spawn=lambda run: run()))
        with mock.patch.object(api.blocked, "info",
                               return_value={"enabled": True,
                                             "installed": True,
                                             "count": 81061}), \
                mock.patch.object(api.routes, "proxy_domains",
                                  return_value=[]), \
                mock.patch.object(api.health, "_http_retry",
                                  return_value={"ok": True, "status": 200}) as retry, \
                mock.patch.object(api.health, "_stream_context") as context:
            out = facade.probe_destinations([item], force=True)
        return out[item], retry, context

    def test_zapret_probe_is_direct(self) -> None:
        result, retry, context = self._probe(
            "youtube", youtube_via_vpn=False,
            status={"zapret": {"running": True}})

        context.assert_not_called()
        self.assertIsNone(retry.call_args.args[1])
        self.assertEqual(result["state"], "ok")
        self.assertTrue(result["detail"].startswith("напрямую · "))

    def test_vpn_probe_uses_proxy(self) -> None:
        result, retry, context = self._probe(
            "youtube", youtube_via_vpn=True,
            proxy={"running": True, "port": 10818},
            status={"zapret": {"running": True}})

        context.assert_not_called()
        self.assertEqual(retry.call_args.args[1], 10818)
        self.assertTrue(result["detail"].startswith("через VPN · "))


class StableProbeKeyTests(unittest.TestCase):
    """Ключ пробы не кодирует путь: смена маршрута не теряет результат."""

    def test_discord_probe_visible_after_path_change(self) -> None:
        app = FakeApp(report={}, droute_enabled=True, discord_via="zapret",
                      status={"zapret": {"running": True}})
        facade = api.Api(app, live=api.LiveChecks(spawn=lambda run: run()))
        with mock.patch.object(api.blocked, "info",
                               return_value={"enabled": True,
                                             "installed": True,
                                             "count": 81061}), \
                mock.patch.object(api.routes, "proxy_domains",
                                  return_value=[]), \
                mock.patch.object(api.health, "_http_retry",
                                  return_value={"ok": True, "status": 200}):
            # Проба снята, пока путь на схеме — zapret.
            facade.probe_destinations(["discord"], force=True)
            # Схема переехала на vpn: zapret остановлен, droute уводит в туннель.
            app.status = {"zapret": {"running": False}}
            nodes = facade._destinations(app.cfg, {}, {}, app.status)
        node = {item["id"]: item for item in nodes}["discord"]

        self.assertEqual(node["path"], "vpn")
        self.assertEqual(node["status"], "ok")
        self.assertEqual(node["probe_path"], "zapret")
        self.assertIn("проверено по пути zapret", node["detail"])

    def test_telegram_probe_key_matches(self) -> None:
        # Запись (probe_destinations) и чтение (_destinations) — один ключ,
        # поэтому живой результат виден, а не подменяется пустым health.
        app = FakeApp(telegram_mode="xray", report={},
                      proxy={"running": True, "port": 10818})
        facade = api.Api(app, live=api.LiveChecks(spawn=lambda run: run()))
        with mock.patch.object(api.blocked, "info",
                               return_value={"enabled": True,
                                             "installed": True,
                                             "count": 81061}), \
                mock.patch.object(api.routes, "proxy_domains",
                                  return_value=[]), \
                mock.patch.object(api.health, "_check_telegram",
                                  return_value={"state": "ok",
                                                "detail": "Bot API отвечает"}):
            facade.probe_destinations(["telegram"], force=True)
            nodes = facade._destinations(app.cfg, {}, {}, app.status)
        node = {item["id"]: item for item in nodes}["telegram"]

        self.assertEqual(node["path"], "vpn")
        self.assertEqual(node["status"], "ok")
        self.assertIn("Bot API", node["detail"])


class LiveChecksStateTests(unittest.TestCase):
    def test_running_false_after_sync_probe(self) -> None:
        live = api.LiveChecks(spawn=lambda run: run())
        out = live.result("probe:test", lambda: {"state": "ok",
                                                 "detail": "ок"})

        self.assertIs(out["running"], False)
        self.assertEqual(out["state"], "ok")

    def test_peek_does_not_start_probe(self) -> None:
        spawn = mock.Mock()
        live = api.LiveChecks(spawn=spawn)

        self.assertIsNone(live.peek("probe:test"))
        spawn.assert_not_called()


class SnapshotNoNetworkTests(unittest.TestCase):
    def test_snapshot_probes_nothing(self) -> None:
        app = FakeApp(report=_report(("youtube", "ok"), ("discord", "ok")))
        facade = api.Api(app)
        with mock.patch.object(api.tun, "status", return_value={}), \
                mock.patch.object(api.status, "is_admin", return_value=False), \
                mock.patch.object(api.components, "latest_zapret_release",
                                  return_value=None), \
                mock.patch.object(api.traffic.xraystats, "query",
                                  return_value=None), \
                mock.patch.object(api.health, "collect") as collect, \
                mock.patch.object(api.health, "probe_streams") as streams, \
                mock.patch.object(api.health, "_http") as http, \
                mock.patch.object(api.health, "_http_retry") as retry, \
                mock.patch.object(api.health, "_tcp") as tcp, \
                mock.patch.object(api.routes, "probe") as route_probe, \
                mock.patch.object(api.routes, "proxy_domains",
                                  return_value=[]) as proxy_domains, \
                mock.patch.object(api.blocked, "info",
                                  return_value={"enabled": True,
                                                "installed": True,
                                                "count": 81061}) as blocked_info:
            first = facade.snapshot()
            second = facade.snapshot()

        for label, spy in (("health.collect", collect),
                           ("health.probe_streams", streams),
                           ("health._http", http),
                           ("health._http_retry", retry),
                           ("health._tcp", tcp),
                           ("routes.probe", route_probe)):
            with self.subTest(probe=label):
                spy.assert_not_called()
        self.assertIn("destinations", first)
        self.assertIn("destinations", second)
        self.assertEqual(first["destinations"], second["destinations"])
        # Число доменов кэшируется: файл geosite не разбирается на каждый тик.
        self.assertEqual(blocked_info.call_count, 1)
        self.assertEqual(proxy_domains.call_count, 1)


if __name__ == "__main__":
    unittest.main()
