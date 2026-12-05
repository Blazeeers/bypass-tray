"""``components.update_zapret``: успех, отказ без ядра 2.0 и откат каталога.

Сеть, служба и процессы подменяются: тест не должен трогать живую установку.
"""

from __future__ import annotations

import contextlib
import shutil
import sys
import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import actions, components, config, strategy  # noqa: E402

ASSET = {"name": "zapret.zip", "url": "https://example.invalid/zapret.zip",
         "size": 10, "tag": "2.0.1", "repo": components.ZAPRET_REPO}

V2_ENTRIES = {
    "bin/winws2.exe": b"MZ",
    "lua/zapret-lib.lua": b"--",
    "general.bat": b"@echo off\n",
}
V1_ENTRIES = {
    "bin/winws.exe": b"MZ",
    "general.bat": b"@echo off\n",
}


class StreamsGateTests(unittest.TestCase):
    """``components._streams_ok``: честное состояние проб, а не «норма».

    Успех — только когда оба сервиса подтвердили работу; непроверенный
    сервис — ``None``, явный отказ — ``False`` с именем сервиса.
    """

    def test_both_true_is_success(self) -> None:
        report = components._streams_ok({"youtube": True, "discord": True})
        self.assertIs(report["ok"], True)
        self.assertEqual(report["reason"], "")

    def test_youtube_false_without_discord_check_is_failure(self) -> None:
        report = components._streams_ok({"youtube": False, "discord": None})
        self.assertIs(report["ok"], False)
        self.assertIn("YouTube", report["reason"])
        self.assertNotIn("Discord", report["reason"])

    def test_unchecked_discord_is_neither_success_nor_failure(self) -> None:
        report = components._streams_ok({"youtube": True, "discord": None})
        self.assertIsNone(report["ok"])
        self.assertEqual(report["reason"], "Discord не проверен")

    def test_discord_false_is_failure_with_service_name(self) -> None:
        report = components._streams_ok({"youtube": True, "discord": False})
        self.assertIs(report["ok"], False)
        self.assertIn("Discord", report["reason"])

    def test_missing_streams_dict_is_reported_unchecked(self) -> None:
        report = components._streams_ok({})
        self.assertIsNone(report["ok"])
        self.assertIn("не проверены", report["reason"])


class UpdateZapretTests(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="bypass-tray-upz-")
        self.addCleanup(self._tmp.cleanup)
        self.addCleanup(config.set_config_dir, None)
        config.set_config_dir(Path(self._tmp.name))
        self.root = Path(self._tmp.name)
        self.target = self.root / "zapret"
        (self.target / "bin").mkdir(parents=True)
        (self.target / "bin" / "winws.exe").write_bytes(b"MZ")
        (self.target / "general.bat").write_text("@echo off\n",
                                                 encoding="utf-8")
        (self.target / "old.txt").write_text("старое", encoding="utf-8")
        self.cfg = {"zapret_dir": str(self.target), "zapret_bat": "general.bat"}
        self._archive: Path | None = None

    def make_archive(self, entries: dict[str, bytes]) -> None:
        self._archive = self.root / "release.zip"
        with zipfile.ZipFile(self._archive, "w") as bundle:
            for name, data in entries.items():
                bundle.writestr(name, data)

    def fake_download(self, url, target, progress=None):
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(self._archive, target)
        return Path(target)

    def _stack(self, install_service) -> contextlib.ExitStack:
        stack = contextlib.ExitStack()
        stack.enter_context(mock.patch.object(
            components, "latest_asset", return_value=ASSET))
        stack.enter_context(mock.patch.object(
            components, "download", side_effect=self.fake_download))
        stack.enter_context(mock.patch.object(
            components, "_service_binpath", return_value=""))
        stack.enter_context(mock.patch.object(
            actions, "service_state", return_value="stopped"))
        stack.enter_context(mock.patch.object(
            actions, "_pids", return_value=set()))
        stack.enter_context(mock.patch.object(
            actions, "control_service", return_value="running"))
        stack.enter_context(mock.patch.object(
            components, "_wait_process_up", return_value=True))
        stack.enter_context(mock.patch.object(
            components, "_probe_streams",
            return_value={"youtube": True, "discord": True}))
        stack.enter_context(mock.patch.object(
            strategy, "extract_command", return_value="winws2 --lua-desync=x"))
        stack.enter_context(mock.patch.object(
            strategy, "install_service", side_effect=install_service))
        return stack

    def test_success_writes_tag_and_swaps_dir(self) -> None:
        self.make_archive(V2_ENTRIES)
        with self._stack(lambda *a, **k: True):
            result = components.update_zapret(self.cfg)

        self.assertTrue(result["ok"], result.get("error"))
        self.assertEqual(result["core"], "v2")
        self.assertEqual(result["strategy"], "general.bat")
        self.assertEqual(result["tag"], "2.0.1")
        self.assertTrue((self.target / "bin" / "winws2.exe").is_file())
        self.assertFalse((self.target / "old.txt").exists())
        self.assertEqual(
            config.load_state()["installed"]["zapret"], "2.0.1")

    def test_archive_without_v2_kernel_leaves_dir(self) -> None:
        self.make_archive(V1_ENTRIES)
        with self._stack(lambda *a, **k: True):
            result = components.update_zapret(self.cfg)

        self.assertFalse(result["ok"])
        self.assertIn("winws2", result["error"])
        # Каталог не тронут: ни подмены, ни потери прежних файлов.
        self.assertTrue((self.target / "old.txt").is_file())
        self.assertTrue((self.target / "bin" / "winws.exe").is_file())
        self.assertFalse((self.target / "bin" / "winws2.exe").exists())

    def test_unanswering_youtube_tries_next_strategy(self) -> None:
        """`{youtube: false, discord: null}` — не успех: перебор идёт дальше."""
        self.make_archive({**V2_ENTRIES, "general (ALT).bat": b"@echo off\n"})
        probes: list[dict] = []

        def probe(cfg):
            probes.append({"youtube": False, "discord": None}
                          if not probes
                          else {"youtube": True, "discord": True})
            return probes[-1]

        with self._stack(lambda *a, **k: True):
            with mock.patch.object(
                    components, "_probe_streams", side_effect=probe):
                result = components.update_zapret(self.cfg)

        self.assertTrue(result["ok"], result.get("error"))
        self.assertEqual(result["strategy"], "general (ALT).bat")
        self.assertEqual(len(probes), 2)
        self.assertEqual(result["streams_note"], "")

    def test_unchecked_discord_does_not_block_install(self) -> None:
        """Непроверенный Discord — оговорка, а не отказ установке."""
        self.make_archive(V2_ENTRIES)
        with self._stack(lambda *a, **k: True):
            with mock.patch.object(
                    components, "_probe_streams",
                    return_value={"youtube": True, "discord": None}):
                result = components.update_zapret(self.cfg)

        self.assertTrue(result["ok"], result.get("error"))
        self.assertIsNone(result["streams"]["discord"])
        self.assertEqual(result["streams_note"], "Discord не проверен")

    def test_failure_after_install_rolls_back(self) -> None:
        self.make_archive(V2_ENTRIES)
        with self._stack(lambda *a, **k: False):
            result = components.update_zapret(self.cfg)

        self.assertFalse(result["ok"])
        self.assertTrue(result["error"], result)
        # Прежний каталог вернулся на место, нового ядра нет.
        self.assertTrue((self.target / "old.txt").is_file())
        self.assertTrue((self.target / "bin" / "winws.exe").is_file())
        self.assertFalse((self.target / "bin" / "winws2.exe").exists())
        # Откат не должен записывать тег установленной версии.
        self.assertNotIn("zapret", config.load_state().get("installed") or {})


if __name__ == "__main__":
    unittest.main()
