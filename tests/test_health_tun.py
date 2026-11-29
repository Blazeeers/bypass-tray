"""TUN и выбор сервера: off-статусы в полном туннеле, фильтр РФ.

Живая сеть и файлы не трогаются: ``tun.status``, ``cached_servers`` и
проверки серверов подменяются. Запуск:
``python -m unittest discover -s tests -p "test_*.py"``.
"""

from __future__ import annotations

import sys
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import health, xray  # noqa: E402

UUID = "11111111-1111-1111-1111-111111111111"
RU_LINK = (f"vless://{UUID}@ru-yt.watchnode.shop:443#ru-fast")
FOREIGN_LINK = f"vless://{UUID}@fi.example.com:443#fi-slow"

RU_ROW = {"name": "🇷🇺 Россия YouTube 1 без рекламы",
          "host": "ru-yt.watchnode.shop", "port": 443,
          "latency": 10, "link": RU_LINK}
FOREIGN_ROW = {"name": "🇫🇮 Финляндия 2", "host": "fi.example.com",
               "port": 443, "latency": 60, "link": FOREIGN_LINK}


class TunHealthTests(unittest.TestCase):
    """В TUN zapret и tg-ws-proxy выключены намеренно — это не тревога."""

    def _zapret(self):
        with mock.patch("bypass_tray.tun.status",
                        return_value={"running": False}):
            return health._check_zapret(
                {"zapret": {"running": False, "dir": "C:/Zapret"}},
                {"tun_enabled": True})

    def _tgws(self):
        with mock.patch("bypass_tray.tun.status",
                        return_value={"running": False}):
            return health._check_tgws(
                {"tgwsproxy": {"listening": False}},
                {"tun_enabled": True})

    def test_zapret_off_in_tun(self) -> None:
        item = self._zapret()
        self.assertEqual(item["state"], "off")
        self.assertIn("работает TUN", item["detail"])

    def test_tgws_off_in_tun(self) -> None:
        item = self._tgws()
        self.assertEqual(item["state"], "off")
        self.assertIn("режим TUN", item["detail"])

    def test_verdict_not_degraded_by_tun_off(self) -> None:
        items = [self._zapret(), self._tgws(),
                 {"id": "vpn", "state": "ok"},
                 {"id": "youtube", "state": "ok"},
                 {"id": "discord", "state": "ok"},
                 {"id": "deepseek", "state": "ok"},
                 {"id": "telegram", "state": "ok"}]
        cfg = {"tun_enabled": True}
        self.assertEqual(health.level(items, cfg), "ok")
        self.assertEqual(health.verdict(items), "ok")


class RussianServerTests(unittest.TestCase):
    def test_flag_and_name(self) -> None:
        self.assertTrue(xray.is_russian_server(
            {"name": "🇷🇺 Россия YouTube 1 без рекламы",
             "host": "ru-yt.watchnode.shop"}))

    def test_foreign_name(self) -> None:
        self.assertFalse(xray.is_russian_server(
            {"name": "🇫🇮 Финляндия 2", "host": "x.watchnode.shop"}))

    def test_ru_tld(self) -> None:
        self.assertTrue(xray.is_russian_server({"name": "X", "host": "example.ru"}))

    def test_ru_inside_word_is_not_russia(self) -> None:
        # «ru» внутри слова — не домен .ru и не префикс ru-.
        self.assertFalse(xray.is_russian_server(
            {"name": "Rutracker", "host": "rutracker.org"}))

    def test_missing_fields(self) -> None:
        self.assertFalse(xray.is_russian_server(None))
        self.assertFalse(xray.is_russian_server({}))


class RankingTests(unittest.TestCase):
    """Быстрый РФ-сервер не должен выигрывать у медленного зарубежного."""

    def _probe(self, server, timeout=5.0) -> int:
        return 10 if server["host"] == "ru-yt.watchnode.shop" else 60

    def test_rank_servers_excludes_russian(self) -> None:
        with mock.patch.object(xray, "probe_server", side_effect=self._probe):
            alive = xray.rank_servers([RU_LINK, FOREIGN_LINK])
        self.assertEqual([s["host"] for s in alive], ["fi.example.com"])

    def test_pick_server_skips_russian(self) -> None:
        with mock.patch.object(xray, "probe_server", side_effect=self._probe):
            picked = xray.pick_server([RU_LINK, FOREIGN_LINK])
        self.assertIsNotNone(picked)
        self.assertEqual(picked["host"], "fi.example.com")


class SwitchCandidateTests(unittest.TestCase):
    def test_only_russian_returns_error(self) -> None:
        result, attempted, used = xray._switch_candidates(
            [dict(RU_ROW)], set(), None, 3)
        self.assertFalse(result.get("ok"))
        self.assertEqual(result.get("error"), "нет доступных зарубежных серверов")
        self.assertEqual(attempted, set())
        self.assertEqual(used, 0)

    def test_foreign_candidate_is_chosen(self) -> None:
        seen: list[dict] = []

        def apply(server, cfg=None, **kwargs):
            seen.append(server)
            return {"ok": True}

        with mock.patch.object(xray, "_apply_verified", side_effect=apply):
            result, _attempted, used = xray._switch_candidates(
                [dict(RU_ROW), dict(FOREIGN_ROW)], set(), None, 3)
        self.assertTrue(result.get("ok"))
        self.assertEqual([s["host"] for s in seen], ["fi.example.com"])
        self.assertEqual(used, 1)


class PickForeignServerTests(unittest.TestCase):
    def test_picks_foreign_from_cache(self) -> None:
        with mock.patch.object(xray, "cached_servers",
                               return_value=[dict(RU_ROW), dict(FOREIGN_ROW)]):
            picked = xray.pick_foreign_server({})
        self.assertIsNotNone(picked)
        self.assertEqual(picked["host"], "fi.example.com")

    def test_empty_cache_returns_none(self) -> None:
        with mock.patch.object(xray, "cached_servers", return_value=[]):
            self.assertIsNone(xray.pick_foreign_server(None))

    def test_only_russian_cache_returns_none(self) -> None:
        with mock.patch.object(xray, "cached_servers",
                               return_value=[dict(RU_ROW)]):
            self.assertIsNone(xray.pick_foreign_server({}))


if __name__ == "__main__":
    unittest.main()
