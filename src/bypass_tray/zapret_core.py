"""Поколение zapret: v1 (``winws.exe``) и 2.0 (``winws2.exe``).

Модуль намеренно не импортирует другие модули проекта: его тянут
``status``, ``strategy``, ``config`` и ``components``, а взаимные импорты
между ними уже образуют кольца.
"""

from __future__ import annotations

from pathlib import Path

CORE_V1 = "v1"
CORE_V2 = "v2"
CORE_UNKNOWN = ""


def exe_name(core: str) -> str:
    """Имя исполняемого файла ядра; пустая строка — поколение неизвестно."""
    if core == CORE_V2:
        return "winws2.exe"
    if core == CORE_V1:
        return "winws.exe"
    return ""


def detect(zapret_dir) -> str:
    """Поколение по файлам каталога zapret. Ошибки чтения — «неизвестно».

    2.0 узнаётся по ``bin\\winws2.exe`` или каталогу ``lua\\`` (в 1.10.x его
    нет), v1 — по ``bin\\winws.exe``. Смешанный каталог считается 2.0:
    при обновлении поверх старой версии важнее новое ядро.
    """
    if not zapret_dir:
        return CORE_UNKNOWN
    try:
        root = Path(zapret_dir)
        if (root / "bin" / "winws2.exe").is_file():
            return CORE_V2
        if (root / "lua").is_dir():
            return CORE_V2
        if (root / "bin" / "winws.exe").is_file():
            return CORE_V1
    except (OSError, TypeError, ValueError):
        return CORE_UNKNOWN
    return CORE_UNKNOWN


def from_cmdline(cmd) -> str:
    """Поколение по командной строке.

    ``winws2`` проверяется раньше ``winws``: иначе 2.0 приняли бы за v1,
    потому что имя ``winws2.exe`` содержит ``winws``.
    """
    try:
        text = str(cmd or "").lower()
    except (TypeError, ValueError):
        return CORE_UNKNOWN
    if "winws2" in text:
        return CORE_V2
    if "winws" in text:
        return CORE_V1
    return CORE_UNKNOWN
