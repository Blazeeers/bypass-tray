"""zapret 2.0: имя стратегии из реестра службы и отпечаток winws2."""

from __future__ import annotations

import sys
import tempfile
import types
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import status, zapret_core  # noqa: E402

SERVICE_PATH = r"SYSTEM\CurrentControlSet\Services\zapret"
HKEY_LOCAL_MACHINE = 0x80000002

GENERAL_BAT = (
    '@echo off\n'
    'set "BIN=%~dp0bin\\"\n'
    'set "LISTS=%~dp0lists\\"\n'
    'start "zapret: general" /min "%BIN%winws2.exe" '
    "--wf-tcp-out=80,443 ^\n"
    '--hostlist="%LISTS%list-general.txt" ^\n'
    "--lua-desync=fake:blob=quic_google:repeats=6 ^\n"
    "--lua-desync=multisplit:pos=1:seqovl=681 ^\n"
    "--new\n"
)

ALT14_BAT = (
    '@echo off\n'
    'set "BIN=%~dp0bin\\"\n'
    'set "LISTS=%~dp0lists\\"\n'
    'start "zapret: alt14" /min "%BIN%winws2.exe" '
    "--wf-tcp-out=80,443 ^\n"
    '--hostlist="%LISTS%list-general.txt" ^\n'
    "--lua-desync=fake:blob=stun2:repeats=11 ^\n"
    "--lua-desync=multidisorder:pos=1,midsld ^\n"
    "--new\n"
)

GENERAL_CMD = (
    r'"C:\zapret\bin\winws2.exe" --wf-tcp-out=80,443 '
    r'--hostlist="C:\zapret\lists\list-general.txt" '
    "--lua-desync=fake:blob=quic_google:repeats=6 "
    "--lua-desync=multisplit:pos=1:seqovl=681 --new"
)

ALT14_CMD = (
    r'"C:\zapret\bin\winws2.exe" --wf-tcp-out=80,443 '
    r'--hostlist="C:\zapret\lists\list-general.txt" '
    "--lua-desync=fake:blob=stun2:repeats=11 "
    "--lua-desync=multidisorder:pos=1,midsld --new"
)


class _FakeKey:
    def __init__(self, path: str) -> None:
        self.path = path

    def __enter__(self) -> "_FakeKey":
        return self

    def __exit__(self, *exc) -> bool:
        return False

    def Close(self) -> None:
        return None


class _FakeWinreg(types.ModuleType):
    """Мини-замена ``winreg``: одна служба и одно значение."""

    HKEY_LOCAL_MACHINE = HKEY_LOCAL_MACHINE

    def __init__(self, values: dict[str, str] | None = None) -> None:
        super().__init__("winreg")
        self.values = dict(values or {})
        self.queried: list[tuple[str, str]] = []

    def OpenKey(self, root, path):
        if (root, path) != (HKEY_LOCAL_MACHINE, SERVICE_PATH) or not self.values:
            raise FileNotFoundError(2, "не найдено")
        return _FakeKey(path)

    def QueryValueEx(self, key, name):
        self.queried.append((key.path, name))
        if name not in self.values:
            raise FileNotFoundError(2, "не найдено")
        return (self.values[name], 1)

    def CloseKey(self, key) -> None:
        return None


def _with_winreg(values: dict[str, str] | None = None):
    return mock.patch.dict(sys.modules, {"winreg": _FakeWinreg(values)})


class StrategyNameTests(unittest.TestCase):
    def test_value_from_registry(self) -> None:
        fake = _FakeWinreg({"zapret-discord-youtube": "  general (ALT14) "})
        with mock.patch.dict(sys.modules, {"winreg": fake}):
            self.assertEqual(status.strategy_name(), "general (ALT14)")
        self.assertEqual(fake.queried, [(SERVICE_PATH, status.STRATEGY_VALUE)])

    def test_missing_value_is_empty(self) -> None:
        with _with_winreg({"другое": "x"}):
            self.assertEqual(status.strategy_name(), "")

    def test_missing_service_is_empty(self) -> None:
        with _with_winreg(None):
            self.assertEqual(status.strategy_name(), "")

    def test_import_error_is_empty(self) -> None:
        with mock.patch.dict(sys.modules, {"winreg": None}):
            self.assertEqual(status.strategy_name(), "")

    def test_registry_value_constant(self) -> None:
        self.assertEqual(status.STRATEGY_VALUE, "zapret-discord-youtube")


class DigestTests(unittest.TestCase):
    def test_v2_collects_lua_methods(self) -> None:
        cmdline = (
            r'"C:\z\bin\winws2.exe" '
            "--lua-desync=fake:blob=quic_google:repeats=6 "
            "--lua-desync=multisplit:pos=1:seqovl=681"
        )
        self.assertEqual(status.strategy_digest(cmdline), "fake multisplit")

    def test_v2_keeps_order_and_deduplicates(self) -> None:
        cmdline = (
            "winws2.exe --lua-desync=multidisorder:pos=1 "
            "--lua-desync=fake:blob=a --lua-desync=multidisorder:pos=2"
        )
        self.assertEqual(status.strategy_digest(cmdline),
                         "multidisorder fake")

    def test_v1_unchanged(self) -> None:
        cmdline = ("winws.exe --dpi-desync=fake --dpi-desync=fake "
                   "--dpi-desync=split")
        self.assertEqual(status.strategy_digest(cmdline), "fake split")

    def test_empty(self) -> None:
        self.assertEqual(status.strategy_digest(""), "")


class IdentifyV2Tests(unittest.TestCase):
    def test_exact_match(self) -> None:
        bats = {"general.bat": GENERAL_BAT, "general (ALT14).bat": ALT14_BAT}
        self.assertEqual(status.identify_v2(bats, GENERAL_CMD), "general.bat")
        self.assertEqual(status.identify_v2(bats, ALT14_CMD),
                         "general (ALT14).bat")

    def test_mismatch_is_empty(self) -> None:
        bats = {"general.bat": GENERAL_BAT}
        self.assertEqual(status.identify_v2(bats, ALT14_CMD), "")

    def test_empty_cmdline_is_empty(self) -> None:
        self.assertEqual(status.identify_v2({"general.bat": GENERAL_BAT}, ""),
                         "")


class CollectTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.dir = Path(self.tmp.name)
        (self.dir / "bin").mkdir()
        (self.dir / "bin" / "winws2.exe").write_bytes(b"")
        (self.dir / "general.bat").write_text(GENERAL_BAT, encoding="utf-8")
        (self.dir / "general (ALT14).bat").write_text(
            ALT14_BAT, encoding="utf-8")
        self.cfg = {"zapret_dir": str(self.dir)}
        self.addCleanup(self.tmp.cleanup)

    def collect(self, processes, service_cmd, registered):
        with mock.patch.object(status, "_processes", return_value=processes), \
                mock.patch.object(status, "_service_exists",
                                  return_value=bool(service_cmd)), \
                mock.patch.object(status, "service_image_path",
                                  return_value=service_cmd), \
                _with_winreg({"zapret-discord-youtube": registered}
                             if registered else None):
            return status.collect(self.cfg)["zapret"]

    def test_process_matching_registry(self) -> None:
        zapret = self.collect([("winws2.exe", GENERAL_CMD)], ALT14_CMD,
                              "general")
        self.assertEqual(zapret["core"], zapret_core.CORE_V2)
        self.assertEqual(zapret["strategy"], "general.bat")
        self.assertEqual(zapret["cmdline_source"], "process")

    def test_stale_registry_with_other_process_is_empty(self) -> None:
        zapret = self.collect([("winws2.exe", GENERAL_CMD)], ALT14_CMD,
                              "general (ALT14)")
        self.assertEqual(zapret["strategy"], "")

    def test_service_uses_registry_name(self) -> None:
        zapret = self.collect([], ALT14_CMD, "general (ALT14)")
        self.assertEqual(zapret["core"], zapret_core.CORE_V2)
        self.assertEqual(zapret["strategy"], "general (ALT14).bat")
        self.assertEqual(zapret["cmdline_source"], "service")

    def test_process_without_registry_uses_fingerprint(self) -> None:
        zapret = self.collect([("winws2.exe", GENERAL_CMD)], "", "")
        self.assertEqual(zapret["strategy"], "general.bat")

    def test_v1_strategy_still_identified(self) -> None:
        (self.dir / "bin" / "winws2.exe").unlink()
        (self.dir / "bin" / "winws.exe").write_bytes(b"")
        (self.dir / "general.bat").write_text(
            '@echo off\nstart "x" /min "%BIN%winws.exe" '
            "--dpi-desync=fake --dpi-desync=fake "
            "--dpi-desync=split --dpi-desync=split\n",
            encoding="utf-8")
        cmd = (r'"C:\zapret\bin\winws.exe" --dpi-desync=fake '
               "--dpi-desync=fake --dpi-desync=split --dpi-desync=split")
        zapret = self.collect([("winws.exe", cmd)], "", "")
        self.assertEqual(zapret["core"], zapret_core.CORE_V1)
        self.assertEqual(zapret["strategy"], "general.bat")


if __name__ == "__main__":
    unittest.main()
