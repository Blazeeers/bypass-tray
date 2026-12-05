"""Живой разбор вёрстки панели: реальные размеры и правила CSS.

Поднимает ``WebPanel`` из исходников в своём процессе (как web_smoke), ждёт
мост, ресайзит окно через ``SetWindowPos`` и на заданных ширинах снимает:
высоту доминирующей кнопки (rect и computed), высоты плиток, прокрутку
контейнера, а также правила из ``document.styleSheets``, объявляющие
``height``/``min-height`` для этой кнопки. Плюс скриншот окна.

Запуск: .venv\\Scripts\\python.exe tools\\ui_probe.py
        .venv\\Scripts\\python.exe tools\\ui_probe.py --widths 900,1040
        .venv\\Scripts\\python.exe tools\\ui_probe.py --shot tools\\out\\ui.png
        .venv\\Scripts\\python.exe tools\\ui_probe.py --no-strategy
"""

from __future__ import annotations

import argparse
import ctypes
import json
import os
import sys
import threading
import time
from pathlib import Path

TOOLS = Path(__file__).resolve().parent
ROOT = TOOLS.parent
sys.path.insert(0, str(ROOT / "src"))
sys.path.insert(0, str(TOOLS))

from bypass_tray import runtime, web_window  # noqa: E402
import web_smoke  # noqa: E402

TOTAL_TIMEOUT = 90.0

#: Правила, которые наследуются/перебиваются — собираем все объявления
#: height/min-height у подходящих селекторов, а не только победителя.
RULES_JS = r"""
(function (selector) {
  var el = document.querySelector(selector);
  if (!el) return "нет элемента";
  var out = [];
  for (var s = 0; s < document.styleSheets.length; s++) {
    var sheet = document.styleSheets[s];
    var href = sheet.href ? sheet.href.split('/').pop() : 'inline';
    var rules;
    try { rules = sheet.cssRules; } catch (e) { continue; }
    if (!rules) continue;
    for (var r = 0; r < rules.length; r++) {
      var rule = rules[r];
      if (!rule.selectorText || !rule.style) continue;
      if (!el.matches(rule.selectorText)) continue;
      var decl = [];
      ['height', 'min-height', 'max-height', 'padding', 'box-sizing',
       'line-height', 'display', 'border', 'border-color', 'background'
      ].forEach(function (prop) {
        var value = rule.style.getPropertyValue(prop);
        if (value) decl.push(prop + ': ' + value);
      });
      if (decl.length) {
        out.push({sheet: href, selector: rule.selectorText,
                  style: decl.join('; '),
                  matches: el.matches(rule.selectorText)});
      }
    }
  }
  return JSON.stringify(out);
})(%s)
"""

MEASURE_JS = r"""
JSON.stringify((function () {
  var toggle = document.getElementById('dash-toggle');
  var view = document.getElementById('view');
  var tiles = [...document.querySelectorAll('.tile')];
  var details = [...document.querySelectorAll('.tile__detail')];
  var styles = toggle ? getComputedStyle(toggle) : null;
  return {
    innerWidth: window.innerWidth,
    innerHeight: window.innerHeight,
    toggle: toggle ? {
      text: toggle.textContent,
      cls: toggle.className,
      rect_h: toggle.getBoundingClientRect().height,
      computed_height: styles.height,
      computed_min_height: styles.minHeight,
      computed_padding: styles.padding,
      computed_box_sizing: styles.boxSizing,
      computed_bg: styles.backgroundColor,
      computed_border: styles.borderTopWidth
    } : null,
    view: view ? {
      client_h: view.clientHeight,
      scroll_h: view.scrollHeight,
      overflow: getComputedStyle(view).overflowY
    } : null,
    tiles: tiles.map(function (t) {
      return {key: t.dataset.service,
              h: Math.round(t.getBoundingClientRect().height),
              min_h: getComputedStyle(t).minHeight};
    }),
    tile_detail: details.map(function (d) {
      var cs = getComputedStyle(d);
      return {clamp: cs.webkitLineClamp,
              clamp_prop: cs.getPropertyValue('-webkit-line-clamp'),
              display: cs.display,
              h: Math.round(d.getBoundingClientRect().height)};
    }),
    zapret_badge: (function () {
      var tile = document.querySelector('.tile[data-service="zapret"]');
      if (!tile) return null;
      var badge = tile.querySelector('.badge');
      return {badge_cls: badge ? badge.className : null,
              badge_text: badge ? badge.textContent : null,
              detail: (tile.querySelector('.tile__detail') || {}).textContent};
    })()
  };
})());
"""


def _rect(hwnd):
    from ctypes import wintypes

    user32 = ctypes.windll.user32
    user32.GetWindowRect.argtypes = [wintypes.HWND,
                                     ctypes.POINTER(wintypes.RECT)]
    rect = wintypes.RECT()
    if not user32.GetWindowRect(hwnd, ctypes.byref(rect)):
        return None
    return rect.left, rect.top, rect.right, rect.bottom


def resize_inner(window, hwnd, width: int, height: int, timeout: float = 4.0):
    """Подогнать внешний размер окна так, чтобы innerWidth/Height совпали."""
    user32 = ctypes.windll.user32
    user32.SetWindowPos.argtypes = [ctypes.c_void_p, ctypes.c_void_p,
                                    ctypes.c_int, ctypes.c_int,
                                    ctypes.c_int, ctypes.c_int, ctypes.c_uint]
    frame_w = frame_h = 0
    for _ in range(6):
        rect = _rect(hwnd)
        if rect is None:
            return None
        outer_w = rect[2] - rect[0]
        outer_h = rect[3] - rect[1]
        inner_w = web_smoke.safe_eval(window, "window.innerWidth")
        inner_h = web_smoke.safe_eval(window, "window.innerHeight")
        if not isinstance(inner_w, int):
            return None
        frame_w, frame_h = outer_w - inner_w, outer_h - inner_h
        target_w = width + frame_w
        target_h = height + frame_h
        user32.SetWindowPos(hwnd, ctypes.c_void_p(0), 0, 0, target_w,
                            target_h, 0x0002 | 0x0004)  # NOMOVE | NOZORDER
        deadline = time.time() + timeout
        while time.time() < deadline:
            time.sleep(0.1)
            if web_smoke.safe_eval(window, "window.innerWidth") == width:
                return {"inner_w": width, "inner_h": web_smoke.safe_eval(
                    window, "window.innerHeight")}
        if abs(inner_w - width) <= 1:
            return {"inner_w": inner_w, "inner_h": inner_h}
    return {"inner_w": web_smoke.safe_eval(window, "window.innerWidth"),
            "inner_h": web_smoke.safe_eval(window, "window.innerHeight")}


def probe(panel, results: dict, done: threading.Event, args) -> None:
    window = None
    try:
        window = web_smoke.wait_window(panel, 25.0)
        if window is None:
            results["error"] = "окно не создалось за 25 с"
            return
        panel.open()
        time.sleep(1.0)
        results["bridge_ready"] = web_smoke.wait_api(window, 25.0)
        if not results["bridge_ready"]:
            results["error"] = "мост pywebview.api не появился"
            return
        hwnd = web_smoke.find_window(web_smoke.TITLE)
        results["hwnd"] = bool(hwnd)
        if not hwnd:
            results["error"] = "HWND не найден"
            return
        results["rules_toggle"] = web_smoke.safe_eval(
            window, RULES_JS % json.dumps("#dash-toggle"))
        results["sizes"] = {}
        for width in args.widths:
            results["sizes"][str(width)] = resize_inner(window, hwnd, width, 720)
            time.sleep(0.5)
            raw = web_smoke.safe_eval(window, MEASURE_JS)
            try:
                results["sizes"][str(width)]["measure"] = (
                    json.loads(raw) if isinstance(raw, str) else raw)
            except ValueError:
                results["sizes"][str(width)]["measure"] = raw
        if args.shot:
            results["screenshot"] = web_smoke.grab_screenshot(
                Path(args.shot).name)
            results["screenshot_path"] = args.shot
        results["errors"] = web_smoke.safe_eval(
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
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--widths", default="900,1040",
                        help="ширины клиента через запятую")
    parser.add_argument("--shot", default="", metavar="PATH",
                        help="скриншот окна в файл (tools\\out\\...)")
    parser.add_argument("--no-strategy", action="store_true",
                        help="снимок с zapret.running и пустой стратегией")
    args = parser.parse_args()
    args.widths = [int(x) for x in args.widths.split(",") if x.strip()]
    runtime.enable_dpi_awareness()

    app = web_smoke.FakeApp()
    if args.no_strategy:
        app.status["zapret"]["strategy"] = ""
    panel = web_window.WebPanel(app)
    results: dict = {"is_web": bool(getattr(panel, "is_web", False))}
    done = threading.Event()
    timer = threading.Timer(TOTAL_TIMEOUT, lambda: os._exit(2))
    timer.daemon = True
    timer.start()
    thread = threading.Thread(target=probe, args=(panel, results, done, args),
                              daemon=True, name="ui-probe")
    thread.start()
    print("PROBE START", flush=True)
    panel.run()
    timer.cancel()
    print("PROBE RESULTS " + json.dumps(results, ensure_ascii=False,
                                        default=str), flush=True)
    return 0 if results.get("bridge_ready") else 3


if __name__ == "__main__":
    raise SystemExit(main())
