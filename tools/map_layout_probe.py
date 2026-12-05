"""Замер компоновки схемы на Главной: ширина узлов, переносы, высота карточки.

Запуск: .venv\\Scripts\\python.exe tools\\map_layout_probe.py
Своё окно WebPanel (тот же FakeApp, что в web_smoke), живой трей не трогает.
Снимки: tools\\out\\map-layout-dark.png и map-layout-light.png (клиент 1040x720).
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
from bypass_tray import runtime, web_window  # noqa: E402

MEASURE = (
    "JSON.stringify((function(){"
    "var q=function(s){return document.querySelector(s);};"
    "var cs=function(e,p){return e?getComputedStyle(e).getPropertyValue(p):null;};"
    "var card=q('.map-card'),br=q('.map-branches'),node=q('.map-branches .map-node');"
    "var met=q('.map-node__metrics'),det=q('.map-dest__detail');"
    "var bl=q('.map-dest[data-dest=blocked]'),blt=bl?bl.querySelector('.map-dest__title'):null;"
    "var view=document.getElementById('view');"
    "var cb=card.getBoundingClientRect(),bb=br.getBoundingClientRect();"
    "var nb=node.getBoundingClientRect();"
    "return {"
    " viewport:[innerWidth,innerHeight],"
    " card:{w:+cb.width.toFixed(1),h:+cb.height.toFixed(1),"
    "  x:+cb.left.toFixed(1),right:+cb.right.toFixed(1)},"
    " branches:{w:+bb.width.toFixed(1),cols:cs(br,'grid-template-columns'),"
    "  display:cs(br,'display'),"
    "  colGap:cs(br,'column-gap'),rowGap:cs(br,'row-gap')},"
    " node:{w:+nb.width.toFixed(1),min:cs(node,'min-width'),"
    "  ws:cs(node,'white-space'),wb:cs(node,'word-break')},"
    " blocked:bl?{card:[bl.clientWidth,bl.scrollWidth],"
    "  title:blt?[blt.clientWidth,blt.scrollWidth]:null,"
    "  clamp:blt?cs(blt,'-webkit-line-clamp'):null,"
    "  ws:blt?cs(blt,'white-space'):null,"
    "  h:+bl.getBoundingClientRect().height.toFixed(1)}:null,"
    " metrics:met?{ws:cs(met,'white-space'),fs:cs(met,'font-size'),"
    "  lh:cs(met,'line-height'),rows:met.children.length,"
    "  top:+met.getBoundingClientRect().top.toFixed(1)}:null,"
    " dest:det?{clamp:cs(det,'-webkit-line-clamp'),ow:cs(det,'overflow-wrap'),"
    "  ws:cs(det,'white-space'),cards:document.querySelectorAll('.map-dest').length,"
    "  details:document.querySelectorAll('.map-dest__detail').length}:null,"
    " overflow:{viewX:view.scrollWidth-view.clientWidth,"
    "  cardX:card.scrollWidth-card.clientWidth,"
    "  pageX:document.documentElement.scrollWidth-innerWidth},"
    " heights:{map:+q('#dash-map').getBoundingClientRect().height.toFixed(1),"
    "  head:+q('.card__head').getBoundingClientRect().height.toFixed(1),"
    "  status:+q('.map-status').getBoundingClientRect().height.toFixed(1),"
    "  gridGap:cs(q('.map-grid'),'row-gap'),"
    "  wan:+q('#dash-node-wan').getBoundingClientRect().height.toFixed(1),"
    "  tun:+q('#dash-node-tun').getBoundingClientRect().height.toFixed(1),"
    "  direct:+q('#dash-node-direct').getBoundingClientRect().height.toFixed(1),"
    "  zapret:+q('#dash-node-zapret').getBoundingClientRect().height.toFixed(1),"
    "  vpn:+q('#dash-node-vpn').getBoundingClientRect().height.toFixed(1),"
    "  tgws:+q('#dash-node-tgws').getBoundingClientRect().height.toFixed(1),"
    "  dests:+q('.map-dests').getBoundingClientRect().height.toFixed(1)},"
    " tunBox:[+document.getElementById('dash-node-tun').getBoundingClientRect().left.toFixed(1),"
    "  +document.getElementById('dash-node-tun').getBoundingClientRect().right.toFixed(1),"
    "  +document.getElementById('dash-chip-direct').getBoundingClientRect().left.toFixed(1)],"
    " zapret:q('#dash-body-zapret').textContent.replace(/\\s+/g,' ').trim(),"
    " vpn:q('#dash-body-vpn').textContent.replace(/\\s+/g,' ').trim(),"
    " tun:q('#dash-body-tun').textContent.trim(),"
    " dests:[...document.querySelectorAll('.map-dest')].map(function(c){"
    "  var t=c.querySelector('.map-dest__title');"
    "  return {d:c.dataset.dest,t:t?t.textContent.trim():null,"
    "   tw:t?t.scrollWidth:-1,cw:t?t.clientWidth:-1,"
    "   detail:!!c.querySelector('.map-dest__detail')};})"
    "};})())")


def measure(window) -> dict:
    raw = smoke.safe_eval(window, MEASURE)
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
        window.resize(1040, 720)
        time.sleep(1.2)
        smoke.goto(window, "dashboard", settle=2.0)
        time.sleep(1.0)
        results["dark"] = measure(window)
        results["shot_dark"] = smoke.grab_screenshot("map-layout-dark.png")
        smoke.safe_eval(window, "window.__bypassSetTheme('light')")
        time.sleep(0.8)
        results["light"] = measure(window)
        results["shot_light"] = smoke.grab_screenshot("map-layout-light.png")
        window.resize(900, 700)
        time.sleep(1.2)
        results["narrow"] = measure(window)
        results["shot_narrow"] = smoke.grab_screenshot("map-narrow-900.png")
        window.resize(1040, 720)
        time.sleep(0.6)
        smoke.safe_eval(window, "window.__bypassSetTheme('dark')")
        results["errors"] = smoke.safe_eval(
            window, "JSON.stringify(window.__bypassErrors || [])")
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
        print("PROBE TIMEOUT", flush=True)
        os._exit(2)

    timer = threading.Timer(60.0, bail)
    timer.daemon = True
    timer.start()

    thread = threading.Thread(target=drive, args=(panel, results, done),
                              daemon=True, name="probe-driver")
    thread.start()

    panel.run()
    timer.cancel()
    print("PROBE RESULTS " + json.dumps(results, ensure_ascii=False, default=str),
          flush=True)
    dark = results.get("dark") or {}
    node = (dark.get("node") or {}).get("w") or 0
    height = (dark.get("card") or {}).get("h") or 0
    blocked = dark.get("blocked") or {}
    bcard = blocked.get("card") or [0, 1]
    btitle = blocked.get("title") or [0, 1]
    narrow = results.get("narrow") or {}
    narrow_display = (narrow.get("branches") or {}).get("display")
    narrow_x = (narrow.get("overflow") or {}).get("pageX", -1)
    errors = results.get("errors") or "[]"
    ok = (not results.get("error") and node >= 190 and height <= 710
          and bcard[1] <= bcard[0] and narrow_display == "flex" and narrow_x == 0
          and errors in ("[]", []))
    print(f"PROBE CHECK node={node} card_h={height} "
          f"blocked_cw={bcard[0]} blocked_sw={bcard[1]} "
          f"blocked_title_cw={btitle[0]} blocked_title_sw={btitle[1]} "
          f"narrow_display={narrow_display} narrow_pageX={narrow_x} "
          f"errors={errors} ok={ok}", flush=True)
    sys.stdout.flush()
    os._exit(0 if ok else 3)


if __name__ == "__main__":
    raise SystemExit(main())
