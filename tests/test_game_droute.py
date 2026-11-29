"""Игра WARNO через Droute: правило Xray, реестр, кэш пары, контроллер.

Настоящий реестр и сеть не трогаются: примитивы реестра, droute.exe и Xray
подменяются. Запуск:
``python -m unittest discover -s tests -p "test_*.py"``.
"""

from __future__ import annotations

import sys
import tempfile
import time
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import actions, app, config, droute, xray  # noqa: E402

SERVER = {
    "name": "test",
    "host": "example.com",
    "port": 443,
    "outbound": {"tag": "proxy", "protocol": "vless",
                 "settings": {"vnext": []}},
}


def wait(predicate, timeout: float = 2.0) -> bool:
    deadline = time.time() + timeout
    while not predicate() and time.time() < deadline:
        time.sleep(0.01)
    return predicate()


class GameConfigTests(unittest.TestCase):
    def rule(self, **kwargs) -> dict:
        built = xray.build_config(SERVER, 10818, routing_mode="blocked",
                                  **kwargs)
        return next(item for item in built["routing"]["rules"]
                    if item.get("inboundTag") == ["droute"])

    def test_game_flag_sends_droute_to_proxy(self) -> None:
        self.assertEqual(self.rule(game_via_proxy=True)["outboundTag"], "proxy")

    def test_both_flags_off_keep_direct(self) -> None:
        rule = self.rule(discord_via_proxy=False, game_via_proxy=False)
        self.assertEqual(rule["outboundTag"], "direct")

    def test_discord_flag_still_works(self) -> None:
        self.assertEqual(self.rule(discord_via_proxy=True)["outboundTag"],
                         "proxy")

    def test_defaults(self) -> None:
        self.assertFalse(config.DEFAULTS["droute_game_enabled"])
        self.assertEqual(config.DEFAULTS["game_exe"], "")


class FakeRegistry:
    """Подмена примитивов реестра droute: значения в памяти."""

    def __init__(self, values: dict | None = None,
                 key_exists: bool = False) -> None:
        self.values = dict(values or {})
        self.key_exists = key_exists
        self.writes: list[tuple[str, object, int]] = []

    def install(self, case: unittest.TestCase) -> None:
        def write(name, value, kind):
            self.values[name] = (value, kind)
            self.key_exists = True
            self.writes.append((name, value, kind))

        def read(name):
            return self.values.get(name)

        def delete(name):
            self.values.pop(name, None)

        def empty():
            return not self.values

        def delete_key():
            self.values.clear()
            self.key_exists = False

        patches = [
            mock.patch.object(droute, "_is_windows", return_value=True),
            mock.patch.object(droute, "_root_key_exists",
                              side_effect=lambda: self.key_exists),
            mock.patch.object(droute, "_read_root_value", side_effect=read),
            mock.patch.object(droute, "_write_root_value", side_effect=write),
            mock.patch.object(droute, "_delete_root_value", side_effect=delete),
            mock.patch.object(droute, "_root_key_empty", side_effect=empty),
            mock.patch.object(droute, "_delete_root_key",
                              side_effect=delete_key),
        ]
        for patcher in patches:
            patcher.start()
            case.addCleanup(patcher.stop)


class GameRegistrySettingsTests(unittest.TestCase):
    def test_write_settings_returns_backup_and_port_kind(self) -> None:
        import winreg

        registry = FakeRegistry()
        registry.install(self)
        result = droute.write_settings("127.0.0.1", 10819)
        self.assertTrue(result["ok"])
        self.assertEqual(registry.values["Host"], ("127.0.0.1",
                                                   winreg.REG_SZ))
        self.assertEqual(registry.values["Port"], (10819, winreg.REG_DWORD))
        backup = result["backup"]
        self.assertFalse(backup["key_exists"])
        self.assertEqual(backup["values"], {})
        self.assertEqual(droute.settings_port(), 10819)

    def test_restore_removes_new_key(self) -> None:
        registry = FakeRegistry()
        registry.install(self)
        written = droute.write_settings("127.0.0.1", 10819)
        self.assertTrue(droute.restore_settings(written["backup"])["ok"])
        self.assertEqual(registry.values, {})
        self.assertFalse(registry.key_exists)

    def test_restore_returns_previous_values(self) -> None:
        import winreg

        registry = FakeRegistry(
            {"Port": (1080, winreg.REG_DWORD), "LogLevel": (2, winreg.REG_DWORD)},
            key_exists=True)
        registry.install(self)
        written = droute.write_settings("127.0.0.1", 10819)
        self.assertEqual(registry.values["Port"][0], 10819)
        self.assertTrue(droute.restore_settings(written["backup"])["ok"])
        self.assertEqual(registry.values["Port"], (1080, winreg.REG_DWORD))
        # Чужое значение не тронуто, ключ не удалён.
        self.assertEqual(registry.values["LogLevel"], (2, winreg.REG_DWORD))
        self.assertTrue(registry.key_exists)

    def test_restore_without_backup_deletes_own_values(self) -> None:
        registry = FakeRegistry()
        registry.install(self)
        droute.write_settings("127.0.0.1", 10819)
        self.assertTrue(droute.restore_settings(None)["ok"])
        self.assertEqual(registry.values, {})


class GamePairTests(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.root = Path(self._tmp.name)
        config.set_config_dir(self.root / "config")
        self.addCleanup(config.set_config_dir, None)
        patcher = mock.patch.object(droute, "_is_windows", return_value=True)
        patcher.start()
        self.addCleanup(patcher.stop)

    def make_pair(self, directory: Path) -> Path:
        directory.mkdir(parents=True, exist_ok=True)
        (directory / "version.dll").write_bytes(b"v")
        (directory / "droute.dll").write_bytes(b"d")
        return directory

    def test_cache_pair_and_cached_pair(self) -> None:
        self.assertIsNone(droute.cached_pair())
        source = self.make_pair(self.root / "discord-app")
        result = droute.cache_pair(source)
        self.assertTrue(result["ok"])
        cached = droute.cached_pair()
        self.assertIsNotNone(cached)
        self.assertTrue((cached / "version.dll").is_file())
        self.assertTrue((cached / "droute.dll").is_file())

    def test_cache_pair_missing_files(self) -> None:
        source = self.root / "empty"
        source.mkdir()
        result = droute.cache_pair(source)
        self.assertFalse(result["ok"])
        self.assertIn("version.dll", result["error"])

    def test_install_and_uninstall_into_game_dir(self) -> None:
        pair = droute.cache_pair(self.make_pair(self.root / "pair"))["dir"]
        target = self.root / "game" / "201602"
        target.mkdir(parents=True)
        (target / "WARNO.exe").write_bytes(b"MZ")
        result = droute.install_into(target, pair)
        self.assertTrue(result["ok"], result.get("error"))
        self.assertTrue(droute.installed_into(target))
        self.assertEqual(sorted(p.name for p in target.iterdir()),
                         ["WARNO.exe", "droute.dll", "version.dll"])
        removed = droute.uninstall_from(target)
        self.assertTrue(removed["ok"])
        self.assertEqual(sorted(p.name for p in target.iterdir()),
                         ["WARNO.exe"])

    def test_install_into_without_exe_fails_quietly(self) -> None:
        pair = droute.cache_pair(self.make_pair(self.root / "pair"))["dir"]
        target = self.root / "no-game"
        target.mkdir()
        result = droute.install_into(target, pair)
        self.assertFalse(result["ok"])
        self.assertIn("WARNO.exe", result["error"])
        self.assertEqual(list(target.iterdir()), [])

    def test_ensure_pair_source_without_discord(self) -> None:
        with mock.patch.object(droute, "discord_bases", return_value=[]):
            result = droute.ensure_pair_source(10819)
        self.assertFalse(result["ok"])
        self.assertEqual(result["action"], "discord_absent")
        self.assertTrue(result["error"])

    def test_ensure_pair_source_caches_discord_pair(self) -> None:
        base = self.root / "Discord"
        app_dir = self.make_pair(base / "app-100")
        with mock.patch.object(droute, "_base_for_branch", return_value=base), \
                mock.patch.object(droute, "latest_app_dir",
                                  return_value=app_dir):
            result = droute.ensure_pair_source(10819)
        self.assertTrue(result["ok"], result.get("error"))
        self.assertEqual(result["action"], "cached")
        self.assertIsNotNone(droute.cached_pair())


class SteamDiscoveryTests(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.root = Path(self._tmp.name)

    def test_steam_libraries_parses_vdf(self) -> None:
        steam = self.root / "Steam"
        (steam / "steamapps" / "common").mkdir(parents=True)
        extra = self.root / "library2"
        (extra / "steamapps" / "common").mkdir(parents=True)
        escaped = str(extra).replace("\\", "\\\\")
        (steam / "steamapps" / "libraryfolders.vdf").write_text(
            '"libraryfolders"\n{\n "0"\n {\n  "path" "%s"\n }\n}\n'
            % escaped, encoding="utf-8")
        patcher = mock.patch.object(actions, "steam_path", return_value=steam)
        patcher.start()
        self.addCleanup(patcher.stop)
        libraries = actions.steam_libraries()
        self.assertEqual(libraries, [steam / "steamapps" / "common",
                                     extra / "steamapps" / "common"])

    def test_steam_libraries_without_steam(self) -> None:
        with mock.patch.object(actions, "steam_path", return_value=None):
            self.assertEqual(actions.steam_libraries(), [])

    def test_game_build_dirs_with_override(self) -> None:
        build = self.root / "override" / "WARNO" / "Data" / "PC" / "210942"
        build.mkdir(parents=True)
        (build / "WARNO.exe").write_bytes(b"MZ")
        with mock.patch.object(actions, "steam_libraries", return_value=[]):
            dirs = actions.game_build_dirs({"game_exe": str(build)})
            self.assertEqual(dirs, [build])
            # Оверрайд файлом — каталог файла.
            dirs = actions.game_build_dirs(
                {"game_exe": str(build / "WARNO.exe")})
            self.assertEqual(dirs, [build])
            # Несуществующий путь — пустой список, без исключения.
            dirs = actions.game_build_dirs({"game_exe": str(self.root / "nope")})
            self.assertEqual(dirs, [])

    def test_game_build_dirs_scans_steam(self) -> None:
        common = self.root / "common"
        build = common / "WARNO" / "Data" / "PC" / "193438"
        build.mkdir(parents=True)
        (build / "WARNO.exe").write_bytes(b"MZ")
        (common / "WARNO" / "WARNO.exe").write_bytes(b"MZ")  # корневой exe
        with mock.patch.object(actions, "steam_libraries",
                               return_value=[common]):
            dirs = actions.game_build_dirs({})
        # Боевые сборки — обязательно. Каталог корневого exe сейчас тоже
        # попадает в список: живой тест покажет, какой exe запускает Steam.
        self.assertIn(build, dirs)
        self.assertIn(common / "WARNO", dirs)
        self.assertEqual(len(dirs), len({str(item).lower() for item in dirs}))


def tray(cfg: dict | None = None, running: bool = True) -> app.TrayApp:
    instance = app.TrayApp.__new__(app.TrayApp)
    instance.cfg = dict(cfg or {})
    instance.busy = {}
    instance._signature = None
    instance.proxy = {"running": running, "busy": False, "port": 10818}
    instance.refresh = lambda: None
    instance.refresh_activity = lambda: None
    instance.notify = lambda *args, **kwargs: None
    instance._game_checked = False
    instance._game_warned = False
    return instance


GAME_DIR = Path("C:/game/201602")


class GameControllerTests(unittest.TestCase):
    def setUp(self) -> None:
        patcher = mock.patch.object(app.config, "save_config",
                                    return_value=True)
        patcher.start()
        self.addCleanup(patcher.stop)
        patcher = mock.patch.object(app.config, "load_state", return_value={})
        patcher.start()
        self.addCleanup(patcher.stop)
        patcher = mock.patch.object(app.config, "save_state",
                                    return_value=True)
        patcher.start()
        self.addCleanup(patcher.stop)
        patcher = mock.patch.object(app.activity, "log")
        patcher.start()
        self.addCleanup(patcher.stop)

    def test_enable_requires_vpn(self) -> None:
        instance = tray(running=False)
        with mock.patch.object(app.actions, "game_build_dirs",
                               return_value=[GAME_DIR]) as dirs:
            self.assertFalse(instance.set_game_enabled(True))
        dirs.assert_not_called()
        self.assertFalse(instance.cfg.get("droute_game_enabled"))

    def test_enable_requires_game(self) -> None:
        instance = tray()
        with mock.patch.object(app.actions, "game_build_dirs",
                               return_value=[]):
            self.assertFalse(instance.set_game_enabled(True))
        self.assertFalse(instance.cfg.get("droute_game_enabled"))

    def test_enable_full_flow(self) -> None:
        instance = tray({"droute_socks_port": 10819})
        restart = mock.Mock(return_value={"ok": True, "port": 10818})
        with mock.patch.object(app.actions, "game_build_dirs",
                               return_value=[GAME_DIR]), \
                mock.patch.object(app.actions, "stop_game") as stop_game, \
                mock.patch.object(app.droute, "ensure_pair_source",
                                  return_value={"ok": True,
                                                "dir": "C:/cache",
                                                "version": "2.2.1"}), \
                mock.patch.object(app.droute, "install_into",
                                  return_value={"ok": True}) as install, \
                mock.patch.object(app.droute, "write_settings",
                                  return_value={"ok": True,
                                                "backup": {"key_exists": False,
                                                           "values": {}}}
                                  ) as write, \
                mock.patch.object(app.xray, "restart", restart), \
                mock.patch.object(app.xray, "status",
                                  return_value={"running": True}):
            self.assertTrue(instance.set_game_enabled(True))
            self.assertTrue(wait(lambda: not instance.busy))
        stop_game.assert_called_once()
        install.assert_called_once_with(GAME_DIR, "C:/cache")
        write.assert_called_once_with("127.0.0.1", 10819)
        self.assertTrue(instance.cfg["droute_game_enabled"])
        restart.assert_called_once()
        self.assertTrue(restart.call_args[0][0]["droute_game_enabled"])

    def test_enable_rolls_back_when_registry_fails(self) -> None:
        instance = tray({"droute_socks_port": 10819})
        with mock.patch.object(app.actions, "game_build_dirs",
                               return_value=[GAME_DIR]), \
                mock.patch.object(app.actions, "stop_game"), \
                mock.patch.object(app.droute, "ensure_pair_source",
                                  return_value={"ok": True,
                                                "dir": "C:/cache"}), \
                mock.patch.object(app.droute, "install_into",
                                  return_value={"ok": True}), \
                mock.patch.object(app.droute, "write_settings",
                                  return_value={"ok": False,
                                                "error": "denied"}), \
                mock.patch.object(app.droute, "uninstall_from",
                                  return_value={"ok": True}) as uninstall, \
                mock.patch.object(app.xray, "restart") as restart:
            self.assertTrue(instance.set_game_enabled(True))
            self.assertTrue(wait(lambda: not instance.busy))
        uninstall.assert_called_once_with(GAME_DIR)
        restart.assert_not_called()
        self.assertFalse(instance.cfg.get("droute_game_enabled"))

    def test_disable_order_and_flag(self) -> None:
        instance = tray({"droute_socks_port": 10819,
                         "droute_game_enabled": True})
        order: list[str] = []

        def uninstall(directory):
            order.append("uninstall")
            return {"ok": True}

        def restore(backup):
            order.append("restore")
            return {"ok": True}

        def restart(cfg=None, **kwargs):
            order.append("restart")
            return {"ok": True}

        with mock.patch.object(app.actions, "game_build_dirs",
                               return_value=[GAME_DIR]), \
                mock.patch.object(app.actions, "stop_game"), \
                mock.patch.object(app.droute, "uninstall_from",
                                  side_effect=uninstall), \
                mock.patch.object(app.droute, "restore_settings",
                                  side_effect=restore), \
                mock.patch.object(app.xray, "restart", side_effect=restart), \
                mock.patch.object(app.xray, "status",
                                  return_value={"running": True}):
            self.assertTrue(instance.set_game_enabled(False))
            self.assertTrue(wait(lambda: not instance.busy))
        self.assertEqual(order, ["uninstall", "restore", "restart"])
        self.assertFalse(instance.cfg["droute_game_enabled"])

    def test_startup_check_skips_when_disabled(self) -> None:
        instance = tray({})
        instance._maybe_game_startup()
        self.assertTrue(instance._game_checked)

    def test_startup_check_waits_for_manual_action(self) -> None:
        instance = tray({"droute_game_enabled": True})
        instance.busy["droute_game"] = "работаю…"
        instance._maybe_game_startup()
        self.assertFalse(instance._game_checked)


if __name__ == "__main__":
    unittest.main()
