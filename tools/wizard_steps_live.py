"""Живая проверка шагов мастера в настоящем окне «Обходы» через UI Automation.

Сценарий: поднять окно двойным кликом по иконке в области уведомлений,
«Главная» → баннер «Продолжить», клик по шагу «4 Автозапуск», затем по
шагу «3 Проверка» и «Назад». После каждого клика — снимок имён контролов,
тост (текст + цвет рамки) и скриншот в tools\\out\\.

Окно принадлежит повышенному процессу (иконка трея тоже), поэтому скрипт
запускать только с правами администратора. winws2 и трей не трогает.

Запуск (повышенный):
    python tools\\wizard_steps_live.py
"""
from __future__ import annotations

import ctypes
import json
import re
import sys
import time
from pathlib import Path

UILIB = Path(r"C:\Users\Egor Egorov\AppData\Local\Temp\opencode\uilib")
if UILIB.is_dir():
    sys.path.insert(0, str(UILIB))

import uiautomation as auto  # noqa: E402

TITLE = "Обходы"
HERE = Path(__file__).resolve().parent
OUT = HERE / "out"
OUT.mkdir(parents=True, exist_ok=True)
REPORT = OUT / "wizard-steps-live.json"
SHOT_MAIN = "wizard-steps-live.png"

# Тексты тостов фронта (dom.js notify / failure): только они, чтобы не
# спутать тост с кнопкой «Готово» или заголовком шага.
TOAST_RE = re.compile(
    r"^(Шаг |Не получилось:|Стратегия выбрана$|Проверка пройдена$|"
    r"Компоненты готовы$|Мастер завершён$)"
)

BUTTON_KINDS = {"ButtonControl", "HyperlinkControl", "ListItemControl",
                "TabItemControl", "MenuItemControl", "CheckBoxControl"}
TEXT_KINDS = {"TextControl", "GroupControl", "StatusBarControl", "PaneControl",
              "DocumentControl", "ImageControl", "EditControl"}

AUTOSTART_BOX = "Запускать при входе"


def log(msg: str) -> None:
    print(f"[{time.strftime('%H:%M:%S')}] {msg}", flush=True)


def walk(ctrl, depth: int = 0, maxdepth: int = 30):
    """Рекурсивный обход: WebView2 прячет кнопки на глубине 5+."""
    if depth > maxdepth:
        return
    try:
        children = ctrl.GetChildren()
    except Exception:
        return
    for child in children:
        yield child, depth + 1
        yield from walk(child, depth + 1, maxdepth)


def safe(getter, default=None):
    try:
        return getter()
    except Exception:
        return default


def rect_of(ctrl):
    r = safe(lambda: ctrl.BoundingRectangle)
    if r is None:
        return None
    return [r.left, r.top, r.right, r.bottom]


def dump(win) -> dict:
    """Имена контролов + текстовые метки + кандидаты в тост."""
    controls, labels, toasts = [], [], []
    seen_labels = set()
    for c, depth in walk(win):
        name = safe(lambda: (c.Name or "").strip(), "")
        if not name:
            continue
        ct = safe(lambda: c.ControlTypeName, "")
        if ct in BUTTON_KINDS:
            controls.append({
                "type": ct, "name": name, "depth": depth,
                "enabled": bool(safe(lambda: c.IsEnabled, False)),
                "offscreen": bool(safe(lambda: c.IsOffscreen, False)),
                "rect": rect_of(c),
            })
        elif ct in TEXT_KINDS and name not in seen_labels and len(name) < 160:
            seen_labels.add(name)
            labels.append(name)
        if TOAST_RE.match(name) and len(name) < 300:
            toasts.append({
                "name": name,
                "type": ct,
                "class": safe(lambda: c.ClassName, ""),
                "localized": safe(lambda: c.LocalizedControlType, ""),
                "rect": rect_of(c),
            })
    return {"controls": controls, "labels": labels, "toasts": toasts}


def step_of(snap: dict) -> str:
    """Текущий шаг по содержимому панели, а не по CSS-классу."""
    names = [c["name"] for c in snap["controls"]]
    labels = snap["labels"]
    if any(AUTOSTART_BOX in n for n in names) or any(AUTOSTART_BOX in t for t in labels):
        return "autostart"
    if "Проверить" in names:
        return "verify"
    if "Подобрать" in names:
        return "strategy"
    if "Что установлено" in labels or "Скачать" in names or "Обновить" in names:
        return "components"
    if "Мастер настройки" not in labels:
        return "не мастер"
    return "unknown"


def find_button(win, match: str):
    """Кнопка по точному имени или по хвосту («4 Автозапуск» → «Автозапуск»)."""
    for c, _ in walk(win):
        ct = safe(lambda: c.ControlTypeName, "")
        if ct not in BUTTON_KINDS:
            continue
        name = safe(lambda: (c.Name or "").strip(), "")
        if name == match or name.endswith(" " + match):
            return c
    return None


def press(ctrl) -> str:
    try:
        ctrl.GetInvokePattern().Invoke()
        return "invoke"
    except Exception as exc:
        log(f"invoke не сработал ({exc!r}), пробую Click")
        ctrl.Click(simulateMove=False)
        return "click"


def grab(rect):
    from PIL import ImageGrab
    return ImageGrab.grab(bbox=(rect[0], rect[1], rect[2], rect[3]))


def toast_pixels(toast: dict) -> dict:
    """Цвет рамки тоста: toast--error красная, toast--ok зелёная."""
    rect = toast.get("rect")
    if not rect or rect[2] - rect[0] < 8 or rect[3] - rect[1] < 8:
        return {"error": "нет рамки"}
    try:
        img = grab(rect).convert("RGB")
    except Exception as exc:
        return {"error": repr(exc)}
    w, h = img.size
    pixels = img.load()
    best = (0, (0, 0, 0))
    # Рамка 1px: верхняя и нижняя кромки, середина по X.
    for y in (0, 1, h - 2, h - 1):
        if not 0 <= y < h:
            continue
        for x in range(4, w - 4):
            r, g, b = pixels[x, y]
            spread = max(r, g, b) - min(r, g, b)
            if spread > best[0]:
                best = (spread, (r, g, b))
    r, g, b = best[1]
    if r > g + 15 and r > b + 15:
        tone = "error (красная рамка)"
    elif g > r + 15:
        tone = "ok (зелёная рамка)"
    elif r > g + 5 and r > b + 5:
        tone = "warm (жёлтая рамка)"
    else:
        tone = "нейтральная"
    return {"rgb": [r, g, b], "spread": best[0], "tone": tone}


def shot(win, name: str) -> dict:
    rect = rect_of(win)
    path = OUT / name
    grab(rect).save(path)
    return {"path": str(path), "rect": rect}


def bring_front(win) -> None:
    win.SetActive()
    try:
        win.SetTopmost(True)
        time.sleep(0.4)
        win.SetTopmost(False)
    except Exception as exc:
        log(f"SetTopmost: {exc!r}")
    time.sleep(0.8)


def open_from_tray() -> dict:
    """Двойной клик по иконке в области уведомлений."""
    u32 = ctypes.windll.user32
    info: dict = {}
    tb = auto.PaneControl(searchDepth=1, ClassName="Shell_TrayWnd")

    def find_icon(root):
        for c, _ in walk(root, maxdepth=16):
            name = safe(lambda: (c.Name or "").strip(), "")
            if not name.lower().startswith("bypass"):
                continue
            if safe(lambda: c.ControlTypeName, "") != "ButtonControl":
                continue
            r = rect_of(c)
            if r and r[2] > r[0] and r[3] > r[1]:
                return c, r
        return None, None

    icon, rect = find_icon(tb)
    if icon is None:
        # Иконка в «скрытых значках» — открыть переполнение и искать снова.
        for c, _ in walk(tb, maxdepth=8):
            name = safe(lambda: (c.Name or "").strip(), "").lower()
            if "скрытые значки" in name or name.startswith("скрыт"):
                safe(lambda: c.Click(simulateMove=False))
                info["overflow_opened"] = safe(lambda: c.Name, "")
                break
        time.sleep(1.0)
        icon, rect = find_icon(tb)
    if icon is None:
        info["error"] = "иконка трея не найдена"
        return info

    info["icon_rect"] = rect
    info["icon_name"] = safe(lambda: icon.Name, "")
    cx, cy = (rect[0] + rect[2]) // 2, (rect[1] + rect[3]) // 2
    info["click_point"] = [cx, cy]
    u32.SetCursorPos(cx, cy)
    time.sleep(0.3)
    down, up = 0x0002, 0x0004
    for _ in range(2):
        u32.mouse_event(down, 0, 0, 0, 0)
        u32.mouse_event(up, 0, 0, 0, 0)
        time.sleep(0.06)
    info["clicked"] = True
    return info


def main() -> int:
    report: dict = {"started": time.strftime("%Y-%m-%d %H:%M:%S")}
    win = auto.WindowControl(searchDepth=1, Name=TITLE)
    visible = win.Exists(1, 1) and not safe(lambda: win.IsOffscreen, True)
    report["window_before"] = {"exists": win.Exists(0, 0), "visible": visible}
    log(f"окно до клика: {report['window_before']}")

    if not visible:
        report["tray"] = open_from_tray()
        log(f"трей: {report['tray']}")
        opened = False
        for _ in range(12):
            time.sleep(0.5)
            if win.Exists(0, 0) and not safe(lambda: win.IsOffscreen, True):
                opened = True
                break
        report["opened"] = opened
        if not opened:
            report["error"] = "окно не открылось после двойного клика по иконке"
            REPORT.write_text(json.dumps(report, ensure_ascii=False, indent=1),
                              encoding="utf-8")
            print("REPORT " + json.dumps(report, ensure_ascii=False, indent=1))
            return 2

    report["hwnd"] = safe(lambda: win.NativeWindowHandle)
    report["pid"] = safe(lambda: win.ProcessId)
    log(f"окно: hwnd={report['hwnd']} pid={report['pid']}")
    bring_front(win)

    snap = dump(win)
    report["initial"] = {"step": step_of(snap), "controls": [c["name"] for c in snap["controls"]],
                         "labels": snap["labels"][:25]}
    log(f"стартовый шаг: {report['initial']['step']}")

    names = [c["name"] for c in snap["controls"]]
    if "Продолжить" not in names:
        home = find_button(win, "Главная")
        if home is None:
            report["error"] = "нет ни баннера «Продолжить», ни пункта «Главная»"
            REPORT.write_text(json.dumps(report, ensure_ascii=False, indent=1),
                              encoding="utf-8")
            print("REPORT " + json.dumps(report, ensure_ascii=False, indent=1))
            return 3
        report["home_press"] = press(home)
        time.sleep(1.6)
        snap = dump(win)
        report["dashboard"] = {"labels": snap["labels"][:25],
                               "controls": [c["name"] for c in snap["controls"]],
                               "toasts": snap["toasts"]}
        log("вернулся на «Главную»")

    banner = find_button(win, "Продолжить")
    if banner is None:
        report["error"] = "нет кнопки «Продолжить» (баннер мастера)"
        REPORT.write_text(json.dumps(report, ensure_ascii=False, indent=1), encoding="utf-8")
        print("REPORT " + json.dumps(report, ensure_ascii=False, indent=1))
        return 3
    report["banner_press"] = press(banner)
    log("нажал баннер «Продолжить»")
    time.sleep(2.0)
    snap = dump(win)
    report["after_banner"] = {"step": step_of(snap), "controls": [c["name"] for c in snap["controls"]],
                              "toasts": snap["toasts"]}
    log(f"после баннера шаг: {report['after_banner']['step']}")

    clicks = [
        ("autostart", "Автозапуск", "wizard-steps-live-autostart.png", 3.4),
        ("verify", "Проверка", "wizard-steps-live-verify.png", 2.4),
        ("back", "Назад", SHOT_MAIN, 2.4),
    ]
    report["clicks"] = []
    for key, label, shot_name, wait in clicks:
        ctrl = find_button(win, label)
        if ctrl is None:
            report["clicks"].append({"key": key, "error": f"кнопка «{label}» не найдена"})
            log(f"кнопка «{label}» не найдена")
            continue
        how = press(ctrl)
        log(f"нажал «{label}» ({how})")
        time.sleep(1.1)  # тост живёт 3.5 с — ловим его до снимка
        snap = dump(win)
        entry = {
            "key": key, "label": label, "press": how,
            "step": step_of(snap),
            "controls": [c["name"] for c in snap["controls"]],
            "labels": snap["labels"][:30],
            "toasts": snap["toasts"],
            "shot": shot(win, shot_name),
        }
        for toast in entry["toasts"]:
            toast["pixels"] = toast_pixels(toast)
        log(f"  шаг: {entry['step']}, тосты: {[t['name'] for t in entry['toasts']]}")
        time.sleep(max(0.0, wait - 1.1))
        snap = dump(win)
        entry["step_after_wait"] = step_of(snap)
        entry["controls_after_wait"] = [c["name"] for c in snap["controls"]]
        entry["toasts_after_wait"] = snap["toasts"]
        log(f"  шаг через {wait} с: {entry['step_after_wait']}")
        report["clicks"].append(entry)

    report["finished"] = time.strftime("%Y-%m-%d %H:%M:%S")
    REPORT.write_text(json.dumps(report, ensure_ascii=False, indent=1), encoding="utf-8")
    print("REPORT " + json.dumps(report, ensure_ascii=False, indent=1))
    return 0


if __name__ == "__main__":
    sys.exit(main())
