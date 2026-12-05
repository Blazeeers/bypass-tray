"""Живой прогон мастера на 8 шагов в окне «Обходы» (сборка 2.0.2).

Скрипт запускается повышенным (окно процесса тоже повышенное) и получает
PID уже запущенного экземпляра: ``python tools\\wizard8_live.py --pid 1234``.

Сценарий: Перенос → «Далее» → Компоненты («Пропустить» есть) → VPN
(«Далее» без серверов отклонён, причина строкой; «Назад» → Компоненты) →
пропуск до Профилей (2 плитки и ссылка «Другой сервис или игра») →
Стратегия («Пропустить» нет) → «Назад».
Скриншоты — tools\\out\\wizard8-<шаг>.png, отчёт — wizard8-live.json.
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
OUT.mkdir(parents=True, exist_ok=True)
REPORT = OUT / "wizard8-live.json"

TITLE = "Обходы"
STEPS = ["Перенос", "Компоненты", "VPN", "Telegram", "Профили",
         "Стратегия", "Проверка", "Готово"]
# Шаг «Профили» в мастере — две плитки, за остальным ведёт ссылка на
# экран «Профили»: YouTube, Discord и Telegram настроены в базовом режиме.
TILE_TITLES = ["Игры с античитом", "Стримы из OBS"]
TILE_LINK = "Другой сервис или игра"
APPLY_BUTTON = "Включить выбранные"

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
    controls, names = [], []
    for c, depth in walk(win):
        name = safe(lambda: (c.Name or "").strip(), "")
        if not name:
            continue
        ct = safe(lambda: c.ControlTypeName, "")
        entry = {
            "type": ct, "name": name, "depth": depth,
            "enabled": bool(safe(lambda: c.IsEnabled, False)),
            "offscreen": bool(safe(lambda: c.IsOffscreen, False)),
            "rect": rect_of(c),
        }
        if ct in BUTTON_KINDS:
            controls.append(entry)
        names.append(name)
    return {"controls": controls, "names": names}


def detect(snap: dict) -> str:
    names = [c["name"] for c in snap["controls"]]
    joined = " | ".join(snap["names"])

    def has(text):
        return text in joined or text in names

    if "Запускать при входе" in joined:
        return "autostart"
    if "Подобрать стратегии" in names or "Подобрать стратегию" in names:
        return "strategy"
    if "Включить выбранные" in names:
        return "profiles"
    # «Telegram» раньше «Проверки»: на шаге Telegram тоже есть «Проверить».
    if has("Ссылка для Telegram") or has("Режим:"):
        return "telegram"
    if "Проверить" in names:
        return "verify"
    if "Проверить и сохранить" in names:
        return "vpn"
    if "Установить всё" in names or "Установить обновления" in names:
        return "components"
    if has("Начинаем с чистого листа") or has("Оставить мои настройки") \
            or has("Начать с нуля"):
        return "transfer"
    return "unknown"


def find_control(win, text: str):
    for c, _ in walk(win):
        ct = safe(lambda: c.ControlTypeName, "")
        if ct not in BUTTON_KINDS:
            continue
        name = safe(lambda: (c.Name or "").strip(), "")
        if name == text:
            return c
    return None


def press(ctrl) -> str:
    try:
        ctrl.GetInvokePattern().Invoke()
        return "invoke"
    except Exception as exc:
        log(f"invoke не сработал ({exc!r}), пробую Click с перемещением")
        # Click(simulateMove=False) жмёт по текущей позиции курсора, а не по
        # кнопке; поэтому только Click() с наведением на центр элемента.
        ctrl.Click()
        return "click"


def grab(rect):
    from PIL import ImageGrab
    return ImageGrab.grab(bbox=(rect[0], rect[1], rect[2], rect[3]))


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
    screen_w = u32.GetSystemMetrics(0)
    screen_h = u32.GetSystemMetrics(1)
    if (width <= 0 or height <= 0 or rect[0] < 0 or rect[1] < 0
            or rect[2] > screen_w or rect[3] > screen_h):
        log(f"окно вне экрана {rect}, ставлю в (60,60) 1040x720")
        u32.SetWindowPos(hwnd, 0, 60, 60, 1040, 720,
                         0x0004 | 0x0040)  # SWP_NOZORDER | SWP_SHOWWINDOW
        time.sleep(0.4)
        rect = window_rect(hwnd)
    u32.SetForegroundWindow(hwnd)
    time.sleep(0.2)
    return rect


def shot(win, name: str) -> dict:
    rect = frame_rect(win)
    path = OUT / name
    grab(rect).save(path)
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
        if detect(snap) == expected:
            return snap
        time.sleep(0.5)
        snap = dump(win)
    return snap


def record(report: dict, key: str, win, snap: dict, shot_name: str | None = None):
    entry = {
        "step": detect(snap),
        "controls": [c["name"] for c in snap["controls"]],
        "labels": snap["names"][:60],
    }
    if shot_name:
        entry["shot"] = shot(win, shot_name)
    report[key] = entry
    log(f"{key}: шаг={entry['step']}, кнопки={entry['controls']}")
    return entry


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
    log(f"стартовый шаг: {detect(snap)}")

    # Первый запуск: главная с баннером «Продолжить».
    if detect(snap) != "transfer":
        banner = find_control(win, "Продолжить")
        if banner is None:
            home = find_control(win, "Главная")
            if home is not None:
                press(home)
                time.sleep(1.5)
                banner = find_control(win, "Продолжить")
        if banner is None:
            report["error"] = "нет баннера «Продолжить» на главной"
            report["initial"] = {"step": detect(snap),
                                 "names": snap["names"][:80]}
            REPORT.write_text(json.dumps(report, ensure_ascii=False, indent=1),
                              encoding="utf-8")
            print("REPORT " + json.dumps(report, ensure_ascii=False))
            return 3
        press(banner)
        time.sleep(2.2)
        snap = dump(win)

    snap = wait_step(win, "transfer", 8)
    entry = record(report, "transfer", win, snap, "wizard8-transfer.png")
    joined = " | ".join(entry["labels"])
    report["step_labels_found"] = [s for s in STEPS if s in joined]
    report["step_labels_missing"] = [s for s in STEPS if s not in joined]

    # «Далее» → Компоненты.
    nxt = find_control(win, "Далее")
    report["transfer_next_press"] = press(nxt) if nxt else "нет кнопки"
    snap = wait_step(win, "components", 8)
    entry = record(report, "components", win, snap, "wizard8-components.png")
    report["components_has_skip"] = "Пропустить" in entry["controls"]

    # «Пропустить» → VPN.
    skip = find_control(win, "Пропустить")
    report["components_skip_press"] = press(skip) if skip else "нет кнопки"
    snap = wait_step(win, "vpn", 8)
    entry = record(report, "vpn", win, snap, "wizard8-vpn.png")

    # «Далее» без серверов: отказ, шаг не меняется.
    nxt = find_control(win, "Далее")
    report["vpn_next_press"] = press(nxt) if nxt else "нет кнопки"
    time.sleep(1.4)
    snap = dump(win)
    entry = record(report, "vpn_after_next", win, snap,
                   "wizard8-vpn-next.png")
    report["vpn_next_refused"] = entry["step"] == "vpn"
    report["vpn_error_text"] = next(
        (n for n in snap["names"] if "нет сохранённых" in n), None)
    report["vpn_next_texts"] = [n for n in snap["names"]
                                if "сервер" in n or "Не получилось" in n]

    # «Назад» → Компоненты.
    back = find_control(win, "Назад")
    report["vpn_back_press"] = press(back) if back else "нет кнопки"
    snap = wait_step(win, "components", 8)
    entry = record(report, "vpn_back", win, snap)
    report["vpn_back_to_components"] = entry["step"] == "components"

    # Дальше по «Пропустить»: Компоненты → VPN → Telegram → Профили.
    path = []
    for expected, shot_name in (("vpn", None), ("telegram", "wizard8-telegram.png"),
                                ("profiles", "wizard8-profiles.png")):
        skip = find_control(win, "Пропустить")
        if skip is None:
            path.append({"expected": expected, "error": "нет «Пропустить»"})
            break
        path.append({"expected": expected, "press": press(skip)})
        snap = wait_step(win, expected, 10)
        entry = record(report, f"skip_to_{expected}", win, snap, shot_name)
        path[-1]["step"] = entry["step"]
    report["skip_path"] = path

    snap = dump(win)
    checkboxes = [c for c in snap["controls"]
                  if c["type"] == "CheckBoxControl"]
    joined = " | ".join(snap["names"])
    report["profiles_checkboxes"] = [c["name"] for c in checkboxes]
    report["profiles_tiles_found"] = [
        t for t in TILE_TITLES
        if any(t.lower() in c["name"].lower() for c in checkboxes)]
    report["profiles_tiles_count"] = len(report["profiles_tiles_found"])
    report["profiles_link_found"] = TILE_LINK in joined
    report["profiles_apply_button"] = APPLY_BUTTON in joined

    # «Далее» → Стратегия; «Пропустить» быть не должно.
    nxt = find_control(win, "Далее")
    report["profiles_next_press"] = press(nxt) if nxt else "нет кнопки"
    snap = wait_step(win, "strategy", 10)
    entry = record(report, "strategy", win, snap, "wizard8-strategy.png")
    report["strategy_has_skip"] = "Пропустить" in entry["controls"]

    back = find_control(win, "Назад")
    if back is not None:
        report["strategy_back_press"] = press(back)
        snap = wait_step(win, "profiles", 8)
        record(report, "strategy_back", win, snap)
        report["strategy_back_to_profiles"] = detect(snap) == "profiles"

    report["finished"] = time.strftime("%Y-%m-%d %H:%M:%S")
    REPORT.write_text(json.dumps(report, ensure_ascii=False, indent=1),
                      encoding="utf-8")
    print("REPORT " + json.dumps(report, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main())
