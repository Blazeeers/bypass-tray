"""Живая проверка мастера в настоящем окне «Обходы» через UI Automation.

Окно принадлежит повышенному процессу, поэтому скрипт нужно запускать
тоже с правами администратора. Сценарий: поднять окно, при необходимости
вернуться на «Главную», нажать баннер «Продолжить», на шаге «Стратегия»
проверить «Назад», вернуться на «Компоненты» и проверить «Далее».
Скриншоты — tools\\out\\.

Запуск (повышенный):
    python tools\\wizard_live.py
"""
from __future__ import annotations

import json
import sys
import time
from pathlib import Path

TITLE = "Обходы"
OUT = Path(__file__).resolve().parent / "out"
OUT.mkdir(parents=True, exist_ok=True)


def log(msg: str) -> None:
    print(f"[{time.strftime('%H:%M:%S')}] {msg}", flush=True)


def walk(ctrl, depth: int = 0, maxdepth: int = 30):
    """Рекурсивный обход: WebView2 прячет кнопки на глубине 5+."""
    if depth > maxdepth:
        return
    for child in ctrl.GetChildren():
        yield child, depth + 1
        yield from walk(child, depth + 1, maxdepth)


def inventory(win, limit: int = 120) -> list[dict]:
    """Все именованные интерактивные контролы (кнопки, ссылки, вкладки)."""
    kinds = {"ButtonControl", "HyperlinkControl", "ListItemControl",
             "TabItemControl", "MenuItemControl"}
    found = []
    for c, depth in walk(win):
        try:
            ct = c.ControlTypeName
            if ct in kinds:
                name = (c.Name or "").strip()
                if name and name not in ("Свернуть", "Развернуть", "Закрыть"):
                    r = c.BoundingRectangle
                    found.append({"type": ct, "name": name, "depth": depth,
                                  "enabled": bool(c.IsEnabled),
                                  "offscreen": bool(c.IsOffscreen),
                                  "rect": [r.left, r.top, r.right, r.bottom]})
        except Exception:
            pass
        if len(found) >= limit:
            break
    return found


def find(win, text: str):
    for c, _ in walk(win):
        try:
            if (c.Name or "").strip() == text and c.ControlTypeName in (
                    "ButtonControl", "HyperlinkControl", "ListItemControl",
                    "TabItemControl"):
                return c
        except Exception:
            pass
    return None


def press(ctrl) -> str:
    try:
        ctrl.GetInvokePattern().Invoke()
        return "invoke"
    except Exception as exc:
        log(f"invoke failed ({exc!r}), fallback Click")
        ctrl.Click(simulateMove=False)
        return "click"


def shot(win, name: str) -> dict:
    from PIL import ImageGrab

    r = win.BoundingRectangle
    img = ImageGrab.grab(bbox=(r.left, r.top, r.right, r.bottom))
    path = OUT / name
    img.save(path)
    return {"path": str(path), "size": list(img.size)}


def names(items) -> list[str]:
    return [i["name"] for i in items]


def main() -> int:
    import uiautomation as auto

    report: dict = {}
    win = auto.WindowControl(searchDepth=1, Name=TITLE)
    if not win.Exists(3, 1):
        log("окно не найдено")
        return 2
    log(f"hwnd={win.NativeWindowHandle} pid={win.ProcessId}")

    win.SetActive()
    try:
        win.SetTopmost(True)
        time.sleep(0.4)
        win.SetTopmost(False)
    except Exception as exc:
        log(f"SetTopmost: {exc!r}")
    time.sleep(1.0)

    inv = inventory(win)
    report["initial"] = names(inv)
    log(f"стартовый экран: {names(inv)}")

    if "Продолжить" not in names(inv):
        home = find(win, "Главная")
        if home is None:
            report["error"] = "нет ни баннера «Продолжить», ни пункта «Главная»"
            print("REPORT " + json.dumps(report, ensure_ascii=False, indent=1))
            return 3
        report["home_press"] = press(home)
        log("вернулся на «Главную»")
        time.sleep(1.8)
        inv = inventory(win)
        report["dashboard"] = names(inv)
        log(f"главная: {names(inv)}")

    go = find(win, "Продолжить")
    if go is None:
        report["error"] = "нет кнопки «Продолжить» (баннер мастера)"
        print("REPORT " + json.dumps(report, ensure_ascii=False, indent=1))
        return 3
    report["banner_press"] = press(go)
    log("нажал баннер «Продолжить»")
    time.sleep(2.2)

    inv = inventory(win)
    report["strategy_buttons"] = names(inv)
    log(f"шаг «Стратегия»: {names(inv)}")
    report["strategy_has_back"] = "Назад" in names(inv)
    report["strategy_shot"] = shot(win, "wizard-final-strategy.png")

    back = find(win, "Назад")
    if back is not None and back.IsEnabled:
        report["back_press"] = press(back)
        log("нажал «Назад»")
        time.sleep(2.2)
        inv = inventory(win)
        report["components_buttons"] = names(inv)
        log(f"шаг «Компоненты»: {names(inv)}")
        report["components_has_next"] = "Далее" in names(inv)
        report["final_shot"] = shot(win, "wizard-final.png")

        nxt = find(win, "Далее")
        if nxt is not None and nxt.IsEnabled:
            report["next_press"] = press(nxt)
            log("нажал «Далее» — вернулся на «Стратегию»")
            time.sleep(2.2)
            report["after_next"] = names(inventory(win))
    else:
        report["error"] = "нет активной кнопки «Назад» на шаге «Стратегия»"

    print("REPORT " + json.dumps(report, ensure_ascii=False, indent=1))
    ok = report.get("strategy_has_back") and report.get("components_has_next")
    return 0 if ok else 4


if __name__ == "__main__":
    sys.exit(main())
