# -*- coding: utf-8 -*-
"""Снимки разделов «Обходы» 2.0.2 (dist-202c) для docs\\img.

Запускать ПОВЫШЕННЫМ (окно приложения тоже повышенное — иначе UIPI
блокирует ShowWindow/SetWindowPos/PrintWindow и UIA не видит дерево).

Сценарий: старт exe с временным --config-dir, обход сайдбара по UIA,
PrintWindow на каждую страницу, мастер от «Компонентов» до «Профилей»,
снимок серой кнопки «Далее» на шаге VPN, возврат тёмной темы, гашение
дерева процесса и чистка временного конфига. Отчёт — tools\\out\\shots.json.
"""

from __future__ import annotations

import ctypes
import json
import os
import shutil
import subprocess
import sys
import time
import traceback
from ctypes import wintypes
from pathlib import Path

import uiautomation as auto
from PIL import Image, ImageStat

ROOT = Path(r"F:\Plugins\bypass-tray")
OUT = ROOT / "tools" / "out"
DOCS = ROOT / "docs" / "img"
TMP = Path(os.environ.get("TEMP", r"C:\Windows\Temp"))
CFG = TMP / "bt-shots"
EXE = OUT / "dist-202c" / "Обходы" / "Обходы.exe"
REPORT = OUT / "shots.json"
VPN_SHOT = OUT / "wizard-vpn-disabled.png"

TITLE = "Обходы"
STALE_PID = 29380          # зависший экземпляр из прошлого прогона
KEEP_PIDS = (27060, 22824)  # рабочий трей и winws2 — не трогать

WIN_W, WIN_H = 1040, 1000
SIDE_XMAX = 240             # правый край сайдбара 232px + запас

PW_RENDERFULLCONTENT = 0x2
SWP_NOZORDER = 0x0004
SW_RESTORE = 9

u32 = ctypes.windll.user32
gdi32 = ctypes.windll.gdi32
u32.SetWindowPos.argtypes = [wintypes.HWND, wintypes.HWND, ctypes.c_int,
                             ctypes.c_int, ctypes.c_int, ctypes.c_int,
                             ctypes.c_uint]

TYPE_RANK = {"ButtonControl": 6, "HyperlinkControl": 6, "ListItemControl": 5,
             "TabItemControl": 5, "MenuItemControl": 5, "CheckBoxControl": 5,
             "ImageControl": 3, "TextControl": 2}


def log(msg: str) -> None:
    print(f"[{time.strftime('%H:%M:%S')}] {msg}", flush=True)


def safe(getter, default=None):
    try:
        return getter()
    except Exception:
        return default


class RECT(ctypes.Structure):
    _fields_ = [("left", ctypes.c_long), ("top", ctypes.c_long),
                ("right", ctypes.c_long), ("bottom", ctypes.c_long)]


class BITMAPINFOHEADER(ctypes.Structure):
    _fields_ = [("biSize", wintypes.DWORD), ("biWidth", ctypes.c_long),
                ("biHeight", ctypes.c_long),
                ("biPlanes", wintypes.WORD), ("biBitCount", wintypes.WORD),
                ("biCompression", wintypes.DWORD),
                ("biSizeImage", wintypes.DWORD),
                ("biXPelsPerMeter", ctypes.c_long),
                ("biYPelsPerMeter", ctypes.c_long),
                ("biClrUsed", wintypes.DWORD),
                ("biClrImportant", wintypes.DWORD)]


# 64-битные HWND/HDC не влезают в int по умолчанию — прототипы обязательны.
u32.GetWindowRect.argtypes = [wintypes.HWND, ctypes.POINTER(RECT)]
u32.GetWindowRect.restype = wintypes.BOOL
u32.GetWindowDC.argtypes = [wintypes.HWND]
u32.GetWindowDC.restype = wintypes.HDC
u32.PrintWindow.argtypes = [wintypes.HWND, wintypes.HDC, wintypes.UINT]
u32.PrintWindow.restype = wintypes.BOOL
u32.ReleaseDC.argtypes = [wintypes.HWND, wintypes.HDC]
u32.ReleaseDC.restype = ctypes.c_int
u32.SetWindowPos.restype = wintypes.BOOL
gdi32.CreateCompatibleDC.argtypes = [wintypes.HDC]
gdi32.CreateCompatibleDC.restype = wintypes.HDC
gdi32.CreateCompatibleBitmap.argtypes = [wintypes.HDC, ctypes.c_int, ctypes.c_int]
gdi32.CreateCompatibleBitmap.restype = wintypes.HBITMAP
gdi32.SelectObject.argtypes = [wintypes.HDC, wintypes.HGDIOBJ]
gdi32.SelectObject.restype = wintypes.HGDIOBJ
gdi32.GetDIBits.argtypes = [wintypes.HDC, wintypes.HBITMAP, wintypes.UINT,
                            wintypes.UINT, ctypes.c_void_p,
                            ctypes.POINTER(BITMAPINFOHEADER), wintypes.UINT]
gdi32.GetDIBits.restype = ctypes.c_int
gdi32.DeleteObject.argtypes = [wintypes.HGDIOBJ]
gdi32.DeleteObject.restype = wintypes.BOOL
gdi32.DeleteDC.argtypes = [wintypes.HDC]
gdi32.DeleteDC.restype = wintypes.BOOL

u32.ShowWindow.argtypes = [wintypes.HWND, ctypes.c_int]
u32.ShowWindow.restype = wintypes.BOOL
u32.SetForegroundWindow.argtypes = [wintypes.HWND]
u32.SetForegroundWindow.restype = wintypes.BOOL
u32.BringWindowToTop.argtypes = [wintypes.HWND]
u32.BringWindowToTop.restype = wintypes.BOOL
u32.SetCursorPos.argtypes = [ctypes.c_int, ctypes.c_int]
u32.mouse_event.argtypes = [wintypes.DWORD, wintypes.DWORD, wintypes.DWORD,
                            wintypes.DWORD, ctypes.c_size_t]
u32.keybd_event.argtypes = [wintypes.BYTE, wintypes.BYTE, wintypes.DWORD,
                            ctypes.c_size_t]


def window_rect(hwnd) -> list[int]:
    r = RECT()
    u32.GetWindowRect(hwnd, ctypes.byref(r))
    return [r.left, r.top, r.right, r.bottom]


def capture(hwnd) -> tuple[Image.Image, list[int], int]:
    """PrintWindow в память: окно может быть перекрыто, кадр всё равно снимается."""
    r = window_rect(hwnd)
    w, h = r[2] - r[0], r[3] - r[1]
    hdc_win = u32.GetWindowDC(hwnd)
    hdc_mem = gdi32.CreateCompatibleDC(hdc_win)
    hbmp = gdi32.CreateCompatibleBitmap(hdc_win, w, h)
    gdi32.SelectObject(hdc_mem, hbmp)
    ok = u32.PrintWindow(hwnd, hdc_mem, PW_RENDERFULLCONTENT)
    bi = BITMAPINFOHEADER()
    bi.biSize = ctypes.sizeof(BITMAPINFOHEADER)
    bi.biWidth = w
    bi.biHeight = -h
    bi.biPlanes = 1
    bi.biBitCount = 32
    buf = ctypes.create_string_buffer(w * h * 4)
    gdi32.GetDIBits(hdc_mem, hbmp, 0, h, buf, ctypes.byref(bi), 0)
    img = Image.frombuffer("RGBA", (w, h), buf, "raw", "BGRA", 0, 1).convert("RGB")
    gdi32.DeleteObject(hbmp)
    gdi32.DeleteDC(hdc_mem)
    u32.ReleaseDC(hwnd, hdc_win)
    return img, r, int(ok)


def send_ctrl_home() -> None:
    """Без возврата прокрутки к началу PrintWindow отдаёт чёрный кадр."""
    VK_CONTROL, VK_HOME, KEYUP = 0x11, 0x24, 0x2
    u32.keybd_event(VK_CONTROL, 0, 0, 0)
    u32.keybd_event(VK_HOME, 0, 0, 0)
    u32.keybd_event(VK_HOME, 0, KEYUP, 0)
    u32.keybd_event(VK_CONTROL, 0, KEYUP, 0)


def kill_tree(pid: int) -> str:
    res = subprocess.run(["taskkill", "/PID", str(pid), "/T", "/F"],
                         capture_output=True, text=True,
                         encoding="oem", errors="replace")
    return (res.stdout or res.stderr or "").strip()


def pid_alive(pid: int) -> bool:
    h = ctypes.windll.kernel32.OpenProcess(0x1000, False, pid)
    if not h:
        return False
    code = wintypes.DWORD()
    alive = bool(ctypes.windll.kernel32.GetExitCodeProcess(h, ctypes.byref(code))) \
        and code.value == 259
    ctypes.windll.kernel32.CloseHandle(h)
    return alive


def find_window(pid: int):
    for w in auto.GetRootControl().GetChildren():
        if safe(lambda: w.ProcessId) == pid and \
                safe(lambda: (w.Name or "").strip(), "") == TITLE:
            return w
    return None


def walk(ctrl, depth: int = 0, maxdepth: int = 28):
    if depth > maxdepth:
        return
    children = safe(lambda: ctrl.GetChildren(), [])
    for child in children:
        yield child, depth + 1
        yield from walk(child, depth + 1, maxdepth)


class ShotError(RuntimeError):
    pass


class App:
    def __init__(self, proc: subprocess.Popen):
        self.proc = proc
        self.pid = proc.pid
        self.win = None
        self.hwnd = 0
        self.shots: list[dict] = []
        self.notes: dict = {}

    # ---- окно ---------------------------------------------------------
    def attach(self, timeout: float = 60.0) -> None:
        deadline = time.time() + timeout
        while time.time() < deadline:
            self.win = find_window(self.pid)
            if self.win is not None:
                self.hwnd = safe(lambda: self.win.NativeWindowHandle, 0)
                if self.hwnd:
                    log(f"окно найдено: hwnd={self.hwnd} pid={self.pid}")
                    return
            time.sleep(0.5)
        raise ShotError(f"окно «{TITLE}» процесса {self.pid} не появилось за {timeout} с")

    def focus(self) -> None:
        u32.ShowWindow(self.hwnd, SW_RESTORE)
        u32.SetWindowPos(self.hwnd, None, 0, 0, WIN_W, WIN_H, SWP_NOZORDER)
        u32.SetForegroundWindow(self.hwnd)
        u32.BringWindowToTop(self.hwnd)
        time.sleep(0.3)

    # ---- дерево UIA ----------------------------------------------------
    def dump(self) -> list[dict]:
        out = []
        for c, _ in walk(self.win):
            name = safe(lambda: (c.Name or "").strip(), "")
            if not name:
                continue
            r = safe(lambda: c.BoundingRectangle)
            rect = None if r is None else [r.left, r.top, r.right, r.bottom]
            out.append({
                "type": safe(lambda: c.ControlTypeName, ""),
                "name": name,
                "rect": rect,
                "enabled": bool(safe(lambda: c.IsEnabled, False)),
                "offscreen": bool(safe(lambda: c.IsOffscreen, False)),
                "ctrl": c,
            })
        return out

    def find(self, name: str, prefix: bool = False, sidebar: bool = False):
        best, best_score = None, -1
        for item in self.dump():
            nm = item["name"]
            if prefix:
                if not nm.startswith(name):
                    continue
            elif nm != name:
                continue
            r = item["rect"]
            if not r or r[2] - r[0] <= 0 or r[3] - r[1] <= 0:
                continue
            if item["offscreen"]:
                continue
            cx = (r[0] + r[2]) / 2
            if sidebar and cx > SIDE_XMAX:
                continue
            score = TYPE_RANK.get(item["type"], 1) * 10
            if sidebar:
                score += 5
            if score > best_score:
                best, best_score = item, score
        return best

    def has(self, needle: str) -> bool:
        return any(needle in item["name"] and not item["offscreen"]
                   for item in self.dump())

    def wait(self, needles, timeout: float = 15.0, absent: bool = False) -> bool:
        deadline = time.time() + timeout
        while time.time() < deadline:
            found = [any(n in item["name"] for item in self.dump()
                         if not item["offscreen"]) for n in needles]
            if (not any(found)) if absent else any(found):
                return True
            time.sleep(0.4)
        return False

    def click(self, item: dict, wait: float = 0.4) -> None:
        r = item["rect"]
        cx, cy = (r[0] + r[2]) // 2, (r[1] + r[3]) // 2
        u32.SetForegroundWindow(self.hwnd)
        u32.SetCursorPos(cx, cy)
        time.sleep(0.12)
        u32.mouse_event(0x0002, 0, 0, 0, 0)  # left down
        u32.mouse_event(0x0004, 0, 0, 0, 0)  # left up
        time.sleep(wait)

    def click_name(self, name: str, prefix: bool = False, sidebar: bool = False,
                   wait: float = 0.5) -> bool:
        item = self.find(name, prefix=prefix, sidebar=sidebar)
        if item is None:
            log(f"нет контрола «{name}»")
            return False
        self.click(item, wait=wait)
        log(f"клик «{name}» rect={item['rect']} тип={item['type']}")
        return True

    def wait_page(self, title: str, timeout: float = 12.0) -> bool:
        deadline = time.time() + timeout
        while time.time() < deadline:
            for item in self.dump():
                r = item["rect"]
                if item["name"] == title and r and (r[0] + r[2]) / 2 > SIDE_XMAX \
                        and not item["offscreen"]:
                    return True
            time.sleep(0.4)
        return False

    def nav(self, name: str, title: str) -> None:
        if not self.click_name(name, sidebar=True):
            raise ShotError(f"пункт меню «{name}» не найден")
        if not self.wait_page(title):
            raise ShotError(f"раздел «{title}» не открылся")
        time.sleep(0.8)

    # ---- тема ----------------------------------------------------------
    def theme_is_dark(self) -> bool:
        img, _, _ = capture(self.hwnd)
        # полоса сайдбара без текста: 8..30 px по X, 300..700 по Y
        crop = img.crop((8, 300, 30, 700)).convert("L")
        return ImageStat.Stat(crop).mean[0] < 120

    def toggle_theme(self) -> None:
        """Кнопка в шапке: имя из aria-label либо геометрия правого верхнего угла."""
        item = self.find("Переключить тему")
        if item is None:
            r = window_rect(self.hwnd)
            for it in self.dump():
                rr = it["rect"]
                if not rr or it["type"] != "ButtonControl":
                    continue
                cx, cy = (rr[0] + rr[2]) / 2, (rr[1] + rr[3]) / 2
                if cy < r[1] + 120 and cx > r[2] - 200:
                    item = it
                    break
        if item is not None:
            self.click(item, wait=1.4)
            log(f"клик темы rect={item['rect']} имя={item['name']!r}")
            return
        r = window_rect(self.hwnd)
        self.focus()
        u32.SetCursorPos(r[2] - 60, r[1] + 50)
        time.sleep(0.1)
        u32.mouse_event(0x0002, 0, 0, 0, 0)
        u32.mouse_event(0x0004, 0, 0, 0, 0)
        log(f"клик темы по координате ({r[2]-60},{r[1]+50})")
        time.sleep(1.4)

    def ensure_theme(self, dark: bool) -> bool:
        for _ in range(3):
            if self.theme_is_dark() == dark:
                return True
            self.toggle_theme()
        return self.theme_is_dark() == dark

    # ---- снимки --------------------------------------------------------
    def shot(self, path: Path, label: str, attempts: int = 2) -> dict:
        path.parent.mkdir(parents=True, exist_ok=True)
        info = {}
        for attempt in range(1, attempts + 1):
            self.focus()
            send_ctrl_home()
            time.sleep(0.7)
            img, rect, ok = capture(self.hwnd)
            img.save(path)
            size = path.stat().st_size
            brightness = round(ImageStat.Stat(img.convert("L")).mean[0], 1)
            w, h = img.size
            good = size > 30 * 1024 and brightness > 10 and 900 <= h <= 1000
            info = {"file": str(path), "label": label, "bytes": size,
                    "w": w, "h": h, "brightness": brightness,
                    "printwindow": ok, "attempt": attempt, "ok": good,
                    "window_rect": rect, "mtime": time.strftime(
                        "%Y-%m-%d %H:%M:%S", time.localtime(path.stat().st_mtime))}
            log(f"снимок {path.name}: {w}x{h}, {size} байт, яркость {brightness}, "
                f"PW={ok}, попытка {attempt}, ok={good}")
            if good:
                break
            # второй заход: поднять окно поверх и переснять
            try:
                self.win.SetTopmost(True)
                time.sleep(0.4)
                self.win.SetTopmost(False)
            except Exception:
                pass
            time.sleep(0.8)
        self.shots.append(info)
        if not info.get("ok"):
            raise ShotError(f"кадр {path.name} пустой после {attempts} попыток: {info}")
        if path != VPN_SHOT:
            self.notes.setdefault("shots", {})[path.name] = label
        return info

    def toggle_section(self, name: str, marker: str, want: bool,
                       prefix: bool = False) -> bool:
        for _ in range(3):
            if self.has(marker) == want:
                return True
            if not self.click_name(name, prefix=prefix, wait=0.9):
                return False
        ok = self.has(marker) == want
        log(f"аккордеон «{name}» → {'раскрыт' if want else 'свёрнут'}: {ok}")
        return ok


def button_evidence(path: Path, rect: list[int], win_rect: list[int]) -> dict:
    img = Image.open(path).convert("RGB")
    x0 = max(0, rect[0] - win_rect[0])
    y0 = max(0, rect[1] - win_rect[1])
    x1 = min(img.width, rect[2] - win_rect[0])
    y1 = min(img.height, rect[3] - win_rect[1])
    crop = img.crop((x0, y0, x1, y1))
    stat = ImageStat.Stat(crop)
    mean = [round(v) for v in stat.mean]
    return {"crop": [x0, y0, x1, y1], "mean_rgb": mean,
            "spread": round(max(mean) - min(mean), 1)}


def run(app: App, report: dict) -> None:
    app.attach(60)
    app.focus()
    time.sleep(1.2)

    # Главная, тёмная тема
    app.nav("Главная", "Главная")
    time.sleep(1.2)
    dark = app.ensure_theme(dark=True)
    report["theme_dark_at_start"] = dark
    if not dark:
        raise ShotError("не удалось включить тёмную тему")
    app.shot(DOCS / "screen-dashboard.png", "Главная: состояние, тёмная тема")

    app.nav("Профили", "Профили")
    time.sleep(1.5)
    app.shot(DOCS / "screen-profiles.png", "Профили: плитки сервисов")

    app.nav("VPN", "VPN")
    time.sleep(1.2)
    app.shot(DOCS / "screen-vpn.png", "VPN: серверы и подключение")

    app.nav("Диагностика", "Диагностика")
    time.sleep(1.8)
    app.shot(DOCS / "screen-diagnostics.png", "Диагностика: проверки")

    app.nav("Журнал", "Журнал")
    time.sleep(1.2)
    app.shot(DOCS / "screen-journal.png", "Журнал: события")

    # Настройки: «Соединение» и «Обход DPI» раскрыты с монтирования
    app.nav("Настройки", "Настройки")
    app.wait(["Соединение"], 10)
    time.sleep(1.5)
    report["settings_connection_open"] = app.has("Подписка и серверы")
    report["settings_dpi_open"] = app.has("Версия zapret")
    app.shot(DOCS / "screen-settings.png",
             "Настройки: «Соединение» и «Обход DPI» раскрыты")

    # Место для «Расширенных»: свернуть верхние секции, раскрыть нижнюю
    app.toggle_section("Соединение", "Подписка и серверы", want=False)
    app.toggle_section("Обход DPI", "Версия zapret", want=False)
    if not app.toggle_section("Расширенные", "Полный туннель (TUN) для игр",
                              want=True, prefix=True):
        raise ShotError("аккордеон «Расширенные» не раскрылся")
    time.sleep(0.8)
    app.shot(DOCS / "screen-settings-advanced.png",
             "Настройки: «Расширенные» раскрыты")

    # Светлая тема
    app.toggle_theme()
    if not app.ensure_theme(dark=False):
        raise ShotError("светлая тема не включилась")
    report["theme_light"] = True
    app.nav("Главная", "Главная")
    time.sleep(1.2)
    app.shot(DOCS / "screen-light.png", "Главная: светлая тема")
    # вернуть тёмную
    app.toggle_theme()
    if not app.ensure_theme(dark=True):
        raise ShotError("не удалось вернуть тёмную тему")
    report["theme_restored_dark"] = True

    # Мастер
    if not app.click_name("Продолжить", wait=1.5):
        raise ShotError("на главной нет баннера «Продолжить»")
    if not app.wait_page("Мастер"):
        raise ShotError("мастер не открылся")
    if not app.wait(["чистого листа", "прежние настройки"], 12):
        raise ShotError("шаг «Перенос» не показался")
    time.sleep(0.8)

    if not app.click_name("Далее", wait=1.2):
        raise ShotError("на шаге «Перенос» нет кнопки «Далее»")
    if not app.wait(["Установить"], 15):
        raise ShotError("шаг «Компоненты» не показался")
    time.sleep(1.2)
    app.shot(DOCS / "screen-wizard.png", "Мастер: шаг «Компоненты»")

    if not app.click_name("Пропустить", wait=1.2):
        raise ShotError("на шаге «Компоненты» нет «Пропустить»")
    if not app.wait(["Проверить и сохранить"], 15):
        raise ShotError("шаг VPN не показался")
    time.sleep(1.2)

    next_ctrl = app.find("Далее")
    if next_ctrl is None:
        raise ShotError("на шаге VPN нет кнопки «Далее»")
    next_state = {"enabled": next_ctrl["enabled"], "rect": next_ctrl["rect"]}
    vpn_info = app.shot(VPN_SHOT, "Мастер: VPN, «Далее» недоступна")
    next_state["fill"] = button_evidence(VPN_SHOT, next_ctrl["rect"],
                                         vpn_info["window_rect"])
    note = next((d["name"] for d in app.dump() if "нет сохранённых" in d["name"]), "")
    next_state["note"] = note
    report["wizard_vpn_next"] = next_state
    if next_ctrl["enabled"]:
        raise ShotError("на шаге VPN кнопка «Далее» активна, а должна быть серой")
    log(f"VPN: «Далее» disabled, заливка {next_state['fill']['mean_rgb']}")

    if not app.click_name("Пропустить", wait=1.2):
        raise ShotError("на шаге VPN нет «Пропустить»")
    app.wait(["Ссылка для Telegram", "Режим:"], 12)
    time.sleep(0.8)
    if not app.click_name("Пропустить", wait=1.2):
        raise ShotError("на шаге Telegram нет «Пропустить»")
    if not app.wait(["Включить"], 15):
        raise ShotError("шаг «Профили» не показался")
    time.sleep(1.8)
    app.shot(DOCS / "screen-wizard-profiles.png",
             "Мастер: шаг «Профили», плитки сервисов")


def main() -> int:
    try:
        ctypes.windll.shcore.SetProcessDpiAwareness(2)
    except Exception:
        pass

    report: dict = {"started": time.strftime("%Y-%m-%d %H:%M:%S"),
                    "stale_pid": STALE_PID, "keep_pids": list(KEEP_PIDS)}
    proc = None
    exit_code = 0
    try:
        if pid_alive(STALE_PID):
            report["stale_kill"] = kill_tree(STALE_PID)
            time.sleep(1.5)
        report["stale_alive_after"] = pid_alive(STALE_PID)

        shutil.rmtree(CFG, ignore_errors=True)
        log(f"временный конфиг очищен: {CFG} (есть: {CFG.exists()})")
        if not EXE.exists():
            raise ShotError(f"нет exe: {EXE}")

        proc = subprocess.Popen([str(EXE), "--config-dir", str(CFG), "--ui-web"],
                                cwd=str(EXE.parent))
        log(f"запущен exe pid={proc.pid}")
        report["pid"] = proc.pid

        app = App(proc)
        run(app, report)
        report["shots"] = app.shots
        report["notes"] = app.notes
    except Exception as exc:
        exit_code = 1
        report["error"] = f"{type(exc).__name__}: {exc}"
        report.setdefault("shots", [])
        traceback.print_exc()
    finally:
        if proc is not None and pid_alive(proc.pid):
            report["kill"] = kill_tree(proc.pid)
            time.sleep(1.5)
        for _ in range(3):
            shutil.rmtree(CFG, ignore_errors=True)
            if not CFG.exists():
                break
            time.sleep(1.0)
        report["cfg_removed"] = not CFG.exists()
        report["pids_alive"] = {str(p): pid_alive(p) for p in KEEP_PIDS}
        report["stale_29380_alive"] = pid_alive(STALE_PID)
        report["finished"] = time.strftime("%Y-%m-%d %H:%M:%S")
        REPORT.write_text(json.dumps(report, ensure_ascii=False, indent=1),
                          encoding="utf-8")
        log(f"отчёт: {REPORT}")
        print("REPORT " + json.dumps(
            {k: report.get(k) for k in ("error", "shots", "pids_alive",
                                        "cfg_removed", "wizard_vpn_next")},
            ensure_ascii=False), flush=True)
    return exit_code


if __name__ == "__main__":
    sys.exit(main())
