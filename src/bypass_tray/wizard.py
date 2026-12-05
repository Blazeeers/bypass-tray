"""Мастер первого запуска: конечный автомат шагов установки.

Здесь только переходы и их проверка: шаги ``transfer → components → vpn →
telegram → profiles → strategy → verify → autostart → done``. Сами шаги
(скачивание, подбор стратегии, проверки, автозапуск) выполняет вызывающий —
``api``/``jobs`` — и сообщает результат через :meth:`Wizard.advance`. Такое
разделение позволяет тестировать логику без сети и UAC.

Состояние живёт в ``state.json`` под ключом ``wizard``:

    {"schema": 2, "step": "transfer|components|vpn|telegram|profiles|strategy|
     verify|autostart|done|failed:<шаг>", "done_at": <время>,
     "skipped": [...], "results": {шаг: результат}, "notes": {шаг: текст}}

Схема 1 (старые установки) читается как есть: имена шагов ``components``,
``strategy``, ``verify``, ``autostart`` совпадают с новым кортежем, шаг и
результаты не сбрасываются, ``skipped`` чистится по новому списку, а
отсутствующие шаги в него не добавляются.
"""

from __future__ import annotations

import time

from . import zapret_core

#: Порядок шагов мастера.
STEPS = ("transfer", "components", "vpn", "telegram", "profiles",
         "strategy", "verify", "autostart")

#: Что можно пропустить: подбор стратегии — нельзя, остальное можно.
SKIPPABLE = tuple(step for step in STEPS if step != "strategy")

SCHEMA = 2


def _blank() -> dict:
    return {"schema": SCHEMA, "step": STEPS[0], "done_at": 0.0,
            "skipped": [], "results": {}, "notes": {}}


def _copy(data: dict) -> dict:
    """Копия состояния без общих изменяемых объектов."""
    result = dict(data)
    result["skipped"] = list(data.get("skipped") or [])
    results = data.get("results")
    result["results"] = dict(results) if isinstance(results, dict) else {}
    notes = data.get("notes")
    result["notes"] = dict(notes) if isinstance(notes, dict) else {}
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
        # Имена шагов схемы 1 есть в новом кортеже: шаг находится по имени,
        # поэтому его индекс пересчитывается по STEPS, а пройденное не рвётся.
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
        notes = data.get("notes")
        if isinstance(notes, dict):
            base["notes"] = {str(step_name): str(text)
                             for step_name, text in notes.items()
                             if str(step_name) in STEPS}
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

    def can_back(self) -> bool:
        """Есть ли предыдущий шаг: с первого и с ``done`` — нет."""
        step = self.current_step()
        return step in STEPS and STEPS.index(step) > 0

    def can_next(self) -> bool:
        """Есть ли следующий шаг; последний закрывает «Завершить»."""
        if str(self.data.get("step") or "").startswith("failed:"):
            return False
        step = self.current_step()
        return step in STEPS and STEPS.index(step) < len(STEPS) - 1

    @staticmethod
    def _known(step) -> str:
        name = str(step or "")
        if name not in STEPS:
            raise ValueError(f"неизвестный шаг мастера: {name!r}")
        return name

    def set_result(self, step, payload) -> str:
        """Запомнить результат шага, не двигая мастер (для шагов без перехода)."""
        name = self._known(step)
        results = self.data.setdefault("results", {})
        results[name] = payload
        return name

    def note(self, step, text) -> str:
        """Заметка шага для UI: чем закончился, что осталось."""
        name = self._known(step)
        notes = self.data.setdefault("notes", {})
        notes[name] = str(text)
        return name

    def reset(self) -> str:
        """Начать мастер заново: шаг, результаты, пропуски и заметки — пустые."""
        self.data = _blank()
        return self.data["step"]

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

    def clear_failure(self) -> str:
        """Снять отметку ``failed:``, оставшись на том же шаге.

        Нужна повторной проверке: новый прогон доказывает, что шаг жив, и
        «Далее» снова должна работать без обязательного «Назад».
        """
        step = self.current_step()
        if str(self.data.get("step") or "").startswith("failed:"):
            self.data["step"] = step
        return self.data["step"]

    def skip(self, step: str | None = None) -> str:
        """Пропустить шаг. Подбор стратегии пропускать нельзя."""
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
