"""Мост бэкенд → WebView2: очередь событий и проверка WebView2 Runtime.

``emit`` можно звать из любого потока: событие кладётся в очередь, а
``evaluate_js`` вызывает единственный поток-эмиттер. Это важно: pywebview не
обещает потокобезопасность вызовов окна, а прогресс задач приходит как раз из
daemon-потоков.

Секреты маскируются до подстановки в JS: мост стоит на границе с UI, и
подписка/ссылки не должны оказаться в теле страницы.
"""

from __future__ import annotations

import json
import queue
import threading
import time

from . import secrets

try:  # pragma: no cover - на не-Windows модуля нет
    import winreg
except ImportError:  # pragma: no cover
    winreg = None

#: CLSID клиента WebView2 Runtime в EdgeUpdate.
WEBVIEW2_CLIENT = "{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}"

#: Ветки реестра: 32-бит и 64-бит HKLM, плюс HKCU (установка «для пользователя»).
WEBVIEW2_KEYS = (
    ("HKLM", rf"SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{WEBVIEW2_CLIENT}"),
    ("HKLM", rf"SOFTWARE\Microsoft\EdgeUpdate\Clients\{WEBVIEW2_CLIENT}"),
    ("HKCU", rf"Software\WOW6432Node\Microsoft\EdgeUpdate\Clients\{WEBVIEW2_CLIENT}"),
    ("HKCU", rf"Software\Microsoft\EdgeUpdate\Clients\{WEBVIEW2_CLIENT}"),
)

#: Значения, где EdgeUpdate хранит версию клиента.
_VERSION_VALUES = ("pv", "Version", "version")


def _redact(payload):
    """Маскировать секреты, если модуль ``secrets`` это умеет."""
    redact = getattr(secrets, "redact_obj", None)
    if not callable(redact):
        return payload
    try:
        return redact(payload)
    except Exception:  # noqa: BLE001 - fail-closed: пустое лучше утечки
        return "" if isinstance(payload, str) else {}


def _signature(payload) -> str:
    """Стабильная подпись состояния для дросселирования."""
    try:
        return json.dumps(payload, ensure_ascii=False, sort_keys=True,
                          default=str)
    except (TypeError, ValueError):
        return repr(payload)


def _read_version(module, key) -> str:
    """Версия из открытого ключа; пустая строка — значения нет."""
    for name in _VERSION_VALUES:
        try:
            value = module.QueryValueEx(key, name)[0]
        except Exception:  # noqa: BLE001 - ключа/значения нет
            continue
        text = str(value or "").strip()
        if text:
            return text
    return ""


def detect_webview2() -> dict:
    """Есть ли WebView2 Runtime: ``{"present": bool, "version": str}``.

    Читает EdgeUpdate в HKLM (обе разрядности) и HKCU. Любой сбой реестра
    означает «неизвестно», а не исключение: от этого зависит выбор движка UI,
    и падать из-за прав/отсутствующей ветки нельзя.
    """
    result = {"present": False, "version": ""}
    module = winreg
    if module is None:
        return result
    roots = {
        "HKLM": getattr(module, "HKEY_LOCAL_MACHINE", None),
        "HKCU": getattr(module, "HKEY_CURRENT_USER", None),
    }
    for root_name, path in WEBVIEW2_KEYS:
        root = roots.get(root_name)
        if root is None:
            continue
        key = None
        try:
            key = module.OpenKey(root, path)
            version = _read_version(module, key)
        except Exception:  # noqa: BLE001
            continue
        finally:
            if key is not None:
                close = getattr(key, "Close", None)
                if callable(close):
                    try:
                        close()
                    except Exception:  # noqa: BLE001
                        pass
        if version:
            return {"present": True, "version": version}
        result["present"] = True
    return result


def webview_runtime_present() -> bool:
    """Короткий ответ для фабрики панели."""
    try:
        return bool(detect_webview2().get("present"))
    except Exception:  # noqa: BLE001
        return False


class WebBridge:
    """Очередь событий и один поток, дергающий ``window.evaluate_js``."""

    def __init__(self, window=None) -> None:
        self._window = window
        self._queue: queue.Queue = queue.Queue()
        self._lock = threading.Lock()
        self._cond = threading.Condition(self._lock)
        self._pending = 0
        self._thread: threading.Thread | None = None
        self._state_signature: str | None = None

    # ---- подключение окна --------------------------------------------------
    def attach(self, window):
        """Подключить окно pywebview (можно после первого emit)."""
        with self._lock:
            self._window = window
        self._ensure_thread()
        return self

    def detach(self) -> None:
        """Отключить окно: очередь продолжится, когда окно подключат снова."""
        with self._lock:
            self._window = None

    # ---- отправка ----------------------------------------------------------
    def emit(self, event: str, payload=None) -> bool:
        """Поставить событие в очередь. ``state`` дубликаты не шлются.

        Возвращает True, если событие принято к отправке.
        """
        payload = _redact({} if payload is None else payload)
        if str(event) == "state":
            signature = _signature(payload)
            with self._lock:
                if signature == self._state_signature:
                    return False
                self._state_signature = signature
        item = {"event": str(event), "payload": payload, "at": time.time()}
        with self._cond:
            self._pending += 1
        self._queue.put(item)
        self._ensure_thread()
        return True

    def eval_js(self, script: str, attempts: int = 1, delay: float = 0.0) -> bool:
        """Поставить готовый скрипт в очередь эмиттера — единственного, кто
        трогает окно.

        Вызывать можно из любого потока (меню трея, задача, обработчик
        закрытия): pywebview не обещает потокобезопасности ``evaluate_js``, а
        прямой вызов из потока pystray вешает цикл окна. ``attempts``/``delay``
        — повторные попытки, пока страница ещё не загрузилась.
        """
        if not str(script or "").strip():
            return False
        with self._lock:
            if self._window is None:
                # Окно ещё не подключено: класть скрипт некуда, вызывающий
                # решает сам (например, отложить переход до показа окна).
                return False
        with self._cond:
            self._pending += 1
        self._queue.put({
            "script": str(script),
            "attempts": max(1, int(attempts)),
            "delay": max(0.0, float(delay)),
        })
        self._ensure_thread()
        return True

    def flush(self, timeout: float = 2.0) -> bool:
        """Дождаться, пока очередь опустеет (для тестов и аккуратного выхода)."""
        deadline = time.monotonic() + max(0.0, float(timeout))
        with self._cond:
            while self._pending > 0:
                left = deadline - time.monotonic()
                if left <= 0:
                    return False
                self._cond.wait(left)
            return True

    def stop(self, timeout: float = 2.0) -> None:
        """Остановить поток-эмиттер после разбора очереди."""
        self.flush(timeout)
        with self._lock:
            thread = self._thread
        if thread is None:
            return
        self._queue.put(None)
        thread.join(max(0.1, float(timeout)))

    # ---- поток -------------------------------------------------------------
    def _ensure_thread(self) -> None:
        with self._lock:
            if self._thread is not None and self._thread.is_alive():
                return
            thread = threading.Thread(target=self._loop, daemon=True,
                                      name="web-bridge")
            self._thread = thread
        thread.start()

    def _loop(self) -> None:
        """Единственный поток, который трогает окно."""
        while True:
            item = self._queue.get()
            try:
                if item is None:
                    return
                window = self._window
                if window is None:
                    continue
                if isinstance(item, dict) and item.get("script") is not None:
                    # Готовый скрипт (goto, тема, диалог): повторяем, пока
                    # страница не загрузилась. Окно могли пересоздать —
                    # берём его заново на каждой попытке.
                    for attempt in range(int(item.get("attempts") or 1)):
                        if attempt:
                            time.sleep(float(item.get("delay") or 0.0))
                        window = self._window
                        if window is None:
                            break
                        try:
                            window.evaluate_js(item["script"])
                            break
                        except Exception:  # noqa: BLE001 - страница грузится
                            continue
                    continue
                try:
                    script = ("window.__bypassEmit("
                              + json.dumps({"event": item["event"],
                                            "payload": item["payload"]},
                                           ensure_ascii=False, default=str)
                              + ");")
                except Exception:  # noqa: BLE001 - payload не сериализуется
                    script = ("window.__bypassEmit('bridge-error', "
                              '{"error":"serialize"});')
                try:
                    window.evaluate_js(script)
                except Exception:  # noqa: BLE001 - окно закрылось/ещё не готово
                    pass
            finally:
                with self._cond:
                    self._pending = max(0, self._pending - 1)
                    self._cond.notify_all()
