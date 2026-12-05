"""Пути самой программы: исходники и собранный ONEDIR.

В исходном дереве ``__file__`` лежит в ``src/bypass_tray``, поэтому корень —
``parents[2]``. В собранном exe (PyInstaller ``sys.frozen``) такого корня нет:
там программа живёт рядом с ``Обходы.exe``, и ``parents[2]`` уводит выше
папки сборки. Один этот модуль решает, где искать файлы, — остальные не
должны считать глубину путей сами.
"""

from __future__ import annotations

import sys
from pathlib import Path


def is_frozen() -> bool:
    """True, если код запущен из собранного PyInstaller-архива."""
    return bool(getattr(sys, "frozen", False))


def app_dir() -> Path:
    """Каталог программы: папка exe в сборке, корень проекта из исходников."""
    if is_frozen():
        return Path(sys.executable).resolve().parent
    return Path(__file__).resolve().parents[2]


def project_root() -> Path:
    """Корень рабочего дерева.

    В исходниках это каталог с ``src``/``run.bat``; в сборке — каталог рядом
    с exe (там же лежат ``bin``, ``data`` и ``web``).
    """
    return app_dir()
