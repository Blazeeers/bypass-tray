"""zapret 2.0: реальные ``general*.bat`` релиза Flowseal против образа службы.

Фикстуры — настоящие ``general.bat`` и ``general (ALT14).bat`` из
``zapret-discord-youtube-2.0.0.zip``. Образ службы собирается по правилам
``service.bat`` (строки 288–334): хвост строки запуска после ``winws2.exe``,
склейка ``^``-продолжений, подстановки ``%BIN%``/``%LISTS%``/``%LUA%``,
GameFilter и YouTube WS, экранирование кавычек. Пустые строки, как и
``for /f``, пропускаются.
"""

from __future__ import annotations

import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import status  # noqa: E402

FIXTURES = Path(__file__).resolve().parent / "fixtures" / "zapret2"

#: Профиль YouTube WS «ws-disorder» из service.bat 2.0.0: глобальные опции
#: и профиль GooglevideoWS с действием выбранного режима.
WS_OPTIONS = (
    '--wf-tcp-empty=1 --ipcache-hostname=1 '
    '--lua-init=@"..\\lua\\wssize-compensate.lua" '
    '--lua-init=@"..\\lua\\wssize-retry.lua"'
)
WS_PROFILE = (
    '--name=GooglevideoWS --filter-tcp=443 '
    '--hostlist-domains=googlevideo.com --payload=all '
    '--in-range=-s1 --lua-desync=wssize_first_retry '
    '--lua-desync=wssize_compensate --in-range=x '
    '--lua-desync=wssize:wsize=1:scale=1 '
    '--payload=tls_client_hello '
    '--lua-desync=multidisorder:pos=1,midsld-1:ip_id=zero --new'
)


def service_image(bat_text: str, game_tcp: str = "",
                  game_udp: str = "", youtube_ws: bool = False) -> str:
    """Собрать ImagePath службы из .bat так, как это делает service.bat."""
    ws_options = WS_OPTIONS if youtube_ws else ""
    ws_profile = WS_PROFILE if youtube_ws else ""

    args = "--chdir"
    capture = 0
    for raw in bat_text.splitlines():
        line = raw
        # for /f пропускает пустые строки; без этого захват рвался на пустой
        # строке между строкой запуска и ^-продолжениями.
        if not line.strip():
            continue
        if capture == 0 and line.lower().startswith("start "):
            index = line.lower().find("winws2.exe")
            if index != -1:
                line = line[index + len("winws2.exe"):]
                capture = 1
        if capture == 1:
            if line.endswith("^"):
                line = line[:-1]
            else:
                capture = 2
            if line.startswith(" "):
                line = line[1:]
            if line.endswith(" "):
                line = line[:-1]
            line = line.replace("%BIN%", ".\\")
            line = line.replace("%LISTS%", "..\\lists\\")
            line = line.replace("%LUA%", "..\\lua\\")
            line = line.replace("%GameFilterTCP%", game_tcp)
            line = line.replace("%GameFilterUDP%", game_udp)
            line = line.replace("%YoutubeWSOptions%", ws_options)
            line = line.replace("%YoutubeWSProfile%", ws_profile)
            args = args + " " + line
    return '"C:\\zapret\\bin\\winws2.exe" ' + args.replace('"', '\\"')


def read_bats() -> dict[str, str]:
    return {name: (FIXTURES / name).read_text(encoding="utf-8")
            for name in ("general.bat", "general (ALT14).bat")}


class RealBatFingerprintTests(unittest.TestCase):
    def test_fingerprint_is_not_eaten_by_bat_variables(self) -> None:
        # Старый BAT_VAR_RE (%[^%]+%) съедал текст от %~dp0 до %~n0 целиком,
        # и отпечаток реального .bat выходил пустым.
        for name, text in read_bats().items():
            with self.subTest(name=name):
                pairs = status._fingerprint_v2(text, name)
                self.assertGreater(len(pairs), 3)
                self.assertTrue(any(option.startswith("lua-desync")
                                    for option, _value in pairs))


class RealBatIdentifyTests(unittest.TestCase):
    def setUp(self) -> None:
        self.bats = read_bats()

    def assert_identified(self, game_tcp: str, game_udp: str,
                          youtube_ws: bool) -> None:
        for name, text in self.bats.items():
            with self.subTest(name=name, tcp=game_tcp or "off",
                              udp=game_udp or "off", ws=youtube_ws):
                image = service_image(text, game_tcp, game_udp, youtube_ws)
                self.assertEqual(status.identify_v2(self.bats, image), name)

    def test_ws_off_game_filter_off(self) -> None:
        self.assert_identified("", "", False)

    def test_ws_off_game_filter_all(self) -> None:
        self.assert_identified("1024-65535", "1024-65535", False)

    def test_ws_off_game_filter_tcp_only(self) -> None:
        self.assert_identified("443", "", False)

    def test_ws_on_game_filter_off(self) -> None:
        self.assert_identified("", "", True)

    def test_ws_on_game_filter_all(self) -> None:
        self.assert_identified("1024-65535", "1024-65535", True)

    def test_ws_on_game_filter_mixed(self) -> None:
        self.assert_identified("443,8443", "50000-50100", True)


class RealBatDigestTests(unittest.TestCase):
    def test_digest_skips_wssize_methods(self) -> None:
        text = read_bats()["general.bat"]
        image = service_image(text, youtube_ws=True)
        self.assertIn("wssize", image)
        digest = status.strategy_digest(image)
        self.assertTrue(digest)
        self.assertNotIn("wssize", digest)


if __name__ == "__main__":
    unittest.main()
