"""Снимок диалога экспорта профилей в собственном окне (FakeApp).

Живой трей без своих профилей экспорт не открывает (тост «нечего»), а конфиг
пользователя трогать нельзя. Поэтому окно поднимается отдельно, с фейковым
приложением, и в его памяти — один валидный свой профиль через боевой
``custom_profiles.import_text``. Службы (zapret/Xray) не запускаются.

Запуск: .venv\\Scripts\\python.exe -u tools\\export_dialog_shot.py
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

import web_smoke as smoke  # noqa: E402
from bypass_tray import custom_profiles, runtime, web_window  # noqa: E402


def main() -> int:
    try:
        sys.stdout.reconfigure(encoding="utf-8")
    except (AttributeError, ValueError):
        pass
    runtime.enable_dpi_awareness()

    app = smoke.FakeApp()
    seed = [{
        "title": "Экспорт-тест",
        "note": "временный профиль для снимка диалога",
        "path": "vpn",
        "domains": ["example.org"],
        "ports": {},
    }]
    imported = custom_profiles.import_text(
        dict(app.cfg), json.dumps(seed, ensure_ascii=False))
    if imported.get("cfg"):
        app.cfg = imported["cfg"]

    panel = web_window.WebPanel(app)
    results: dict = {}
    done = threading.Event()

    def drive() -> None:
        window = None
        try:
            window = smoke.wait_window(panel, 20.0)
            if window is None:
                results["error"] = "окно не создалось"
                return
            panel.open()
            time.sleep(1.0)
            if not smoke.wait_api(window, 20.0):
                results["error"] = "мост pywebview.api не появился"
                return
            window.resize(1040, 980)
            time.sleep(1.2)
            smoke.goto(window, "profiles", settle=2.2)
            results["cards"] = smoke.safe_eval(
                window,
                "document.querySelectorAll('.profile-card, [data-profile]').length")
            results["export_btn"] = smoke.safe_eval(
                window, "!!document.getElementById('profiles-export')")
            smoke.safe_eval(
                window, "document.getElementById('profiles-export').click()")
            time.sleep(1.8)
            results["dialog_open"] = smoke.safe_eval(
                window,
                "(function(){var d=document.getElementById('profile-export');"
                "return d?d.open:null;})()")
            results["buttons"] = smoke.safe_eval(
                window,
                "JSON.stringify([...document.querySelectorAll("
                "'#profile-export .dialog__actions button')]"
                ".map(function(b){return b.textContent.trim();}))")
            results["shot"] = smoke.grab_screenshot("profiles-export-file.png")
        finally:
            if window is not None:
                try:
                    panel._destroying = True
                    window.destroy()
                    results["destroy"] = "ok"
                except Exception as exc:  # noqa: BLE001
                    results["destroy"] = f"{type(exc).__name__}: {exc}"
            done.set()

    thread = threading.Thread(target=drive, daemon=True)
    thread.start()

    def bail() -> None:
        print("EXPORT SHOT TIMEOUT", flush=True)
        os._exit(2)

    timer = threading.Timer(60.0, bail)
    timer.daemon = True
    timer.start()

    panel.run()
    timer.cancel()
    print("EXPORT SHOT " + json.dumps(results, ensure_ascii=False, default=str),
          flush=True)
    sys.stdout.flush()
    os._exit(0 if results.get("dialog_open") and not results.get("error") else 3)


if __name__ == "__main__":
    raise SystemExit(main())
