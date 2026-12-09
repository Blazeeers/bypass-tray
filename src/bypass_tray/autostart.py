"""Автозапуск: ярлык на ``run.bat`` в папке «Автозагрузка» пользователя.

Права администратора не нужны: ярлык лежит в профиле пользователя. Создаётся
через WScript.Shell (PowerShell), потому что чистого stdlib-способа сделать
.lnk нет.
"""

from __future__ import annotations

import os
import subprocess
import sys
from pathlib import Path

from .actions import CREATE_NO_WINDOW


def project_root() -> Path:
    return Path(__file__).resolve().parents[2]


def run_bat() -> Path:
    return project_root() / "run.bat"


def link_path() -> Path:
    base = os.environ.get("APPDATA") or str(Path.home() / "AppData" / "Roaming")
    return (Path(base) / "Microsoft" / "Windows" / "Start Menu" / "Programs"
            / "Startup" / "bypass-tray.lnk")


def current_target() -> Path | None:
    """Файл, на который сейчас должен вести ярлык автозапуска.

    В сборке — сам exe, из исходников — ``run.bat``. ``None`` — файла нет,
    автозапуск заведомо нерабочий.
    """
    if getattr(sys, "frozen", False):
        executable = Path(sys.executable).resolve()
        return executable if executable.is_file() else None
    target = run_bat()
    return target.resolve() if target.is_file() else None


def _shortcut_points_to(link: Path, target: Path) -> bool:
    """Указывает ли ярлык ``link`` на ``target``.

    Путь пишется в .lnk целиком (LinkInfo), поэтому ищем его в байтах файла
    в UTF-16LE и системной кодировке — без запуска PowerShell на каждом
    старте. Кодировка сравнивается та же, что пишет ``enable()``; регистр —
    без учёта, как принято в Windows для путей.
    """
    try:
        data = link.read_bytes()
    except OSError:
        return False
    text = str(target)
    for encoding in ("utf-16-le", "mbcs", "utf-8"):
        try:
            encoded = text.encode(encoding)
        except (LookupError, UnicodeError):
            continue
        if encoded and encoded in data:
            return True
    # Регистр: байты не сравнить без учёта регистра (UTF-16LE сломается),
    # поэтому декодируем тело ярлыка и сверяем текст.
    wanted = text.casefold()
    for encoding in ("mbcs", "utf-16-le"):
        try:
            decoded = data.decode(encoding, errors="ignore")
        except LookupError:
            continue
        if wanted in decoded.casefold():
            return True
    return False


def is_enabled() -> bool:
    """Включён ли автозапуск: ярлык есть и ведёт на текущую программу.

    После переустановки в другую папку прежний ярлык указывает на удалённый
    файл: считать такой автозапуск рабочим нельзя (иначе «Подключаться при
    входе» включён, а программа не запускается).
    """
    link = link_path()
    try:
        if not link.is_file():
            return False
    except OSError:
        return False
    target = current_target()
    if target is None:
        return False
    return _shortcut_points_to(link, target)


def _ps_quote(value: str) -> str:
    """Строка PowerShell в одинарных кавычках; апостроф внутри удваивается."""
    return "'" + str(value).replace("'", "''") + "'"


def _discard(path: Path) -> None:
    """Убирает временный файл; сбой очистки не должен скрывать причину."""
    try:
        path.unlink(missing_ok=True)
    except OSError:
        pass


def enable() -> bool:
    """Создаёт ярлык в автозагрузке. False — если не вышло.

    Новый ярлык собирается во временном файле и подменяет старый атомарно:
    при сбое PowerShell прежний автозапуск остаётся рабочим.
    """
    target = link_path()
    if not target.parent.is_dir():
        return False
    frozen = bool(getattr(sys, "frozen", False))
    # Та же цель, которую проверяет is_enabled(): ярлык и проверка не разойдутся.
    executable = current_target()
    if executable is None:
        return False
    workdir = executable.parent if frozen else project_root()
    # Ярлык собирается рядом и подменяет старый только после успеха: если
    # PowerShell недоступен, прежний автозапуск остаётся на месте.
    # WScript.Shell требует имя с расширением .lnk: иначе CreateShortcut
    # падает, и автозапуск не создаётся вовсе.
    temp = target.with_name(f"{target.stem}.tmp-{os.getpid()}{target.suffix}")
    try:
        temp.unlink(missing_ok=True)
    except OSError:
        return False
    script = (
        "$ErrorActionPreference = 'Stop';"
        "$s = (New-Object -ComObject WScript.Shell).CreateShortcut("
        + _ps_quote(str(temp)) + ");"
        "$s.TargetPath = " + _ps_quote(str(executable)) + ";"
        "$s.WorkingDirectory = " + _ps_quote(str(workdir)) + ";"
        # Признак автозапуска: окно при входе в Windows не открывается.
        + "$s.Arguments = '--autostart';"
        + ("$s.IconLocation = " + _ps_quote(str(executable) + ",0") + ";"
           if frozen else "")
        + "$s.Description = 'Обходы';$s.Save()"
    )
    try:
        completed = subprocess.run(
            ["powershell", "-NoProfile", "-Command", script],
            capture_output=True, timeout=30, close_fds=True,
            creationflags=CREATE_NO_WINDOW,
        )
    except (OSError, subprocess.SubprocessError):
        _discard(temp)
        return False
    if completed.returncode != 0 or not temp.is_file():
        _discard(temp)
        return False
    try:
        os.replace(temp, target)
    except OSError:
        _discard(temp)
        return False
    return target.is_file()


def disable() -> bool:
    """Удаляет ярлык автозапуска. True — если ярлыка больше нет."""
    target = link_path()
    try:
        target.unlink(missing_ok=True)
        return True
    except OSError:
        return not target.exists()
