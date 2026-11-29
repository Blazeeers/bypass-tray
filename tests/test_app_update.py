"""Самообновление программы: скачивание, наложение, бэкап и restart.ps1.

Сеть не трогается: архивы собираются в ``tempfile``, ``download_source`` и
пути подменяются. ``%APPDATA%`` не должен даже открываться. Запуск:
``python -m unittest discover -s tests -p "test_*.py"``.
"""

from __future__ import annotations

import os
import re
import sys
import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import __version__, updates  # noqa: E402


def make_zip(path: Path, files: dict[str, bytes]) -> Path:
    with zipfile.ZipFile(path, "w") as archive:
        for name, data in files.items():
            archive.writestr(name, data)
    return path


def make_project(root: Path) -> Path:
    (root / "src" / "bypass_tray").mkdir(parents=True)
    (root / "src" / "bypass_tray" / "__init__.py").write_text(
        '__version__ = "0.1.0"\n', encoding="utf-8")
    (root / "bin").mkdir()
    (root / "bin" / "tool.bin").write_bytes(b"old-bin")
    (root / "data").mkdir()
    (root / "data" / "state.json").write_bytes(b'{"old": true}')
    (root / ".venv").mkdir()
    (root / ".venv" / "pyvenv.cfg").write_bytes(b"old-venv")
    (root / "run.bat").write_bytes(b"old-run")
    (root / "pyproject.toml").write_text(
        'version = "0.1.0"\n', encoding="utf-8")
    return root


def make_source(root: Path) -> Path:
    (root / "src" / "bypass_tray").mkdir(parents=True)
    (root / "src" / "bypass_tray" / "__init__.py").write_text(
        '__version__ = "9.9.9"\n', encoding="utf-8")
    (root / "src" / "bypass_tray" / "newmod.py").write_text(
        "VALUE = 1\n", encoding="utf-8")
    (root / "src" / "bypass_tray" / "__pycache__").mkdir()
    (root / "src" / "bypass_tray" / "__pycache__" / "x.pyc").write_bytes(b"x")
    (root / "run.bat").write_bytes(b"new-run")
    (root / "pyproject.toml").write_text(
        'version = "9.9.9"\n', encoding="utf-8")
    # Эти каталоги обновление обязано игнорировать.
    (root / "bin").mkdir()
    (root / "bin" / "tool.bin").write_bytes(b"new-bin")
    (root / "data").mkdir()
    (root / "data" / "state.json").write_bytes(b'{"new": true}')
    (root / ".venv").mkdir()
    (root / ".venv" / "pyvenv.cfg").write_bytes(b"new-venv")
    return root


class VersionTests(unittest.TestCase):
    def test_pyproject_matches_package(self) -> None:
        text = (ROOT / "pyproject.toml").read_text(encoding="utf-8")
        match = re.search(r'^\s*version\s*=\s*"([^"]+)"', text, re.MULTILINE)
        self.assertIsNotNone(match)
        self.assertEqual(match.group(1), __version__)


class ExtractZipTests(unittest.TestCase):
    def test_path_traversal_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            archive = make_zip(base / "bad.zip", {
                "root/ok.txt": b"ok",
                "../evil.txt": b"evil",
            })
            with self.assertRaises(ValueError):
                updates.extract_zip(archive, base / "out")
            self.assertFalse((base / "evil.txt").exists())

    def test_absolute_path_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            archive = make_zip(base / "bad.zip", {
                "root/ok.txt": b"ok",
                "C:/evil.txt": b"evil",
            })
            with self.assertRaises(ValueError):
                updates.extract_zip(archive, base / "out")

    def test_too_large_archive_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            archive = make_zip(base / "big.zip", {
                "root/big.txt": b"x" * 100,
            })
            with mock.patch.object(updates, "MAX_UPDATE_BYTES", 10):
                with self.assertRaises(ValueError):
                    updates.extract_zip(archive, base / "out")

    def test_single_root_returned(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            archive = make_zip(base / "ok.zip", {
                "project/src/bypass_tray/__init__.py": b"x = 1\n",
            })
            root = updates.extract_zip(archive, base / "out")
            self.assertEqual(root.name, "project")
            self.assertTrue(
                (root / "src" / "bypass_tray" / "__init__.py").is_file())


class ApplyTests(unittest.TestCase):
    def apply(self, project: Path, source: Path, updates_dir: Path) -> dict:
        with mock.patch.object(updates, "PROJECT_ROOT", project), \
                mock.patch.object(updates, "update_dir", lambda: updates_dir), \
                mock.patch.object(updates.config, "config_dir",
                                  side_effect=AssertionError("APPDATA")):
            return updates.apply_from_dir(source)

    def test_overlay_keeps_preserved_and_backs_up(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            project = make_project(base / "project")
            source = make_source(base / "source")
            updates_dir = base / "update"
            fixed = 1_600_000_000
            for rel in ("bin/tool.bin", "data/state.json",
                        ".venv/pyvenv.cfg"):
                os.utime(project / rel, (fixed, fixed))
            result = self.apply(project, source, updates_dir)

            self.assertTrue(result["ok"], result)
            self.assertEqual(
                (project / "src" / "bypass_tray" / "__init__.py")
                .read_text(encoding="utf-8"), '__version__ = "9.9.9"\n')
            self.assertTrue(
                (project / "src" / "bypass_tray" / "newmod.py").is_file())
            self.assertEqual((project / "run.bat").read_bytes(), b"new-run")
            # PRESERVE: содержимое и mtime не тронуты.
            self.assertEqual((project / "bin" / "tool.bin").read_bytes(),
                             b"old-bin")
            self.assertEqual((project / "data" / "state.json").read_bytes(),
                             b'{"old": true}')
            self.assertEqual((project / ".venv" / "pyvenv.cfg").read_bytes(),
                             b"old-venv")
            self.assertEqual(int((project / "bin" / "tool.bin").stat().st_mtime),
                             fixed)
            # Бэкап: старая версия src и run.bat.
            backup = Path(result["backup"])
            self.assertTrue((backup / "src" / "bypass_tray"
                             / "__init__.py").is_file())
            self.assertEqual((backup / "run.bat").read_bytes(), b"old-run")

    def test_compile_error_rolls_back(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            project = make_project(base / "project")
            source = make_source(base / "source")
            (source / "src" / "bypass_tray" / "__init__.py").write_text(
                "def broken(:\n", encoding="utf-8")
            result = self.apply(project, source, base / "update")

            self.assertFalse(result["ok"], result)
            self.assertIn("compileall", result["error"])
            self.assertEqual(
                (project / "src" / "bypass_tray" / "__init__.py")
                .read_text(encoding="utf-8"), '__version__ = "0.1.0"\n')
            self.assertEqual((project / "run.bat").read_bytes(), b"old-run")


class RestartHelperTests(unittest.TestCase):
    def test_helper_waits_and_runs_bat(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            project = make_project(base / "project")
            updates_dir = base / "update"
            with mock.patch.object(updates, "update_dir", lambda: updates_dir):
                path = updates.write_restart_helper(
                    pid=1234, project=project)
            text = path.read_text(encoding="utf-8")
            self.assertTrue(path.is_file())
            self.assertIn("Wait-Process -Id $ProcessId -Timeout 30", text)
            self.assertIn("run.bat", text)
            self.assertIn("Start-Process", text)


class DownloadGuardTests(unittest.TestCase):
    def test_non_github_host_rejected(self) -> None:
        with self.assertRaises(ValueError):
            updates._safe_url("https://evil.example/update.zip")
        self.assertEqual(updates._safe_url(
            "https://codeload.github.com/x/y/zip/refs/tags/v1"),
            "https://codeload.github.com/x/y/zip/refs/tags/v1")

    def test_http_rejected(self) -> None:
        with self.assertRaises(ValueError):
            updates._safe_url("http://github.com/x.zip")

    def test_bad_tag_rejected(self) -> None:
        with self.assertRaises(ValueError):
            updates.download_source("../evil")


if __name__ == "__main__":
    unittest.main()
