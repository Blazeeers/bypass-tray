"""Последний релиз zapret: сравнение тегов, кэш с TTL, запись тега после установки.

Сети нет: ``_api`` подменяется, кэш живёт во временном каталоге конфигурации.
"""

from __future__ import annotations

import json
import shutil
import sys
import tempfile
import threading
import time
import unittest
import zipfile
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import components, config  # noqa: E402

ASSET = {"name": "zapret.zip", "url": "https://example.invalid/zapret.zip",
         "size": 10, "tag": "2.0.3", "repo": components.ZAPRET_REPO}

V2_ENTRIES = {
    "bin/winws2.exe": b"MZ",
    "lua/zapret-lib.lua": b"--",
    "general.bat": b"@echo off\n",
}


class _ConfigDirCase(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="bypass-tray-rel-")
        self.addCleanup(self._tmp.cleanup)
        self.addCleanup(config.set_config_dir, None)
        config.set_config_dir(Path(self._tmp.name))
        self.root = Path(self._tmp.name)
        # Кэш в памяти модуля живёт между тестами — обнуляем на входе и выходе.
        components._RELEASE_MEM = None
        self.addCleanup(self._reset_memory)

    @staticmethod
    def _reset_memory() -> None:
        components._RELEASE_MEM = None

    def make_installed(self, core: str = "v2") -> Path:
        target = self.root / "zapret"
        (target / "bin").mkdir(parents=True)
        exe = "winws2.exe" if core == "v2" else "winws.exe"
        (target / "bin" / exe).write_bytes(b"MZ")
        if core == "v2":
            (target / "lua").mkdir()
        (target / "general.bat").write_text("@echo off\n", encoding="utf-8")
        return target

    def write_cache(self, tag: str, age: float) -> Path:
        path = config.config_dir() / components.RELEASE_CACHE_NAME
        path.write_text(json.dumps({
            "tag": tag, "asset": "zapret.zip",
            "url": "https://example.invalid/zapret.zip",
            "checked_at": time.time() - age,
        }), encoding="utf-8")
        return path


class TagComparisonTests(_ConfigDirCase):
    """``zapret_state``: update_available по тегу установленного и релиза."""

    def state(self, installed_tag: str, release: dict | None) -> dict:
        target = self.make_installed("v2")
        config.save_state({"installed": {"zapret": installed_tag}})
        with mock.patch.object(components, "latest_zapret_release",
                               return_value=release):
            return components.zapret_state({"zapret_dir": str(target)})

    def test_equal_tags_no_update(self) -> None:
        state = self.state("2.0.0", {"tag": "v2.0.0", "checked_at": 1.0,
                                     "stale": False})
        self.assertFalse(state["update_available"])
        self.assertEqual(state["latest"], "v2.0.0")

    def test_different_tags_need_update(self) -> None:
        state = self.state("2.0.0", {"tag": "2.0.1", "checked_at": 1.0,
                                     "stale": False})
        self.assertTrue(state["update_available"])

    def test_no_latest_is_unknown(self) -> None:
        state = self.state("2.0.0", None)
        self.assertIsNone(state["update_available"])
        self.assertIsNone(state["latest"])


class ReleaseCacheTests(_ConfigDirCase):
    """Кэш ``release_cache.json``: свежий не ходит в сеть, старый — stale."""

    def test_fresh_cache_skips_network(self) -> None:
        self.write_cache("2.0.0", age=3600)
        with mock.patch.object(components, "_api",
                               side_effect=AssertionError("сеть не нужна")):
            release = components.latest_zapret_release()
        self.assertIsNotNone(release)
        self.assertEqual(release["tag"], "2.0.0")
        self.assertFalse(release["stale"])

    def test_expired_cache_with_network_error_is_stale(self) -> None:
        self.write_cache("2.0.0", age=components.RELEASE_CACHE_TTL + 60)
        with mock.patch.object(components, "_api",
                               side_effect=OSError("нет сети")):
            release = components.latest_zapret_release()
        self.assertIsNotNone(release)
        self.assertEqual(release["tag"], "2.0.0")
        self.assertTrue(release["stale"])

    def test_network_error_without_cache_is_none(self) -> None:
        with mock.patch.object(components, "_api",
                               side_effect=OSError("нет сети")):
            self.assertIsNone(components.latest_zapret_release())

    def test_force_bypasses_fresh_cache(self) -> None:
        self.write_cache("2.0.0", age=60)
        payload = {"tag_name": "2.0.2", "assets": [{
            "name": "zapret.zip", "size": 10,
            "browser_download_url": "https://example.invalid/zapret.zip"}]}
        with mock.patch.object(components, "_api",
                               return_value=payload) as api:
            release = components.latest_zapret_release(force=True)
        api.assert_called_once()
        self.assertEqual(release["tag"], "2.0.2")
        self.assertFalse(release["stale"])
        # Свежий ответ перезаписал кэш на диске.
        cached = json.loads(
            (config.config_dir() / components.RELEASE_CACHE_NAME)
            .read_text(encoding="utf-8"))
        self.assertEqual(cached["tag"], "2.0.2")


class InstallWritesTagTests(_ConfigDirCase):
    """После ``install_zapret`` тег релиза попадает в ``state["installed"]``."""

    def test_install_records_release_tag(self) -> None:
        archive = self.root / "release.zip"
        with zipfile.ZipFile(archive, "w") as bundle:
            for name, data in V2_ENTRIES.items():
                bundle.writestr(name, data)

        def fake_download(url, target, progress=None):
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(archive, target)
            return Path(target)

        target = self.root / "zapret"
        with mock.patch.object(components, "zapret_dir",
                               return_value=target), \
                mock.patch.object(components, "latest_asset",
                                  return_value=ASSET), \
                mock.patch.object(components, "download",
                                  side_effect=fake_download), \
                mock.patch.object(components.actions, "_pids",
                                  return_value=set()):
            result = components.install_zapret()

        self.assertTrue(result["ok"], result["error"])
        self.assertEqual(config.load_state()["installed"]["zapret"], "2.0.3")


class ApiDeadlineTests(unittest.TestCase):
    """``_api_with_deadline``: общий срок запроса, включая зависший DNS.

    Регресс: ``urlopen(timeout=...)`` не прерывает ``getaddrinfo``, и запрос
    к GitHub вешал того, кто его вызвал.
    """

    def test_hanging_api_raises_timeout(self) -> None:
        started = threading.Event()

        def hang(url, timeout=25):
            started.set()
            time.sleep(5)
            return {}

        with mock.patch.object(components, "_api", side_effect=hang):
            began = time.monotonic()
            with self.assertRaises(TimeoutError):
                components._api_with_deadline("https://example.invalid", 0.3)
            elapsed = time.monotonic() - began
        self.assertTrue(started.is_set(), "запрос даже не начался")
        self.assertLess(elapsed, 2.0, f"дедлайн не сработал: {elapsed:.2f} с")

    def test_success_passes_payload(self) -> None:
        with mock.patch.object(components, "_api",
                               return_value={"tag_name": "v1"}):
            payload = components._api_with_deadline(
                "https://example.invalid", 2)
        self.assertEqual(payload, {"tag_name": "v1"})

    def test_api_error_propagates(self) -> None:
        with mock.patch.object(components, "_api",
                               side_effect=OSError("нет сети")):
            with self.assertRaises(OSError):
                components._api_with_deadline("https://example.invalid", 2)


if __name__ == "__main__":
    unittest.main()
