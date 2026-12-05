"""Диагностика кнопки «Далее» в окне «Обходы»: rect, DPI, паттерны."""
from __future__ import annotations

import argparse
import ctypes
import json
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
OUT = HERE / "out"


def safe(fn, default=None):
    try:
        return fn()
    except Exception as exc:  # noqa: BLE001
        return default


def walk(ctrl, depth=0, maxdepth=30):
    if depth > maxdepth:
        return
    try:
        children = ctrl.GetChildren()
    except Exception:
        return
    for child in children:
        yield child, depth + 1
        yield from walk(child, depth + 1, maxdepth)


def rect(c):
    r = safe(lambda: c.BoundingRectangle)
    if r is None:
        return None
    return [r.left, r.top, r.right, r.bottom]


def main():
    import uiautomation as auto
    parser = argparse.ArgumentParser()
    parser.add_argument("--pid", type=int, required=True)
    args = parser.parse_args()

    root = auto.GetRootControl()
    win = None
    for w in root.GetChildren():
        if safe(lambda: w.ProcessId) == args.pid and \
                safe(lambda: w.Name, "").strip() == "Обходы":
            win = w
            break
    if win is None:
        print("no window")
        return 2
    hwnd = win.NativeWindowHandle
    u32 = ctypes.windll.user32

    class RECT(ctypes.Structure):
        _fields_ = [("left", ctypes.c_long), ("top", ctypes.c_long),
                    ("right", ctypes.c_long), ("bottom", ctypes.c_long)]
    r = RECT()
    u32.GetWindowRect(hwnd, ctypes.byref(r))
    dpi = u32.GetDpiForWindow(hwnd) if hasattr(u32, "GetDpiForWindow") else 0
    report = {
        "hwnd": hwnd,
        "win_rect_uia": rect(win),
        "getwindowrect": [r.left, r.top, r.right, r.bottom],
        "dpi": dpi,
        "screen": [u32.GetSystemMetrics(0), u32.GetSystemMetrics(1)],
        "dpi_aware": safe(lambda: ctypes.windll.shcore.GetProcessDpiAwareness(0)),
    }
    nodes = []
    for c, depth in walk(win):
        name = safe(lambda: (c.Name or "").strip(), "")
        if name == "Далее":
            info = {
                "depth": depth,
                "rect": rect(c),
                "clickable": safe(lambda: list(c.GetClickablePoint())),
                "offscreen": safe(lambda: c.IsOffscreen),
                "enabled": safe(lambda: c.IsEnabled),
                "class": safe(lambda: c.ClassName),
                "type": safe(lambda: c.ControlTypeName),
                "help": safe(lambda: c.HelpText),
                "patterns": [],
            }
            for attr in ("GetInvokePattern", "GetLegacyIAccessiblePattern",
                         "GetTogglePattern", "GetSelectionItemPattern"):
                try:
                    getattr(c, attr)()
                    info["patterns"].append(attr)
                except Exception as exc:  # noqa: BLE001
                    info["patterns"].append(f"{attr}: {type(exc).__name__}")
            nodes.append(info)
    report["daledee"] = nodes
    text = json.dumps(report, ensure_ascii=False, indent=1)
    (OUT / "wizard8-diag.json").write_text(text, encoding="utf-8")
    print(text)
    return 0


if __name__ == "__main__":
    sys.exit(main())
