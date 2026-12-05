"""Живой прогон мастера до шага «Профили» на сборке dist-202c.

Запускать ПОВЫШЕННЫМ (окно процесса тоже повышенное), PID — уже
запущенный экземпляр: ``python tools\\wizard_new_live.py --pid 1234``.

Сценарий: Главная → «Продолжить» → Перенос → «Далее» → Компоненты →
«Пропустить» → VPN (снимок и дословная заметка, почему «Далее» закрыта) →
«Пропустить» → Telegram → «Пропустить» → Профили (снимок и состав плиток).

Отчёт — tools\\out\\wizard-profiles-new.json; снимки —
tools\\out\\wizard-vpn-new.png и tools\\out\\wizard-profiles-new.png.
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
REPORT = OUT / "wizard-profiles-new.json"
VPN_REPORT = OUT / "wizard-vpn-new.json"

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


def dump(win) -> dict:
    names, controls = [], []
    for c, _ in walk(win):
        name = safe(lambda: (c.Name or "").strip(), "")
        if not name:
            continue
        ct = safe(lambda: c.ControlTypeName, "")
        names.append(name)
        controls.append({"type": ct, "name": name, "rect": rect_of(c),
                         "offscreen": bool(safe(lambda: c.IsOffscreen, False))})
    return {"names": names, "controls": controls}


def step_of(snap: dict) -> str:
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


def find(win, text: str):
    for c, _ in walk(win):
        if safe(lambda: c.ControlTypeName, "") not in BUTTON_KINDS:
            continue
        if safe(lambda: (c.Name or "").strip(), "") == text:
            return c
    return None


def press(win, text: str) -> dict:
    ctrl = find(win, text)
    if ctrl is None:
        return {"error": f"нет кнопки «{text}»"}
    rect = rect_of(ctrl)
    how = "invoke"
    try:
        ctrl.GetInvokePattern().Invoke()
    except Exception:
        how = "raw-click"
        if not rect or rect[2] - rect[0] <= 0 or rect[3] - rect[1] <= 0:
            return {"error": f"у «{text}» пустой rect: {rect}"}
        cx = (rect[0] + rect[2]) // 2
        cy = (rect[1] + rect[3]) // 2
        u32 = ctypes.windll.user32
        u32.SetCursorPos(cx, cy)
        time.sleep(0.15)
        u32.mouse_event(0x0002, 0, 0, 0, 0)
        u32.mouse_event(0x0004, 0, 0, 0, 0)
    return {"how": how, "rect": rect}


def window_rect(hwnd) -> list[int]:
    class RECT(ctypes.Structure):
        _fields_ = [("left", ctypes.c_long), ("top", ctypes.c_long),
                    ("right", ctypes.c_long), ("bottom", ctypes.c_long)]
    rect = RECT()
    ctypes.windll.user32.GetWindowRect(hwnd, ctypes.byref(rect))
    return [rect.left, rect.top, rect.right, rect.bottom]


def frame_rect(win) -> list[int]:
    """Свежий GetWindowRect; окно при необходимости возвращается в экран."""
    hwnd = safe(lambda: win.NativeWindowHandle)
    u32 = ctypes.windll.user32
    rect = window_rect(hwnd)
    width, height = rect[2] - rect[0], rect[3] - rect[1]
    screen_w, screen_h = u32.GetSystemMetrics(0), u32.GetSystemMetrics(1)
    if (width <= 0 or height <= 0 or rect[0] < 0 or rect[1] < 0
            or rect[2] > screen_w or rect[3] > screen_h):
        log(f"окно вне экрана {rect}, ставлю в (60,60) 1040x720")
        u32.SetWindowPos(hwnd, 0, 60, 60, 1040, 720, 0x0004 | 0x0040)
        time.sleep(0.4)
        rect = window_rect(hwnd)
    u32.SetForegroundWindow(hwnd)
    time.sleep(0.2)
    return rect


def shot(win, name: str) -> dict:
    from PIL import ImageGrab

    rect = frame_rect(win)
    path = OUT / name
    ImageGrab.grab(bbox=tuple(rect)).save(path)
    return {"path": str(path), "rect": rect}


def bring_front(win) -> None:
    u32 = ctypes.windll.user32
    hwnd = safe(lambda: win.NativeWindowHandle)
    if hwnd:
        u32.ShowWindow(hwnd, 9)  # SW_RESTORE
        u32.SetForegroundWindow(hwnd)
    win.SetActive()
    try:
        win.SetTopmost(True)
        time.sleep(0.4)
        win.SetTopmost(False)
    except Exception as exc:
        log(f"SetTopmost: {exc!r}")
    time.sleep(1.0)


def find_window(pid: int):
    import uiautomation as auto

    root = auto.GetRootControl()
    for _ in range(60):
        for w in root.GetChildren():
            if safe(lambda: w.ProcessId) == pid and \
                    safe(lambda: w.Name, "").strip() == TITLE:
                return w
        time.sleep(0.5)
    return None


def wait_step(win, expected: str, timeout: float = 12.0) -> dict:
    deadline = time.time() + timeout
    snap = dump(win)
    while time.time() < deadline:
        if step_of(snap) == expected:
            return snap
        time.sleep(0.5)
        snap = dump(win)
    return snap


def main() -> int:
    import uiautomation as auto  # noqa: F401  (нужен для UIA-дерева)

    parser = argparse.ArgumentParser()
    parser.add_argument("--pid", type=int, required=True)
    args = parser.parse_args()

    report: dict = {"started": time.strftime("%Y-%m-%d %H:%M:%S"),
                    "pid": args.pid}
    win = find_window(args.pid)
    if win is None:
        report["error"] = f"окно «{TITLE}» процесса {args.pid} не найдено"
        REPORT.write_text(json.dumps(report, ensure_ascii=False, indent=1),
                          encoding="utf-8")
        print("REPORT " + json.dumps(report, ensure_ascii=False))
        return 2
    report["hwnd"] = safe(lambda: win.NativeWindowHandle)
    log(f"окно: hwnd={report['hwnd']} pid={args.pid}")
    bring_front(win)

    snap = dump(win)
    log(f"стартовый шаг: {step_of(snap)}")

    # Первый запуск: главная с баннером «Продолжить».
    if step_of(snap) != "transfer":
        banner = find(win, "Продолжить")
        if banner is None:
            home = find(win, "Главная")
            if home is not None:
                press(win, "Главная")
                time.sleep(1.5)
                banner = find(win, "Продолжить")
        if banner is None:
            report["error"] = "нет баннера «Продолжить» на главной"
            report["initial_names"] = snap["names"][:80]
            REPORT.write_text(json.dumps(report, ensure_ascii=False, indent=1),
                              encoding="utf-8")
            print("REPORT " + json.dumps(report, ensure_ascii=False))
            return 3
        report["continue_press"] = press(win, "Продолжить")
        time.sleep(2.2)

    snap = wait_step(win, "transfer", 8)
    report["transfer_step"] = step_of(snap)
    report["transfer_next"] = press(win, "Далее")
    snap = wait_step(win, "components", 8)
    report["components_step"] = step_of(snap)
    report["components_skip"] = press(win, "Пропустить")
    snap = wait_step(win, "vpn", 8)
    report["vpn_step"] = step_of(snap)
    time.sleep(1.0)  # дать фронтенду дорисовать заметку

    snap = dump(win)
    note = next((n for n in snap["names"] if "нет сохранённых" in n), "")
    report["vpn_note"] = note
    report["vpn_buttons"] = [c["name"] for c in snap["controls"]
                             if c["type"] != "CheckBoxControl"]
    next_ctrl = find(win, "Далее")
    next_info: dict = {"found": next_ctrl is not None}
    if next_ctrl is not None:
        next_info["enabled"] = bool(safe(lambda: next_ctrl.IsEnabled, False))
        next_info["rect"] = rect_of(next_ctrl)
    report["vpn_next"] = next_info
    note_geom = None
    note_ctrl = next((c for c in snap["controls"]
                      if note and c["name"] == note and c["rect"]), None)
    if note_ctrl is not None:
        r = note_ctrl["rect"]
        note_geom = {"rect": r, "height": r[3] - r[1],
                     "width": r[2] - r[0]}
    report["vpn_note_geometry"] = note_geom
    report["vpn_shot"] = shot(win, "wizard-vpn-new.png")
    vpn_report = {
        "timestamp": time.strftime("%Y-%m-%d %H:%M:%S"),
        "pid": args.pid,
        "vpn_note": note,
        "next_button": next_info,
        "next_state": ("disabled" if next_info.get("found")
                       and not next_info.get("enabled") else "enabled"),
        "inline_note": note_geom,
        "shot": report["vpn_shot"]["path"],
    }
    VPN_REPORT.write_text(
        json.dumps(vpn_report, ensure_ascii=False, indent=1),
        encoding="utf-8")
    log(f"VPN: заметка={note!r}, Далее={vpn_report['next_state']}, "
        f"inline-note={note_geom}")

    report["vpn_skip"] = press(win, "Пропустить")
    snap = wait_step(win, "telegram", 10)
    report["telegram_step"] = step_of(snap)
    report["telegram_skip"] = press(win, "Пропустить")
    snap = wait_step(win, "profiles", 10)
    time.sleep(1.0)
    snap = dump(win)
    report["profiles_step"] = step_of(snap)

    checkboxes = [c for c in snap["controls"]
                  if c["type"] == "CheckBoxControl"]
    tiles = [c for c in checkboxes if not c["offscreen"]
             and c["rect"] and c["rect"][2] > c["rect"][0]]
    joined = " | ".join(snap["names"])
    report["profiles"] = {
        "tiles_count": len(tiles),
        "tile_labels": [c["name"] for c in tiles],
        "other_checkboxes": [c["name"] for c in checkboxes
                             if c not in tiles],
        "link_found": "Другой сервис или игра" in joined,
        "link_control": next((c for c in snap["controls"]
                              if "Другой сервис или игра" in c["name"]), None),
        "baseline_text_found":
            "YouTube, Discord и Telegram уже настроены" in joined,
        "apply_button": next((c["name"] for c in snap["controls"]
                              if c["name"] == "Включить выбранные"), None),
        "names": snap["names"],
    }
    report["profiles_shot"] = shot(win, "wizard-profiles-new.png")
    log(f"Профили: плиток={len(tiles)}, ссылка="
        f"{report['profiles']['link_found']}")

    report["finished"] = time.strftime("%Y-%m-%d %H:%M:%S")
    REPORT.write_text(json.dumps(report, ensure_ascii=False, indent=1),
                      encoding="utf-8")
    print("REPORT " + json.dumps(report, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main())
