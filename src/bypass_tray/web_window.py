"""Панель на Tkinter или WebView2 и всё, что нужно окну.

``WebPanel`` поднимает pywebview-окно, локальный статический сервер (только
loopback, путь с токеном), отдаёт фронтенду ``web/`` и связывает его с
``Api`` через ``window.pywebview.api``. События идут через ``WebBridge``:
``evaluate_js`` трогает единственный поток-эмиттер.

pywebview на Windows требует ``webview.start()`` из главного потока, поэтому
цикл окна живёт в ``WebPanel.run()``, а трей TrayApp уводит в фоновый поток.

Откат: если ``import webview`` падает или WebView2 Runtime не найден,
``make_panel`` возвращает ``ui.Panel`` и причину в ``web_fallback_reason``.
"""

from __future__ import annotations

import ctypes
import importlib.util
import json
import secrets
import sys
import threading
import time
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import unquote, urlsplit

from . import activity, bridge, config, runtime, startup_log

#: MIME по расширениям: браузеру нужен честный тип, иначе модули не грузятся.
MIME_TYPES = {
    ".html": "text/html; charset=utf-8",
    ".css": "text/css; charset=utf-8",
    ".js": "text/javascript; charset=utf-8",
    ".mjs": "text/javascript; charset=utf-8",
    ".json": "application/json; charset=utf-8",
    ".svg": "image/svg+xml",
    ".woff2": "font/woff2",
    ".png": "image/png",
    ".ico": "image/x-icon",
}

#: Клиенты, которым можно отдавать файлы (сервер слушает только 127.0.0.1).
_LOOPBACK = ("127.0.0.1", "::1")

#: Заголовок окна: по нему ищется HWND, если pywebview не отдал ``native``.
WINDOW_TITLE = "Обходы"

#: ShowWindow: 0 — спрятать, 5 — показать.
SW_HIDE = 0
SW_SHOW = 5

#: Предел одновременно обслуживаемых запросов: сверх него — сразу 503,
#: а не поток на каждый запрос без ограничения.
_REQUEST_SLOTS = threading.BoundedSemaphore(16)


def web_root() -> Path:
    """Каталог ``web/`` с фронтендом: и в исходниках, и в сборке PyInstaller."""
    candidates: list[Path] = []
    bundled = getattr(sys, "_MEIPASS", None)
    if bundled:
        candidates.append(Path(bundled) / "web")
    if getattr(sys, "frozen", False):
        candidates.append(Path(sys.executable).resolve().parent / "web")
    candidates.append(Path(__file__).resolve().parent / "web")
    for candidate in candidates:
        if (candidate / "index.html").is_file():
            return candidate
    # Ни один кандидат не собран: отдаём путь рядом с пакетом — ошибку покажет
    # WebPanel.run() понятным сообщением, а не падение при импорте модуля.
    return candidates[-1]


class _StaticHandler(BaseHTTPRequestHandler):
    """Отдача файлов ``web/`` по пути ``/t/<token>/...``; всё остальное — 404."""

    server_version = "bypass-tray"
    sys_version = ""
    #: Клиент, не приславший запрос, не держит поток обслуживания вечно.
    timeout = 5

    def do_GET(self) -> None:  # noqa: N802 - имя задаёт BaseHTTPRequestHandler
        self._serve(send_body=True)

    def do_HEAD(self) -> None:  # noqa: N802
        self._serve(send_body=False)

    def log_message(self, fmt: str, *args) -> None:
        # Сервер локальный и однопользовательский: журнал только шумит.
        pass

    def _reply(self, status: int, body: bytes, content_type: str,
               send_body: bool) -> None:
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.send_header("X-Content-Type-Options", "nosniff")
        self.send_header("Referrer-Policy", "no-referrer")
        self.send_header("Content-Security-Policy",
                         "default-src 'self'; img-src 'self' data:; "
                         "style-src 'self' 'unsafe-inline'; "
                         "script-src 'self'")
        self.end_headers()
        if send_body:
            self.wfile.write(body)

    def _not_found(self, send_body: bool) -> None:
        self._reply(HTTPStatus.NOT_FOUND, b"not found",
                    "text/plain; charset=utf-8", send_body)

    def _forbidden(self, send_body: bool) -> None:
        self._reply(HTTPStatus.FORBIDDEN, b"forbidden",
                    "text/plain; charset=utf-8", send_body)

    def _busy(self, send_body: bool) -> None:
        self._reply(HTTPStatus.SERVICE_UNAVAILABLE, b"busy",
                    "text/plain; charset=utf-8", send_body)

    def _serve(self, send_body: bool) -> None:
        if not _REQUEST_SLOTS.acquire(blocking=False):
            self._busy(send_body)
            return
        try:
            self._serve_locked(send_body)
        finally:
            _REQUEST_SLOTS.release()

    def _serve_locked(self, send_body: bool) -> None:
        client = self.client_address[0] if self.client_address else ""
        if client not in _LOOPBACK:
            self._forbidden(send_body)
            return
        root: Path = self.server.web_root  # type: ignore[attr-defined]
        prefix: str = self.server.prefix  # type: ignore[attr-defined]
        path = unquote(urlsplit(self.path).path)
        # Только префикс с завершающим слэшем: голый "/t/<token>" — не путь.
        if not path.startswith(prefix + "/"):
            self._not_found(send_body)
            return
        rel = path[len(prefix):].lstrip("/") or "index.html"
        # Каталог и подъём наверх закрыты до чтения диска: "..", ".", "\" и ":".
        if "\\" in rel or ":" in rel or any(
                part in ("..", ".") for part in rel.split("/")):
            self._not_found(send_body)
            return
        try:
            base = root.resolve()
            candidate = (base / rel).resolve()
            inside = candidate == base or base in candidate.parents
        except OSError:
            inside = False
            candidate = base
        if not inside or not candidate.is_file():
            self._not_found(send_body)
            return
        try:
            body = candidate.read_bytes()
        except OSError:
            self._not_found(send_body)
            return
        mime = MIME_TYPES.get(candidate.suffix.lower(),
                              "application/octet-stream")
        self._reply(HTTPStatus.OK, body, mime, send_body)


class _StaticServer(ThreadingHTTPServer):
    daemon_threads = True
    allow_reuse_address = True


class StaticServer:
    """Локальный статический сервер фронтенда с токеном в пути."""

    def __init__(self, root: Path | None = None,
                 token: str | None = None) -> None:
        self.root = Path(root) if root is not None else web_root()
        self.token = token or secrets.token_hex(16)
        self._httpd: ThreadingHTTPServer | None = None
        self._thread: threading.Thread | None = None

    @property
    def prefix(self) -> str:
        return f"/t/{self.token}"

    @property
    def port(self) -> int:
        httpd = self._httpd
        return int(httpd.server_address[1]) if httpd is not None else 0

    @property
    def base_url(self) -> str:
        return f"http://127.0.0.1:{self.port}{self.prefix}/"

    def url(self, *parts: str) -> str:
        tail = "/".join(str(part).strip("/") for part in parts if str(part))
        return self.base_url + tail

    def start(self) -> str:
        """Поднять сервер на свободном порту loopback; вернуть базовый URL."""
        if self._httpd is not None:
            return self.base_url
        httpd = _StaticServer(("127.0.0.1", 0), _StaticHandler)
        httpd.web_root = self.root  # type: ignore[attr-defined]
        httpd.prefix = self.prefix  # type: ignore[attr-defined]
        self._httpd = httpd
        thread = threading.Thread(target=httpd.serve_forever,
                                  kwargs={"poll_interval": 0.2},
                                  daemon=True, name="web-static")
        self._thread = thread
        thread.start()
        return self.base_url

    def stop(self) -> None:
        httpd, thread = self._httpd, self._thread
        self._httpd, self._thread = None, None
        if httpd is not None:
            try:
                httpd.shutdown()
            except Exception:  # noqa: BLE001 - сервер мог не подняться
                pass
            try:
                httpd.server_close()
            except Exception:  # noqa: BLE001
                pass
        if thread is not None:
            thread.join(timeout=2.0)


def _make_tk(app):
    """Tk-панель: импорт ui только по требованию (ui тянет tkinter)."""
    from . import ui

    return ui.Panel(app)


def webview_available() -> tuple[bool, str]:
    """``(доступен ли WebView2-движок, причина отказа)`` без создания окна."""
    try:
        present = bridge.webview_runtime_present()
    except Exception as exc:  # noqa: BLE001
        return False, f"не удалось проверить WebView2: {exc}"
    if not present:
        return False, "WebView2 Runtime не найден"
    try:
        found = importlib.util.find_spec("webview") is not None
    except (ImportError, ValueError):
        found = False
    if not found:
        return False, "pywebview не установлен"
    return True, ""


def _native_hwnd(window) -> int:
    """HWND из ``window.native`` (WinForms-форма pywebview); 0, если его нет."""
    native = getattr(window, "native", None) if window is not None else None
    handle = getattr(native, "Handle", None) if native is not None else None
    if handle is None:
        return 0
    # IntPtr: ToInt64 — основной путь, ToInt32 — для старых сборок pythonnet.
    for name in ("ToInt64", "ToInt32"):
        convert = getattr(handle, name, None)
        if not callable(convert):
            continue
        try:
            value = int(convert())
        except (TypeError, ValueError, OverflowError):
            continue
        if value:
            return value
    return 0


def _find_window_hwnd(title: str = WINDOW_TITLE) -> int:
    """HWND верхнего окна с заголовком через ``FindWindowW``; 0, если не нашли."""
    user32 = ctypes.windll.user32
    find = user32.FindWindowW
    # HWND на 64-битной не влезает в int32 — просим указатель.
    find.restype = ctypes.c_void_p
    return int(find(None, title) or 0)


class WebPanel:
    """Окно WebView2 и тот же публичный контракт, что у ``ui.Panel``."""

    #: TrayApp по этому признаку решает, чей цикл гнать в главном потоке.
    is_web = True

    def __init__(self, app) -> None:
        self.app = app
        self._window = None
        self._server: StaticServer | None = None
        self._started = False
        #: Цикл WebView2 хоть раз прошёл целиком: по этому признаку TrayApp
        #: отличает штатный выход от раннего возврата после сбоя окна.
        self.ever_started = False
        self._destroying = False
        #: Подсказку «свёрнуто в трей» показываем только один раз.
        self._hide_hint_shown = False
        #: Окно спрятано прямым Win32-вызовом: pywebview о нём не знает.
        self._hidden_natively = False
        self._theme_mode = config.normalise_theme_mode(
            (getattr(app, "cfg", None) or {}).get("theme_mode"))
        #: Причина последнего сбоя открытия — её покажет трей/журнал.
        self.last_error = ""
        #: Пусто у веб-панели: откат уже не случился.
        self.web_fallback_reason = ""
        from .api import Api  # тяжёлый фасад — только когда окно реально нужно

        self.bridge = bridge.WebBridge()
        self.api = Api(app, bridge=self.bridge)

    # ---- окно --------------------------------------------------------------
    def run(self) -> None:
        """Создать окно и гнать цикл pywebview. Только главный поток."""
        if self._started:
            return
        if runtime.is_test_mode():
            # В тестовом прогоне настоящее окно WebView2 не создаём: даже
            # hidden=True у pywebview может мелькнуть нативное окно, а гнать
            # его цикл в тестах незачем.
            startup_log.write("web", "тестовый режим: окно не создаётся")
            return
        try:
            import webview  # ленивый импорт: без движка модуль не нужен
        except ImportError as exc:
            self.last_error = f"pywebview не установлен: {exc}"
            startup_log.write("web", f"окно не поднялось: {self.last_error}")
            return
        try:
            root = web_root()
            if not (root / "index.html").is_file():
                raise FileNotFoundError(f"нет {root / 'index.html'}")
            self._server = StaticServer(root)
            url = self._server.start()
            window = webview.create_window(
                WINDOW_TITLE, url, js_api=self.api.public_api(),
                width=1040, height=720, min_size=(900, 620), hidden=True)
        except Exception as exc:  # noqa: BLE001
            self.last_error = f"окно WebView2 не создано: {exc}"
            startup_log.write(
                "web", f"окно не создано: {type(exc).__name__}: {exc}")
            server, self._server = self._server, None
            if server is not None:
                server.stop()
            return
        self._window = window
        self._started = True
        startup_log.write("web", "окно WebView2 создано")
        try:
            self.bridge.attach(window)
        except Exception:  # noqa: BLE001 - мост уже стартовал бы сам
            pass
        try:
            window.events.closing += self._on_closing
        except Exception:  # noqa: BLE001 - версия pywebview без события closing
            pass
        try:
            webview.start()
            # Сюда попадаем, только когда окно уничтожено; штатный путь —
            # выход из трея (TrayApp.stop ставит _shutting_down и рвёт окно).
            self.ever_started = True
        except Exception as exc:  # noqa: BLE001
            self.last_error = f"цикл WebView2 упал: {exc}"
            startup_log.write(
                "web", f"цикл WebView2 упал: {type(exc).__name__}: {exc}")
        finally:
            self._started = False
            server, self._server = self._server, None
            if server is not None:
                server.stop()

    def open(self) -> None:
        """Показать окно (вызывается из трея, любой поток)."""
        if self._window is None:
            return  # окно появится при run(): скрытым, до первого open()
        self._show_window()

    def close(self) -> None:
        """Спрятать окно; при выходе приложения — закрыть его совсем."""
        window = self._window
        if window is None or self._destroying:
            return
        if bool(getattr(self.app, "_shutting_down", False)):
            # Закрытие окна — единственный способ вернуть webview.start().
            self._destroying = True
            try:
                window.destroy()
            except Exception:  # noqa: BLE001
                pass
            return
        self._hide_native()

    def show_settings(self) -> None:
        """Открыть окно на странице настроек."""
        self._goto("settings")

    def _on_closing(self) -> bool:
        """Крестик окна сворачивает его в трей, а не завершает приложение.

        Событие отменяем (``False``), окно прячем прямым ``ShowWindow``.
        Внутри обработчика закрытия pywebview звать нельзя: ``evaluate_js``
        ждёт ответа UI-потока и вешает цикл окна намертво (проверено на
        pywebview 6.2.1). Поэтому тост уходит из отдельного потока уже
        после возврата. Выход — только пункт меню трея «Выход»: он ставит
        ``_shutting_down`` и вызывает ``close()``, где окно уничтожается.
        """
        if self._destroying or bool(getattr(self.app, "_shutting_down", False)):
            return True
        if self._window is None:
            return True
        self._hide_native()
        if not self._hide_hint_shown:
            self._hide_hint_shown = True
            threading.Thread(target=self._send_hide_hint, daemon=True,
                             name="web-hint").start()
        return False

    def _send_hide_hint(self) -> None:
        """Тост «свёрнуто в трей» — вне обработчика закрытия."""
        self._evaluate("window.__bypassEmit('toast', {text: "
                       "'Свёрнуто в трей — приложение продолжает работать', "
                       "kind: 'info'});")

    def _hwnd(self) -> int:
        """HWND окна: сначала ``native``, затем поиск по заголовку."""
        hwnd = _native_hwnd(self._window)
        if hwnd:
            return hwnd
        try:
            return _find_window_hwnd()
        except (AttributeError, OSError):
            return 0

    def _hide_native(self) -> bool:
        """Спрятать окно через ``ShowWindow(SW_HIDE)``; без pywebview и потоков."""
        hwnd = self._hwnd()
        if not hwnd:
            self.last_error = "не удалось найти окно для сворачивания в трей"
            return False
        try:
            ctypes.windll.user32.ShowWindow(hwnd, SW_HIDE)
        except (AttributeError, OSError) as exc:
            self.last_error = f"свернуть окно не удалось: {exc}"
            return False
        self._hidden_natively = True
        return True

    def _show_window(self) -> None:
        """Показать окно: первый раз — pywebview, после нативного скрытия — Win32.

        ``window.show()`` после ``ShowWindow(SW_HIDE)`` виснет: WinForms
        считает окно видимым и не показывает его заново.
        """
        if runtime.is_test_mode():
            # Прогон тестов строится в headless-сессии: окно наружу не отдаём.
            return
        window = self._window
        if window is None:
            return
        if not self._hidden_natively:
            try:
                window.show()
            except Exception as exc:  # noqa: BLE001
                self.last_error = f"показать окно не удалось: {exc}"
            return
        hwnd = self._hwnd()
        if not hwnd:
            self.last_error = "показать окно не удалось: окно не найдено"
            return
        user32 = ctypes.windll.user32
        user32.ShowWindow(hwnd, SW_SHOW)
        try:
            user32.SetForegroundWindow(hwnd)
        except (AttributeError, OSError):
            pass  # фокус мог не отдаться (foreground lock) — окно уже видно

    def _goto(self, view: str) -> None:
        window = self._window
        if window is None:
            return
        self._show_window()
        script = (f"window.__bypassGoto && window.__bypassGoto("
                  f"{json.dumps(str(view))});")
        self._evaluate(script)

    def _evaluate(self, script: str) -> bool:
        """``evaluate_js``; до загрузки страницы — одна повторная попытка."""
        window = self._window
        if window is None:
            return False
        try:
            window.evaluate_js(script)
            return True
        except Exception:  # noqa: BLE001 - окно ещё грузится
            pass
        threading.Thread(target=self._retry_evaluate, args=(script,),
                         daemon=True, name="web-eval").start()
        return False

    def _retry_evaluate(self, script: str, attempts: int = 10,
                        delay: float = 0.3) -> None:
        for _ in range(attempts):
            time.sleep(delay)
            window = self._window
            if window is None:
                return
            try:
                window.evaluate_js(script)
                return
            except Exception:  # noqa: BLE001
                continue

    # ---- тема --------------------------------------------------------------
    def theme_mode(self) -> str:
        return self._theme_mode

    def set_theme_mode(self, mode: str) -> None:
        self._theme_mode = config.normalise_theme_mode(mode)
        self._evaluate("window.__bypassSetTheme && "
                       f"window.__bypassSetTheme("
                       f"{json.dumps(self._theme_mode)});")

    # ---- подтверждения -----------------------------------------------------
    def ask_yesno(self, title: str, question: str, *, timeout: float = 120.0) -> bool:
        """Подтверждение в веб-UI: пока диалога нет — безопасный отказ.

        Без протокола подтверждений согласие по умолчанию опасно: молча
        запускать перебор/переключение нельзя. Отказ пишем в журнал, чтобы
        пользователь видел причину несработавшего действия.
        """
        text = (f"подтверждение «{title}» отклонено: "
                f"диалог в веб-UI не реализован")
        log = getattr(self.app, "log", None)
        if callable(log):
            log(text)
        else:
            activity.log(text, kind="warn")
        # TODO: window.__bypassAsk — настоящий диалог с ожиданием ответа.
        return False


class FailsafePanel:
    """Заглушка вместо окна: интерфейс не поднялся, но трей жив.

    Если не поднялись ни WebView2, ни Tk (в сборке нет Tcl/Tk, сломан
    ``_tkinter``), приложение не должно исчезать молча: «Открыть панель»
    покажет MessageBox с причиной и путём журнала.
    """

    is_web = False

    def __init__(self, reason: str = "") -> None:
        self.reason = reason or "интерфейс недоступен"
        self.last_error = self.reason
        self.web_fallback_reason = self.reason

    def open(self) -> None:
        startup_log.write("web", f"показ ошибки интерфейса: {self.reason}")
        _error_box(
            "Не удалось открыть окно приложения.\n\n"
            f"{self.reason}\n\n"
            f"Журнал запуска: {startup_log.log_file()}")

    def show_settings(self) -> None:
        self.open()

    def close(self) -> None:
        return None

    def run(self) -> None:
        return None

    def ask_yesno(self, *args, **kwargs) -> bool:
        # Без окна нет и диалога: безопасный отказ, как у веб-панели.
        return False


def _error_box(text: str, title: str = "Обходы") -> None:
    """Окно ошибки без Tk: WinAPI есть всегда, tkinter — не всегда."""
    if not sys.platform.startswith("win"):
        return
    try:
        ctypes.windll.user32.MessageBoxW(None, text, title, 0x10)
    except (AttributeError, OSError):
        pass


def tk_or_failsafe(app, reason: str = ""):
    """Tk-панель, а если и она не поднялась — заглушка с ошибкой."""
    try:
        panel = _make_tk(app)
    except Exception as exc:  # noqa: BLE001
        startup_log.write(
            "web", f"Tk-панель не поднялась: {type(exc).__name__}: {exc}")
        detail = f"Tk: {type(exc).__name__}: {exc}"
        return FailsafePanel(f"{detail} · WebView2: {reason}"
                             if reason else detail)
    if reason:
        try:
            panel.web_fallback_reason = reason
        except Exception:  # noqa: BLE001
            pass
    return panel


def make_panel(app, engine: str):
    """Панель по движку из конфига.

    ``tk`` — существующий ``ui.Panel``. ``web`` — ``WebPanel``, а если движок
    недоступен, — Tk-панель с причиной в ``web_fallback_reason``. Если не
    поднялась и Tk, возвращается ``FailsafePanel``: старт не умирает молча.
    """
    mode = config.normalise_ui_engine(engine)
    if mode != "web":
        return tk_or_failsafe(app)
    available, reason = webview_available()
    if not available:
        return tk_or_failsafe(app, reason)
    return WebPanel(app)
