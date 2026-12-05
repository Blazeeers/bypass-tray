"""Проверка и подготовка обновления самой программы.

Сеть здесь только в ``latest_release``/``prepare``; ``cached`` и ``current_version``
ничего не запрашивают — их зовёт снимок панели каждую секунду. Последний
ответ GitHub лежит в ``%APPDATA%\\bypass-tray\\app_release.json`` (6 часов),
чтобы кнопка «Проверить» не дёргала API без нужды.
"""

from __future__ import annotations

import json
import os
import re
import tempfile
import threading
import time
import urllib.request
import zipfile
from pathlib import PurePosixPath
from pathlib import Path

from . import __version__, config, updates

#: Сколько кэш релиза считается свежим.
CACHE_TTL = 6 * 3600.0

#: Тестовое переопределение источника релиза: локальный zip или URL.
#: При заданном ``BYPASS_TRAY_UPDATE_URL`` GitHub не запрашивается вовсе.
UPDATE_URL_ENV = "BYPASS_TRAY_UPDATE_URL"
UPDATE_VERSION_ENV = "BYPASS_TRAY_UPDATE_VERSION"
UPDATE_VERSION_FALLBACK = "9.9.9"

#: Имя exe собранной программы: по нему узнаём настоящий архив релиза.
EXE_NAME = "Обходы.exe"

#: Каталог скачивания под ``%TEMP%`` (не %APPDATA%: настройки не трогаем).
DOWNLOAD_DIR_NAME = "bypass-tray-update"

#: Кэш в памяти для снимка: файл читается не чаще раза в 20 секунд.
_MEMO_TTL = 20.0
_memo: dict = {"at": 0.0, "data": None}
_memo_lock = threading.Lock()

#: Автопроверка раз в сутки: не больше одного потока и одного запроса.
_auto_lock = threading.Lock()
_auto_last = 0.0
_auto_running = False


def current_version() -> str:
    """Версия установленной программы (``bypass_tray.__version__``)."""
    try:
        return str(__version__ or "").strip()
    except Exception:  # noqa: BLE001
        return ""


# ---- сравнение версий ------------------------------------------------------


def _version_tuple(text: str) -> tuple[int, ...] | None:
    """«v2.0.10» → ``(2, 0, 10)``; ``None``, если это не числовая версия.

    Сравнивать строки нельзя: «2.0.10» как текст меньше «2.0.9». Суффикс
    пререлиза отбрасывается — такие релизы всё равно не ставим.
    """
    raw = str(text or "").strip()
    if not raw:
        return None
    raw = raw.lstrip("vV")
    for separator in ("-", "+"):
        if separator in raw:
            raw = raw.split(separator, 1)[0]
    parts = raw.split(".")
    if not parts or any(not part.isdigit() for part in parts):
        return None
    return tuple(int(part) for part in parts)


def _is_newer(installed: str, latest: str) -> bool:
    """Установленная версия строго старше последней."""
    have = _version_tuple(installed)
    want = _version_tuple(latest)
    if have is None or want is None:
        return False
    size = max(len(have), len(want))
    have += (0,) * (size - len(have))
    want += (0,) * (size - len(want))
    return have < want


# ---- кэш -------------------------------------------------------------------


def cache_path() -> Path:
    """Путь кэша последнего релиза программы."""
    return config.config_dir() / "app_release.json"


def _read_cache() -> dict | None:
    try:
        data = json.loads(cache_path().read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return None
    return data if isinstance(data, dict) else None


def _write_cache(release: dict) -> None:
    payload = dict(release)
    payload["checked_at"] = time.time()
    try:
        path = cache_path()
        temporary = path.with_suffix(".tmp")
        temporary.write_text(
            json.dumps(payload, ensure_ascii=False), encoding="utf-8")
        os.replace(temporary, path)
    except OSError:
        pass


def _release_from(data: dict) -> dict:
    return {
        "tag": str(data.get("tag") or ""),
        "version": str(data.get("version") or ""),
        "url": str(data.get("url") or ""),
        "size": int(data.get("size") or 0),
        "published_at": str(data.get("published_at") or ""),
    }


# ---- GitHub ----------------------------------------------------------------


def _fetch_release(timeout: float = 6.0) -> dict:
    """Сырой ответ GitHub ``releases/latest`` (без разбора ассетов)."""
    request = urllib.request.Request(
        f"https://api.github.com/repos/{updates.APP_REPO}/releases/latest",
        headers={"Accept": "application/vnd.github+json",
                 "User-Agent": "bypass-tray"},
    )
    with urllib.request.urlopen(request, timeout=max(1.0, float(timeout))) as response:
        return json.loads(response.read())


def _parse_release(data: dict) -> dict | None:
    """Выбирает релиз и его zip-ассет; пререлизы и черновики пропускает."""
    if not isinstance(data, dict):
        return None
    if data.get("prerelease") or data.get("draft"):
        return None
    tag = str(data.get("tag_name") or "").strip()
    if not tag:
        return None
    asset = None
    for item in data.get("assets") or []:
        item = item if isinstance(item, dict) else {}
        name = str(item.get("name") or "").lower()
        url = str(item.get("browser_download_url") or "")
        if name.endswith(".zip") and url:
            asset = item
            break
    if asset is None:
        return None
    url = str(asset.get("browser_download_url") or "")
    try:
        updates._safe_url(url)
    except ValueError:
        return None
    return {
        "tag": tag,
        "version": tag.lstrip("vV"),
        "url": url,
        "size": int(asset.get("size") or 0),
        "published_at": str(data.get("published_at") or ""),
    }


def latest_release(timeout: float = 6.0) -> dict | None:
    """Последний релиз: ``{tag, version, url, size, published_at}``.

    Свежий кэш (моложе 6 часов) отдаётся без сети. ``None`` — GitHub не
    ответил, релиза нет или он помечен пререлизом. Если задан
    ``BYPASS_TRAY_UPDATE_URL``, вместо GitHub разбирается этот архив (для
    тестов самообновления); версия — из ``BYPASS_TRAY_UPDATE_VERSION``,
    имени файла, ``pyproject.toml`` внутри zip или ``9.9.9``.
    """
    override = str(os.environ.get(UPDATE_URL_ENV) or "").strip()
    if override:
        return _env_release(override)
    cached = _read_cache()
    if cached:
        age = time.time() - float(cached.get("checked_at") or 0)
        if age < CACHE_TTL and cached.get("url"):
            return _release_from(cached)
    try:
        data = _fetch_release(timeout)
    except Exception:  # noqa: BLE001 - нет сети не должно ронять вызывающего
        return None
    release = _parse_release(data)
    if release is None:
        return None
    _write_cache(release)
    return release


# ---- тестовое переопределение релиза ---------------------------------------


def _version_from_text(text: str) -> str:
    match = re.search(r'(?m)^\s*version\s*=\s*"([^"]+)"', text)
    return match.group(1).strip() if match else ""


def _version_from_name(path: Path) -> str:
    match = re.search(r"(\d+(?:\.\d+)+)", path.stem)
    return match.group(1) if match else ""


def _version_from_zip(path: Path) -> str:
    try:
        with zipfile.ZipFile(path) as archive:
            for name in archive.namelist():
                leaf = PurePosixPath(str(name).replace("\\", "/")).name
                if leaf.casefold() == "pyproject.toml":
                    return _version_from_text(
                        archive.read(name).decode("utf-8", "replace"))
    except (OSError, zipfile.BadZipFile, KeyError):
        return ""
    return ""


def _env_archive(value: str) -> Path:
    """Локальный путь к тестовому архиву; http(s)/file: скачиваются в %TEMP%."""
    lowered = value.lower()
    if lowered.startswith(("http://", "https://", "file:")):
        target = download_dir() / "release-probe.zip"
        request = urllib.request.Request(value, headers={"User-Agent": "bypass-tray"})
        with urllib.request.urlopen(request, timeout=15) as response:
            with target.open("wb") as handle:
                while True:
                    chunk = response.read(65536)
                    if not chunk:
                        break
                    handle.write(chunk)
        return target
    return Path(value)


def _env_release(value: str) -> dict | None:
    try:
        path = _env_archive(value)
    except Exception:  # noqa: BLE001 - битый тестовый URL = «релиза нет»
        return None
    version = str(os.environ.get(UPDATE_VERSION_ENV) or "").strip()
    if not version and path.exists():
        version = (_version_from_name(path) or _version_from_zip(path)
                   or UPDATE_VERSION_FALLBACK)
    if not version:
        version = UPDATE_VERSION_FALLBACK
    size = 0
    try:
        size = int(path.stat().st_size)
    except OSError:
        pass
    return {"tag": f"v{version}", "version": version, "url": value,
            "size": size, "published_at": ""}


# ---- проверка --------------------------------------------------------------


def _block(installed: str, release: dict | None, checked_at: float,
           error: str = "") -> dict:
    latest = str((release or {}).get("version") or "")
    return {
        "installed": installed,
        "latest": latest,
        "update_available": bool(
            latest and _is_newer(installed, latest)),
        "url": str((release or {}).get("url") or ""),
        "checked_at": float(checked_at or 0),
        "error": str(error or ""),
    }


def _remember(block: dict) -> dict:
    with _memo_lock:
        _memo["at"] = time.time()
        _memo["data"] = dict(block)
    return block


def check(timeout: float = 6.0) -> dict:
    """Сверить установленную версию с последним релизом GitHub.

    ``error`` непустой — проверка не удалась; ``update_available`` в этом
    случае False, но это «неизвестно», а не «актуально».
    """
    installed = current_version()
    release = latest_release(timeout)
    if release is None:
        return _remember(_block(installed, None, time.time(),
                                "нет связи с GitHub"))
    cached = _read_cache() or {}
    checked_at = time.time()
    if str(cached.get("version") or "") == str(release.get("version") or ""):
        checked_at = float(cached.get("checked_at") or checked_at)
    return _remember(_block(installed, release, checked_at))


def cached() -> dict:
    """Последний известный ответ без сети (для snapshot/get_config)."""
    now = time.time()
    with _memo_lock:
        data = _memo.get("data")
        if data is not None and now - float(_memo.get("at") or 0) < _MEMO_TTL:
            return dict(data)
    stored = _read_cache()
    if stored and stored.get("url") and stored.get("version"):
        block = _block(current_version(), _release_from(stored),
                       float(stored.get("checked_at") or 0))
    else:
        block = _block(current_version(), None, 0.0)
    return _remember(block)


def auto_check(interval_hours: float = 24.0, on_result=None) -> bool:
    """Фоновая проверка не чаще раза в ``interval_hours``; True — запущена.

    ``on_result`` получает блок ``check()`` в фоновом потоке: вызывающий пишет
    журнал, не трогая UI. Исключение колбэка не роняет поток.
    """
    global _auto_last, _auto_running
    now = time.time()
    interval = max(1.0, float(interval_hours)) * 3600.0
    with _auto_lock:
        if _auto_running:
            return False
        if _auto_last and now - _auto_last < interval:
            return False
    stored = _read_cache()
    if stored and now - float(stored.get("checked_at") or 0) < interval:
        return False
    with _auto_lock:
        if _auto_running or (_auto_last and now - _auto_last < interval):
            return False
        _auto_last = now
        _auto_running = True

    def worker() -> None:
        global _auto_running
        block = None
        try:
            block = check()
        except Exception:  # noqa: BLE001
            pass
        finally:
            with _auto_lock:
                _auto_running = False
        if on_result is not None and block is not None:
            try:
                on_result(block)
            except Exception:  # noqa: BLE001 - журнал не важнее проверки
                pass

    threading.Thread(target=worker, daemon=True, name="app-update-check").start()
    return True


# ---- скачивание ------------------------------------------------------------


def download_dir() -> Path:
    """Каталог под ``%TEMP%`` для архива обновления."""
    directory = Path(tempfile.gettempdir()) / DOWNLOAD_DIR_NAME
    directory.mkdir(parents=True, exist_ok=True)
    return directory


def _report(on_progress, percent: int, text: str) -> None:
    if on_progress is None:
        return
    try:
        on_progress(int(percent), str(text))
    except Exception:  # noqa: BLE001 - прогресс не важнее загрузки
        pass


def _download(url: str, target: Path, on_progress=None) -> int:
    """Скачивает файл, проверяя домен и предел размера; возвращает байты."""
    request = urllib.request.Request(
        updates._safe_url(url), headers={"User-Agent": "bypass-tray"})
    total = 0
    with urllib.request.urlopen(request, timeout=60) as response:
        updates._safe_url(response.geturl())
        length = int(response.headers.get("Content-Length") or 0)
        with target.open("wb") as handle:
            while True:
                chunk = response.read(65536)
                if not chunk:
                    break
                total += len(chunk)
                if total > updates.MAX_UPDATE_BYTES:
                    raise ValueError("архив больше 60 МБ")
                handle.write(chunk)
                if length:
                    percent = min(99, int(total * 100 / length))
                    _report(on_progress, percent,
                            f"скачано {total / 1048576:.1f} из "
                            f"{length / 1048576:.1f} МБ")
    _report(on_progress, 100, "скачано")
    return total


def _zip_has_exe(path: Path) -> bool:
    try:
        with zipfile.ZipFile(path) as archive:
            for name in archive.namelist():
                leaf = PurePosixPath(str(name).replace("\\", "/")).name
                if leaf.casefold() == EXE_NAME.casefold():
                    return True
    except (OSError, zipfile.BadZipFile):
        return False
    return False


def prepare(asset, on_progress=None) -> Path:
    """Скачать релизный архив и проверить, что это сборка программы.

    ``asset`` — словарь из ``latest_release`` или готовая https-ссылка.
    Проверяются домен, предел размера, наличие ``Обходы.exe`` и размер
    (расхождение с API больше 1 % — ошибка загрузки).
    """
    if isinstance(asset, dict):
        url = str(asset.get("url") or "")
        expected = int(asset.get("size") or 0)
    else:
        url = str(asset or "")
        expected = 0
    if not url:
        raise ValueError("не указана ссылка на архив обновления")
    updates._safe_url(url)
    target = download_dir() / "obhody.zip"
    try:
        target.unlink()
    except OSError:
        pass
    _report(on_progress, 0, "начинаю загрузку")
    downloaded = _download(url, target, on_progress)
    if expected > 0 and abs(downloaded - expected) > expected * 0.01:
        raise ValueError(
            f"размер архива не совпал: {downloaded} вместо {expected} байт")
    if not _zip_has_exe(target):
        raise ValueError("в архиве обновления нет Обходы.exe")
    return target
