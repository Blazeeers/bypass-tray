"""Живая проверка навигации мастера в отдельном окне WebPanel.

Ставит мастер на шаг «Стратегия», кликает «Назад» и «Далее», читает шаг и
бейдж компонентов в двух состояниях снимка zapret и снимает окно. Затем
проверяет клики по шагам-индикаторам: вперёд с «Компонентов» и назад с
«Автозапуска».

Запуск: .venv\\Scripts\\python.exe tools\\wizard_probe.py
Окно своё: HWND ищется по PID процесса, живое окно трея не трогается.
Состояние мастера — только в памяти, ``config.save_state`` подменён на
заглушку: файл ``state.json`` не пишется.
"""

from __future__ import annotations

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

from bypass_tray import api as api_module  # noqa: E402
from bypass_tray import config, runtime, web_window  # noqa: E402
import web_smoke  # noqa: E402

TITLE = web_smoke.TITLE
OUT_DIR = TOOLS / "out"
OUT_NAME = "wizard-nav.png"
TOTAL_TIMEOUT = 90.0

#: Шаг «Компоненты» читает status.zapret_state. Снимок подменяем на ходу:
#: сеть не нужна, зато проверяются оба вида бейджа.
ZAPRET_STATE: dict = {
    "installed": True,
    "core": "v2",
    "tag": "2.0.0",
    "latest": "2.0.0",
    "update_available": False,
    "checked_at": time.time(),
    "stale": False,
}

#: Вызовы save_state в этом прогоне: пишем только в память, не на диск.
SAVE_STATE_CALLS = 0


def set_zapret_state(**fields) -> None:
    ZAPRET_STATE.update(fields)


def _fake_zapret_state(cfg=None, blocking=True) -> dict:
    return dict(ZAPRET_STATE)


def _fake_save_state(state) -> bool:
    global SAVE_STATE_CALLS
    SAVE_STATE_CALLS += 1
    return True


# web_smoke на импорте тоже подменяет _zapret_state — наш вариант ставим после.
api_module.Api._zapret_state = staticmethod(_fake_zapret_state)
config.save_state = _fake_save_state


class FakeApp(web_smoke.FakeApp):
    """Заготовка web_smoke + реальный конфиг и wizard-состояние в памяти."""

    def __init__(self) -> None:
        super().__init__()
        self.cfg = config.load_config()
        self.state = {"wizard": {"schema": 1, "step": "strategy",
                                 "done_at": 0.0, "skipped": [], "results": {}}}


def _window_rect(hwnd):
    from ctypes import wintypes

    user32 = ctypes.windll.user32
    user32.GetWindowRect.argtypes = [wintypes.HWND,
                                     ctypes.POINTER(wintypes.RECT)]
    rect = wintypes.RECT()
    if not user32.GetWindowRect(hwnd, ctypes.byref(rect)):
        return None
    return (rect.left, rect.top, rect.right, rect.bottom)


def own_window() -> int:
    """Самое большое видимое окно верхнего уровня этого процесса; 0 — нет."""
    from ctypes import wintypes

    user32 = ctypes.windll.user32
    enum_proc = ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p,
                                   ctypes.c_void_p)
    found: list[tuple[int, int]] = []
    pid = os.getpid()

    def callback(hwnd, _lparam):
        owner = wintypes.DWORD()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(owner))
        if owner.value != pid or not user32.IsWindowVisible(hwnd):
            return True
        rect = _window_rect(hwnd)
        if not rect:
            return True
        area = (rect[2] - rect[0]) * (rect[3] - rect[1])
        if area > 0:
            found.append((area, int(hwnd)))
        return True

    user32.EnumWindows(enum_proc(callback), 0)
    found.sort(reverse=True)
    return found[0][1] if found else 0


def grab_window(name: str = OUT_NAME) -> str:
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    target = OUT_DIR / name
    hwnd = own_window()
    if not hwnd:
        return "ошибка: окно своего процесса не найдено"
    try:
        from PIL import ImageGrab
    except ImportError:
        return "пропущен: Pillow недоступен"
    web_smoke.set_topmost(hwnd, True)
    time.sleep(0.5)
    try:
        bbox = _window_rect(hwnd)
        if bbox is None:
            return "ошибка: GetWindowRect вернул пусто"
        image = ImageGrab.grab(bbox=bbox)
        image.save(target)
    except Exception as exc:  # noqa: BLE001
        return f"ошибка захвата: {type(exc).__name__}: {exc}"
    finally:
        web_smoke.set_topmost(hwnd, False)
    return f"ok: {target} {image.size[0]}x{image.size[1]}, ImageGrab по GetWindowRect"


def eval_json(window, script: str):
    raw = web_smoke.safe_eval(window, script)
    try:
        return json.loads(raw) if isinstance(raw, str) else {"raw": raw}
    except ValueError:
        return {"raw": raw}


def current_step(window):
    return web_smoke.safe_eval(
        window,
        "(document.querySelector('.wizard-step.is-current "
        ".wizard-step__title') || {}).textContent || null")


def wait_step(window, want: str, timeout: float = 12.0):
    deadline = time.time() + timeout
    value = None
    while time.time() < deadline:
        value = current_step(window)
        if value == want:
            return value
        time.sleep(0.15)
    return value


COMPONENTS_JS = (
    "JSON.stringify((function(){"
    "var kv=[...document.querySelectorAll('#wizard-body .kv')];"
    "var badges=kv.map(function(row){"
    "var b=row.querySelector('.badge');var s=b?getComputedStyle(b):null;"
    "return {name:(row.querySelector('span')||{}).textContent||'',"
    " text:b?b.textContent:null, cls:b?b.className:null,"
    " color:s?s.color:null, bg:s?s.backgroundColor:null};});"
    "return {step:(document.querySelector('.wizard-step.is-current "
    ".wizard-step__title')||{}).textContent||null,"
    " badges:badges,"
    " has_next:!!document.querySelector('#wizard-body [data-act=\"next\"]'),"
    " buttons:[...document.querySelectorAll('#wizard-body [data-act]')]"
    ".map(function(b){return b.dataset.act;})};})())")


def components_state(window) -> dict:
    return eval_json(window, COMPONENTS_JS)


def click(window, act: str) -> None:
    web_smoke.safe_eval(
        window,
        "var b=document.querySelector('#wizard-body [data-act=\"%s\"]');"
        "if(b)b.click();" % act)


def click_step(window, step_id: str) -> None:
    web_smoke.safe_eval(
        window,
        "var b=document.querySelector('.wizard-step[data-step=\"%s\"]');"
        "if(b)b.click();" % step_id)


def toast_state(window) -> dict:
    return eval_json(
        window,
        "JSON.stringify((function(){"
        "var t=document.getElementById('toast');"
        "return t?{text:t.textContent,cls:t.className,hidden:!!t.hidden}"
        ":null;})())")


def set_wizard_step(app, step: str) -> None:
    """Поставить шаг мастеру в памяти прогона (на диск не пишется)."""
    state = app.state.get("wizard")
    if not isinstance(state, dict):
        state = {"schema": 1, "step": step, "done_at": 0.0,
                 "skipped": [], "results": {}}
        app.state["wizard"] = state
    state["step"] = step


def zapret_badge(state: dict) -> dict:
    for item in state.get("badges") or []:
        if item.get("name") == "zapret":
            return item
    return {}


def drive(panel, app, results: dict, done: threading.Event) -> None:
    window = None
    try:
        window = web_smoke.wait_window(panel, 20.0)
        if window is None:
            results["error"] = "окно не создалось за 20 с"
            return
        panel.open()
        time.sleep(1.2)
        results["bridge_ready"] = web_smoke.wait_api(window, 20.0)
        if not results["bridge_ready"]:
            results["error"] = "мост pywebview.api не появился"
            return

        # Открыть мастер: стартовое состояние — шаг «Стратегия».
        web_smoke.goto(window, "wizard", settle=1.2)
        results["initial_step"] = wait_step(window, "Стратегия")

        # «Назад» → «Компоненты»: шаг, бейдж, кнопка «Далее».
        click(window, "back")
        results["after_back_step"] = wait_step(window, "Компоненты")
        results["components_last"] = components_state(window)
        results["badge_last"] = zapret_badge(results["components_last"])
        results["screenshot_nav"] = grab_window()

        # «Далее» → снова «Стратегия».
        click(window, "next")
        results["after_next_step"] = wait_step(window, "Стратегия")

        # Второе состояние бейджа: доступно обновление. «Назад» заново
        # перечитывает get_wizard, поэтому подмены снимка достаточно.
        set_zapret_state(update_available=True, latest="2.0.1", tag="2.0.0")
        click(window, "back")
        results["after_back_step_update"] = wait_step(window, "Компоненты")
        results["components_update"] = components_state(window)
        results["badge_update"] = zapret_badge(results["components_update"])

        # Повторный вход: экран размонтируется и монтируется заново.
        # Старый обработчик на общем #view не должен пережить уход, иначе
        # «Назад» достанется ему и шаг визуально не сдвинется.
        web_smoke.goto(window, "dashboard", settle=1.0)
        web_smoke.goto(window, "wizard", settle=1.2)
        results["reenter_first_step"] = wait_step(window, "Компоненты")
        click(window, "next")
        results["reenter_first_next"] = wait_step(window, "Стратегия")

        web_smoke.goto(window, "dashboard", settle=1.0)
        web_smoke.goto(window, "wizard", settle=1.2)
        results["reenter_second_step"] = wait_step(window, "Стратегия")
        click(window, "back")
        results["reenter_second_back"] = wait_step(window, "Компоненты")

        # Шаги-индикаторы. Клик по «4 Автозапуск» с «Компонентов»: три
        # wizard_next подряд (components→strategy→verify→autostart) должны
        # сменить шаг без тоста об ошибке.
        results["steps_from_components"] = wait_step(window, "Компоненты")
        click_step(window, "autostart")
        results["after_step4_step"] = wait_step(window, "Автозапуск", 8.0)
        results["after_step4_toast"] = toast_state(window)
        results["screenshot"] = grab_window("wizard-steps-clickable.png")

        # Клик по «1 Компоненты» с «Автозапуска»: wizard_back трижды.
        set_wizard_step(app, "autostart")
        web_smoke.goto(window, "dashboard", settle=1.0)
        web_smoke.goto(window, "wizard", settle=1.2)
        results["steps_from_autostart"] = wait_step(window, "Автозапуск")
        click_step(window, "components")
        results["after_step1_step"] = wait_step(window, "Компоненты")
        results["after_step1_toast"] = toast_state(window)

        results["errors"] = web_smoke.safe_eval(
            window, "JSON.stringify(window.__bypassErrors || [])")
        results["save_state_calls"] = SAVE_STATE_CALLS
    finally:
        if window is not None:
            try:
                panel._destroying = True
                window.destroy()
                results["destroy"] = "ok"
            except Exception as exc:  # noqa: BLE001
                results["destroy"] = f"{type(exc).__name__}: {exc}"
        done.set()


def checks(results: dict) -> dict:
    last = results.get("badge_last") or {}
    update = results.get("badge_update") or {}
    step4_cls = str((results.get("after_step4_toast") or {}).get("cls") or "")
    step1_cls = str((results.get("after_step1_toast") or {}).get("cls") or "")
    return {
        "initial_strategy": results.get("initial_step") == "Стратегия",
        "back_to_components": results.get("after_back_step") == "Компоненты",
        "next_present": bool((results.get("components_last") or {}).get("has_next")),
        "badge_last_ok": (last.get("cls") == "badge badge--ok"
                          and last.get("text") == "zapret 2.0.0 — последняя версия"),
        "back_to_strategy": results.get("after_next_step") == "Стратегия",
        "badge_update_warn": (update.get("cls") == "badge badge--warn"
                              and update.get("text") == "есть обновление: 2.0.0 → 2.0.1"),
        "reenter_first_components": results.get("reenter_first_step") == "Компоненты",
        "reenter_first_next": results.get("reenter_first_next") == "Стратегия",
        "reenter_second_strategy": results.get("reenter_second_step") == "Стратегия",
        "reenter_second_back": results.get("reenter_second_back") == "Компоненты",
        # Клик по «4 Автозапуск» с «Компонентов»: шаг обязан смениться,
        # тоста ошибки быть не должно (остаточный успешный тост допустим).
        "step4_from_components": (
            results.get("steps_from_components") == "Компоненты"
            and results.get("after_step4_step") in ("Проверка", "Автозапуск")
            and "toast--error" not in step4_cls),
        "step4_no_error_toast": "toast--error" not in step4_cls,
        "step4_screenshot": str(results.get("screenshot") or "").startswith(
            "ok:")
        and results.get("screenshot", "").find("wizard-steps-clickable.png") > 0,
        # Клик по «1 Компоненты» с «Автозапуска» возвращает на первый шаг.
        "step1_from_autostart": (results.get("steps_from_autostart") == "Автозапуск"
                                 and results.get("after_step1_step") == "Компоненты"
                                 and "toast--error" not in step1_cls),
        "no_errors": (results.get("errors") in (None, "[]")),
    }


def main() -> int:
    try:
        sys.stdout.reconfigure(encoding="utf-8")
    except (AttributeError, ValueError):
        pass
    runtime.enable_dpi_awareness()

    app = FakeApp()
    panel = web_window.WebPanel(app)
    results: dict = {"is_web": bool(getattr(panel, "is_web", False))}
    done = threading.Event()

    def bail() -> None:
        print(f"WIZARD TIMEOUT: окно не закрылось за {TOTAL_TIMEOUT:.0f} с",
              flush=True)
        os._exit(2)

    timer = threading.Timer(TOTAL_TIMEOUT, bail)
    timer.daemon = True
    timer.start()

    thread = threading.Thread(target=drive, args=(panel, app, results, done),
                              daemon=True, name="wizard-probe")
    thread.start()

    print("WIZARD START: panel.run() в главном потоке", flush=True)
    panel.run()
    timer.cancel()
    results["checks"] = checks(results)
    results["ok"] = all(results["checks"].values())
    print("WIZARD run() вернулся, last_error="
          f"{panel.last_error!r}", flush=True)
    print("WIZARD RESULTS " + json.dumps(results, ensure_ascii=False,
                                         default=str), flush=True)
    sys.stdout.flush()
    os._exit(0 if results["ok"] else 3)


if __name__ == "__main__":
    raise SystemExit(main())
