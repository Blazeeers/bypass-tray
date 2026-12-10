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
import time
import unittest
import zipfile
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import __version__, app, app_update, config, updates  # noqa: E402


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
                "project/Обходы.exe": b"exe",
            })
            root = updates.extract_zip(archive, base / "out")
            self.assertEqual(root.name, "project")
            self.assertTrue(
                (root / "src" / "bypass_tray" / "__init__.py").is_file())


class ApplyTests(unittest.TestCase):
    def apply(self, project: Path, source: Path, updates_dir: Path) -> dict:
        with mock.patch.object(updates.app_paths, "project_root",
                               return_value=project), \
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


class AppUpdateVersionTests(unittest.TestCase):
    """Сравнение версий самой программы — числовое, а не строковое."""

    def test_patch_numbers_compare_numerically(self) -> None:
        self.assertTrue(app_update._is_newer("2.0.9", "2.0.10"))
        self.assertFalse(app_update._is_newer("2.0.10", "2.0.9"))

    def test_v_prefix_is_ignored(self) -> None:
        self.assertFalse(app_update._is_newer("2.0.1", "v2.0.1"))
        self.assertFalse(app_update._is_newer("v2.0.1", "2.0.1"))

    def test_prerelease_suffix_is_dropped(self) -> None:
        self.assertEqual(app_update._version_tuple("v2.0.1-rc1"), (2, 0, 1))
        self.assertFalse(app_update._is_newer("2.0.1", "2.0.1-rc2"))

    def test_garbage_is_not_compared(self) -> None:
        self.assertIsNone(app_update._version_tuple("build-new"))
        self.assertFalse(app_update._is_newer("", "2.0.1"))


class AppUpdateReleaseTests(unittest.TestCase):
    """Разбор релиза: берём zip-ассет, пререлизы и черновики пропускаем."""

    def release_payload(self, **overrides) -> dict:
        data = {
            "tag_name": "v2.0.10",
            "prerelease": False,
            "draft": False,
            "published_at": "2026-12-01T00:00:00Z",
            "assets": [
                {"name": "Обходы.exe",
                 "browser_download_url": "https://github.com/x/y/Обходы.exe"},
                {"name": "bypass-tray-2.0.10.zip",
                 "browser_download_url": "https://github.com/x/y/old.zip",
                 "size": 111},
                {"name": "obhody-2.0.10.zip",
                 "browser_download_url": "https://github.com/x/y/build.zip",
                 "size": 12345,
                 "digest": "sha256:" + "a" * 64},
            ],
        }
        data.update(overrides)
        return data

    def test_asset_is_selected_by_exact_name(self) -> None:
        release = app_update._parse_release(self.release_payload())
        self.assertIsNotNone(release)
        self.assertEqual(release["version"], "2.0.10")
        self.assertTrue(release["url"].endswith("/build.zip"))
        self.assertEqual(release["size"], 12345)
        self.assertEqual(release["digest"], "sha256:" + "a" * 64)

    def test_other_zip_is_not_selected(self) -> None:
        payload = self.release_payload(assets=[
            {"name": "bypass-tray-2.0.10.zip",
             "browser_download_url": "https://github.com/x/y/old.zip",
             "size": 111},
        ])
        self.assertIsNone(app_update._parse_release(payload))

    def test_prerelease_is_ignored(self) -> None:
        self.assertIsNone(app_update._parse_release(
            self.release_payload(prerelease=True)))
        self.assertIsNone(app_update._parse_release(
            self.release_payload(draft=True)))

    def test_without_zip_asset_is_ignored(self) -> None:
        payload = self.release_payload(assets=[
            {"name": "Обходы.exe",
             "browser_download_url": "https://github.com/x/y/Обходы.exe"},
        ])
        self.assertIsNone(app_update._parse_release(payload))

    def test_foreign_host_is_ignored(self) -> None:
        payload = self.release_payload(assets=[
            {"name": "obhody-2.0.10.zip",
             "browser_download_url": "https://evil.example/build.zip"},
        ])
        self.assertIsNone(app_update._parse_release(payload))

    def test_fresh_cache_does_not_touch_network(self) -> None:
        stored = {"tag": "v2.0.10", "version": "2.0.10",
                  "url": "https://github.com/x/y/build.zip",
                  "size": 1, "published_at": "",
                  "checked_at": time.time()}
        with mock.patch.object(app_update, "_read_cache",
                               return_value=stored), \
                mock.patch.object(
                    app_update, "_fetch_release",
                    side_effect=AssertionError("сеть запрещена")):
            release = app_update.latest_release()
        self.assertIsNotNone(release)
        self.assertEqual(release["version"], "2.0.10")

    def test_offline_check_returns_error_not_exception(self) -> None:
        app_update._memo.update({"at": 0.0, "data": None})
        self.addCleanup(app_update._memo.update, {"at": 0.0, "data": None})
        with mock.patch.object(app_update, "_read_cache",
                               return_value=None), \
                mock.patch.object(app_update, "_fetch_release",
                                  side_effect=OSError("нет сети")):
            block = app_update.check()
        self.assertIn("нет связи", block["error"])
        self.assertFalse(block["update_available"])
        self.assertEqual(block["installed"], __version__)

    def test_cached_reads_disk_without_network(self) -> None:
        app_update._memo.update({"at": 0.0, "data": None})
        self.addCleanup(app_update._memo.update, {"at": 0.0, "data": None})
        stored = {"tag": "v2.0.10", "version": "2.0.10",
                  "url": "https://github.com/x/y/build.zip",
                  "size": 1, "published_at": "",
                  "checked_at": time.time()}
        with mock.patch.object(app_update, "_read_cache",
                               return_value=stored), \
                mock.patch.object(
                    app_update, "_fetch_release",
                    side_effect=AssertionError("сеть запрещена")):
            block = app_update.cached()
        self.assertEqual(block["latest"], "2.0.10")
        self.assertTrue(block["update_available"])


class ArchiveCompositionTests(unittest.TestCase):
    """Полный состав архива обязателен: иначе обновление не начнём."""

    def make(self, files: dict[str, bytes]) -> Path:
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        return make_zip(Path(self.tmp.name) / "obhody.zip", files)

    def test_complete_archive(self) -> None:
        archive = self.make({
            "Обходы/Обходы.exe": b"exe",
            "Обходы/web/index.html": b"<html>",
            "Обходы/bin/tun2socks.exe": b"tun",
            "Обходы/bin/wintun.dll": b"dll",
        })
        self.assertEqual(app_update._archive_missing(archive), [])

    def test_flat_archive_complete(self) -> None:
        archive = self.make({
            "Обходы.exe": b"exe",
            "web/index.html": b"<html>",
            "bin/tun2socks.exe": b"tun",
            "bin/wintun.dll": b"dll",
        })
        self.assertEqual(app_update._archive_missing(archive), [])

    def test_missing_bin_files(self) -> None:
        archive = self.make({
            "Обходы/Обходы.exe": b"exe",
            "Обходы/web/index.html": b"<html>",
        })
        self.assertEqual(app_update._archive_missing(archive),
                         ["bin/tun2socks.exe", "bin/wintun.dll"])

    def test_missing_exe(self) -> None:
        archive = self.make({"Обходы/web/index.html": b"<html>"})
        self.assertEqual(app_update._archive_missing(archive),
                         list(app_update.ARCHIVE_REQUIRED))


class PrepareDigestTests(unittest.TestCase):
    """prepare: хеш опубликованного ассета и отказ при несовпадении."""

    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.base = Path(self.tmp.name)
        patcher = mock.patch.object(app_update, "download_dir",
                                    return_value=self.base / "download")
        patcher.start()
        self.addCleanup(patcher.stop)
        (self.base / "download").mkdir()
        self.payload = {
            "Обходы/Обходы.exe": b"exe",
            "Обходы/web/index.html": b"<html>",
            "Обходы/bin/tun2socks.exe": b"tun",
            "Обходы/bin/wintun.dll": b"dll",
        }
        self.archive = make_zip(self.base / "src.zip", self.payload)
        self.data = self.archive.read_bytes()

    def prepare(self, digest: str, warnings: list[str] | None = None) -> dict:
        asset = {"url": "https://github.com/x/y/obhody-2.0.10.zip",
                 "size": len(self.data), "digest": digest}

        def fake_download(url, target, on_progress=None):
            target.write_bytes(self.data)
            return len(self.data)

        with mock.patch.object(app_update, "_download",
                               side_effect=fake_download), \
                mock.patch.object(app_update, "_warn",
                                  side_effect=(warnings.append
                                               if warnings is not None
                                               else lambda text: None)):
            return app_update.prepare(asset)

    def test_matching_digest_is_verified(self) -> None:
        import hashlib

        digest = "sha256:" + hashlib.sha256(self.data).hexdigest()
        result = self.prepare(digest)
        self.assertTrue(result["verified"])
        self.assertTrue(Path(result["path"]).is_file())

    def test_mismatched_digest_removes_file(self) -> None:
        with self.assertRaises(ValueError) as caught:
            self.prepare("sha256:" + "0" * 64)
        self.assertIn("не совпал с опубликованным хешем", str(caught.exception))
        self.assertFalse((self.base / "download" / "obhody.zip").exists())

    def test_missing_digest_is_rejected(self) -> None:
        # План 4.1: без опубликованного GitHub SHA256 архив не ставится.
        with self.assertRaises(ValueError) as caught:
            self.prepare("")
        self.assertIn("не опубликовал SHA256", str(caught.exception))
        self.assertFalse((self.base / "download" / "obhody.zip").exists())

    def test_unsupported_digest_is_rejected(self) -> None:
        # Неподдерживаемый алгоритм (не sha256) считается отсутствием хеша.
        with self.assertRaises(ValueError):
            self.prepare("md5:" + "a" * 32)

    def test_incomplete_archive_is_rejected(self) -> None:
        import hashlib

        incomplete = make_zip(self.base / "bad.zip",
                              {"Обходы/Обходы.exe": b"exe"})
        self.data = incomplete.read_bytes()
        digest = "sha256:" + hashlib.sha256(self.data).hexdigest()
        with self.assertRaises(ValueError) as caught:
            self.prepare(digest)
        self.assertIn("bin/tun2socks.exe", str(caught.exception))


class AppUpdateEnvTests(unittest.TestCase):
    """BYPASS_TRAY_UPDATE_URL: тестовый релиз без похода в GitHub."""

    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.base = Path(self.tmp.name)

    def env_patch(self, url: str, version: str | None = None):
        values = {app_update.UPDATE_URL_ENV: url}
        if version is not None:
            values[app_update.UPDATE_VERSION_ENV] = version
        return mock.patch.dict(os.environ, values, clear=True)

    def test_env_url_bypasses_github_and_uses_env_version(self) -> None:
        archive = make_zip(self.base / "build.zip",
                           {"Обходы/Обходы.exe": b"exe"})
        with self.env_patch(str(archive), "9.9.8"), \
                mock.patch.object(app_update, "_fetch_release",
                                  side_effect=AssertionError("сеть запрещена")):
            release = app_update.latest_release()
        self.assertIsNotNone(release)
        self.assertEqual(release["version"], "9.9.8")
        self.assertEqual(release["url"], str(archive))
        self.assertEqual(release["size"], archive.stat().st_size)

    def test_env_version_from_file_name(self) -> None:
        archive = make_zip(self.base / "bypass-tray-2.0.2-windows.zip", {})
        with self.env_patch(str(archive)):
            release = app_update.latest_release()
        self.assertEqual(release["version"], "2.0.2")

    def test_env_version_from_pyproject_inside_zip(self) -> None:
        archive = make_zip(self.base / "release.zip", {
            "project/pyproject.toml": b'[project]\nversion = "2.0.3"\n',
        })
        with self.env_patch(str(archive)):
            release = app_update.latest_release()
        self.assertEqual(release["version"], "2.0.3")

    def test_env_default_version(self) -> None:
        archive = make_zip(self.base / "release.zip", {})
        with self.env_patch(str(archive)):
            release = app_update.latest_release()
        self.assertEqual(release["version"], "9.9.9")


class ComponentsAutoTests(unittest.TestCase):
    """Автопроверка компонентов: флаг, часовой интервал, журнал и сбои."""

    def tray(self, **cfg) -> app.TrayApp:
        instance = app.TrayApp.__new__(app.TrayApp)
        instance.cfg = {"auto_update_components": True, **cfg}
        instance._components_auto_at = 0.0
        return instance

    @staticmethod
    def wait(predicate, timeout: float = 1.0) -> bool:
        deadline = time.time() + timeout
        while not predicate() and time.time() < deadline:
            time.sleep(0.01)
        return predicate()

    def test_disabled_flag_does_not_start(self) -> None:
        instance = self.tray(auto_update_components=False)
        with mock.patch.object(app.components_auto, "auto",
                               side_effect=AssertionError("запуск запрещён")) as auto:
            instance._maybe_components_auto()
        auto.assert_not_called()

    def test_not_more_than_once_an_hour(self) -> None:
        instance = self.tray()
        started: list[dict] = []

        def auto(cfg: dict) -> dict:
            started.append(cfg)
            return {"results": []}

        with mock.patch.object(app.components_auto, "auto",
                               side_effect=auto), \
                mock.patch.object(app.activity, "log"):
            instance._maybe_components_auto()
            instance._maybe_components_auto()
            self.assertTrue(self.wait(lambda: len(started) == 1))

        self.assertEqual(len(started), 1)
        self.assertGreater(instance._components_auto_at, 0.0)

    def test_update_writes_journal_line(self) -> None:
        result = {"results": [{"id": "zapret", "action": "updated",
                               "ok": True, "version": "2.0.0",
                               "latest": "2.0.1"}]}
        instance = self.tray()
        with mock.patch.object(app.components_auto, "auto",
                               return_value=result), \
                mock.patch.object(app.activity, "log") as log:
            instance._maybe_components_auto()
            self.assertTrue(self.wait(lambda: log.called))

        self.assertIn("компоненты обновлены: zapret 2.0.0 → 2.0.1",
                      log.call_args.args[0])
        self.assertEqual(log.call_args.kwargs.get("kind"), "ok")

    def test_exception_is_logged_not_raised(self) -> None:
        instance = self.tray()
        with mock.patch.object(app.components_auto, "auto",
                               side_effect=RuntimeError("сеть недоступна")), \
                mock.patch.object(app.activity, "log") as log:
            instance._maybe_components_auto()
            self.assertTrue(self.wait(lambda: log.called))

        text = log.call_args.args[0]
        self.assertIn("RuntimeError", text)
        self.assertIn("сеть недоступна", text)
        self.assertEqual(log.call_args.kwargs.get("kind"), "warn")


if __name__ == "__main__":
    unittest.main()
