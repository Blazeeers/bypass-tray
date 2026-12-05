"""Счётчик трафика по путям: VPN (Xray), zapret (winws), прямой.

VPN считается **по статистике самого Xray** (``xraystats``, StatsService):
на Windows ``psutil.Process.io_counters()`` не учитывает байты сокетов —
замерено 04.12.2026, при 30 МБ через прокси счётчик процесса Xray не рос.
Если StatsService недоступен, скорость VPN честно помечается
``available: False`` с причиной, а не выдаётся за ноль.

zapret по-прежнему читается из I/O процесса (``psutil``). Там, где счётчик
не растёт (на Windows это норма), скорость отдаётся как ``None`` —
«не измеряется», а не ложные «0 B/s».

``direct`` — оценка: из скорости всех интерфейсов вычитается VPN, остаток
относится к прямым соединениям (``estimate: True``). Запросы через loopback
в счётчик интерфейсов не попадают, поэтому оценка смещена вниз.
"""

from __future__ import annotations

import time

try:
    import psutil
except ImportError:  # pragma: no cover - psutil есть в зависимостях
    psutil = None

from . import xraystats

#: Имена процессов (в нижнем регистре): ядро Xray и служба zapret.
VPN_NAMES = frozenset({"xray", "xray.exe"})
ZAPRET_NAMES = frozenset({"winws", "winws.exe", "winws2", "winws2.exe"})

#: Имена интерфейсов, чей трафик не считаем: петля не выходит в сеть.
LOOPBACK_NAMES = frozenset({"lo", "lo0", "loopback pseudo-interface 1"})

#: Сглаживание EMA: вес нового замера.
EMA_ALPHA = 0.4

#: Минимальный интервал между опросами: чаще снимок отдаёт последнее.
MIN_INTERVAL = 0.5

#: Как часто пересчитывать число доменов в маршрутах (файл routes).
DOMAINS_TTL = 30.0

_domains_cache: tuple[float, int] | None = None


def _empty_pair() -> dict:
    return {"in": 0, "out": 0}


def _process_bytes(names) -> dict:
    """Суммарный I/O всех процессов с этими именами; нет psutil — нули."""
    total = _empty_pair()
    if psutil is None:
        return total
    denied = (psutil.NoSuchProcess, psutil.AccessDenied)
    try:
        processes = psutil.process_iter(["name"])
    except Exception:  # noqa: BLE001 - перечисление не должно ронять снимок
        return total
    for proc in processes:
        name = str((proc.info or {}).get("name") or "").lower()
        if name not in names:
            continue
        try:
            counters = proc.io_counters()
        except denied:
            continue
        except Exception:  # noqa: BLE001 - чужой процесс без счётчиков
            continue
        total["in"] += int(getattr(counters, "read_bytes", 0) or 0)
        total["out"] += int(getattr(counters, "write_bytes", 0) or 0)
    return total


def _process_alive(names) -> bool:
    """Есть ли живой процесс с таким именем (для «не измеряется»)."""
    if psutil is None:
        return False
    try:
        processes = psutil.process_iter(["name"])
    except Exception:  # noqa: BLE001
        return False
    for proc in processes:
        name = str((proc.info or {}).get("name") or "").lower()
        if name in names:
            return True
    return False


def _is_loopback(name: str) -> bool:
    low = str(name or "").strip().lower()
    return low in LOOPBACK_NAMES or "loopback" in low


def _net_bytes() -> dict:
    """Сумма по сетевым интерфейсам без петли; ошибка чтения — нули."""
    total = _empty_pair()
    if psutil is None:
        return total
    try:
        per_nic = psutil.net_io_counters(pernic=True) or {}
    except Exception:  # noqa: BLE001
        return total
    for name, counters in per_nic.items():
        if _is_loopback(name):
            continue
        total["in"] += int(getattr(counters, "bytes_recv", 0) or 0)
        total["out"] += int(getattr(counters, "bytes_sent", 0) or 0)
    return total


def _route_domain_count() -> int:
    """Сколько доменов в маршрутах аудита (``routes.load_overrides``).

    Именно эти домены защищает маршрутизация; число пересчитывается раз в
    ``DOMAINS_TTL`` и не роняет снимок, если файл недоступен.
    """
    global _domains_cache
    now = time.monotonic()
    if _domains_cache is not None and now - _domains_cache[0] < DOMAINS_TTL:
        return _domains_cache[1]
    value = 0
    try:
        from . import routes

        data = routes.load_overrides()
        if isinstance(data, dict):
            value = len(data)
    except Exception:  # noqa: BLE001 - нет маршрутов — ноль
        value = 0
    _domains_cache = (now, value)
    return value


def sample(stats_port: int | None = None) -> dict:
    """Сырой снимок: счётчики Xray (StatsService), zapret и все интерфейсы.

    ``vpn`` — накопительные байты из Xray или ``None``, если статистика
    недоступна. ``zapret_alive`` нужен, чтобы отличить «0 B/s» от «счётчик
    не работает». Исключения не выходят.
    """
    vpn = None
    try:
        vpn = xraystats.query(stats_port)
    except Exception:  # noqa: BLE001 - статистика не должна ронять снимок
        vpn = None
    return {
        "vpn": vpn,
        "zapret": _process_bytes(ZAPRET_NAMES),
        "zapret_alive": _process_alive(ZAPRET_NAMES),
        "net": _net_bytes(),
    }


def _rate(current: int, previous: int, interval: float) -> float:
    """Байты/с между снимками; отрицательная дельта (рестарт) — ноль."""
    if interval <= 0:
        return 0.0
    delta = float(current) - float(previous)
    if delta <= 0:
        return 0.0
    return delta / interval


def _smooth(old: dict, new_in: float, new_out: float) -> dict:
    keep = 1.0 - EMA_ALPHA
    return {
        "in": round(EMA_ALPHA * new_in + keep * float(old["in"]), 2),
        "out": round(EMA_ALPHA * new_out + keep * float(old["out"]), 2),
    }


def _zero_values() -> dict:
    return {"vpn": _empty_pair(), "direct": _empty_pair()}


class Rates:
    """Скорости по путям из последовательных снимков ``sample()``.

    ``update()`` считает дельту счётчиков за интервал между вызовами,
    сглаживает её EMA (``EMA_ALPHA``). VPN берётся из накопительных
    ``uplink/downlink`` Xray (downlink = «в», uplink = «из»); недоступная
    статистика даёт ``available: False`` и причину в снимке.

    zapret измеряется через I/O процесса, но на Windows сокеты туда не
    попадают: пока счётчик ни разу не вырос, ``measured`` ложно, а скорости
    отдаются как ``None`` — «не измеряется», а не «0 B/s».

    ``direct`` — оценка (сеть минус VPN), наружу идёт с ``estimate: True``.
    """

    def __init__(self, sampler=None, clock=time.monotonic,
                 domain_counter=None) -> None:
        self._sampler = sampler or sample
        self._clock = clock
        self._domain_counter = domain_counter or _route_domain_count
        self._previous: dict | None = None
        self._previous_at: float | None = None
        self._last_poll: float | None = None
        self._sampled_at = 0.0
        self._values = _zero_values()
        self._zapret = _empty_pair()
        self._zapret_measured = False
        self._vpn_available = False
        self._vpn_reason = "нет данных StatsService"
        self._domains = 0

    @property
    def values(self) -> dict:
        """Последние скорости (копия, не ссылка на внутреннее состояние)."""
        return self.snapshot()

    def snapshot(self) -> dict:
        vpn = dict(self._values["vpn"])
        vpn["available"] = bool(self._vpn_available)
        vpn["reason"] = "" if self._vpn_available else self._vpn_reason
        measured = bool(self._zapret_measured)
        zapret = {
            "in": self._zapret["in"] if measured else None,
            "out": self._zapret["out"] if measured else None,
            "domains": int(self._domains),
            "measured": measured,
        }
        direct = dict(self._values["direct"])
        direct["estimate"] = True
        return {
            "vpn": vpn,
            "zapret": zapret,
            "direct": direct,
            "vpn_available": bool(self._vpn_available),
            "vpn_reason": "" if self._vpn_available else self._vpn_reason,
            "direct_is_estimate": True,
            "sampled_at": self._sampled_at,
        }

    def _update_vpn(self, vpn: dict | None, previous: dict | None,
                    interval: float) -> tuple[float, float]:
        """Скорости VPN и флаг доступности; нет данных — нули и причина."""
        if vpn is None:
            self._vpn_available = False
            self._vpn_reason = "StatsService недоступен"
            return 0.0, 0.0
        self._vpn_available = True
        self._vpn_reason = ""
        if previous is None:
            # Данные есть, но дельту считать ещё не от чего.
            return 0.0, 0.0
        downlink = _rate(vpn.get("downlink") or 0,
                         previous.get("downlink") or 0, interval)
        uplink = _rate(vpn.get("uplink") or 0,
                       previous.get("uplink") or 0, interval)
        return downlink, uplink

    def update(self, force: bool = False) -> dict:
        """Опрос не чаще ``MIN_INTERVAL`` (``force`` — мимо кэша).

        Первый вызов всегда даёт нули: дельту считать не от чего. Нулевой
        или отрицательный интервал — тоже нули, а не деление на ноль.
        """
        now = float(self._clock())
        if (not force and self._last_poll is not None
                and now - self._last_poll < MIN_INTERVAL):
            return self.snapshot()
        current = self._sampler()
        previous = self._previous
        interval = (0.0 if previous is None or self._previous_at is None
                    else now - self._previous_at)
        self._previous = current
        self._previous_at = now
        self._last_poll = now
        self._sampled_at = time.time()
        self._domains = self._domain_counter()
        vpn_in, vpn_out = self._update_vpn(
            current.get("vpn"), previous.get("vpn") if previous else None,
            interval)
        if previous is None:
            self._values = _zero_values()
            return self.snapshot()
        zapret_in = _rate(current["zapret"]["in"],
                          previous["zapret"]["in"], interval)
        zapret_out = _rate(current["zapret"]["out"],
                           previous["zapret"]["out"], interval)
        # Счётчик процесса на Windows сокеты не видит: пока он ни разу не
        # вырос — это «не измеряется», а не честный ноль.
        if zapret_in > 0 or zapret_out > 0:
            self._zapret_measured = True
        self._zapret = _smooth(self._zapret, zapret_in, zapret_out)
        net_in = _rate(current["net"]["in"], previous["net"]["in"], interval)
        net_out = _rate(current["net"]["out"], previous["net"]["out"], interval)
        # Остаток сети после прокси; отрицательное значение — шум округления.
        direct_in = max(0.0, net_in - vpn_in)
        direct_out = max(0.0, net_out - vpn_out)
        self._values = {
            "vpn": _smooth(self._values["vpn"], vpn_in, vpn_out),
            "direct": _smooth(self._values["direct"], direct_in, direct_out),
        }
        return self.snapshot()


def format_rate(value) -> str:
    """Скорость по-человечески: ``19.8 KB/s``, KB = 1024, один знак."""
    try:
        number = float(value)
    except (TypeError, ValueError):
        return "0 B/s"
    if not number > 0:  # заодно ловит NaN
        number = 0.0
    for limit, suffix in ((1024 ** 3, "GB/s"), (1024 ** 2, "MB/s"),
                          (1024, "KB/s")):
        if number >= limit:
            return f"{number / limit:.1f} {suffix}"
    return f"{int(number)} B/s"
