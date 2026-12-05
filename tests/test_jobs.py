"""Тесты реестра фоновых задач: запуск, прогресс, лимит, отмена."""

from __future__ import annotations

import sys
import threading
import time
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray.jobs import JobRunner  # noqa: E402


def wait_done(runner: JobRunner, job_id: str, timeout: float = 3.0) -> dict:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        snapshot = runner.get(job_id)
        if snapshot is not None and snapshot.get("done"):
            return snapshot
        time.sleep(0.01)
    raise AssertionError(f"задача {job_id} не завершилась за {timeout} с")


class SubmitTests(unittest.TestCase):
    def test_submit_and_one_per_kind(self) -> None:
        runner = JobRunner()
        gate = threading.Event()
        first = runner.submit("probe", lambda progress: gate.wait(2), title="Тест")
        self.assertTrue(first["accepted"])
        self.assertEqual(first["job"], "j-1")
        self.assertIsNone(first["error"])

        second = runner.submit("probe", lambda progress: None)
        self.assertFalse(second["accepted"])
        self.assertIsNone(second["job"])
        self.assertEqual(second["reason"], "busy")

        other = runner.submit("other", lambda progress: None)
        self.assertTrue(other["accepted"])
        self.assertEqual(other["job"], "j-2")

        gate.set()
        wait_done(runner, "j-1")
        wait_done(runner, "j-2")
        # После завершения тот же kind снова свободен.
        again = runner.submit("probe", lambda progress: None)
        self.assertTrue(again["accepted"])
        wait_done(runner, again["job"])

    def test_progress_updates_fields(self) -> None:
        runner = JobRunner()

        def fn(progress):
            progress(text="первый шаг", percent=40, step="download")
            return {"ok": True}

        job_id = runner.submit("progress", fn, title="Прогресс")["job"]
        snapshot = wait_done(runner, job_id)
        self.assertEqual(snapshot["message"], "первый шаг")
        self.assertEqual(snapshot["percent"], 40)
        self.assertEqual(snapshot["step"], "download")
        self.assertTrue(snapshot["ok"])
        self.assertEqual(snapshot["error"], "")
        self.assertEqual(snapshot["title"], "Прогресс")

    def test_failure_is_reported_not_raised(self) -> None:
        runner = JobRunner()

        def fn(progress):
            raise ValueError("boom")

        job_id = runner.submit("fail", fn)["job"]
        snapshot = wait_done(runner, job_id)
        self.assertFalse(snapshot["ok"])
        self.assertIn("ValueError", snapshot["error"])
        self.assertIn("boom", snapshot["error"])

    def test_registry_limit(self) -> None:
        runner = JobRunner(limit=3)
        ids = []
        for index in range(5):
            job_id = runner.submit(f"kind-{index}", lambda progress: None)["job"]
            ids.append(job_id)
            wait_done(runner, job_id)
        listed = runner.list()
        self.assertEqual(len(listed), 3)
        self.assertEqual([item["id"] for item in listed], ids[::-1][:3])
        self.assertIsNone(runner.get(ids[0]))

    def test_cancel_sets_flag(self) -> None:
        runner = JobRunner()
        gate = threading.Event()

        def fn(progress):
            progress(text="жду отмены")
            gate.wait(2)
            return {"ok": True}

        job_id = runner.submit("cancel", fn)["job"]
        self.assertTrue(runner.cancel(job_id))
        self.assertTrue(runner.get(job_id)["cancelled"])
        # Повторная отмена завершённой задачи — False.
        gate.set()
        wait_done(runner, job_id)
        self.assertFalse(runner.cancel(job_id))

    def test_get_and_list_are_copies(self) -> None:
        runner = JobRunner()
        job_id = runner.submit("copy", lambda progress: {"ok": True})["job"]
        wait_done(runner, job_id)
        snapshot = runner.get(job_id)
        snapshot["message"] = "подмена"
        snapshot["percent"] = 99
        self.assertNotEqual(runner.get(job_id)["message"], "подмена")
        self.assertNotEqual(runner.get(job_id)["percent"], 99)
        listed = runner.list()
        listed[0]["message"] = "другая"
        self.assertNotEqual(runner.get(job_id)["message"], "другая")

    def test_listener_sees_start_and_finish(self) -> None:
        seen: list[bool] = []
        runner = JobRunner(listener=lambda snapshot: seen.append(
            bool(snapshot.get("done"))))
        job_id = runner.submit("listen", lambda progress: None)["job"]
        wait_done(runner, job_id)
        self.assertTrue(seen)
        self.assertFalse(seen[0])
        self.assertTrue(seen[-1])

    def test_unknown_job(self) -> None:
        runner = JobRunner()
        self.assertIsNone(runner.get("j-999"))
        self.assertFalse(runner.cancel("j-999"))
        self.assertEqual(runner.list(), [])


if __name__ == "__main__":
    unittest.main()
