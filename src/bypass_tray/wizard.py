"""Мастер первого запуска: конечный автомат шагов установки.

Здесь только переходы и их проверка: шаги ``components → strategy → verify
→ autostart → done``. Сами шаги (скачивание, подбор стратегии, проверки,
автозапуск) выполняет вызывающий — ``api``/``jobs`` — и сообщает результат
через :meth:`Wizard.advance`. Такое разделение позволяет тестировать
логику без сети и UAC.

Состояние живёт в ``state.json`` под ключом ``wizard``:

    {"schema": 1, "step": "components|strategy|verify|autostart|done|failed:<шаг>",
     "done_at": <время>, "skipped": [...], "results": {шаг: результат}}
"""

from __future__ import annotations

import time

from . import zapret_core

#: Порядок шагов мастера.
STEPS = ("components", "strategy", "verify", "autostart")

#: Что можно пропустить: установку и подбор стратегии — нельзя.
SKIPPABLE = ("verify", "autostart")

SCHEMA = 1


def _blank() -> dict:
    return {"schema": SCHEMA, "step": STEPS[0], "done_at": 0.0,
            "skipped": [], "results": {}}


def _copy(data: dict) -> dict:
    """Копия состояния без общих изменяемых объектов."""
    result = dict(data)
    result["skipped"] = list(data.get("skipped") or [])
    results = data.get("results")
    result["results"] = dict(results) if isinstance(results, dict) else {}
    return result


def is_done(state: dict | None) -> bool:
    """Мастер пройден полностью."""
    raw = (state or {}).get("wizard") if isinstance(state, dict) else None
    return isinstance(raw, dict) and str(raw.get("step") or "") == "done"


def needs_run(state: dict | None, cfg: dict | None = None) -> bool:
    """Нужен ли мастер: он не пройден или компоненты не установлены.

    Даже при пройденном мастере отсутствие zapret/tg-ws-proxy (например,
    пользователь удалил папку) снова зовёт мастер: без них обход не работает.
    Засчитывается только ядро 2.0: старая 1.x — это ещё не рабочий обход.
    """
    if not is_done(state):
        return True
    try:
        from . import components

        installed = components.installed(cfg)
    except Exception:  # noqa: BLE001
        return True
    return not (installed.get("zapret") and installed.get("tgws")
                and installed.get("zapret_core") == zapret_core.CORE_V2)


class Wizard:
    """Состояние мастера и разрешённые переходы."""

    def __init__(self, data: dict | None = None) -> None:
        self.data = self._normalise(data)

    @staticmethod
    def _normalise(data: dict | None) -> dict:
        base = _blank()
        if not isinstance(data, dict):
            return base
        step = str(data.get("step") or "")
        if step == "done" or step in STEPS:
            base["step"] = step
        elif step.startswith("failed:") and step.split(":", 1)[1] in STEPS:
            base["step"] = step
        try:
            base["done_at"] = float(data.get("done_at") or 0)
        except (TypeError, ValueError):
            base["done_at"] = 0.0
        skipped = data.get("skipped")
        if isinstance(skipped, (list, tuple)):
            base["skipped"] = [str(item) for item in skipped
                               if str(item) in SKIPPABLE]
        results = data.get("results")
        if isinstance(results, dict):
            base["results"] = dict(results)
        return base

    @classmethod
    def load(cls, state: dict | None) -> "Wizard":
        """Создать мастер из ``state.json`` (ключ ``wizard``) или его среза."""
        if isinstance(state, dict) and isinstance(state.get("wizard"), dict):
            raw = state["wizard"]
        else:
            raw = state
        return cls(raw)

    def current_step(self) -> str:
        """Текущий шаг без отметки ``failed:``."""
        step = str(self.data.get("step") or "")
        if step.startswith("failed:"):
            return step.split(":", 1)[1]
        return step

    def to_state(self) -> dict:
        """Срез для записи: ``{"wizard": {...}}`` — смёржить в state.json."""
        return {"wizard": _copy(self.data)}

    def advance(self, result=None) -> str:
        """Шаг пройден: запомнить результат и перейти дальше.

        Повторный вызов на ``done`` ничего не меняет. После неудачи
        (``failed:<шаг>``) успешный вызов стирает отметку и идёт дальше.
        """
        step = self.current_step()
        if step == "done":
            return "done"
        if step not in STEPS:
            self.data["step"] = STEPS[0]
            return self.data["step"]
        if result is not None:
            results = self.data.setdefault("results", {})
            results[step] = result
        index = STEPS.index(step)
        if index + 1 < len(STEPS):
            self.data["step"] = STEPS[index + 1]
        else:
            self.data["step"] = "done"
            self.data["done_at"] = time.time()
        return self.data["step"]

    def next(self) -> str:
        """Перейти к следующему шагу, ничего не устанавливая («Далее»).

        Установку и подбор по-прежнему делает вызывающий; этот переход нужен,
        когда компоненты уже актуальны и повторная установка не требуется.
        """
        step = self.current_step()
        if step not in STEPS:
            raise ValueError(f"шаг «{step}» уже последний")
        return self.advance()

    def back(self) -> str:
        """Вернуться на предыдущий шаг; с первого шага и с ``done`` — отказ."""
        step = self.current_step()
        if step not in STEPS:
            raise ValueError(f"шаг «{step}» не имеет предыдущего")
        index = STEPS.index(step)
        if index == 0:
            raise ValueError("это первый шаг мастера")
        self.data["step"] = STEPS[index - 1]
        return self.data["step"]

    def fail(self, step: str, error: str = "") -> str:
        """Шаг не удался: отметить ``failed:<шаг>`` и запомнить причину."""
        step = str(step or "")
        if step not in STEPS:
            raise ValueError(f"неизвестный шаг мастера: {step!r}")
        self.data["step"] = f"failed:{step}"
        results = self.data.setdefault("results", {})
        results[step] = {"error": str(error)}
        return self.data["step"]

    def skip(self, step: str | None = None) -> str:
        """Пропустить шаг. Установку и стратегию пропускать нельзя."""
        step = str(step or self.current_step())
        if step not in STEPS:
            raise ValueError(f"неизвестный шаг мастера: {step!r}")
        if step not in SKIPPABLE:
            raise ValueError(f"шаг «{step}» пропустить нельзя")
        if self.current_step() != step:
            raise ValueError(
                f"сейчас шаг «{self.current_step()}», а не «{step}»")
        skipped = self.data.setdefault("skipped", [])
        if step not in skipped:
            skipped.append(step)
        return self.advance()
