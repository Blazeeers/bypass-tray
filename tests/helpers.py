"""Общие помощники GUI-тестов: тестовый режим и скрытый корень Tk.

Тесты строят настоящие панели, но показывать их на экране нельзя. Импорт
модуля включает ``BYPASS_TRAY_TEST`` до создания окон, а :func:`hidden_root`
возвращает уже скрытый ``Tk`` — его виджеты можно наполнять без мелькания.
"""

from __future__ import annotations

import os


def enable_test_mode() -> None:
    """Включает тестовый режим: ``runtime.is_test_mode()`` станет ``True``."""
    os.environ["BYPASS_TRAY_TEST"] = "1"


def hidden_root():
    """Создаёт корневое окно Tk и сразу прячет его."""
    import tkinter as tk

    enable_test_mode()
    root = tk.Tk()
    root.withdraw()
    return root
