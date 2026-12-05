"""Стратегия, когда psutil отдал командную строку без кавычек.

Живой случай: winws.exe запущен службой из ``C:\\Program Files\\Zapret``.
``psutil`` склеивает argv и теряет кавычки, путь с пробелом рвётся на первом
пробеле (``--dpi-desync-fake-tls=C:\\Program``), и отпечаток не совпадает ни
с одним ``general*.bat``. Образ службы в реестре кавычки сохраняет — по нему
стратегия и находится.
"""

from __future__ import annotations

import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import status  # noqa: E402

#: v1-стратегия с fake-файлом в пути с пробелом: именно это значение
#: обрывается на пробеле, если кавычки потеряны.
GENERAL_BAT_V1 = (
    '@echo off\n'
    'start "zapret: general" /min "%~dp0bin\\winws.exe" '
    "--wf-tcp=80,443 ^\n"
    "--dpi-desync=fake ^\n"
    '--dpi-desync-fake-tls="%~dp0bin\\tls_clienthello_www_google_com.bin" ^\n'
    "--dpi-desync=fake,multisplit ^\n"
    "--dpi-desync-split-pos=1 --new\n"
)

#: Командная строка процесса: кавычек нет, путь развалился.
BROKEN_CMD = (
    "C:\\Program Files\\Zapret\\bin\\winws.exe --wf-tcp=80,443 "
    "--dpi-desync=fake "
    "--dpi-desync-fake-tls=C:\\Program Files\\Zapret\\bin"
    "\\tls_clienthello_www_google_com.bin "
    "--dpi-desync=fake,multisplit --dpi-desync-split-pos=1 --new"
)

#: ImagePath службы: кавычки на месте.
SERVICE_CMD = (
    '"C:\\Program Files\\Zapret\\bin\\winws.exe" --wf-tcp=80,443 '
    "--dpi-desync=fake "
    '--dpi-desync-fake-tls="C:\\Program Files\\Zapret\\bin'
    '\\tls_clienthello_www_google_com.bin" '
    "--dpi-desync=fake,multisplit --dpi-desync-split-pos=1 --new"
)

GENERAL_BAT_V2 = (
    '@echo off\n'
    'start "zapret: general" /min "%~dp0bin\\winws2.exe" '
    "--wf-tcp-out=80,443 ^\n"
    '--hostlist="%~dp0lists\\list-general.txt" ^\n'
    "--lua-desync=fake:blob=quic_google:repeats=6 ^\n"
    "--lua-desync=multisplit:pos=1:seqovl=681 ^\n"
    "--new\n"
)

BROKEN_CMD_V2 = (
    "C:\\Program Files\\Zapret\\bin\\winws2.exe --wf-tcp-out=80,443 "
    "--hostlist=C:\\Program Files\\Zapret\\lists\\list-general.txt "
    "--lua-desync=fake:blob=quic_google:repeats=6 "
    "--lua-desync=multisplit:pos=1:seqovl=681 --new"
)

SERVICE_CMD_V2 = (
    '"C:\\Program Files\\Zapret\\bin\\winws2.exe" --wf-tcp-out=80,443 '
    '--hostlist="C:\\Program Files\\Zapret\\lists\\list-general.txt" '
    "--lua-desync=fake:blob=quic_google:repeats=6 "
    "--lua-desync=multisplit:pos=1:seqovl=681 --new"
)


class _FakeKey:
    def __enter__(self):
        return self

    def __exit__(self, *exc) -> bool:
        return False

    def Close(self) -> None:
        return None


class _NoWinreg:
    """Службы в реестре нет: запись стратегии пуста, но модуль есть."""

    HKEY_LOCAL_MACHINE = 0x80000002

    def OpenKey(self, root, path):
        raise FileNotFoundError(2, "не найдено")

    def QueryValueEx(self, key, name):
        raise FileNotFoundError(2, "не найдено")


def _no_winreg():
    return mock.patch.dict(sys.modules, {"winreg": _NoWinreg()})


class CollectMixin:
    """Сборка ``collect`` на временном каталоге с одним .bat."""

    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.base = Path(self.tmp.name)

    def collect(self, processes, service_cmd, cfg):
        with mock.patch.object(status, "_processes", return_value=processes), \
                mock.patch.object(status, "_service_exists",
                                  return_value=bool(service_cmd)), \
                mock.patch.object(status, "service_image_path",
                                  return_value=service_cmd), \
                _no_winreg():
            return status.collect(cfg)["zapret"]


class QuotesV1Tests(CollectMixin, unittest.TestCase):
    def test_unquoted_cmdline_falls_back_to_service(self) -> None:
        zapret_dir = self.base / "Zapret"
        (zapret_dir / "bin").mkdir(parents=True)
        (zapret_dir / "bin" / "winws.exe").write_bytes(b"")
        (zapret_dir / "general.bat").write_text(GENERAL_BAT_V1,
                                                encoding="utf-8")
        zapret = self.collect([("winws.exe", BROKEN_CMD)], SERVICE_CMD,
                              {"zapret_dir": str(zapret_dir)})
        self.assertEqual(zapret["strategy"], "general.bat")
        self.assertEqual(zapret["cmdline_source"], "service")

    def test_broken_cmdline_without_service_is_empty(self) -> None:
        zapret_dir = self.base / "Zapret"
        (zapret_dir / "bin").mkdir(parents=True)
        (zapret_dir / "bin" / "winws.exe").write_bytes(b"")
        (zapret_dir / "general.bat").write_text(GENERAL_BAT_V1,
                                                encoding="utf-8")
        zapret = self.collect([("winws.exe", BROKEN_CMD)], "",
                              {"zapret_dir": str(zapret_dir)})
        self.assertEqual(zapret["strategy"], "")
        self.assertEqual(zapret["cmdline_source"], "process")

    def test_bats_dir_next_to_service_exe(self) -> None:
        zapret_dir = self.base / "Zapret"
        (zapret_dir / "bin").mkdir(parents=True)
        (zapret_dir / "bin" / "winws.exe").write_bytes(b"")
        (zapret_dir / "general.bat").write_text(GENERAL_BAT_V1,
                                                encoding="utf-8")
        image_path = SERVICE_CMD.replace(
            '"C:\\Program Files\\Zapret\\bin\\winws.exe"',
            f'"{zapret_dir / "bin" / "winws.exe"}"')
        zapret = self.collect([], image_path, {"zapret_dir": ""})
        self.assertEqual(zapret["bats_dir"], str(zapret_dir))
        self.assertEqual(zapret["strategy"], "general.bat")
        self.assertEqual(zapret["dir"], "")


class QuotesV2Tests(CollectMixin, unittest.TestCase):
    def test_unquoted_cmdline_falls_back_to_service(self) -> None:
        zapret_dir = self.base / "Zapret"
        (zapret_dir / "bin").mkdir(parents=True)
        (zapret_dir / "bin" / "winws2.exe").write_bytes(b"")
        (zapret_dir / "general.bat").write_text(GENERAL_BAT_V2,
                                                encoding="utf-8")
        zapret = self.collect([("winws2.exe", BROKEN_CMD_V2)], SERVICE_CMD_V2,
                              {"zapret_dir": str(zapret_dir)})
        self.assertEqual(zapret["core"], "v2")
        self.assertEqual(zapret["strategy"], "general.bat")

    def test_broken_cmdline_without_service_is_empty(self) -> None:
        zapret_dir = self.base / "Zapret"
        (zapret_dir / "bin").mkdir(parents=True)
        (zapret_dir / "bin" / "winws2.exe").write_bytes(b"")
        (zapret_dir / "general.bat").write_text(GENERAL_BAT_V2,
                                                encoding="utf-8")
        zapret = self.collect([("winws2.exe", BROKEN_CMD_V2)], "",
                              {"zapret_dir": str(zapret_dir)})
        self.assertEqual(zapret["strategy"], "")


class ServiceBatsDirTests(unittest.TestCase):
    def test_parent_of_bin(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp) / "Zapret"
            (root / "bin").mkdir(parents=True)
            (root / "general.bat").write_text("", encoding="utf-8")
            found = status.service_bats_dir(f'"{root / "bin" / "winws.exe"}"')
            self.assertEqual(found, root)

    def test_bat_next_to_exe(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "general.bat").write_text("", encoding="utf-8")
            found = status.service_bats_dir(f'"{root / "winws.exe"}" --wf-tcp=1')
            self.assertEqual(found, root)

    def test_no_bats_is_none(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "bin").mkdir()
            self.assertIsNone(
                status.service_bats_dir(f'"{root / "bin" / "winws.exe"}"'))
        self.assertIsNone(status.service_bats_dir(""))


if __name__ == "__main__":
    unittest.main()
