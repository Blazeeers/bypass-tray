"""Точка входа PyInstaller: GUI-трей и автономный деинсталлятор.

Одна Analysis даёт два exe: ``Обходы.exe`` (трей) и ``unins.exe`` (автономное
удаление, план 6.1). Сценарий выбирается по имени exe — так ``unins.exe``
переиспользует всю сборку и не требует отдельного бандла.
"""

from __future__ import annotations

import sys
from pathlib import Path

#: Имя автономного деинсталлятора: второй exe той же ONEDIR-сборки.
UNINSTALLER_EXE = "unins.exe"


def _is_uninstaller() -> bool:
    """True, если запущен unins.exe, а не основной трей."""
    return Path(sys.executable).name.casefold() == UNINSTALLER_EXE


if __name__ == "__main__":
    if _is_uninstaller():
        from bypass_tray import uninstall

        sys.exit(uninstall.standalone())
    from bypass_tray.__main__ import main

    sys.exit(main())