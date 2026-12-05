"""Живой замер трафика: 5 сэмплов с интервалом 1 с (проверка traffic.py).

Запуск: ``.venv\\Scripts\\python.exe tools\\traffic_probe.py``

VPN берётся из StatsService Xray; zapret на Windows честно показывается как
«не измеряется» (счётчик процессов не видит сокеты).
"""

from __future__ import annotations

import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import traffic, xraystats  # noqa: E402


def _processes() -> str:
    """Список найденных Xray/zapret с PID — доказательство, что считаем живых."""
    found = []
    for proc in traffic.psutil.process_iter(["name", "pid"]):
        name = str((proc.info or {}).get("name") or "").lower()
        if name in traffic.VPN_NAMES or name in traffic.ZAPRET_NAMES:
            found.append(f"{name}#{proc.info.get('pid')}")
    return ", ".join(found) or "не найдены"


def _vpn(data: dict) -> str:
    if not data["vpn"]["available"]:
        return f"недоступно ({data['vpn']['reason']})"
    return (f"in {traffic.format_rate(data['vpn']['in'])}"
            f" / out {traffic.format_rate(data['vpn']['out'])}")


def _zapret(data: dict) -> str:
    if not data["zapret"]["measured"]:
        return f"не измеряется (доменов {data['zapret']['domains']})"
    return (f"in {traffic.format_rate(data['zapret']['in'])}"
            f" / out {traffic.format_rate(data['zapret']['out'])}")


def main() -> int:
    print("процессы:", _processes())
    print("порт API статистики:", xraystats.stats_port(),
          "| сырой ответ:", xraystats.query())
    rates = traffic.Rates()
    base = rates.update()
    print("базовый снимок: vpn", _vpn(base), "| zapret", _zapret(base))
    for index in range(1, 6):
        time.sleep(1.0)
        data = rates.update(force=True)
        print(
            f"#{index} vpn {_vpn(data)}"
            f" | zapret {_zapret(data)}"
            f" | direct≈ in {traffic.format_rate(data['direct']['in'])}"
            f" / out {traffic.format_rate(data['direct']['out'])}"
        )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
