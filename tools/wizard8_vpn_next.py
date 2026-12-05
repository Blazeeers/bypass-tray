"""Точечная проверка: «Далее» на шаге «VPN» без серверов.

Окно принадлежит повышенному процессу, скрипт запускать тоже повышенным.
Ищет окно по PID, возвращает мастер на шаг «VPN» кнопкой «Назад», затем
свежим поиском берёт «Далее», жмёт её сырым кликом (SetCursorPos +
mouse_event) и снимает шаг с текстом причины. Отчёт —
tools\\out\\wizard8-vpn-next.json.
"""
from __future__ import annotations

import argparse
import ctypes
import json
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
OUT = HERE / "out"
REPORT = OUT / "wizard8-vpn-next.json"
TITLE = "Обходы"
BUTTON_KINDS = {"ButtonControl", "HyperlinkControl", "ListItemControl",
                "TabItemControl", "MenuItemControl", "CheckBoxControl"}


def log(msg: str) -> None:
    print(f"[{time.strftime('%H:%M:%S')}] {msg}", flush=True)


def safe(getter, default=None):
    try:
        return getter()
    except Exception:
        return default


def walk(ctrl, depth: int = 0, maxdepth: int = 30):
    if depth > maxdepth:
        return
    try:
        children = ctrl.GetChildren()
    except Exception:
        return
    for child in children:
        yield child, depth + 1
        yield from walk(child, depth + 1, maxdepth)


def rect_of(ctrl):
    r = safe(lambda: ctrl.BoundingRectangle)
    if r is None:
        return None
    return [r.left, r.top, r.right, r.bottom]


def dump(win):
    names, controls = [], []
    for c, _ in walk(win):
        name = safe(lambda: (c.Name or "").strip(), "")
        if not name:
            continue
        names.append(name)
        if safe(lambda: c.ControlTypeName, "") in BUTTON_KINDS:
            controls.append({"name": name, "rect": rect_of(c),
                             "enabled": bool(safe(lambda: c.IsEnabled, False))})
    return {"names": names, "controls": controls}


def step_of(snap):
    joined = " | ".join(snap["names"])
    if "Запускать при входе" in joined:
        return "autostart"
    if "Подобрать стратегии" in joined:
        return "strategy"
    if "Включить выбранные" in joined:
        return "profiles"
    if "Ссылка для Telegram" in joined or "Режим:" in joined:
        return "telegram"
    if "Проверить и сохранить" in joined:
        return "vpn"
    if "Установить всё" in joined or "Установить обновления" in joined:
        return "components"
    if "Начинаем с чистого листа" in joined:
        return "transfer"
    return "unknown"


def find(win, text):
    for c, _ in walk(win):
        if safe(lambda: c.ControlTypeName, "") not in BUTTON_KINDS:
            continue
        if safe(lambda: (c.Name or "").strip(), "") == text:
            return c
    return None


def press(win, text):
    ctrl = find(win, text)
    if ctrl is None:
        return {"error": f"нет кнопки «{text}»"}
    how = "invoke"
    try:
        ctrl.GetInvokePattern().Invoke()
    except Exception:
        how = "raw-click"
        rect = rect_of(ctrl)
        if not rect or rect[2] - rect[0] <= 0 or rect[3] - rect[1] <= 0:
            return {"error": f"у «{text}» пустой rect: {rect}"}
        cx = (rect[0] + rect[2]) // 2
        cy = (rect[1] + rect[3]) // 2
        u32 = ctypes.windll.user32
        u32.SetCursorPos(cx, cy)
        time.sleep(0.15)
        u32.mouse_event(0x0002, 0, 0, 0, 0)
        u32.mouse_event(0x0004, 0, 0, 0, 0)
    return {"how": how, "rect": rect_of(ctrl)}


def window_rect(hwnd):
    class RECT(ctypes.Structure):
        _fields_ = [("left", ctypes.c_long), ("top", ctypes.c_long),
                    ("right", ctypes.c_long), ("bottom", ctypes.c_long)]
    r = RECT()
    ctypes.windll.user32.GetWindowRect(hwnd, ctypes.byref(r))
    return [r.left, r.top, r.right, r.bottom]


def bring_front(win):
    hwnd = safe(lambda: win.NativeWindowHandle)
    u32 = ctypes.windll.user32
    u32.ShowWindow(hwnd, 9)
    u32.SetForegroundWindow(hwnd)
    win.SetActive()
    time.sleep(0.8)


def find_window(pid):
    import uiautomation as auto
    root = auto.GetRootControl()
    for _ in range(40):
        for w in root.GetChildren():
            if safe(lambda: w.ProcessId) == pid and \
                    safe(lambda: w.Name, "").strip() == TITLE:
                return w
        time.sleep(0.5)
    return None


def main():
    import uiautomation as auto  # noqa: F401
    from PIL import ImageGrab

    parser = argparse.ArgumentParser()
    parser.add_argument("--pid", type=int, required=True)
    args = parser.parse_args()

    report = {"pid": args.pid}
    win = find_window(args.pid)
    if win is None:
        report["error"] = "окно не найдено"
        REPORT.write_text(json.dumps(report, ensure_ascii=False, indent=1),
                          encoding="utf-8")
        return 2
    bring_front(win)
    snap = dump(win)
    report["initial_step"] = step_of(snap)
    log(f"стартовый шаг: {report['initial_step']}")

    # Назад до VPN (не больше четырёх раз).
    report["backs"] = []
    for _ in range(4):
        if step_of(dump(win)) == "vpn":
            break
        info = press(win, "Назад")
        report["backs"].append(info)
        time.sleep(1.6)
        log(f"назад: {info} → {step_of(dump(win))}")
    snap = dump(win)
    report["at_vpn"] = step_of(snap) == "vpn"
    # Дать фронтенду закончить перерисовку: свежий поиск кнопки иначе берёт
    # устаревший узел с пустым rect.
    time.sleep(2.0)
    snap = dump(win)
    report["vpn_buttons"] = [c["name"] for c in snap["controls"]]
    log(f"на VPN, кнопки: {report['vpn_buttons']}")

    info = press(win, "Далее")
    report["next_press"] = info
    log(f"нажал «Далее»: {info}")
    time.sleep(2.0)
    snap = dump(win)
    report["after_next_step"] = step_of(snap)
    report["error_text"] = next(
        (n for n in snap["names"] if "нет сохранённых" in n), None)
    report["after_next_names"] = snap["names"][:24]
    log(f"после «Далее» шаг={report['after_next_step']} "
        f"текст={report['error_text']!r}")

    bring_front(win)
    hwnd = safe(lambda: win.NativeWindowHandle)
    rect = window_rect(hwnd)
    path = OUT / "wizard8-vpn-next.png"
    ImageGrab.grab(bbox=tuple(rect)).save(path)
    report["shot"] = {"path": str(path), "rect": rect}

    REPORT.write_text(json.dumps(report, ensure_ascii=False, indent=1),
                      encoding="utf-8")
    print("REPORT " + json.dumps(report, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main())
