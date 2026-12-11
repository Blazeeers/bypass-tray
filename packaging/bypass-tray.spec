# -*- mode: python ; coding: utf-8 -*-
"""ONEDIR-сборка «Обходы»: быстрый старт, bin/data рядом с exe."""

import sys
from pathlib import Path

from PyInstaller.utils.hooks import collect_data_files, collect_submodules

ROOT = Path(SPECPATH).resolve().parent
SRC = ROOT / "src"
LAUNCHER = ROOT / "packaging" / "launcher.py"
BIN = ROOT / "bin"
DATA = ROOT / "data"
WEB = SRC / "bypass_tray" / "web"
ICON = ROOT / "packaging" / "bypass-tray.ico"
VERSION_FILE = ROOT / "packaging" / "version_info.txt"

# bin/ генерируется на этапе сборки (blocked.ensure + xray.ensure_core — шаг 3
# build.bat, в CI «подготовка bin»). Spec ссылается на него в datas, поэтому
# без явной проверки PyInstaller упал бы на несуществующем пути с непонятной
# ошибкой (план 3.3). Даём внятную ошибку с инструкцией.
if not BIN.is_dir():
    raise SystemExit(
        f"Сборка прервана: не найден каталог bin/ ({BIN}).\n"
        "Он создаётся подготовкой компонентов (ядро Xray + список Re:filter).\n"
        "Выполните один из способов:\n"
        "  1) build.bat — шаг 3 сам готовит bin и затем собирает .exe;\n"
        "  2) вручную: set PYTHONPATH=src && python -c \"from bypass_tray "
        "import blocked, xray; blocked.ensure(); xray.ensure_core()\".")

# web/ кладём в корень сборки: web_window.web_root() ищет <_MEIPASS>/web и
# <exe>/web. pywebview тянет pythonnet/clr в рантайме — их подмодули и данные
# PyInstaller сам не видит, поэтому собираем явно.
hiddenimports = (collect_submodules("pystray")
                 + collect_submodules("webview")
                 + ["PIL._tkinter_finder", "clr", "clr_loader", "pythonnet"])

a = Analysis(
    [str(LAUNCHER)],
    pathex=[str(SRC)],
    binaries=[],
    datas=[(str(BIN), "bin"), (str(DATA), "data"),
           (str(WEB), "web"),
           (str(ROOT / "LICENSE"), "."),
           (str(ROOT / "THIRD_PARTY.md"), ".")]
          + collect_data_files("webview"),
    hiddenimports=hiddenimports,
    hookspath=[],
    runtime_hooks=[],
    excludes=["tkinter.test"],
    noarchive=False,
)
pyz = PYZ(a.pure)

exe = EXE(
    pyz,
    a.scripts,
    [],
    exclude_binaries=True,
    name="Обходы",
    debug=False,
    bootloader_ignore_signals=False,
    strip=False,
    upx=False,
    console=False,
    icon=str(ICON),
    version=str(VERSION_FILE),
    contents_directory=".",
)
# Автономный деинсталлятор (план 6.1): второй exe из той же Analysis. Логика
# удаления та же (bypass_tray.uninstall), диспетчеризация по имени exe — в
# launcher.py. console=True, чтобы unins.exe показывал ход удаления. Версию не
# задаём: version_info.txt привязан к Обходы.exe.
unins_exe = EXE(
    pyz,
    a.scripts,
    [],
    exclude_binaries=True,
    name="unins",
    debug=False,
    bootloader_ignore_signals=False,
    strip=False,
    upx=False,
    console=True,
    icon=str(ICON),
    contents_directory=".",
)
coll = COLLECT(
    exe,
    unins_exe,
    a.binaries,
    a.datas,
    strip=False,
    upx=False,
    name="Обходы",
)
