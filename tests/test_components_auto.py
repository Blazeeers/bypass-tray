"""``components_auto``: снимок, кэш тегов, доустановка и правило админа.

Сеть только подменяется: кэш тегов читается/пишется в подменённый каталог
конфига, скачивание — в тестовый zip. Живая установка не трогается.
"""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import (activity, components, components_auto, config,  # noqa: E402
                        runtime, updates, xray)


def _tags_api(mapping: dict[str, str]):
    """``components._api`` по имени репозитория из URL."""

    def api(url: str, timeout: int = 25) -> dict:
        for repo, tag in mapping.items():
            if f"/repos/{repo}/" in url:
                return {"tag_name": tag}
        raise LookupError(f"неожиданный репозиторий: {url}")

    return api


class ComponentsAutoBase(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="bypass-tray-ca-")
        self.addCleanup(self._tmp.cleanup)
        self.addCleanup(config.set_config_dir, None)
        config.set_config_dir(Path(self._tmp.name))
        self.root = Path(self._tmp.name)
        components_auto._CACHE_MEM = None
        components_auto._XRAY_VERSIONS.clear()
        self.addCleanup(setattr, components_auto, "_CACHE_MEM", None)
        self.addCleanup(components_auto._XRAY_VERSIONS.clear)

    def cache_file(self) -> Path:
        return self.root / components_auto.CACHE_NAME

class StatusTests(ComponentsAutoBase):
    def _stack(self, tags: dict, admin: bool = False):
        self.release = mock.patch.object(
            components_auto, "_release_tags",
            return_value={"tags": tags, "checked_at": 0, "stale": False,
                          "error": ""})
        self.release.start()
        self.addCleanup(self.release.stop)
        self.admin = mock.patch.object(
            components_auto.status_module, "is_admin", return_value=admin)
        self.admin.start()
        self.addCleanup(self.admin.stop)

    def _xray_file(self) -> Path:
        target = self.root / "xray.exe"
        target.write_bytes(b"MZ")
        patch = mock.patch.object(xray, "xray_path", return_value=target)
        patch.start()
        self.addCleanup(patch.stop)
        return target

    def test_without_cache_latest_is_none(self) -> None:
        self._stack({})
        self._xray_file()
        with mock.patch.object(
                components, "zapret_state",
                return_value={"installed": True, "tag": "2.0.1", "core": "v2"}):
            with mock.patch.object(updates, "_xray_version",
                                   return_value="25.6.8"):
                rows = components_auto.status({})

        self.assertEqual([row["id"] for row in rows], ["zapret", "tgws", "xray"])
        for row in rows:
            self.assertIsNone(row["latest"], row)
            self.assertIsNone(row["update_available"], row)
        # Снимок не ходит в сеть: только чтение кэша.
        components_auto._release_tags.assert_called_once_with(blocking=False)

    def test_with_cache_compares_versions(self) -> None:
        tags = {"zapret": "2.0.2", "tgws": "v1.1.0", "xray": "v25.6.8"}
        self._stack(tags)
        xray_file = self._xray_file()
        (self.root / "tgwsproxy.exe").write_bytes(b"MZ")
        with mock.patch.object(
                components, "zapret_state",
                return_value={"installed": True, "tag": "2.0.2", "core": "v2"}):
            with mock.patch.object(updates, "_exe_version", return_value="1.0.0"):
                with mock.patch.object(
                        updates, "_xray_version", return_value="25.6.8") as ver:
                    rows = components_auto.status(
                        {"tgws_exe": str(self.root / "tgwsproxy.exe")})

        by_id = {row["id"]: row for row in rows}
        self.assertIs(by_id["zapret"]["update_available"], False)
        self.assertIs(by_id["tgws"]["update_available"], True)
        self.assertIs(by_id["xray"]["update_available"], False)
        # Без прав администратора zapret не обновить, остальное — можно.
        self.assertFalse(by_id["zapret"]["can_update"])
        self.assertIn("администратора", by_id["zapret"]["reason"])
        self.assertTrue(by_id["tgws"]["can_update"])
        self.assertTrue(by_id["xray"]["can_update"])
        self.assertTrue(xray_file.is_file())
        ver.assert_called_once()

    def test_xray_version_is_memoised_by_stat(self) -> None:
        self._stack({"xray": "v25.6.8"})
        xray_file = self._xray_file()
        with mock.patch.object(
                components, "zapret_state",
                return_value={"installed": False, "tag": "", "core": ""}):
            with mock.patch.object(updates, "_xray_version",
                                   return_value="25.6.8") as ver:
                components_auto.status({})
                components_auto.status({})

        ver.assert_called_once()
        self.assertTrue(xray_file.is_file())


class ReleaseTagsTests(ComponentsAutoBase):
    def test_writes_cache_and_skips_network_when_fresh(self) -> None:
        mapping = {"Flowseal/zapret-discord-youtube": "2.0.2",
                   "Flowseal/tg-ws-proxy": "v1.1.0",
                   "XTLS/Xray-core": "v25.6.8"}
        with mock.patch.object(components, "_api",
                               side_effect=_tags_api(mapping)) as api:
            first = components_auto._release_tags(force=True)

        self.assertEqual(api.call_count, 3)
        self.assertEqual(first["tags"], {"zapret": "2.0.2", "tgws": "v1.1.0",
                                         "xray": "v25.6.8"})
        saved = json.loads(self.cache_file().read_text(encoding="utf-8"))
        self.assertEqual(saved["tags"], first["tags"])

        with mock.patch.object(components, "_api",
                               side_effect=AssertionError("сеть не нужна")):
            second = components_auto._release_tags()
        self.assertEqual(second["tags"], first["tags"])
        self.assertFalse(second["stale"])

    def test_partial_failure_keeps_previous_tag(self) -> None:
        good = {"Flowseal/zapret-discord-youtube": "2.0.1",
                "Flowseal/tg-ws-proxy": "v1.0.0",
                "XTLS/Xray-core": "v25.6.8"}
        with mock.patch.object(components, "_api", side_effect=_tags_api(good)):
            components_auto._release_tags(force=True)

        def partial(url: str, timeout: int = 25) -> dict:
            if "zapret-discord-youtube" in url:
                raise OSError("GitHub не ответил")
            if "tg-ws-proxy" in url:
                return {"tag_name": "v1.1.0"}
            return {"tag_name": "v25.7.0"}

        with mock.patch.object(components, "_api", side_effect=partial):
            report = components_auto._release_tags(force=True)

        self.assertEqual(report["tags"]["zapret"], "2.0.1")
        self.assertEqual(report["tags"]["tgws"], "v1.1.0")
        self.assertEqual(report["tags"]["xray"], "v25.7.0")
        self.assertTrue(report["stale"])
        saved = json.loads(self.cache_file().read_text(encoding="utf-8"))
        self.assertEqual(saved["tags"]["zapret"], "2.0.1")

    def test_total_failure_writes_error(self) -> None:
        with mock.patch.object(components, "_api",
                               side_effect=_tags_api({"XTLS/Xray-core": "v1"})):
            components_auto._release_tags(force=True)

        with mock.patch.object(components, "_api",
                               side_effect=OSError("нет связи")):
            report = components_auto._release_tags(force=True)

        self.assertTrue(report["error"])
        self.assertEqual(report["tags"]["xray"], "v1")
        saved = json.loads(self.cache_file().read_text(encoding="utf-8"))
        self.assertTrue(saved.get("error"))
        self.assertEqual(saved["tags"]["xray"], "v1")


class EnsureTests(ComponentsAutoBase):
    def _core_zip(self, entries: dict[str, bytes]):
        def download(url, target, progress=None):
            target.parent.mkdir(parents=True, exist_ok=True)
            with zipfile.ZipFile(target, "w") as bundle:
                for name, data in entries.items():
                    bundle.writestr(name, data)
            return Path(target)

        patch = mock.patch.object(components_auto, "_download",
                                  side_effect=download)
        patch.start()
        self.addCleanup(patch.stop)

    def _bin(self) -> Path:
        target = self.root / "bin" / "xray.exe"
        target.parent.mkdir(parents=True, exist_ok=True)
        (target.parent / "geoip.dat").write_bytes(b"OLDGEO")
        (target.parent / "geosite.dat").write_bytes(b"OLDSITE")
        patch = mock.patch.object(xray, "xray_path", return_value=target)
        patch.start()
        self.addCleanup(patch.stop)
        return target

    def _zapret_and_tgws(self) -> dict:
        tgws = self.root / "tgws.exe"
        tgws.write_bytes(b"MZ")
        zapret = mock.patch.object(
            components, "zapret_state",
            return_value={"installed": True, "tag": "2.0.2", "core": "v2"})
        zapret.start()
        self.addCleanup(zapret.stop)
        return {"tgws_exe": str(tgws)}

    def test_installs_xray_and_keeps_old_as_dot_old(self) -> None:
        target = self._bin()
        cfg = self._zapret_and_tgws()
        self._core_zip({"xray.exe": b"NEW", "geoip.dat": b"NEWGEO",
                        "geosite.dat": b"NEWSITE"})
        with mock.patch.object(updates, "_xray_version",
                               return_value="25.6.8"):
            result = components_auto.ensure(cfg)

        by_id = {item["id"]: item for item in result["results"]}
        self.assertTrue(result["ok"], result)
        self.assertEqual(by_id["xray"]["action"], "installed")
        self.assertEqual(target.read_bytes(), b"NEW")
        self.assertEqual((target.parent / "geoip.dat").read_bytes(), b"NEWGEO")
        self.assertEqual((target.parent / "geoip.dat.old").read_bytes(), b"OLDGEO")
        self.assertEqual((target.parent / "geosite.dat").read_bytes(), b"NEWSITE")
        self.assertEqual((target.parent / "geosite.dat.old").read_bytes(),
                         b"OLDSITE")

    def test_broken_zip_leaves_old_files_untouched(self) -> None:
        target = self._bin()
        cfg = self._zapret_and_tgws()

        def download(url, path, progress=None):
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(b"not a zip at all")
            return Path(path)

        with mock.patch.object(components_auto, "_download",
                               side_effect=download):
            with mock.patch.object(updates, "_xray_version",
                                   return_value="25.6.8"):
                result = components_auto.ensure(cfg)

        by_id = {item["id"]: item for item in result["results"]}
        self.assertFalse(by_id["xray"]["ok"])
        self.assertFalse(target.exists())
        self.assertEqual((target.parent / "geoip.dat").read_bytes(), b"OLDGEO")
        self.assertEqual((target.parent / "geosite.dat").read_bytes(), b"OLDSITE")
        self.assertFalse((target.parent / "geoip.dat.old").exists())
        self.assertFalse((target.parent / "geosite.dat.old").exists())

    def test_tgws_installs_into_localappdata_default(self) -> None:
        local = self.root / "local"
        target_xray = self.root / "bin" / "xray.exe"
        target_xray.parent.mkdir(parents=True, exist_ok=True)
        target_xray.write_bytes(b"MZ")
        patches = [
            mock.patch.object(runtime, "data_dir", return_value=local),
            mock.patch.object(xray, "xray_path", return_value=target_xray),
            mock.patch.object(components, "zapret_state",
                              return_value={"installed": True, "tag": "2.0.2",
                                            "core": "v2"}),
        ]
        for patch in patches:
            patch.start()
            self.addCleanup(patch.stop)
        cfg: dict = {}
        install = mock.patch.object(
            components, "install_tgws",
            return_value={"ok": True, "version": "v1.1.0",
                          "exe": str(local / "tgwsproxy.exe"), "error": ""})
        with install as install_tgws:
            result = components_auto.ensure(cfg)

        install_tgws.assert_called_once()
        called_target = install_tgws.call_args.kwargs["target"]
        self.assertEqual(called_target, local / "tgwsproxy.exe")
        self.assertEqual(cfg["tgws_exe"], str(local / "tgwsproxy.exe"))
        self.assertTrue(result["ok"])


class AutoTests(ComponentsAutoBase):
    def _entries(self):
        return [
            {"id": "zapret", "version": "2.0.1", "latest": "2.0.2",
             "update_available": True},
            {"id": "tgws", "version": "1.0.0", "latest": "v1.1.0",
             "update_available": True},
            {"id": "xray", "version": "25.6.8", "latest": "v25.7.0",
             "update_available": True},
        ]

    def _stack(self, admin: bool):
        patches = [
            mock.patch.object(components_auto, "ensure",
                              return_value={"ok": True, "results": [
                                  {"id": name, "action": "skipped", "ok": True,
                                   "version": "", "message": ""}
                                  for name in components_auto.IDS]}),
            mock.patch.object(components_auto, "check",
                              return_value=self._entries()),
            mock.patch.object(components_auto.status_module, "is_admin",
                              return_value=admin),
        ]
        for patch in patches:
            patch.start()
            self.addCleanup(patch.stop)

    def _apply(self) -> mock.Mock:
        def fake(cfg, name, on_progress=None):
            return {"id": name, "action": "updated", "ok": True,
                    "version": "", "latest": "", "message": ""}

        patch = mock.patch.object(components_auto, "_apply", side_effect=fake)
        started = patch.start()
        self.addCleanup(patch.stop)
        return started

    def test_without_admin_zapret_is_skipped(self) -> None:
        self._stack(admin=False)
        apply_mock = self._apply()
        with mock.patch.object(activity, "log") as log:
            result = components_auto.auto({})

        by_id = {item["id"]: item for item in result["results"]}
        self.assertEqual([item["id"] for item in result["results"]],
                         ["zapret", "tgws", "xray"])
        self.assertEqual(by_id["zapret"]["action"], "skipped")
        self.assertIn("администратора", by_id["zapret"]["message"])
        self.assertEqual(by_id["tgws"]["action"], "updated")
        self.assertEqual(by_id["xray"]["action"], "updated")
        self.assertTrue(result["ok"])
        self.assertEqual(apply_mock.call_count, 2)
        self.assertEqual(log.call_count, 3)
        self.assertTrue(any("администратора" in call.args[0]
                            for call in log.call_args_list))
        self.assertIn("checked_at", result)

    def test_with_admin_updates_all_three(self) -> None:
        self._stack(admin=True)
        apply_mock = self._apply()
        with mock.patch.object(activity, "log") as log:
            result = components_auto.auto({})

        actions = [item["action"] for item in result["results"]]
        self.assertEqual(actions, ["updated", "updated", "updated"])
        self.assertEqual(apply_mock.call_count, 3)
        self.assertEqual(log.call_count, 3)
        self.assertTrue(result["ok"])


class UpdateTests(ComponentsAutoBase):
    def _apply(self) -> mock.Mock:
        def fake(cfg, name, on_progress=None):
            return {"id": name, "action": "updated", "ok": True,
                    "version": "", "latest": "", "message": ""}

        patch = mock.patch.object(components_auto, "_apply", side_effect=fake)
        started = patch.start()
        self.addCleanup(patch.stop)
        return started

    def test_update_all_runs_every_component_and_logs(self) -> None:
        apply_mock = self._apply()
        with mock.patch.object(activity, "log") as log:
            result = components_auto.update({}, "all")

        self.assertTrue(result["ok"])
        self.assertEqual([item["id"] for item in result["results"]],
                         ["zapret", "tgws", "xray"])
        self.assertEqual(apply_mock.call_count, 3)
        self.assertEqual(log.call_count, 3)

    def test_update_single_target(self) -> None:
        apply_mock = self._apply()
        with mock.patch.object(activity, "log"):
            result = components_auto.update({}, "xray")

        self.assertEqual([item["id"] for item in result["results"]], ["xray"])
        self.assertEqual(apply_mock.call_count, 1)

    def test_unknown_target_raises(self) -> None:
        with self.assertRaises(ValueError):
            components_auto.update({}, "droute")


if __name__ == "__main__":
    unittest.main()
