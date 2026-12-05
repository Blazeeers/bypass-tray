"""Статистика Xray: разбор JSON statsquery, ошибки → None, кэш, порт API."""

from __future__ import annotations

import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import xraystats  # noqa: E402

#: Реальный ответ ``xray api statsquery`` (Xray 26.11.9) плюс счётчики
#: прокси-инбаунда и пользователя. Служебный inbound api не учитывается.
REAL_JSON = """
{
    "stat": [
        {"name": "inbound>>>test>>>traffic>>>downlink"},
        {"name": "inbound>>>api>>>traffic>>>uplink", "value": 187},
        {"name": "inbound>>>api>>>traffic>>>downlink", "value": 54},
        {"name": "inbound>>>test>>>traffic>>>uplink"},
        {"name": "inbound>>>in>>>traffic>>>uplink", "value": 1000},
        {"name": "inbound>>>in>>>traffic>>>downlink", "value": 4000},
        {"name": "user>>>alice>>>traffic>>>uplink", "value": 25},
        {"name": "user>>>alice>>>traffic>>>downlink", "value": 50},
        {"name": "outbound>>>direct>>>traffic>>>uplink", "value": 999999}
    ]
}
"""


def _completed(returncode: int = 0, stdout: str = "") -> subprocess.CompletedProcess:
    return subprocess.CompletedProcess(args=["xray"], returncode=returncode,
                                       stdout=stdout, stderr="")


class ParseTests(unittest.TestCase):
    def test_parses_real_json(self) -> None:
        data = xraystats.parse(REAL_JSON)
        # inbound in (1000/4000) + user (25/50); api и outbound не в счёт.
        self.assertEqual(data, {"uplink": 1025, "downlink": 4050})

    def test_missing_value_is_zero(self) -> None:
        text = json.dumps({"stat": [
            {"name": "inbound>>>in>>>traffic>>>uplink"},
            {"name": "inbound>>>in>>>traffic>>>downlink", "value": 12},
        ]})
        self.assertEqual(xraystats.parse(text),
                         {"uplink": 0, "downlink": 12})

    def test_empty_stats_is_zero_pair(self) -> None:
        self.assertEqual(xraystats.parse('{"stat": []}'),
                         {"uplink": 0, "downlink": 0})

    def test_garbage_is_none(self) -> None:
        for text in ("", "not json", "[]", '{"stat": "oops"}', None):
            with self.subTest(text=text):
                self.assertIsNone(xraystats.parse(text))

    def test_ignores_api_inbound(self) -> None:
        text = json.dumps({"stat": [
            {"name": "inbound>>>api>>>traffic>>>uplink", "value": 5000},
            {"name": "inbound>>>api>>>traffic>>>downlink", "value": 7000},
        ]})
        self.assertEqual(xraystats.parse(text), {"uplink": 0, "downlink": 0})


class QueryTests(unittest.TestCase):
    def setUp(self) -> None:
        xraystats.reset_cache()

    def _patch_run(self, **kwargs):
        exe = Path("xray.exe")
        return mock.patch.multiple(
            xraystats, _binary=mock.Mock(return_value=exe),
            _api_open=mock.Mock(return_value=True)), \
            mock.patch.object(xraystats.subprocess, "run", **kwargs)

    def test_query_reads_stdout(self) -> None:
        ctx, run = self._patch_run(return_value=_completed(stdout=REAL_JSON))
        with ctx, run:
            data = xraystats.query(10085)
        self.assertEqual(data, {"uplink": 1025, "downlink": 4050})

    def test_binary_missing_is_none(self) -> None:
        with mock.patch.object(xraystats, "_binary", return_value=None):
            self.assertIsNone(xraystats.query(10085))

    def test_closed_api_is_none_without_process(self) -> None:
        exe = Path("xray.exe")
        with mock.patch.object(xraystats, "_binary", return_value=exe), \
                mock.patch.object(xraystats, "_api_open", return_value=False), \
                mock.patch.object(xraystats.subprocess, "run") as run:
            self.assertIsNone(xraystats.query(10085))
        run.assert_not_called()

    def test_nonzero_exit_is_none(self) -> None:
        ctx, run = self._patch_run(return_value=_completed(returncode=1))
        with ctx, run:
            self.assertIsNone(xraystats.query(10085))

    def test_oserror_is_none(self) -> None:
        ctx, run = self._patch_run(side_effect=OSError("нет файла"))
        with ctx, run:
            self.assertIsNone(xraystats.query(10085))

    def test_timeout_is_none(self) -> None:
        ctx, run = self._patch_run(
            side_effect=subprocess.TimeoutExpired("xray", 1.5))
        with ctx, run:
            self.assertIsNone(xraystats.query(10085))

    def test_bad_port_is_none(self) -> None:
        self.assertIsNone(xraystats.query("не порт"))

    def test_cache_is_one_second(self) -> None:
        with mock.patch.object(xraystats, "_run",
                               return_value={"uplink": 1, "downlink": 2}) as run:
            first = xraystats.query(10085)
            second = xraystats.query(10085)
        self.assertEqual(first, {"uplink": 1, "downlink": 2})
        self.assertEqual(second, first)
        self.assertEqual(run.call_count, 1)

    def test_cache_returns_copy(self) -> None:
        with mock.patch.object(xraystats, "_run",
                               return_value={"uplink": 1, "downlink": 2}):
            first = xraystats.query(10085)
            first["uplink"] = 999
            second = xraystats.query(10085)
        self.assertEqual(second["uplink"], 1)


class PortTests(unittest.TestCase):
    def setUp(self) -> None:
        xraystats.reset_cache()

    def test_port_from_generated_config(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "xray-config.json"
            path.write_text(json.dumps({"inbounds": [
                {"tag": "in", "port": 10818},
                {"tag": "api", "port": 12001},
            ]}), encoding="utf-8")
            from bypass_tray import config

            with mock.patch.object(config, "config_dir", return_value=Path(tmp)):
                self.assertEqual(xraystats.stats_port(), 12001)

    def test_port_falls_back_to_default(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            from bypass_tray import config

            with mock.patch.object(config, "config_dir", return_value=Path(tmp)):
                self.assertEqual(xraystats.stats_port(),
                                 xraystats.DEFAULT_PORT)


if __name__ == "__main__":
    unittest.main()
