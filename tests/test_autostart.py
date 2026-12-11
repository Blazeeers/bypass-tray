"""Автозапуск: ярлык проверяется по цели, а не только по наличию.

Регресс: после переустановки в другую папку старый .lnk вёл на удалённый exe,
а ``is_enabled`` продолжал отвечать «включено». Здесь же — кириллица в пути,
чужой ярлык и регистр. Настоящий ярлык не создаётся: тело .lnk подделывается
байтами, PowerShell не запускается.
"""

from __future__ import annotations

import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import autostart  # noqa: E402

CYRILLIC = Path("C:/Program Files/Обходы/Обходы.exe")


def _mbcs_encodes_cyrillic() -> bool:
    """Может ли ANSI-кодировка runner'а представить кириллицу (cp1251 vs cp1252)."""
    try:
        str(CYRILLIC).encode("mbcs")
    except UnicodeEncodeError:
        return False
    return True


class ShortcutTargetTests(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="bypass-tray-lnk-")
        self.addCleanup(self._tmp.cleanup)
        self.root = Path(self._tmp.name)

    def make_link(self, text: str, encoding: str = "mbcs") -> Path:
        link = self.root / "bypass-tray.lnk"
        # Первые байты — подпись .lnk (не важна): проверяется поиск пути.
        link.write_bytes(b"\x4c\x00\x00\x00" + text.encode(encoding))
        return link

    @unittest.skipUnless(_mbcs_encodes_cyrillic(),
                         "ANSI-кодировка runner'а не представляет кириллицу")
    def test_cyrillic_path_mbcs(self) -> None:
        link = self.make_link(str(CYRILLIC))
        self.assertTrue(autostart._shortcut_points_to(link, CYRILLIC))

    def test_cyrillic_path_utf16(self) -> None:
        link = self.make_link(str(CYRILLIC), encoding="utf-16-le")
        self.assertTrue(autostart._shortcut_points_to(link, CYRILLIC))

    @unittest.skipUnless(_mbcs_encodes_cyrillic(),
                         "ANSI-кодировка runner'а не представляет кириллицу")
    def test_foreign_shortcut(self) -> None:
        link = self.make_link(r"C:\Old\Обходы.exe")
        self.assertFalse(
            autostart._shortcut_points_to(link, Path(r"C:\New\Обходы.exe")))

    def test_case_insensitive(self) -> None:
        link = self.make_link(r"C:\PROGRAM FILES\OBHODY\OBHODY.EXE")
        self.assertTrue(autostart._shortcut_points_to(
            link, Path(r"C:\Program Files\Obhody\Obhody.exe")))

    def test_missing_link(self) -> None:
        self.assertFalse(autostart._shortcut_points_to(
            self.root / "нет.lnk", CYRILLIC))


class IsEnabledTests(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="bypass-tray-lnk-")
        self.addCleanup(self._tmp.cleanup)
        self.link = Path(self._tmp.name) / "bypass-tray.lnk"

    def test_no_link(self) -> None:
        with mock.patch.object(autostart, "link_path",
                               return_value=self.link):
            self.assertFalse(autostart.is_enabled())

    def test_no_current_target(self) -> None:
        # Ярлык есть, но текущей программы нет (исходники без run.bat):
        # такой автозапуск заведомо нерабочий.
        self.link.write_bytes(b"stale")
        with mock.patch.object(autostart, "link_path",
                               return_value=self.link), \
                mock.patch.object(autostart, "current_target",
                                  return_value=None):
            self.assertFalse(autostart.is_enabled())

    def test_link_points_to_current_target(self) -> None:
        target = Path(__file__).resolve()  # любой существующий файл
        self.link.write_bytes(str(target).encode("mbcs"))
        with mock.patch.object(autostart, "link_path",
                               return_value=self.link), \
                mock.patch.object(autostart, "current_target",
                                  return_value=target):
            self.assertTrue(autostart.is_enabled())

    def test_link_points_to_deleted_copy(self) -> None:
        # Переустановка в другую папку: ярлык ведёт на прежний exe.
        self.link.write_bytes(r"C:\Old\bypass-tray.exe".encode("mbcs"))
        with mock.patch.object(autostart, "link_path",
                               return_value=self.link), \
                mock.patch.object(autostart, "current_target",
                                  return_value=Path(r"C:\New\bypass-tray.exe")):
            self.assertFalse(autostart.is_enabled())


if __name__ == "__main__":
    unittest.main()
