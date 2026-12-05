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
    def test_fresh_starts_at_components(self) -> None:
        state = wizard.Wizard.load({})
        self.assertEqual(state.current_step(), "components")
        self.assertEqual(state.data["schema"], wizard.SCHEMA)

    def test_full_run_ends_done(self) -> None:
        state = wizard.Wizard.load({})
        self.assertEqual(state.advance({"ok": 1}), "strategy")
        self.assertEqual(state.data["results"]["components"], {"ok": 1})
        self.assertEqual(state.advance(), "verify")
        self.assertEqual(state.advance(), "autostart")
        self.assertEqual(state.advance(), "done")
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
        self.assertEqual(state.current_step(), "components")

    def test_to_state_shape(self) -> None:
        state = wizard.Wizard.load({})
        payload = state.to_state()
        self.assertEqual(set(payload), {"wizard"})
        self.assertEqual(payload["wizard"]["step"], "components")
        self.assertEqual(payload["wizard"]["skipped"], [])
        self.assertEqual(payload["wizard"]["results"], {})


class SkipTests(unittest.TestCase):
    def test_cannot_skip_components_or_strategy(self) -> None:
        state = wizard.Wizard.load({})
        with self.assertRaises(ValueError):
            state.skip("components")
        state.advance()
        with self.assertRaises(ValueError):
            state.skip("strategy")
        self.assertEqual(state.current_step(), "strategy")

    def test_can_skip_verify(self) -> None:
        state = wizard.Wizard.load({})
        state.advance()  # strategy
        state.advance()  # verify
        self.assertEqual(state.skip(), "autostart")
        self.assertIn("verify", state.data["skipped"])

    def test_can_skip_autostart_to_done(self) -> None:
        state = wizard.Wizard.load({"wizard": {"step": "autostart"}})
        self.assertEqual(state.skip("autostart"), "done")
        self.assertTrue(wizard.is_done(state.to_state()))

    def test_skip_wrong_or_unknown_step(self) -> None:
        state = wizard.Wizard.load({})
        with self.assertRaises(ValueError):
            state.skip("verify")  # сейчас другой шаг
        with self.assertRaises(ValueError):
            state.skip("nope")


class NextBackTests(unittest.TestCase):
    """«Далее» без установки и «Назад» на предыдущий шаг."""

    def test_next_advances_without_result(self) -> None:
        state = wizard.Wizard.load({})
        self.assertEqual(state.next(), "strategy")
        self.assertNotIn("components", state.data["results"])

    def test_next_from_done_refused(self) -> None:
        state = wizard.Wizard.load({"wizard": {"step": "done"}})
        with self.assertRaises(ValueError):
            state.next()

    def test_back_returns_to_previous(self) -> None:
        state = wizard.Wizard.load({"wizard": {"step": "strategy"}})
        self.assertEqual(state.back(), "components")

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
        self.assertEqual(state.advance({"ok": True}), "strategy")

    def test_fail_unknown_step(self) -> None:
        with self.assertRaises(ValueError):
            wizard.Wizard.load({}).fail("nope", "x")

    def test_failed_state_is_not_done(self) -> None:
        state = wizard.Wizard.load({"wizard": {"step": "failed:verify"}})
        self.assertEqual(state.current_step(), "verify")
        self.assertFalse(wizard.is_done(state.to_state()))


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
