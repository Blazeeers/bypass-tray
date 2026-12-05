"""Фоновые задачи для WebView2-UI: прогресс, реестр последних, отмена.

Задачи выполняются в daemon-потоках: длинная установка или перебор не должны
держать ни UI, ни мост. Один вид задачи (``kind``) одновременно один: повтор
возвращает ``accepted=False``, ``reason="busy"`` — так двойной клик по кнопке
не запускает вторую установку.

Наружу отдаются копии: ``Job`` мутируется под замком, а ``get``/``list``
собирают словарь заново, чтобы UI-поток не увидел половину обновления.
"""

from __future__ import annotations

import threading
import time

#: Сколько последних задач держать в реестре.
DEFAULT_LIMIT = 50


class Job:
    """Одна фоновая задача. Поля меняются только под замком ``JobRunner``."""

    def __init__(self, job_id: str, kind: str, title: str = "") -> None:
        self.id = str(job_id)
        self.kind = str(kind)
        self.title = str(title or kind)
        self.started = time.time()
        self.step = ""
        self.percent: int | None = None
        self.message = ""
        self.done = False
        self.ok: bool | None = None
        self.error = ""
        self.cancelled = False
        self.result = None
        #: Флаг отмены: ``progress`` перестаёт обновлять задачу, а сама
        #: функция может проверять его сама, если знает, как остановиться.
        self.cancel_event = threading.Event()

    def as_dict(self) -> dict:
        """Копия состояния для выдачи наружу."""
        return {
            "id": self.id,
            "kind": self.kind,
            "title": self.title,
            "started": self.started,
            "step": self.step,
            "percent": self.percent,
            "message": self.message,
            "done": self.done,
            "ok": self.ok,
            "error": self.error,
            "cancelled": self.cancelled,
            "result": self.result,
        }


class JobRunner:
    """Реестр задач и их потоков.

    ``listener`` (необязательный) получает копию задачи после каждого
    изменения: по нему ``api`` шлёт события ``job`` в мост WebView2.
    """

    def __init__(self, limit: int = DEFAULT_LIMIT, listener=None) -> None:
        try:
            self._limit = max(1, int(limit))
        except (TypeError, ValueError):
            self._limit = DEFAULT_LIMIT
        self._lock = threading.Lock()
        self._jobs: dict[str, Job] = {}
        self._order: list[str] = []
        self._active: dict[str, str] = {}
        self._counter = 0
        self._listener = listener
        self._shutting_down = False

    # ---- настройка ---------------------------------------------------------
    def set_listener(self, listener) -> None:
        """Подменить подписчика (``None`` — отключить)."""
        with self._lock:
            self._listener = listener

    # ---- запуск ------------------------------------------------------------
    def submit(self, kind: str, fn, *, title: str = "") -> dict:
        """Запустить ``fn(progress)`` в daemon-потоке.

        ``progress(text=None, percent=None, step=None)`` обновляет задачу.
        Возвращает ``{"accepted", "job", "error", "reason"}``: ``accepted``
        False — такой ``kind`` уже выполняется (``reason="busy"``).
        """
        kind = str(kind or "job")
        with self._lock:
            if self._shutting_down:
                return {"accepted": False, "job": None,
                        "error": "приложение закрывается", "reason": "shutdown"}
            if kind in self._active:
                return {"accepted": False, "job": None, "error": "busy",
                        "reason": "busy"}
            self._counter += 1
            job = Job(f"j-{self._counter}", kind, title)
            self._jobs[job.id] = job
            self._order.append(job.id)
            self._active[kind] = job.id
            self._trim_locked()
            snapshot = job.as_dict()
        self._notify(snapshot)
        thread = threading.Thread(target=self._run, args=(job, fn),
                                  daemon=True, name=f"job-{job.id}")
        thread.start()
        return {"accepted": True, "job": job.id, "error": None, "reason": ""}

    def _run(self, job: Job, fn) -> None:
        """Тело потока: progress-замыкание, результат, finally-фиксация."""
        cancel = job.cancel_event

        def progress(text=None, percent=None, step=None) -> None:
            with self._lock:
                if job.done or cancel.is_set():
                    return
                if text is not None:
                    job.message = str(text)
                if percent is not None:
                    try:
                        job.percent = max(0, min(100, int(percent)))
                    except (TypeError, ValueError):
                        pass
                if step is not None:
                    job.step = str(step)
                snapshot = job.as_dict()
            self._notify(snapshot)

        ok = False
        error = ""
        result = None
        try:
            if cancel.is_set():
                ok = True
            else:
                result = fn(progress)
                ok, error = _interpret(result)
        except Exception as exc:  # noqa: BLE001
            ok = False
            error = f"{type(exc).__name__}: {exc}"
        finally:
            with self._lock:
                # Отменённая задача — не успех: UI должен видеть, что работа
                # оборвана, а не «готово» с наполовину выполненным действием.
                if cancel.is_set():
                    ok = False
                    error = error or "задача отменена"
                job.done = True
                job.ok = ok
                job.error = error
                job.result = result
                if cancel.is_set():
                    job.cancelled = True
                self._active.pop(job.kind, None)
                snapshot = job.as_dict()
            self._notify(snapshot)

    # ---- чтение ------------------------------------------------------------
    def get(self, job_id: str) -> dict | None:
        """Копия задачи по id или ``None``."""
        with self._lock:
            job = self._jobs.get(str(job_id or ""))
            return job.as_dict() if job is not None else None

    def list(self, limit: int | None = None) -> list[dict]:
        """Копии задач, новые сверху; ``limit`` — сколько максимум."""
        with self._lock:
            ids = list(reversed(self._order))
            if limit is not None:
                try:
                    ids = ids[:max(0, int(limit))]
                except (TypeError, ValueError):
                    pass
            return [self._jobs[job_id].as_dict() for job_id in ids
                    if job_id in self._jobs]

    # ---- отмена ------------------------------------------------------------
    def cancel(self, job_id: str) -> bool:
        """Best-effort отмена: выставляет флаг, поток может её не заметить."""
        with self._lock:
            job = self._jobs.get(str(job_id or ""))
            if job is None or job.done:
                return False
            job.cancel_event.set()
            job.cancelled = True
            snapshot = job.as_dict()
        self._notify(snapshot)
        return True

    # ---- служебное ---------------------------------------------------------
    def shutdown(self) -> None:
        """Запретить новые задачи и пометить все активные отменёнными.

        Поток задачи нельзя убить: флаг лишь просит её остановиться, а
        ``progress`` и ``_wait`` в ``api`` проверяют его и не поднимают Xray
        или zapret после закрытия окна.
        """
        snapshots: list[dict] = []
        with self._lock:
            self._shutting_down = True
            for job in self._jobs.values():
                if job.done:
                    continue
                job.cancel_event.set()
                job.cancelled = True
                snapshots.append(job.as_dict())
        for snapshot in snapshots:
            self._notify(snapshot)

    def _trim_locked(self) -> None:
        """Убрать старые завершённые задачи сверх лимита (активные не трогаем)."""
        while len(self._order) > self._limit:
            victim = None
            for job_id in self._order:
                job = self._jobs.get(job_id)
                if job is not None and not job.done:
                    continue
                victim = job_id
                break
            if victim is None:
                return
            self._order.remove(victim)
            self._jobs.pop(victim, None)

    def _notify(self, snapshot: dict) -> None:
        """Отдать копию подписчику вне замка; его сбой задачу не ломает."""
        with self._lock:
            listener = self._listener
        if listener is None:
            return
        try:
            listener(snapshot)
        except Exception:  # noqa: BLE001
            pass


def _interpret(result) -> tuple[bool, str]:
    """Привести возврат функции к ``(ok, error)``.

    ``dict`` с ``ok`` — основной путь; ``False`` — явный отказ; всё
    остальное (``None``, число, строка) считается успехом.
    """
    if isinstance(result, dict):
        ok = bool(result.get("ok", True))
        error = "" if ok else str(result.get("error") or "не удалось")
        return ok, error
    if result is False:
        return False, "не удалось"
    return True, ""
