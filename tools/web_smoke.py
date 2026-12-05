"""Живой смоук WebPanel: окно, JS-мост, снимок дашборда, скриншот.

Запускается вручную: .venv\\Scripts\\python.exe tools\\web_smoke.py
Окно может мигнуть — это нормально. При зависании процесс выходит через 35 с.
"""

from __future__ import annotations

import ctypes
import json
import os
import sys
import threading
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import api as api_module  # noqa: E402
from bypass_tray import runtime, web_window  # noqa: E402

TITLE = "Обходы"
OUT_DIR = Path(__file__).resolve().parent / "out"
TOTAL_TIMEOUT = 60.0

#: Плитка «обход DPI» читает snap.zapret_state. Снимок подменяем на ходу:
#: сеть и GitHub в смоуке не нужны, зато проходятся все варианты плитки.
ZAPRET_STATE: dict = {
    "installed": True,
    "core": "v2",
    "tag": "v0.9.3",
    "latest": "v1.0.0",
    "update_available": True,
    "checked_at": time.time(),
    "stale": False,
}


def set_zapret_state(**fields) -> None:
    """Подменить снимок версии; дашборд подхватит его следующим опросом."""
    ZAPRET_STATE.update(fields)


def _fake_zapret_state(cfg=None, blocking=True) -> dict:
    return dict(ZAPRET_STATE)


api_module.Api._zapret_state = staticmethod(_fake_zapret_state)

#: Адресаты второго уровня схемы: путь задан снимком, а не сетью.
DESTINATIONS: list[dict] = [
    {"id": "youtube", "title": "YouTube", "path": "vpn", "status": "ok",
     "detail": "видео открывается", "rule": "youtube_via_vpn", "flags": {}},
    {"id": "discord", "title": "Discord", "path": "zapret", "status": "ok",
     "detail": "открывается", "rule": "zapret", "flags": {}},
    {"id": "telegram", "title": "Telegram", "path": "tgws", "status": "ok",
     "detail": "локальный мост", "rule": "tgws", "flags": {}},
    {"id": "blocked", "title": "Заблокированные сайты", "path": "vpn",
     "status": "ok", "detail": "43 домена через VPN", "rule": "vpn", "flags": {}},
    {"id": "other", "title": "Остальные сайты", "path": "direct", "status": "ok",
     "detail": "напрямую", "rule": "direct", "flags": {}},
]


def _fake_destinations(self, cfg, report, tun_state, status_state) -> list[dict]:
    return [dict(item) for item in DESTINATIONS]


api_module.Api._destinations = _fake_destinations


class FakeApp:
    """Ровно те поля, которые читают ``Api.snapshot`` и дашборд."""

    def __init__(self) -> None:
        self.cfg = {"ui_engine": "web", "theme_mode": "dark",
                    "scenario_id": "games"}
        self.state = {}
        self.status = {
            "zapret": {"running": True, "dir": "C:\\Zapret",
                       "strategy": "general-alt.bat", "core": "v2",
                       "bats": [], "as_service": False},
            "tgwsproxy": {"running": True, "port": 1443, "listening": True},
            "telegram": {"mode": "tgws", "endpoint": "127.0.0.1:1443"},
            "admin": False,
            "routing_mode": "blocked",
            "system_proxy": True,
            "bypass": ["localhost"],
        }
        self.proxy = {"running": True, "busy": False, "server": "Тест-сервер",
                      "host": "example.org", "latency": 42, "port": 10818,
                      "message": "подключено"}
        self.busy: dict = {}
        self.health_report = {"verdict": "ok", "level": "ok",
                             "checked": time.time(), "items": []}
        self._level = "ok"
        self.servers = [{"name": "Тест-сервер", "host": "example.org",
                         "port": 443, "latency": 42}]
        self.sweep = {"running": False, "message": ""}
        self.updates_report: dict = {}
        self.updated_at = time.time()
        self._servers_loading = False
        self.health_running = False
        self._shutting_down = False

    def set_proxy(self, enable: bool) -> None:
        self.proxy["running"] = bool(enable)

    def run_health(self) -> bool:
        return True

    def stop(self) -> None:
        self._shutting_down = True


SWP_NOSIZE = 0x0001
SWP_NOMOVE = 0x0002
HWND_TOPMOST = -1
HWND_NOTOPMOST = -2


def _own_windows() -> list:
    """Видимые top-level окна этого процесса (EnumWindows + PID)."""
    from ctypes import wintypes

    user32 = ctypes.windll.user32
    pid = os.getpid()
    found: list = []

    enum_proc = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND,
                                   wintypes.LPARAM)

    def callback(hwnd, _lparam):
        owner = wintypes.DWORD()
        user32.GetWindowThreadProcessId(wintypes.HWND(hwnd),
                                        ctypes.byref(owner))
        if owner.value == pid and user32.IsWindowVisible(hwnd):
            found.append(int(hwnd))
        return True

    user32.EnumWindows(enum_proc(callback), 0)
    return found


def _window_title(hwnd) -> str:
    from ctypes import wintypes

    user32 = ctypes.windll.user32
    user32.GetWindowTextLengthW.argtypes = [wintypes.HWND]
    user32.GetWindowTextW.argtypes = [wintypes.HWND, wintypes.LPWSTR,
                                      ctypes.c_int]
    length = user32.GetWindowTextLengthW(wintypes.HWND(hwnd))
    if length <= 0:
        return ""
    buf = ctypes.create_unicode_buffer(length + 1)
    user32.GetWindowTextW(wintypes.HWND(hwnd), buf, length + 1)
    return buf.value


def find_window(title: str):
    """HWND своего окна по заголовку. Чужое окно с тем же заголовком не берём."""
    own = _own_windows()
    if not own:
        raise RuntimeError(
            f"окно своего PID {os.getpid()} не найдено: "
            "ни одного видимого top-level окна у процесса")
    for hwnd in own:
        if _window_title(hwnd) == title:
            return hwnd
    titles = ", ".join(repr(_window_title(h)) for h in own)
    raise RuntimeError(
        f"окно своего PID {os.getpid()} с заголовком {title!r} не найдено; "
        f"свои окна: {titles}")


def window_bbox(hwnd):
    try:
        from ctypes import wintypes

        user32 = ctypes.windll.user32
        user32.GetWindowRect.argtypes = [wintypes.HWND,
                                         ctypes.POINTER(wintypes.RECT)]
        rect = wintypes.RECT()
        if not user32.GetWindowRect(hwnd, ctypes.byref(rect)):
            return None
        return (rect.left, rect.top, rect.right, rect.bottom)
    except Exception:  # noqa: BLE001
        return None


def set_topmost(hwnd, on: bool) -> None:
    """Поднять окно над соседями на время скриншота (ImageGrab снимает экран)."""
    try:
        user32 = ctypes.windll.user32
        user32.ShowWindow(hwnd, 9)  # SW_RESTORE
        user32.BringWindowToTop(hwnd)
        user32.SetForegroundWindow(hwnd)
        user32.SetWindowPos.argtypes = [ctypes.c_void_p, ctypes.c_void_p,
                                        ctypes.c_int, ctypes.c_int,
                                        ctypes.c_int, ctypes.c_int,
                                        ctypes.c_uint]
        flag = HWND_TOPMOST if on else HWND_NOTOPMOST
        user32.SetWindowPos(hwnd, ctypes.c_void_p(flag), 0, 0, 0, 0,
                            SWP_NOMOVE | SWP_NOSIZE)
    except Exception:  # noqa: BLE001
        pass


def grab_screenshot(name: str = "dashboard.png") -> str:
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    target = OUT_DIR / name
    try:
        from PIL import ImageGrab
    except ImportError:
        return "пропущен: Pillow недоступен"
    hwnd = find_window(TITLE)
    bbox = window_bbox(hwnd)
    if not bbox:
        raise RuntimeError(f"GetWindowRect не дал прямоугольник для HWND {hwnd}")
    set_topmost(hwnd, True)
    time.sleep(0.4)
    try:
        image = ImageGrab.grab(bbox=bbox)
        image.save(target)
    except Exception as exc:  # noqa: BLE001
        return f"ошибка захвата: {type(exc).__name__}: {exc}"
    finally:
        set_topmost(hwnd, False)
    return (f"ok: {target} {image.size[0]}x{image.size[1]}, "
            f"окно своего PID {os.getpid()}, ImageGrab по GetWindowRect")


def safe_eval(window, script: str):
    try:
        value = window.evaluate_js(script)
        return value
    except Exception as exc:  # noqa: BLE001
        return f"<{type(exc).__name__}: {exc}>"


def async_eval(window, script: str, timeout: float = 10.0):
    """Промис из JS отдаётся только через callback ``evaluate_js``."""
    box: dict = {}
    event = threading.Event()

    def callback(value) -> None:
        box["value"] = value
        event.set()

    try:
        window.evaluate_js(script, callback)
    except Exception as exc:  # noqa: BLE001
        return f"<{type(exc).__name__}: {exc}>"
    if not event.wait(timeout):
        return "<таймаут промиса>"
    return box.get("value")


def wait_window(panel, timeout: float):
    deadline = time.time() + timeout
    while time.time() < deadline:
        window = getattr(panel, "_window", None)
        if window is not None:
            return window
        time.sleep(0.1)
    return None


def wait_api(window, timeout: float) -> bool:
    deadline = time.time() + timeout
    while time.time() < deadline:
        ready = safe_eval(
            window,
            "!!(window.pywebview && window.pywebview.api && "
            "window.pywebview.api.snapshot)")
        if ready is True:
            return True
        time.sleep(0.25)
    return False


def goto(window, view: str, settle: float = 1.6) -> None:
    safe_eval(window, f"window.__bypassGoto({json.dumps(view)})")
    time.sleep(settle)


def zapret_tile(window) -> dict:
    """Плитка «обход DPI»: точка, бейдж, подробность, строка версии, data-go."""
    raw = safe_eval(
        window,
        "JSON.stringify((function(){"
        "var t=document.querySelector('.tile[data-service=\"zapret\"]');"
        "if(!t)return null;"
        "var n=t.querySelector('.tile__note');"
        "return {cls:t.className,"
        " dot:(t.querySelector('.dot')||{}).className||'',"
        " badge:(t.querySelector('.badge')||{}).textContent||'',"
        " detail:(t.querySelector('.tile__detail')||{}).textContent||'',"
        " note:n?n.textContent:null,"
        " note_cls:n?n.className:'',"
        " go:t.dataset.go||null};})())")
    try:
        return json.loads(raw) if isinstance(raw, str) else {"raw": raw}
    except ValueError:
        return {"raw": raw}


DEST_JS = (
    "JSON.stringify((function(){"
    "var map=document.querySelector('#dash-map');"
    "var svg=document.querySelector('#dash-lines');"
    "if(!map||!svg)return {ok:false};"
    "var base=map.getBoundingClientRect();"
    "var cards=[];"
    "document.querySelectorAll('.map-dest').forEach(function(c){"
    "var b=c.getBoundingClientRect();"
    "cards.push({id:c.dataset.dest,owner:c.dataset.owner,"
    "title:(c.querySelector('.map-dest__title')||{}).textContent||'',"
    "top:Math.round(b.top-base.top)});});"
    "var groups={};"
    "cards.forEach(function(c){groups[c.owner]=(groups[c.owner]||0)+1;});"
    "var vpn=document.querySelector('#dash-node-vpn');"
    "var p=svg.querySelector('path[data-link=\"youtube\"]');"
    "var line=null;"
    "if(vpn&&p){"
    "var vb=vpn.getBoundingClientRect();"
    "var m=/M\\s+([-\\d.]+)\\s+([-\\d.]+)/.exec(p.getAttribute('d')||'');"
    "if(m){"
    "var sx=parseFloat(m[1]),sy=parseFloat(m[2]);"
    "var right=vb.right-base.left,cy=(vb.top+vb.bottom)/2-base.top;"
    "line={start_x:+sx.toFixed(1),start_y:+sy.toFixed(1),"
    "node_right:+right.toFixed(1),node_cy:+cy.toFixed(1),"
    "dx:+(sx-right).toFixed(2),dy:+(sy-cy).toFixed(2)};}}"
    "return {ok:true,cards:cards,groups:groups,line:line,"
    "paths:svg.querySelectorAll('path[data-link]').length};"
    "})())")


def destinations_state(window) -> dict:
    raw = safe_eval(window, DEST_JS)
    try:
        return json.loads(raw) if isinstance(raw, str) else {"raw": raw}
    except ValueError:
        return {"raw": raw}


def screen_state(window) -> dict:
    """Состояние экрана: длина DOM, счётчики компонентов, ошибки страницы."""
    raw = safe_eval(window, "JSON.stringify({"
                            "view_len:document.getElementById('view').innerHTML.length,"
                            "title:document.getElementById('view-title').textContent,"
                            "cards:document.querySelectorAll('.profile-card').length,"
                            "diag:document.querySelectorAll('.diag-item').length,"
                            "journal:document.querySelectorAll('.journal-item').length,"
                            "empty:document.querySelectorAll('.empty').length})")
    errors = safe_eval(window, "JSON.stringify(window.__bypassErrors||[])")
    try:
        state = json.loads(raw) if isinstance(raw, str) else {}
    except ValueError:
        state = {}
    try:
        errs = json.loads(errors) if isinstance(errors, str) else []
    except ValueError:
        errs = []
    length = int(state.get("view_len") or 0)
    return {
        "title": state.get("title"),
        "view_len": length,
        "cards": state.get("cards"),
        "diag": state.get("diag"),
        "journal": state.get("journal"),
        "empty": state.get("empty"),
        "errors": errs,
        "ok": bool(length > 300 and not errs),
    }


def drive(panel, results: dict, done: threading.Event) -> None:
    window = None
    try:
        window = wait_window(panel, 20.0)
        if window is None:
            results["error"] = "окно не создалось за 20 с"
            return
        panel.open()
        time.sleep(1.0)
        results["bridge_ready"] = wait_api(window, 20.0)
        if not results["bridge_ready"]:
            results["error"] = "мост pywebview.api не появился"
            return
        results["typeof_snapshot"] = safe_eval(
            window, "typeof window.pywebview.api.snapshot")
        results["nav_items"] = safe_eval(
            window, "document.querySelectorAll('.nav__item').length")
        results["tiles"] = safe_eval(
            window, "document.querySelectorAll('.tile').length")
        results["map_chips"] = safe_eval(
            window,
            "JSON.stringify([...document.querySelectorAll('.map-chip')]"
            ".map(function(c){return c.textContent.trim();}))")
        results["dom"] = safe_eval(
            window,
            "JSON.stringify({ready:document.readyState,"
            " view:!!document.getElementById('view'),"
            " view_len:(document.getElementById('view')||{innerHTML:''})"
            ".innerHTML.length,"
            " module:!!document.querySelector('script[type=module]'),"
            " nav_active:document.querySelectorAll('.nav__item.is-active').length})")
        results["fetch_app_js"] = async_eval(
            window, "fetch('js/app.js').then(r=>r.status+' '+r.headers.get('content-type'))")
        results["errors"] = safe_eval(
            window, "JSON.stringify(window.__bypassErrors || [])")
        # Форма из ТЗ: top-level await в eval невалиден, ловим ошибку честно.
        results["snapshot_await_form"] = safe_eval(
            window,
            "window.__smoke = await window.pywebview.api.snapshot(); "
            "JSON.stringify({ok:true, keys:Object.keys(window.__smoke).slice(0,8)})")
        results["snapshot"] = async_eval(
            window,
            "window.pywebview.api.snapshot().then(function(r){"
            "window.__smoke=r;"
            "return JSON.stringify({ok:true, keys:Object.keys(r).slice(0,8),"
            " level:r.level, proxy_running:!!(r.proxy&&r.proxy.running),"
            " zapret_running:!!(r.status&&r.status.zapret&&r.status.zapret.running)"
            "});})")
        results["scenarios"] = safe_eval(
            window,
            "JSON.stringify({count:document.querySelectorAll('.scenario-chip').length,"
            " active:(document.querySelector('.scenario-chip.is-active')||{})"
            ".textContent || null})")
        results["wizard_banner"] = safe_eval(
            window,
            "var b=document.getElementById('dash-wizard');"
            "JSON.stringify({hidden:b.hidden,"
            " text:(b.querySelector('.banner__text')||{}).textContent || null})")
        results["toggle_check"] = safe_eval(
            window,
            "var b=document.querySelector('.map-chip');"
            "JSON.stringify({cls:b.className, text:b.textContent.trim(),"
            " bg:getComputedStyle(b).backgroundColor,"
            " border:getComputedStyle(b).borderTopColor})")
        time.sleep(0.8)
        results["screens"] = {}
        results["screens"]["dashboard"] = screen_state(window)
        results["screenshots"] = {"dashboard": grab_screenshot("dashboard.png")}

        # Схема подключения: узлы, SVG-линии и чипы в одном снимке.
        results["map"] = safe_eval(
            window,
            "JSON.stringify((function(){"
            "var q=function(s){return document.querySelector(s);};"
            "var t=function(s){var e=q(s);return e?e.textContent.trim()"
            ".replace(/\\s+/g,' '):null;};"
            "var svg=q('#dash-lines');"
            "return {"
            " nodes:document.querySelectorAll('.map-node').length,"
            " paths:document.querySelectorAll('#dash-lines path').length,"
            " viewbox:svg?svg.getAttribute('viewBox'):null,"
            " active:document.querySelectorAll('#dash-lines .is-active').length,"
            " wan:t('#dash-body-wan'),tun:t('#dash-body-tun'),"
            " direct:t('#dash-body-direct'),zapret:t('#dash-body-zapret'),"
            " vpn:t('#dash-body-vpn'),status:t('#dash-status'),"
            " chips:[...document.querySelectorAll('.map-chip')].map("
            "function(c){return {label:c.textContent.trim(),"
            " active:c.classList.contains('is-active'),"
            " disabled:c.disabled,"
            " area:getComputedStyle(c).gridArea};})};"
            "})())")
        # Обе темы: линии перечерчиваются по data-theme на html.
        safe_eval(window, "window.__bypassSetTheme('dark')")
        time.sleep(0.6)
        results["screenshots"]["map-dark"] = grab_screenshot("map-dark.png")
        safe_eval(window, "window.__bypassSetTheme('light')")
        time.sleep(0.6)
        results["screenshots"]["map-light"] = grab_screenshot("map-light.png")
        safe_eval(window, "window.__bypassSetTheme('dark')")
        time.sleep(0.4)

        # Колонка адресатов: карточки по path, линия youtube от правого края VPN.
        # Окно выше схемы целиком: иначе нижние карточки (YouTube) уходят за кадр.
        window.resize(1040, 980)
        time.sleep(0.8)
        safe_eval(window,
                  "document.getElementById('dash-map')"
                  ".scrollIntoView({block:'start'})")
        time.sleep(0.8)
        results["destinations"] = destinations_state(window)
        results["screenshots"]["map-destinations-dark"] = grab_screenshot(
            "map-destinations-dark.png")
        safe_eval(window, "window.__bypassSetTheme('light')")
        time.sleep(0.6)
        results["screenshots"]["map-destinations-light"] = grab_screenshot(
            "map-destinations-light.png")
        results["dest_errors"] = safe_eval(
            window, "JSON.stringify(window.__bypassErrors || [])")
        safe_eval(window, "window.__bypassSetTheme('dark')")
        window.resize(1040, 720)
        time.sleep(0.8)
        safe_eval(window,
                  "document.getElementById('view').scrollIntoView({block:'start'})")
        time.sleep(0.4)

        # Проблемный уровень: verdict и «Повторить» вместо «всё работает».
        panel.app._level = "degraded"
        panel.app.health_report = {"verdict": "обход не поднялся",
                                   "level": "degraded", "checked": time.time(),
                                   "items": []}
        panel.app.updated_at = time.time()
        time.sleep(2.4)
        results["status_warn"] = safe_eval(
            window,
            "JSON.stringify({text:document.getElementById('dash-status')"
            ".textContent.trim().replace(/\\s+/g,' '),"
            " retry:!!document.querySelector(\"#dash-status "
            "[data-action='health']\")})")
        panel.app._level = "ok"
        panel.app.health_report = {"verdict": "ok", "level": "ok",
                                   "checked": time.time(), "items": []}

        # Узкое окно: одна колонка, SVG-связи скрыты, чипы на всю ширину.
        window.resize(900, 720)
        time.sleep(1.0)
        results["map_narrow"] = safe_eval(
            window,
            "JSON.stringify({"
            " cols:getComputedStyle(document.querySelector('.map-grid'))"
            ".gridTemplateColumns,"
            " svg:getComputedStyle(document.getElementById('dash-lines')).display,"
            " area:getComputedStyle(document.getElementById('dash-node-direct'))"
            ".gridArea,"
            " chip:Math.round(document.getElementById('dash-chip-direct')"
            ".getBoundingClientRect().width)})")
        results["screenshots"]["map-narrow"] = grab_screenshot("map-narrow.png")
        window.resize(1040, 720)
        time.sleep(1.0)

        for view, shot in (("profiles", "profiles.png"),
                           ("diagnostics", "diagnostics.png"),
                           ("journal", "journal.png")):
            goto(window, view)
            results["screens"][view] = screen_state(window)
            results["screenshots"][view] = grab_screenshot(shot)

        # Фильтр профилей и инлайн-предупреждения (античиты/TUN).
        goto(window, "profiles")
        results["profiles_warns"] = safe_eval(
            window, "document.querySelectorAll('.inline-warn').length")
        safe_eval(window,
                  "document.querySelector(\"#profiles-filters [data-filter='games']\").click()")
        time.sleep(0.3)
        results["profiles_filter_games"] = safe_eval(
            window, "document.querySelectorAll('.profile-card').length")
        safe_eval(window,
                  "document.querySelector(\"#profiles-filters [data-filter='all']\").click()")

        # Пустое состояние журнала: поиск без совпадений даёт понятный экран.
        goto(window, "journal")
        safe_eval(window,
                  "var i=document.getElementById('journal-search');"
                  "i.value='нет-такой-записи';"
                  "i.dispatchEvent(new Event('input'));")
        time.sleep(0.3)
        results["journal_empty_state"] = safe_eval(
            window,
            "JSON.stringify({empty:document.querySelectorAll('#journal-list .empty').length,"
            " text:(document.querySelector('#journal-list .empty__title')||{})"
            ".textContent || null})")
        safe_eval(window,
                  "var i=document.getElementById('journal-search');"
                  "i.value='';i.dispatchEvent(new Event('input'));")

        # Настройки: 5 аккордеонов, раскрыты только первые два.
        goto(window, "settings", settle=1.8)
        results["screens"]["settings"] = screen_state(window)
        results["settings_before"] = safe_eval(
            window,
            "JSON.stringify({total:document.querySelectorAll('details[data-section]').length,"
            " open:[...document.querySelectorAll('details[data-section][open]')]"
            ".map(d=>d.dataset.section),"
            " advanced_open:document.querySelector(\"details[data-section='advanced']\").open,"
            " tun_visible:!!(document.querySelector(\"[data-advanced='tun']\")||{offsetParent:null})"
            ".offsetParent})")
        results["screenshots"]["settings"] = grab_screenshot("settings.png")
        # Раскрываем «Расширенные» и проверяем появление TUN/Droute.
        safe_eval(window,
                  "document.querySelector(\"details[data-section='advanced']\").open = true;"
                  "document.querySelector(\"details[data-section='advanced']\")"
                  ".scrollIntoView({block:'start'});")
        time.sleep(0.4)
        results["settings_advanced"] = safe_eval(
            window,
            "JSON.stringify({open:document.querySelector(\"details[data-section='advanced']\").open,"
            " tun:!!(document.querySelector(\"[data-advanced='tun']\")||{offsetParent:null})"
            ".offsetParent,"
            " droute:!!(document.querySelector(\"[data-advanced='droute']\")||{offsetParent:null})"
            ".offsetParent})")
        results["screenshots"]["settings-advanced"] = grab_screenshot("settings-advanced.png")

        # Мастер: индикатор из 4 шагов, текущий первый, кнопки на месте.
        goto(window, "wizard", settle=1.8)
        results["screens"]["wizard"] = screen_state(window)
        results["wizard"] = safe_eval(
            window,
            "JSON.stringify({steps:document.querySelectorAll('.wizard-step').length,"
            " current:(document.querySelector('.wizard-step.is-current "
            ".wizard-step__title')||{}).textContent || null,"
            " buttons:[...document.querySelectorAll('#wizard-body button[data-act]')]"
            ".map(b=>b.dataset.act),"
            " panel_len:document.getElementById('wizard-body').innerHTML.length})")
        results["screenshots"]["wizard"] = grab_screenshot("wizard.png")

        goto(window, "dashboard")
        results["screens"]["dashboard2"] = screen_state(window)
        results["screenshots"]["dashboard2"] = grab_screenshot("dashboard2.png")
        results["errors_final"] = safe_eval(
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

    app = FakeApp()
    panel = web_window.WebPanel(app)
    results: dict = {"is_web": bool(getattr(panel, "is_web", False))}
    done = threading.Event()

    def bail() -> None:
        print("SMOKE TIMEOUT: окно не закрылось за "
              f"{TOTAL_TIMEOUT:.0f} с", flush=True)
        os._exit(2)

    timer = threading.Timer(TOTAL_TIMEOUT, bail)
    timer.daemon = True
    timer.start()

    thread = threading.Thread(target=drive, args=(panel, results, done),
                              daemon=True, name="smoke-driver")
    thread.start()

    print("SMOKE START: panel.run() в главном потоке", flush=True)
    panel.run()
    timer.cancel()
    print("SMOKE run() вернулся, last_error="
          f"{panel.last_error!r}", flush=True)
    print("SMOKE RESULTS " + json.dumps(results, ensure_ascii=False,
                                        default=str), flush=True)
    code = 0
    screens = results.get("screens") or {}
    if not results.get("bridge_ready") or not all(
            screen.get("ok") for screen in screens.values()):
        code = 3
    sys.stdout.flush()
    os._exit(code)


if __name__ == "__main__":
    raise SystemExit(main())
