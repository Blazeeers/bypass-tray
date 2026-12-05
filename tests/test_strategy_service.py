"""Служба zapret и выбор .bat: binPath без пробелов и путь внутри папки.

``install_service`` обязан передавать ``sc.exe`` абсолютный путь к exe в
кавычках и не запускать exe из чужого каталога; ``resolve_bat`` не пускает
``..`` и абсолютные пути из UI.

Для 2.0 ``binPath`` дополнительно получает ``--chdir``: служба стартует с
системным рабочим каталогом, а winws2 ищет ``..\\lua\\*`` и ``.\\*`` от
каталога exe (так же делает официальный ``service.bat``). У winws v1 такого
флага нет и добавлять его нельзя.
"""

from __future__ import annotations

import shutil
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import actions, strategy  # noqa: E402

FIXTURES = Path(__file__).resolve().parent / "fixtures" / "zapret2"


class InstallServiceBinPathTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name) / "zapret"
        (self.root / "bin").mkdir(parents=True)
        self.exe = self.root / "bin" / "winws2.exe"
        self.exe.write_bytes(b"MZ")
        self.v1_exe = self.root / "bin" / "winws.exe"
        self.v1_exe.write_bytes(b"MZ")

    def _install(self, command: str, zapret_dir=None):
        with mock.patch.object(strategy.actions, "service_state",
                               return_value="absent"), \
                mock.patch.object(strategy.actions, "is_admin",
                                  return_value=False), \
                mock.patch.object(strategy.actions, "run_elevated",
                                  return_value=True) as elevated:
            ok = strategy.install_service(
                command, "zapret", zapret_dir if zapret_dir is not None
                else self.root)
        return ok, elevated.call_args.args[0]

    def test_quoted_absolute_exe_inside_dir(self) -> None:
        ok, args = self._install(f'"{self.exe}" --wf-tcp=80')
        self.assertTrue(ok)
        expected = f'"{self.exe.resolve()}" --chdir --wf-tcp=80'
        self.assertEqual(args[:5], ["sc.exe", "create", "zapret",
                                    "binPath=", expected])

    def test_existing_chdir_is_not_duplicated(self) -> None:
        ok, args = self._install(f'"{self.exe}" --chdir --wf-tcp=80')
        self.assertTrue(ok)
        self.assertEqual(args[4].count("--chdir"), 1)

    def test_winws_v1_has_no_chdir(self) -> None:
        # v1 не знает --chdir: лишний флаг сломал бы запуск службы.
        ok, args = self._install(f'"{self.v1_exe}" --dpi-desync=fake')
        self.assertTrue(ok)
        self.assertEqual(args[4],
                         f'"{self.v1_exe.resolve()}" --dpi-desync=fake')
        self.assertNotIn("--chdir", args[4])

    def test_exe_outside_dir_refused(self) -> None:
        outside = Path(self.tmp.name) / "evil.exe"
        outside.write_bytes(b"MZ")
        with self.assertRaises(ValueError):
            self._install(f'"{outside}" /c')
        nested = Path(self.tmp.name) / "other" / "winws2.exe"
        with self.assertRaises(ValueError):
            self._install(str(nested))

    def test_none_dir_with_relative_exe_uses_config(self) -> None:
        # Обратная совместимость: без zapret_dir путь берётся из конфига,
        # относительный exe разрешается от папки установки.
        with mock.patch.object(strategy.config, "load_config",
                               return_value={"zapret_dir": str(self.root)}):
            ok, args = self._install(r"bin\winws2.exe --new", zapret_dir=None)
        self.assertTrue(ok)
        expected = f'"{self.exe.resolve()}" --chdir --new'
        self.assertEqual(args[4], expected)


class ExtractCommandTests(unittest.TestCase):
    """Команда из настоящего ``general.bat`` 2.0: ``^``-продолжения с пустыми
    строками должны склеиться в одну строку целиком.

    В фикстуре между ``^``-строками стоят пустые строки: cmd превращает их в
    переводы строк, и разбор по первой строке обрезал команду примерно на
    ``--lua-init``. Служба с таким хвостом падала на старте, поэтому замер
    идёт по длине и по последнему аргументу.
    """

    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.dir = Path(self.tmp.name) / "zapret"
        self.dir.mkdir()
        self.bat = self.dir / "general.bat"
        shutil.copyfile(FIXTURES / "general.bat", self.bat)

    def test_multiline_command_is_one_full_line(self) -> None:
        command = strategy.extract_command(self.bat, timeout=30)
        self.assertNotIn("\n", command)
        self.assertIn("winws2.exe", command.lower())
        self.assertGreater(len(command), 3000)
        self.assertEqual(command.count("--name="), 9)
        self.assertTrue(command.endswith(
            "--lua-desync=fake:blob=ACTIVE_GAME:repeats=12:payload=all"))


class ResolveBatTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        self.cfg = {"zapret_dir": str(self.root)}

    def test_known_bat_resolved_inside_dir(self) -> None:
        with mock.patch.object(actions.status, "collect",
                               return_value={"zapret": {"bats": ["general.bat"]}}):
            path = actions.resolve_bat(self.cfg, "general.bat")
        self.assertEqual(path, self.root.resolve() / "general.bat")

    def test_parent_traversal_refused(self) -> None:
        with mock.patch.object(actions.status, "collect",
                               return_value={"zapret": {"bats": []}}):
            with self.assertRaises(ValueError):
                actions.resolve_bat(self.cfg, r"..\..\evil.bat")

    def test_absolute_bat_refused(self) -> None:
        with mock.patch.object(actions.status, "collect",
                               return_value={"zapret": {"bats": []}}):
            with self.assertRaises(ValueError):
                actions.resolve_bat(self.cfg, r"C:\Windows\evil.bat")

    def test_missing_zapret_dir(self) -> None:
        with self.assertRaises(FileNotFoundError):
            actions.resolve_bat({"zapret_dir": ""}, "general.bat")


if __name__ == "__main__":
    unittest.main()
