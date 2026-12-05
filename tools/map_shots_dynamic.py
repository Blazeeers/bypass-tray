"""Снимки схемы с включёнными профилями: блоки адресатов и линии к ним.

Запуск: .venv\\Scripts\\python.exe -u tools\\map_shots_dynamic.py
Своё окно WebPanel (тот же FakeApp, что в web_smoke), живой трей не трогает.
(a) профили выключены  -> tools\\out\\map-dyn-off.png
(b) steam (direct) и twitch (vpn) включены -> tools\\out\\map-dyn-on.png

Каталог профилей подменяется: реальный ``Api._profile_destinations`` сам
превращает включённые профили в блоки схемы, поэтому проверяется боевой путь.
"""

from __future__ import annotations

import json
import os
import sys
import threading
import time
from pathlib import Path

TOOLS = Path(__file__).resolve().parent
ROOT = TOOLS.parent
sys.path.insert(0, str(TOOLS))
sys.path.insert(0, str(ROOT / "src"))

import web_smoke as smoke  # noqa: E402  (патчит Api фейками)
from bypass_tray import api as api_module  # noqa: E402
from bypass_tray import custom_profiles, runtime, web_window  # noqa: E402

#: Состояние каталога: список включённых профилей. Смена — следующий опрос.
PROFILES: list[dict] = []

#: steam идёт напрямую, twitch — через VPN: нужны оба бейджа.
PROFILES_ON = [
    {"id": "steam", "title": "Steam", "path": "direct", "tun": False,
     "enabled": True},
    {"id": "twitch", "title": "Twitch", "path": "vpn", "tun": False,
     "enabled": True},
]

_real_profile_destinations = api_module.Api._profile_destinations


def _fake_list_all(cfg=None) -> list[dict]:
    return [dict(item) for item in PROFILES]


custom_profiles.list_all = _fake_list_all


def _fake_destinations(self, cfg, report, tun_state, status_state) -> list[dict]:
    """Обычные адресаты из смоука + блоки включённых профилей боевым кодом."""
    base = [dict(item) for item in smoke.DESTINATIONS]
    return base + _real_profile_destinations(self, cfg, tun_state)


api_module.Api._destinations = _fake_destinations

#: Что видно в DOM после сборки схемы: блоки профилей, их бейджи и линии.
STATE_JS = (
    "JSON.stringify((function(){"
    "var q=function(s){return document.querySelector(s);};"
    "var profs=[...document.querySelectorAll('.map-dest--profile')].map(function(c){"
    " var b=c.querySelector('.map-dest__badge'),t=c.querySelector('.map-dest__title');"
    " return {id:c.dataset.dest,owner:c.dataset.owner,"
    "  badge:b?b.textContent.trim():null,title:t?t.textContent.trim():null};});"
    "var links=[...document.querySelectorAll('#dash-lines path[data-link]')].map("
    " function(p){return {link:p.dataset.link,"
    "  drawn:(p.getAttribute('d')||'').length>0,cls:p.getAttribute('class')||''};});"
    "var flow=q('#dash-lines path.is-muted.map-line--flow');"
    "var fs=flow?getComputedStyle(flow):null;"
    "return {profiles:profs,"
    " profile_links:links.filter(function(l){return l.link.indexOf('profile:')===0;}),"
    " links_total:links.length,"
    " cards:document.querySelectorAll('.map-dest').length,"
    " notes:document.querySelectorAll('.map-dest--note').length,"
    " direct_flow:fs?{dash:fs.strokeDasharray,anim:fs.animationName,"
    "  offset:fs.strokeDashoffset}:null,"
    " card_h:+q('.map-card').getBoundingClientRect().height.toFixed(1),"
    " pageX:document.documentElement.scrollWidth-innerWidth,"
    " errors:window.__bypassErrors||[]};})())")


def state(window) -> dict:
    raw = smoke.safe_eval(window, STATE_JS)
    try:
        return json.loads(raw) if isinstance(raw, str) else {"raw": raw}
    except ValueError:
        return {"raw": raw}


def drive(panel, results: dict, done: threading.Event) -> None:
    window = None
    try:
        window = smoke.wait_window(panel, 20.0)
        if window is None:
            results["error"] = "окно не создалось за 20 с"
            return
        panel.open()
        time.sleep(1.0)
        if not smoke.wait_api(window, 20.0):
            results["error"] = "мост pywebview.api не появился"
            return
        window.resize(1040, 980)
        time.sleep(1.2)
        smoke.goto(window, "dashboard", settle=2.0)
        smoke.safe_eval(window,
                        "document.getElementById('dash-map')"
                        ".scrollIntoView({block:'start'})")
        time.sleep(0.8)

        # (a) Ни одного включённого профиля: блоков профилей быть не должно.
        PROFILES.clear()
        time.sleep(2.2)
        results["off"] = state(window)
        results["shot_off"] = smoke.grab_screenshot("map-dyn-off.png")

        # (b) Включили steam (direct) и twitch (vpn): два блока и две линии.
        PROFILES[:] = [dict(item) for item in PROFILES_ON]
        time.sleep(2.8)
        results["on"] = state(window)
        results["shot_on"] = smoke.grab_screenshot("map-dyn-on.png")
    finally:
        if window is not None:
            try:
                panel._destroying = True
                window.destroy()
                results["destroy"] = "ok"
            except Exception as exc:  # noqa: BLE001
                results["destroy"] = f"{type(exc).__name__}: {exc}"
        done.set()


def main() -> int:
    try:
        sys.stdout.reconfigure(encoding="utf-8")
    except (AttributeError, ValueError):
        pass
    runtime.enable_dpi_awareness()

    app = smoke.FakeApp()
    panel = web_window.WebPanel(app)
    results: dict = {}
    done = threading.Event()

    def bail() -> None:
        print("DYN TIMEOUT: окно не закрылось за 60 с", flush=True)
        os._exit(2)

    timer = threading.Timer(60.0, bail)
    timer.daemon = True
    timer.start()

    thread = threading.Thread(target=drive, args=(panel, results, done),
                              daemon=True, name="dyn-driver")
    thread.start()

    panel.run()
    timer.cancel()
    print("DYN RESULTS " + json.dumps(results, ensure_ascii=False, default=str),
          flush=True)

    off = results.get("off") or {}
    on = results.get("on") or {}
    off_profiles = off.get("profiles") or []
    on_profiles = {p.get("owner"): p for p in (on.get("profiles") or [])}
    badges = {p.get("badge") for p in (on.get("profiles") or [])}
    on_links = {l.get("link"): l.get("drawn") for l in (on.get("profile_links") or [])}
    direct_flow = on.get("direct_flow") or {}
    ok = (not results.get("error")
          and off.get("cards") == 5 and not off_profiles
          and len(on_profiles) == 2
          and {"Прямо", "VPN"} <= badges
          and on_links.get("profile:steam") is True
          and on_links.get("profile:twitch") is True
          and off.get("pageX") == 0 and on.get("pageX") == 0
          and (direct_flow.get("dash") or "none") != "none"
          and not off.get("errors") and not on.get("errors"))
    print(f"DYN CHECK off_cards={off.get('cards')} "
          f"off_profiles={len(off_profiles)} "
          f"on_profiles={sorted(on_profiles)} badges={sorted(badges)} "
          f"links={on_links} direct_dash={direct_flow.get('dash')} "
          f"direct_anim={direct_flow.get('anim')} ok={ok}", flush=True)
    sys.stdout.flush()
    os._exit(0 if ok else 3)


if __name__ == "__main__":
    raise SystemExit(main())
