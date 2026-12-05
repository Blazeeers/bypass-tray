"""``updates.extract_zip``: три раскладки архива и повреждённый zip.

Source-архив GitHub — один корневой каталог; сборка PyInstaller — файлы в
корне и ``Обходы.exe``; всё остальное архивом программы не считается.
"""

from __future__ import annotations

import sys
import tempfile
import unittest
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import updates  # noqa: E402

EXE = "Обходы.exe"


def make_zip(path: Path, files: dict[str, bytes]) -> Path:
    with zipfile.ZipFile(path, "w") as archive:
        for name, data in files.items():
            archive.writestr(name, data)
    return path


class SingleRootTests(unittest.TestCase):
    """(а) ровно один корневой каталог — как раньше."""

    def test_returns_root_with_exe(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            archive = make_zip(base / "release.zip", {
                f"bypass-tray-2.0.1/{EXE}": b"exe",
                "bypass-tray-2.0.1/src/bypass_tray/__init__.py": b"x = 1\n",
            })
            root = updates.extract_zip(archive, base / "out")
            self.assertEqual(root, base / "out" / "bypass-tray-2.0.1")
            self.assertTrue((root / EXE).is_file())
            self.assertTrue(
                (root / "src" / "bypass_tray" / "__init__.py").is_file())

    def test_source_without_exe_rejected_by_default(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            archive = make_zip(base / "source.zip", {
                "project/src/bypass_tray/__init__.py": b"x = 1\n",
            })
            with self.assertRaises(ValueError) as caught:
                updates.extract_zip(archive, base / "out")
            self.assertIn(EXE, str(caught.exception))

    def test_source_without_exe_allowed_for_manual_update(self) -> None:
        # apply_app_update обновляет исходники: там exe нет по определению.
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            archive = make_zip(base / "source.zip", {
                "project/src/bypass_tray/__init__.py": b"x = 1\n",
            })
            root = updates.extract_zip(archive, base / "out",
                                       require_exe=False)
            self.assertEqual(root.name, "project")
            self.assertTrue((root / "src" / "bypass_tray" / "__init__.py")
                            .is_file())


class FlatBuildTests(unittest.TestCase):
    """(б) файлы в корне и среди них ``Обходы.exe`` — распаковка «как есть»."""

    def test_returns_destination_itself(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            archive = make_zip(base / "build.zip", {
                EXE: b"exe",
                "_internal/python312.dll": b"dll",
                "_internal/base_library.zip": b"library",
            })
            dest = base / "out"
            root = updates.extract_zip(archive, dest)
            self.assertEqual(root, dest)
            self.assertTrue((root / EXE).is_file())
            self.assertTrue((root / "_internal" / "python312.dll").is_file())

    def test_exe_name_is_case_insensitive(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            archive = make_zip(base / "build.zip", {
                "обходы.EXE": b"exe",
                "data/state.json": b"{}",
            })
            root = updates.extract_zip(archive, base / "out")
            self.assertEqual(root, base / "out")
            self.assertTrue(updates.find_exe(root) is not None)


class NotProgramTests(unittest.TestCase):
    """(в) всё остальное — не архив программы."""

    def test_flat_files_without_exe_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            archive = make_zip(base / "other.zip", {
                "readme.txt": b"hi",
                "photos/cat.jpg": b"jpg",
            })
            with self.assertRaises(ValueError) as caught:
                updates.extract_zip(archive, base / "out")
            self.assertIn("не похоже на архив программы",
                          str(caught.exception))

    def test_two_root_directories_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            archive = make_zip(base / "two.zip", {
                f"one/{EXE}": b"exe",
                "two/readme.txt": b"hi",
            })
            with self.assertRaises(ValueError) as caught:
                updates.extract_zip(archive, base / "out")
            self.assertIn("не похоже на архив программы",
                          str(caught.exception))


class CorruptedZipTests(unittest.TestCase):
    def test_garbage_is_not_a_zip(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            archive = base / "broken.zip"
            archive.write_bytes(b"PK\x03\x04 definitely not a zip")
            with self.assertRaises(zipfile.BadZipFile):
                updates.extract_zip(archive, base / "out")

    def test_traversal_still_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            archive = make_zip(base / "evil.zip", {
                f"root/{EXE}": b"exe",
                "../evil.txt": b"evil",
            })
            with self.assertRaises(ValueError):
                updates.extract_zip(archive, base / "out")
            self.assertFalse((base / "evil.txt").exists())


if __name__ == "__main__":
    unittest.main()
