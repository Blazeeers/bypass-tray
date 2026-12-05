"""``--config-dir``: свой каталог настроек — свой экземпляр трея.

Без флага имя мьютекса обязано остаться прежним, иначе второй экземпляр
перестанет замечать работающий трей. Разбор аргументов, имя мьютекса и
подмена каталога проверяются без запуска приложения.
Запуск: ``python -m unittest discover -s tests -p "test_*.py"``.
"""

from __future__ import annotations

import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import config  # noqa: E402
from bypass_tray.__main__ import (  # noqa: E402
    DEFAULT_MUTEX,
    _acquire_single_instance,
    _apply_config_dir,
    _build_parser,
    _mutex_name,
)


class FakeKernel32:
    """Запоминает имя, с которым просили мьютекс."""

    def __init__(self, handle: int = 7, error: int = 0) -> None:
        self.error = error
        self.handle = handle
        self.names: list[str] = []

        def create_mutex(*args) -> int:
            # Функция, а не bound method: на неё ставят .restype/.argtypes.
            self.names.append(args[2])
            return self.handle

        self.CreateMutexW = create_mutex
        self.GetLastError = lambda: self.error
        self.SetLastError = lambda value: setattr(self, "error", value)
        self.CloseHandle = lambda handle: None


class ParserTests(unittest.TestCase):
    def test_default_has_empty_config_dir(self) -> None:
        args = _build_parser().parse_args([])
        self.assertEqual(args.config_dir, "")
        self.assertFalse(args.ui_web)
        self.assertFalse(args.ui_tk)

    def test_config_dir_with_ui_web(self) -> None:
        args = _build_parser().parse_args(
            ["--config-dir", r"C:\Temp\bt-web-test", "--ui-web"])
        self.assertEqual(args.config_dir, r"C:\Temp\bt-web-test")
        self.assertTrue(args.ui_web)

    def test_config_dir_with_ui_tk(self) -> None:
        args = _build_parser().parse_args(["--config-dir", "tmp", "--ui-tk"])
        self.assertEqual(args.config_dir, "tmp")
        self.assertTrue(args.ui_tk)

    def test_ui_flags_are_exclusive(self) -> None:
        with self.assertRaises(SystemExit):
            _build_parser().parse_args(["--ui-web", "--ui-tk"])


class MutexNameTests(unittest.TestCase):
    def test_default_name_unchanged(self) -> None:
        self.assertEqual(DEFAULT_MUTEX, "Local\\Blazeeers.BypassTray.v2")
        self.assertEqual(_mutex_name(None), DEFAULT_MUTEX)

    def test_custom_dir_gets_suffix(self) -> None:
        name = _mutex_name(Path(r"C:\Temp\bt-web-test"))
        self.assertTrue(name.startswith(DEFAULT_MUTEX + "."))
        self.assertNotEqual(name, DEFAULT_MUTEX)

    def test_same_path_same_name(self) -> None:
        one = _mutex_name(Path(r"C:\Temp\bt-web-test"))
        two = _mutex_name(Path(r"C:\Temp\bt-web-test"))
        self.assertEqual(one, two)

    def test_case_and_dots_are_one_mutex(self) -> None:
        # normcase+realpath: регистр, лишние "." и ".." не плодят второй трей.
        one = _mutex_name(Path(r"C:\Temp\bt-web-test"))
        other = _mutex_name(Path(r"c:\temp\.\BT-WEB-TEST\..\bt-web-test"))
        self.assertEqual(one, other)

    def test_different_paths_differ(self) -> None:
        one = _mutex_name(Path(r"C:\Temp\bt-web-test"))
        two = _mutex_name(Path(r"C:\Temp\bt-tk-test"))
        self.assertNotEqual(one, two)

    def test_acquire_uses_given_name(self) -> None:
        kernel = FakeKernel32()
        _acquire_single_instance(kernel32=kernel, name="Local\\Custom")
        self.assertEqual(kernel.names, ["Local\\Custom"])

    def test_acquire_default_name(self) -> None:
        kernel = FakeKernel32()
        _acquire_single_instance(kernel32=kernel)
        self.assertEqual(kernel.names, [DEFAULT_MUTEX])


class ApplyConfigDirTests(unittest.TestCase):
    def setUp(self) -> None:
        self.addCleanup(config.set_config_dir, None)
        # Флаг изоляции — общий на процесс: иначе он протечёт в следующие
        # тесты и те начнут видеть изолированный профиль без --config-dir.
        self.addCleanup(config.set_isolated, False)

    def test_empty_keeps_default(self) -> None:
        self.assertEqual(_apply_config_dir(""), DEFAULT_MUTEX)

    def test_switches_dir_and_name(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            target = Path(tmp) / "bt-web-test"
            name = _apply_config_dir(str(target))
            self.assertEqual(config.config_dir(), target.resolve())
            self.assertEqual(name, _mutex_name(target.resolve()))
            self.assertTrue(name.startswith(DEFAULT_MUTEX + "."))

    def test_flag_name_differs_from_default(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            name = _apply_config_dir(str(Path(tmp) / "cfg"))
            self.assertNotEqual(name, DEFAULT_MUTEX)


if __name__ == "__main__":
    unittest.main()
