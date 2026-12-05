"""Вывод CLI: кириллица и мёртвый stdout у собранного без консоли .exe.

У frozen .exe ``sys.stdout`` — ``os.devnull`` после ``ensure_streams``, и
запись в него даёт ``OSError [Errno 22]``; при перенаправлении локальная
cp1251 превращала кириллицу в «?». Проверяем, что ``_emit`` переживает и то,
и другое, а ``--diagnose`` всегда дублирует отчёт в diagnose.txt.

Запуск: ``python -m unittest discover -s tests -p "test_*.py"``.
"""

from __future__ import annotations

import io
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import __main__ as cli, config  # noqa: E402


class BrokenStdout:
    """Поток, чья запись падает так же, как devnull у windowed .exe."""

    def write(self, text: str) -> int:
        raise OSError(22, "Invalid argument")

    def flush(self) -> None:
        raise OSError(22, "Invalid argument")


class EmitTests(unittest.TestCase):
    def setUp(self) -> None:
        # resolve(): set_config_dir нормализует путь, а mkdtemp в коротком
        # TEMP (8.3) вернул бы другое написание того же каталога.
        self.tmp = Path(tempfile.mkdtemp(prefix="bt-cli-out-")).resolve()
        config.set_config_dir(self.tmp)
        self.path = self.tmp / cli.DIAGNOSE_FILE
        self.addCleanup(config.set_config_dir, None)
        self.addCleanup(self._reset_mirror)

    def _reset_mirror(self) -> None:
        cli._MIRROR_TO_FILE = False

    def text(self) -> str:
        return self.path.read_text(encoding="utf-8")

    def test_emit_writes_stdout_and_no_file(self) -> None:
        buffer = io.StringIO()
        with mock.patch.object(sys, "stdout", buffer):
            cli._emit("версия: 2.0.1\n")
        self.assertEqual(buffer.getvalue(), "версия: 2.0.1\n")
        self.assertFalse(self.path.exists())

    def test_emit_with_none_stdout_writes_file(self) -> None:
        with mock.patch.object(sys, "stdout", None):
            cli._emit("Служба zapret: остановлена\n")
        self.assertIn("Служба zapret: остановлена", self.text())

    def test_emit_with_broken_stdout_writes_file(self) -> None:
        with mock.patch.object(sys, "stdout", BrokenStdout()):
            cli._emit("версия: 2.0.1\n")
        self.assertEqual(self.text(), "версия: 2.0.1\n")

    def test_emit_never_raises(self) -> None:
        with mock.patch.object(sys, "stdout", BrokenStdout()):
            cli._emit("строка\n")  # не должно бросить ни одного исключения

    def test_mirror_writes_both(self) -> None:
        buffer = io.StringIO()
        cli._begin_diagnose()
        with mock.patch.object(sys, "stdout", buffer):
            cli._emit("конфиг: C:\\Temp\\bypass-tray\n")
        self.assertEqual(buffer.getvalue(), "конфиг: C:\\Temp\\bypass-tray\n")
        self.assertEqual(self.text(), "конфиг: C:\\Temp\\bypass-tray\n")

    def test_begin_diagnose_truncates_old_report(self) -> None:
        self.path.write_text("прошлый запуск\n", encoding="utf-8")
        cli._begin_diagnose()
        self.assertEqual(self.text(), "")
        with mock.patch.object(sys, "stdout", io.StringIO()):
            cli._emit("новый запуск\n")
        self.assertNotIn("прошлый", self.text())
        self.assertIn("новый запуск", self.text())

    def test_emit_when_diagnose_file_is_unwritable(self) -> None:
        # Файл — каталог: запись не удастся, но исключение не выйдет наружу.
        self.path.mkdir()
        with mock.patch.object(sys, "stdout", None):
            cli._emit("тихо теряется\n")


class ConfigureCliStdoutTests(unittest.TestCase):
    def test_reconfigures_to_utf8(self) -> None:
        stream = io.TextIOWrapper(io.BytesIO(), encoding="cp1251")
        with mock.patch.object(sys, "stdout", stream):
            cli._configure_cli_stdout()
            self.assertEqual(sys.stdout.encoding.lower().replace("-", ""),
                             "utf8")

    def test_wraps_stream_without_reconfigure(self) -> None:
        raw = io.BytesIO()

        class Plain:
            buffer = raw

        with mock.patch.object(sys, "stdout", Plain()):
            cli._configure_cli_stdout()
            sys.stdout.write("версия\n")
            sys.stdout.flush()
            data = raw.getvalue()
        self.assertIn("версия".encode("utf-8"), data)


if __name__ == "__main__":
    unittest.main()
