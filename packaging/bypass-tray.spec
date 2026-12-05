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
coll = COLLECT(
    exe,
    a.binaries,
    a.datas,
    strip=False,
    upx=False,
    name="Обходы",
)
