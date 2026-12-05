"""``app_paths``: пути программы в исходниках и в собранном exe.

``sys.frozen``/``sys.executable`` подменяются, поэтому тест не зависит от
того, чем запущен прогон. ``__file__`` модуля в исходниках лежит в
``src/bypass_tray``, значит корень — ``parents[2]``.
"""

from __future__ import annotations

import sys
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import app_paths  # noqa: E402


class FrozenPathsTests(unittest.TestCase):
    """Сборка PyInstaller: программа живёт рядом с ``Обходы.exe``."""

    def test_frozen_uses_exe_directory(self) -> None:
        with mock.patch.object(app_paths.sys, "frozen", True, create=True), \
                mock.patch.object(
                    app_paths.sys, "executable",
                    r"C:\Games\bypass\Обходы.exe"):
            self.assertTrue(app_paths.is_frozen())
            self.assertEqual(app_paths.app_dir(), Path(r"C:\Games\bypass"))
            self.assertEqual(app_paths.project_root(),
                             Path(r"C:\Games\bypass"))


class SourcePathsTests(unittest.TestCase):
    """Исходники: корень проекта — каталог с ``src`` и ``pyproject.toml``."""

    def test_source_uses_repository_root(self) -> None:
        with mock.patch.object(app_paths.sys, "frozen", False, create=True):
            self.assertFalse(app_paths.is_frozen())
            self.assertEqual(app_paths.app_dir(), ROOT)
            self.assertEqual(app_paths.project_root(), ROOT)


class ProjectRootTests(unittest.TestCase):
    def test_project_root_follows_app_dir(self) -> None:
        # project_root — тот же каталог и в сборке, и в исходниках.
        with mock.patch.object(app_paths, "app_dir",
                               return_value=Path(r"D:\ByPass")), \
                mock.patch.object(app_paths, "is_frozen", return_value=True):
            self.assertEqual(app_paths.project_root(), Path(r"D:\ByPass"))


if __name__ == "__main__":
    unittest.main()
