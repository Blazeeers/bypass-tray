"""Счётчик трафика: VPN из Xray, zapret «не измеряется», direct-оценка, EMA."""

from __future__ import annotations

import sys
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import traffic  # noqa: E402

KB = 1024
MB = 1024 ** 2


class _Clock:
    """Ручные монотонные часы: интервал между опросами задаёт тест."""

    def __init__(self, value: float = 100.0) -> None:
        self.value = value

    def __call__(self) -> float:
        return self.value

    def advance(self, seconds: float) -> None:
        self.value += seconds


def _vpn(uplink: int = 0, downlink: int = 0) -> dict:
    return {"uplink": uplink, "downlink": downlink}


def _snapshot(vpn=None, zapret_in: int = 0, zapret_out: int = 0,
              net_in: int = 0, net_out: int = 0) -> dict:
    return {
        "vpn": vpn,
        "zapret": {"in": zapret_in, "out": zapret_out},
        "zapret_alive": False,
        "net": {"in": net_in, "out": net_out},
    }


class _Sampler:
    """Отдаёт заготовки по очереди; последняя повторяется."""

    def __init__(self, *snapshots: dict) -> None:
        self._queue = list(snapshots)
        self.calls = 0

    def __call__(self) -> dict:
        self.calls += 1
        if len(self._queue) > 1:
            return self._queue.pop(0)
        return self._queue[0]


def _rates(sampler, clock, domains=0):
    return traffic.Rates(sampler=sampler, clock=clock,
                         domain_counter=lambda: domains)


class FirstSampleTests(unittest.TestCase):
    def test_first_update_is_zero(self) -> None:
        clock = _Clock()
        rates = _rates(_Sampler(_snapshot(vpn=_vpn(10 ** 9, 10 ** 9))), clock)
        data = rates.update()
        self.assertEqual(data["vpn"]["in"], 0)
        self.assertEqual(data["vpn"]["out"], 0)
        self.assertEqual(data["direct"]["in"], 0)
        self.assertEqual(data["direct"]["out"], 0)
        self.assertIs(data["vpn"]["available"], True)
        self.assertGreater(data["sampled_at"], 1_000_000_000.0)

    def test_first_update_without_stats_is_unavailable(self) -> None:
        clock = _Clock()
        rates = _rates(_Sampler(_snapshot(vpn=None)), clock)
        data = rates.update()
        self.assertIs(data["vpn"]["available"], False)
        self.assertEqual(data["vpn_reason"], "StatsService недоступен")
        self.assertIn("StatsService", data["vpn"]["reason"])


class GrowthTests(unittest.TestCase):
    def test_rate_from_xray_counters(self) -> None:
        clock = _Clock()
        sampler = _Sampler(
            _snapshot(vpn=_vpn(1_000, 2_000),
                      net_in=2_500, net_out=1_500),
            _snapshot(vpn=_vpn(1_000 + 200 * KB, 2_000 + 400 * KB),
                      net_in=2_500 + 500 * KB, net_out=1_500 + 250 * KB),
        )
        rates = _rates(sampler, clock)
        rates.update()
        clock.advance(1.0)
        data = rates.update()
        # downlink Xray = «в» для локального клиента, uplink = «из».
        self.assertAlmostEqual(data["vpn"]["in"], 0.4 * 400 * KB, places=2)
        self.assertAlmostEqual(data["vpn"]["out"], 0.4 * 200 * KB, places=2)
        # direct = (сеть - VPN) с тем же сглаживанием.
        self.assertAlmostEqual(data["direct"]["in"], 0.4 * 100 * KB, places=2)
        self.assertAlmostEqual(data["direct"]["out"], 0.4 * 50 * KB, places=2)

    def test_negative_delta_after_restart_is_zero(self) -> None:
        clock = _Clock()
        sampler = _Sampler(
            _snapshot(vpn=_vpn(10 ** 6, 10 ** 6), net_in=10 ** 6,
                      net_out=10 ** 6),
            _snapshot(vpn=_vpn(10, 10), net_in=10, net_out=10),
        )
        rates = _rates(sampler, clock)
        rates.update()
        clock.advance(1.0)
        data = rates.update()
        self.assertEqual(data["vpn"]["in"], 0)
        self.assertEqual(data["vpn"]["out"], 0)
        self.assertEqual(data["direct"]["in"], 0)
        self.assertEqual(data["direct"]["out"], 0)

    def test_zero_interval_is_zero_not_crash(self) -> None:
        clock = _Clock()
        sampler = _Sampler(_snapshot(vpn=_vpn()),
                           _snapshot(vpn=_vpn(0, 10 ** 6)))
        rates = _rates(sampler, clock)
        rates.update()
        data = rates.update(force=True)  # интервал 0 → делить нельзя
        self.assertEqual(data["vpn"]["in"], 0)
        self.assertEqual(data["vpn"]["out"], 0)


class AvailabilityTests(unittest.TestCase):
    def test_absent_stats_marks_vpn_unavailable(self) -> None:
        clock = _Clock()
        sampler = _Sampler(
            _snapshot(vpn=None, net_in=1000),
            _snapshot(vpn=None, net_in=1000 + 200 * KB),
        )
        rates = _rates(sampler, clock)
        rates.update()
        clock.advance(1.0)
        data = rates.update()
        self.assertIs(data["vpn"]["available"], False)
        self.assertIs(data["vpn_available"], False)
        self.assertIn("StatsService", data["vpn_reason"])
        # Без VPN вся скорость сети уходит в прямой канал.
        self.assertGreater(data["direct"]["in"], 0)

    def test_stats_return_after_gap(self) -> None:
        clock = _Clock()
        sampler = _Sampler(
            _snapshot(vpn=None),
            _snapshot(vpn=_vpn(100, 1000)),
        )
        rates = _rates(sampler, clock)
        rates.update()
        clock.advance(1.0)
        data = rates.update()
        self.assertIs(data["vpn"]["available"], True)
        self.assertEqual(data["vpn_reason"], "")


class EmaTests(unittest.TestCase):
    def test_ema_converges(self) -> None:
        clock = _Clock()
        step = {"tick": 0}

        def sampler() -> dict:
            step["tick"] += 1
            return _snapshot(vpn=_vpn(step["tick"] * 1000,
                                      step["tick"] * 1000))

        rates = _rates(sampler, clock)
        rates.update()
        before = 0.0
        for _ in range(30):
            clock.advance(1.0)
            data = rates.update(force=True)
            value = data["vpn"]["in"]
            self.assertGreaterEqual(value, before)
            before = value
        self.assertAlmostEqual(before, 1000.0, delta=1.0)


class ZapretTests(unittest.TestCase):
    def test_zero_rate_is_not_measured(self) -> None:
        clock = _Clock()
        rates = _rates(_Sampler(_snapshot(vpn=_vpn()),
                                _snapshot(vpn=_vpn())), clock)
        rates.update()
        clock.advance(1.0)
        data = rates.update()
        self.assertIs(data["zapret"]["measured"], False)
        self.assertIsNone(data["zapret"]["in"])
        self.assertIsNone(data["zapret"]["out"])

    def test_growth_marks_measured(self) -> None:
        clock = _Clock()
        rates = _rates(_Sampler(_snapshot(vpn=_vpn()),
                                _snapshot(vpn=_vpn(), zapret_in=10 * KB)),
                       clock)
        rates.update()
        clock.advance(1.0)
        data = rates.update()
        self.assertIs(data["zapret"]["measured"], True)
        self.assertAlmostEqual(data["zapret"]["in"], 0.4 * 10 * KB, places=2)

    def test_domains_reported(self) -> None:
        clock = _Clock()
        rates = _rates(_Sampler(_snapshot(vpn=_vpn())), clock, domains=7)
        data = rates.update()
        self.assertEqual(data["zapret"]["domains"], 7)


class SampleTests(unittest.TestCase):
    def test_sample_vpn_none_when_stats_unavailable(self) -> None:
        with mock.patch.object(traffic.xraystats, "query",
                               return_value=None), \
                mock.patch.object(traffic.psutil, "process_iter",
                                  return_value=[]), \
                mock.patch.object(traffic.psutil, "net_io_counters",
                                  return_value={}):
            data = traffic.sample()
        self.assertIsNone(data["vpn"])
        self.assertEqual(data["zapret"], {"in": 0, "out": 0})
        self.assertIs(data["zapret_alive"], False)

    def test_sample_passes_vpn_counters(self) -> None:
        with mock.patch.object(traffic.xraystats, "query",
                               return_value={"uplink": 5, "downlink": 7}), \
                mock.patch.object(traffic.psutil, "process_iter",
                                  return_value=[]), \
                mock.patch.object(traffic.psutil, "net_io_counters",
                                  return_value={}):
            data = traffic.sample()
        self.assertEqual(data["vpn"], {"uplink": 5, "downlink": 7})

    def test_sample_never_raises_on_denied(self) -> None:
        denied = traffic.psutil.AccessDenied(pid=1)

        class _Proc:
            info = {"name": "winws.exe"}

            def io_counters(self):
                raise denied

        with mock.patch.object(traffic.xraystats, "query",
                               return_value=None), \
                mock.patch.object(traffic.psutil, "process_iter",
                                  return_value=[_Proc()]), \
                mock.patch.object(traffic.psutil, "net_io_counters",
                                  return_value={}):
            data = traffic.sample()
        self.assertEqual(data["zapret"], {"in": 0, "out": 0})
        self.assertIs(data["zapret_alive"], True)

    def test_loopback_excluded(self) -> None:
        class _Counters:
            def __init__(self, recv: int, sent: int) -> None:
                self.bytes_recv = recv
                self.bytes_sent = sent

        per_nic = {
            "Ethernet": _Counters(1000, 500),
            "Loopback Pseudo-Interface 1": _Counters(9999, 9999),
            "lo": _Counters(9999, 9999),
        }
        with mock.patch.object(traffic.xraystats, "query",
                               return_value=None), \
                mock.patch.object(traffic.psutil, "process_iter",
                                  return_value=[]), \
                mock.patch.object(traffic.psutil, "net_io_counters",
                                  return_value=per_nic):
            data = traffic.sample()
        self.assertEqual(data["net"], {"in": 1000, "out": 500})


class DomainsTests(unittest.TestCase):
    def test_route_domain_count_reads_routes(self) -> None:
        from bypass_tray import routes

        traffic._domains_cache = None
        self.addCleanup(setattr, traffic, "_domains_cache", None)
        with mock.patch.object(routes, "load_overrides",
                               return_value={"a.com": {}, "b.com": {}}):
            self.assertEqual(traffic._route_domain_count(), 2)

    def test_route_domain_count_survives_error(self) -> None:
        from bypass_tray import routes

        traffic._domains_cache = None
        self.addCleanup(setattr, traffic, "_domains_cache", None)
        with mock.patch.object(routes, "load_overrides",
                               side_effect=OSError("нет файла")):
            self.assertEqual(traffic._route_domain_count(), 0)


class DirectEstimateTests(unittest.TestCase):
    def test_direct_never_negative(self) -> None:
        clock = _Clock()
        sampler = _Sampler(
            _snapshot(vpn=_vpn()),
            _snapshot(vpn=_vpn(downlink=10 * KB), net_in=2 * KB),
        )
        rates = _rates(sampler, clock)
        rates.update()
        clock.advance(1.0)
        data = rates.update()
        self.assertIs(data["direct"]["estimate"], True)
        self.assertGreaterEqual(data["direct"]["in"], 0)
        self.assertGreaterEqual(data["direct"]["out"], 0)
        self.assertEqual(data["direct"]["in"], 0)


class CacheTests(unittest.TestCase):
    def test_cache_window_returns_last(self) -> None:
        clock = _Clock()
        sampler = _Sampler(_snapshot(vpn=_vpn()), _snapshot(vpn=_vpn(1000)))
        rates = _rates(sampler, clock)
        first = rates.update()
        clock.advance(0.2)
        second = rates.update()
        self.assertEqual(sampler.calls, 1)
        self.assertEqual(second["sampled_at"], first["sampled_at"])
        # sampled_at — стенное время (time.time), а не инжектированный
        # монотонный clock: два вызова подряд на Windows часто попадают в
        # один тик таймера (~15 мс) и возвращают равные значения. Разницу
        # обеспечивает подмена стенных часов, а не advance монотонных.
        with mock.patch.object(traffic.time, "time",
                               return_value=first["sampled_at"] + 1.0):
            third = rates.update(force=True)
        self.assertEqual(sampler.calls, 2)
        self.assertGreater(third["sampled_at"], first["sampled_at"])


class FormatTests(unittest.TestCase):
    def test_format_rate(self) -> None:
        cases = (
            (0, "0 B/s"),
            (512, "512 B/s"),
            (19.8 * KB, "19.8 KB/s"),
            (2.1 * MB, "2.1 MB/s"),
            (1.5 * 1024 ** 3, "1.5 GB/s"),
            (-1000, "0 B/s"),
            (None, "0 B/s"),
        )
        for value, expected in cases:
            with self.subTest(value=value):
                self.assertEqual(traffic.format_rate(value), expected)


if __name__ == "__main__":
    unittest.main()
