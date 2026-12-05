"""Тесты мастера: переходы, запреты на пропуск, needs_run."""

from __future__ import annotations

import sys
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import wizard  # noqa: E402


class TransitionTests(unittest.TestCase):
    def test_order_has_eight_steps(self) -> None:
        self.assertEqual(wizard.STEPS, (
            "transfer", "components", "vpn", "telegram", "profiles",
            "strategy", "verify", "autostart"))
        self.assertEqual(set(wizard.SKIPPABLE),
                         set(wizard.STEPS) - {"strategy"})

    def test_fresh_starts_at_transfer(self) -> None:
        state = wizard.Wizard.load({})
        self.assertEqual(state.current_step(), "transfer")
        self.assertEqual(state.data["schema"], wizard.SCHEMA)

    def test_full_run_ends_done(self) -> None:
        state = wizard.Wizard.load({})
        self.assertEqual(state.advance({"ok": 1}), "components")
        self.assertEqual(state.data["results"]["transfer"], {"ok": 1})
        for expected in ("vpn", "telegram", "profiles", "strategy",
                         "verify", "autostart", "done"):
            self.assertEqual(state.advance(), expected)
        self.assertGreater(state.data["done_at"], 0)
        self.assertTrue(wizard.is_done(state.to_state()))
        # Повторный advance на done ничего не меняет.
        done_at = state.data["done_at"]
        self.assertEqual(state.advance(), "done")
        self.assertEqual(state.data["done_at"], done_at)

    def test_load_from_full_state(self) -> None:
        state = wizard.Wizard.load({"wizard": {"step": "verify"}})
        self.assertEqual(state.current_step(), "verify")

    def test_junk_step_falls_back_to_first(self) -> None:
        state = wizard.Wizard.load({"step": "nonsense"})
        self.assertEqual(state.current_step(), "transfer")

    def test_to_state_shape(self) -> None:
        state = wizard.Wizard.load({})
        payload = state.to_state()
        self.assertEqual(set(payload), {"wizard"})
        self.assertEqual(payload["wizard"]["step"], "transfer")
        self.assertEqual(payload["wizard"]["skipped"], [])
        self.assertEqual(payload["wizard"]["results"], {})


class SchemaMigrationTests(unittest.TestCase):
    """Старый state.json (схема 1) читается без потери пройденного."""

    def test_schema1_with_known_step_and_skip(self) -> None:
        legacy = {
            "schema": 1,
            "step": "strategy",
            "done_at": 123.0,
            "skipped": ["verify"],
            "results": {"components": {"ok": True}, "strategy": "выбрана"},
            "notes": {"verify": "старая заметка"},
        }
        state = wizard.Wizard.load({"wizard": legacy})
        self.assertEqual(state.data["schema"], wizard.SCHEMA)
        self.assertEqual(state.current_step(), "strategy")
        self.assertEqual(tuple(state.data["skipped"]), ("verify",))
        self.assertEqual(state.data["results"]["components"], {"ok": True})
        self.assertEqual(state.data["results"]["strategy"], "выбрана")
        self.assertEqual(state.data["done_at"], 123.0)

    def test_broken_state_falls_back_without_error(self) -> None:
        state = wizard.Wizard.load({"step": "мусор", "done_at": "abc",
                                    "results": [], "skipped": "x",
                                    "notes": []})
        self.assertEqual(state.current_step(), "transfer")
        self.assertEqual(state.data["done_at"], 0.0)
        self.assertEqual(state.data["results"], {})
        self.assertEqual(state.data["skipped"], [])
        self.assertEqual(state.data["notes"], {})


class ResultAndResetTests(unittest.TestCase):
    def test_set_result_and_note_do_not_move(self) -> None:
        state = wizard.Wizard.load({"wizard": {"step": "vpn"}})
        self.assertEqual(state.set_result("vpn", {"links_count": 2}), "vpn")
        self.assertEqual(state.note("vpn", "2 сервера"), "vpn")
        self.assertEqual(state.current_step(), "vpn")
        self.assertEqual(state.data["results"]["vpn"], {"links_count": 2})
        self.assertEqual(state.data["notes"]["vpn"], "2 сервера")
        with self.assertRaises(ValueError):
            state.set_result("nope", 1)
        with self.assertRaises(ValueError):
            state.note("nope", "x")

    def test_reset_clears_everything(self) -> None:
        state = wizard.Wizard.load({"wizard": {
            "step": "verify", "skipped": ["telegram"],
            "results": {"vpn": 1}, "notes": {"vpn": "ок"}}})
        self.assertEqual(state.reset(), "transfer")
        self.assertEqual(state.data["schema"], wizard.SCHEMA)
        self.assertEqual(state.data["results"], {})
        self.assertEqual(state.data["notes"], {})
        self.assertEqual(state.data["skipped"], [])


class SkipTests(unittest.TestCase):
    def test_cannot_skip_strategy_only(self) -> None:
        state = wizard.Wizard.load({"wizard": {"step": "strategy"}})
        with self.assertRaises(ValueError):
            state.skip("strategy")
        self.assertEqual(state.current_step(), "strategy")

    def test_cannot_skip_not_current_step(self) -> None:
        state = wizard.Wizard.load({})
        with self.assertRaises(ValueError):
            state.skip("verify")  # сейчас другой шаг

    def test_can_skip_verify(self) -> None:
        state = wizard.Wizard.load({"wizard": {"step": "verify"}})
        self.assertEqual(state.skip(), "autostart")
        self.assertIn("verify", state.data["skipped"])

    def test_can_skip_autostart_to_done(self) -> None:
        state = wizard.Wizard.load({"wizard": {"step": "autostart"}})
        self.assertEqual(state.skip("autostart"), "done")
        self.assertTrue(wizard.is_done(state.to_state()))

    def test_skip_unknown_step(self) -> None:
        state = wizard.Wizard.load({})
        with self.assertRaises(ValueError):
            state.skip("nope")


class NextBackTests(unittest.TestCase):
    """«Далее» без установки и «Назад» на предыдущий шаг."""

    def test_next_advances_without_result(self) -> None:
        state = wizard.Wizard.load({})
        self.assertEqual(state.next(), "components")
        self.assertNotIn("transfer", state.data["results"])

    def test_next_from_done_refused(self) -> None:
        state = wizard.Wizard.load({"wizard": {"step": "done"}})
        with self.assertRaises(ValueError):
            state.next()

    def test_can_back_false_on_first_step(self) -> None:
        self.assertFalse(wizard.Wizard.load({}).can_back())
        self.assertFalse(wizard.Wizard.load(
            {"wizard": {"step": "done"}}).can_back())

    def test_can_next_last_step_closes_with_finish(self) -> None:
        state = wizard.Wizard.load({"wizard": {"step": "autostart"}})
        self.assertTrue(state.can_back())
        self.assertFalse(state.can_next())

    def test_back_returns_to_previous(self) -> None:
        state = wizard.Wizard.load({"wizard": {"step": "strategy"}})
        self.assertEqual(state.back(), "profiles")

    def test_back_from_first_or_done_refused(self) -> None:
        with self.assertRaises(ValueError):
            wizard.Wizard.load({}).back()
        with self.assertRaises(ValueError):
            wizard.Wizard.load({"wizard": {"step": "done"}}).back()

    def test_back_clears_failed_marker(self) -> None:
        state = wizard.Wizard.load({"wizard": {"step": "failed:verify"}})
        self.assertEqual(state.back(), "strategy")
        self.assertEqual(state.current_step(), "strategy")


class FailTests(unittest.TestCase):
    def test_fail_marks_step(self) -> None:
        state = wizard.Wizard.load({})
        self.assertEqual(state.fail("components", "нет сети"),
                         "failed:components")
        self.assertEqual(state.data["results"]["components"]["error"],
                         "нет сети")
        # После успешного повтора отметка снимается и мастер идёт дальше.
        self.assertEqual(state.advance({"ok": True}), "vpn")

    def test_fail_unknown_step(self) -> None:
        with self.assertRaises(ValueError):
            wizard.Wizard.load({}).fail("nope", "x")

    def test_failed_state_is_not_done(self) -> None:
        state = wizard.Wizard.load({"wizard": {"step": "failed:verify"}})
        self.assertEqual(state.current_step(), "verify")
        self.assertFalse(wizard.is_done(state.to_state()))

    def test_clear_failure_keeps_step(self) -> None:
        # Повторная проверка снимает отметку, не перескакивая шаг.
        state = wizard.Wizard.load({"wizard": {"step": "failed:verify"}})
        self.assertEqual(state.clear_failure(), "verify")
        self.assertEqual(state.data["step"], "verify")
        self.assertEqual(state.clear_failure(), "verify")


class NeedsRunTests(unittest.TestCase):
    def test_not_done_needs_run(self) -> None:
        self.assertTrue(wizard.needs_run({}))

    def test_done_with_components_needs_no_run(self) -> None:
        state = {"wizard": {"step": "done"}}
        with mock.patch("bypass_tray.components.installed",
                        return_value={"zapret": True, "tgws": True,
                                      "zapret_core": "v2"}):
            self.assertFalse(wizard.needs_run(state, {}))

    def test_done_with_core_v1_needs_run(self) -> None:
        # Старая 1.x — ещё не рабочий обход: мастер зовёт снова.
        state = {"wizard": {"step": "done"}}
        with mock.patch("bypass_tray.components.installed",
                        return_value={"zapret": True, "tgws": True,
                                      "zapret_core": "v1"}):
            self.assertTrue(wizard.needs_run(state, {}))

    def test_done_with_core_v2_needs_no_run(self) -> None:
        state = {"wizard": {"step": "done"}}
        with mock.patch("bypass_tray.components.installed",
                        return_value={"zapret": True, "tgws": True,
                                      "zapret_core": "v2"}):
            self.assertFalse(wizard.needs_run(state, {}))

    def test_done_without_component_needs_run(self) -> None:
        state = {"wizard": {"step": "done"}}
        with mock.patch("bypass_tray.components.installed",
                        return_value={"zapret": True, "tgws": False}):
            self.assertTrue(wizard.needs_run(state, {}))
        with mock.patch("bypass_tray.components.installed",
                        return_value={}):
            self.assertTrue(wizard.needs_run(state, {}))

    def test_installed_failure_needs_run(self) -> None:
        state = {"wizard": {"step": "done"}}
        with mock.patch("bypass_tray.components.installed",
                        side_effect=OSError("boom")):
            self.assertTrue(wizard.needs_run(state, {}))


if __name__ == "__main__":
    unittest.main()
