"""Тесты диагностики: каждая проверка отдельно и приоритет в списке."""

from __future__ import annotations

import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import diagnostics  # noqa: E402

GOOD_STATUS = {"zapret": {"running": True, "dir": "C:/Zapret", "core": "v2"}}
GOOD_COMPONENTS = {"zapret": True, "tgws": True}
GOOD_HEALTH = {"items": [{"id": "youtube", "state": "ok"}]}
GOOD_CFG = {"zapret_dir": "C:/Zapret", "xray_subscription": "https://sub",
            "xray_links": []}


def run_diagnose(**overrides):
    status_state = overrides.pop("status_state", GOOD_STATUS)
    components_state = overrides.pop("components_state", GOOD_COMPONENTS)
    tun_state = overrides.pop("tun_state", {"running": False})
    state = overrides.pop("state", {"health": GOOD_HEALTH})
    admin = overrides.pop("admin", True)
    cfg = overrides.pop("cfg", GOOD_CFG)
    with mock.patch.object(diagnostics, "_windivert_states",
                           return_value={"WinDivert": {"state": "running",
                                                       "start": "3"}}), \
            mock.patch.object(diagnostics, "_service_image_path",
                              return_value=""):
        return diagnostics.diagnose(
            cfg, status_state=status_state, components_state=components_state,
            tun_state=tun_state, state=state, admin=admin, **overrides)


class CheckTests(unittest.TestCase):
    def test_no_admin(self) -> None:
        self.assertIsNone(diagnostics._check_no_admin(True))
        item = diagnostics._check_no_admin(False)
        self.assertEqual(item["id"], "no_admin")
        self.assertEqual(item["severity"], "error")
        self.assertEqual(item["fix_action"], "relaunch_elevated")
        self.assertTrue(item["fix_label"])

    def test_zapret_missing(self) -> None:
        self.assertIsNone(diagnostics._check_zapret_missing(GOOD_COMPONENTS))
        item = diagnostics._check_zapret_missing({"zapret": False, "tgws": True})
        self.assertEqual(item["id"], "zapret_missing")
        self.assertEqual(item["severity"], "error")
        self.assertEqual(item["fix_action"], "install_components")

    def test_windivert_blocked_when_absent(self) -> None:
        status = {"zapret": {"running": False, "dir": "C:/Zapret"}}
        item = diagnostics._check_windivert_blocked(
            {}, status, {"WinDivert": {"state": "absent", "start": ""}})
        self.assertEqual(item["id"], "windivert_blocked")
        self.assertEqual(item["severity"], "warn")
        self.assertEqual(item["fix_action"], "reinstall_zapret")
        self.assertIn("антивирус", item["detail"])

    def test_windivert_disabled(self) -> None:
        status = {"zapret": {"running": False, "dir": "C:/Zapret"}}
        item = diagnostics._check_windivert_blocked(
            {}, status, {"WinDivert": {"state": "stopped", "start": "4"}})
        self.assertIsNotNone(item)

    def test_windivert_ok_when_stopped_but_configured(self) -> None:
        status = {"zapret": {"running": False, "dir": "C:/Zapret"}}
        self.assertIsNone(diagnostics._check_windivert_blocked(
            {}, status, {"WinDivert": {"state": "stopped", "start": "3"}}))

    def test_windivert_ignored_without_zapret(self) -> None:
        self.assertIsNone(diagnostics._check_windivert_blocked(
            {}, {"zapret": {"running": False, "dir": ""}}, {}))

    def test_no_subscription(self) -> None:
        self.assertIsNone(diagnostics._check_no_subscription(
            {"xray_subscription": "https://sub"}))
        self.assertIsNone(diagnostics._check_no_subscription(
            {"xray_links": ["vless://a@b:443"]}))
        item = diagnostics._check_no_subscription({})
        self.assertEqual(item["id"], "no_subscription")
        self.assertEqual(item["fix_action"], "open_settings_vpn")

    def test_core_mismatch(self) -> None:
        status = {"zapret": {"running": True, "dir": "C:/Zapret", "core": "v1"}}
        item = diagnostics._check_core_mismatch(status, "v2")
        self.assertEqual(item["id"], "core_mismatch")
        self.assertEqual(item["fix_action"], "reinstall_service")
        self.assertIsNone(diagnostics._check_core_mismatch(status, "v1"))
        self.assertIsNone(diagnostics._check_core_mismatch(
            {"zapret": {"core": "v2"}}, "v2"))

    def test_tun_zapret_conflict(self) -> None:
        item = diagnostics._check_tun_zapret_conflict(
            {"running": True}, {"zapret": {"running": True}})
        self.assertEqual(item["id"], "tun_zapret_conflict")
        self.assertEqual(item["severity"], "error")
        self.assertEqual(item["fix_action"], "disable_tun")
        self.assertIsNone(diagnostics._check_tun_zapret_conflict(
            {"running": False}, {"zapret": {"running": True}}))

    def test_service_dir_missing(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            existing = Path(tmp) / "bin"
            existing.mkdir()
            ok_path = f'"{existing / "winws.exe"}" --wf-tcp=80'
            self.assertIsNone(diagnostics._check_service_dir_missing(ok_path))
            missing = f'"{Path(tmp) / "gone" / "winws.exe"}"'
            item = diagnostics._check_service_dir_missing(missing)
            self.assertEqual(item["id"], "service_dir_missing")
            self.assertEqual(item["severity"], "error")
        self.assertIsNone(diagnostics._check_service_dir_missing(""))

    def test_no_health_data(self) -> None:
        item = diagnostics._check_no_health_data({})
        self.assertEqual(item["id"], "no_health_data")
        self.assertEqual(item["severity"], "info")
        self.assertIsNone(diagnostics._check_no_health_data(GOOD_HEALTH))


class DiagnoseTests(unittest.TestCase):
    def test_clean_config_has_no_problems(self) -> None:
        self.assertEqual(run_diagnose(), [])

    def test_priority_errors_first(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            zapret_dir = Path(tmp)
            (zapret_dir / "bin").mkdir()
            (zapret_dir / "bin" / "winws2.exe").write_bytes(b"")
            cfg = {"zapret_dir": str(zapret_dir), "xray_subscription": "",
                   "xray_links": []}
            status = {"zapret": {"running": False, "dir": str(zapret_dir),
                                 "core": "v1"}}
            items = run_diagnose(cfg=cfg, status_state=status, admin=False,
                                 components_state={"zapret": False, "tgws": True},
                                 state={"health": {}})
        ids = [item["id"] for item in items]
        self.assertEqual(ids[0], "no_admin")
        self.assertIn("zapret_missing", ids)
        self.assertIn("core_mismatch", ids)
        self.assertIn("no_health_data", ids)
        severities = [item["severity"] for item in items]
        self.assertEqual(severities, sorted(
            severities, key=lambda value: diagnostics.SEVERITY_RANK[value]))
        self.assertEqual(ids[-1], "no_health_data")

    def test_windivert_warning_in_list(self) -> None:
        status = {"zapret": {"running": False, "dir": "C:/Zapret", "core": "v2"}}
        with mock.patch.object(diagnostics, "_windivert_states",
                               return_value={}), \
                mock.patch.object(diagnostics, "_service_image_path",
                                  return_value=""):
            items = diagnostics.diagnose(
                GOOD_CFG, status_state=status,
                components_state=GOOD_COMPONENTS, tun_state={"running": False},
                state={"health": GOOD_HEALTH}, admin=True)
        self.assertEqual([item["id"] for item in items], ["windivert_blocked"])

    def test_accepts_proxy_argument(self) -> None:
        items = run_diagnose(proxy={"running": True})
        # Хотя бы один вызов не падает на лишнем аргументе.
        self.assertIsInstance(items, list)


if __name__ == "__main__":
    unittest.main()
