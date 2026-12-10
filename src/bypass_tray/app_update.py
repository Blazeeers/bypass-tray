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

#: Фиксированное имя релизного архива: CI и локальная сборка дают одно и то
#: же, а ``latest_release`` выбирает ассет по точному имени, а не «первый zip».
ASSET_TEMPLATE = "obhody-{version}.zip"

#: Что обязательно должно быть в архиве, иначе обновление не начнём.
ARCHIVE_REQUIRED = (
    EXE_NAME,
    "web/index.html",
    "bin/tun2socks.exe",
    "bin/wintun.dll",
)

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
        "digest": str(data.get("digest") or ""),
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
    """Выбирает релиз и его архив; пререлизы и черновики пропускает.

    Ассет ищется по точному имени ``obhody-<version>.zip``: у разных
    прогонов сборки могли быть разные архивы, и «первый zip» ставил бы
    неполный состав.
    """
    if not isinstance(data, dict):
        return None
    if data.get("prerelease") or data.get("draft"):
        return None
    tag = str(data.get("tag_name") or "").strip()
    if not tag:
        return None
    version = tag.lstrip("vV")
    wanted = ASSET_TEMPLATE.format(version=version).casefold()
    asset = None
    for item in data.get("assets") or []:
        item = item if isinstance(item, dict) else {}
        name = str(item.get("name") or "").casefold()
        url = str(item.get("browser_download_url") or "")
        if name == wanted and url:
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
        "version": version,
        "url": url,
        "size": int(asset.get("size") or 0),
        "digest": str(asset.get("digest") or ""),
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
            "size": size, "digest": "", "published_at": ""}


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


def _archive_missing(path: Path) -> list[str]:
    """Чего не хватает в архиве для запуска и обновления.

    Архив может содержать корневую папку (``Обходы/…``): база берётся от
    каталога, в котором лежит ``Обходы.exe``. Пустой список — состав полный.
    """
    try:
        with zipfile.ZipFile(path) as archive:
            names = [str(name).replace("\\", "/")
                     for name in archive.namelist()]
    except (OSError, zipfile.BadZipFile):
        return list(ARCHIVE_REQUIRED)
    lowered = {name.casefold() for name in names}
    exe = next((name for name in names
                if PurePosixPath(name).name.casefold() == EXE_NAME.casefold()),
               None)
    if exe is None:
        return list(ARCHIVE_REQUIRED)
    root = exe.rsplit("/", 1)[0] + "/" if "/" in exe else ""
    missing = []
    for relative in ARCHIVE_REQUIRED:
        if relative.casefold() == EXE_NAME.casefold():
            continue
        if (root + relative).casefold() not in lowered:
            missing.append(relative)
    return missing


def _zip_has_exe(path: Path) -> bool:
    """Есть ли в архиве ``Обходы.exe`` (для обратной совместимости)."""
    return EXE_NAME.casefold() not in (
        item.casefold() for item in _archive_missing(path))


def _sha256(path: Path) -> str:
    """SHA256 файла в hex, потоком: архив бывает до 60 МБ."""
    import hashlib

    digest = hashlib.sha256()
    with Path(path).open("rb") as handle:
        while True:
            chunk = handle.read(1024 * 1024)
            if not chunk:
                break
            digest.update(chunk)
    return digest.hexdigest()


def _digest_hex(value: str) -> str:
    """``sha256:<hex>`` → hex; пустая строка — хеша нет или он не sha256."""
    text = str(value or "").strip().lower()
    if not text.startswith("sha256:"):
        return ""
    hexed = text.split(":", 1)[1].strip()
    return hexed if len(hexed) == 64 else ""


def _warn(text: str) -> None:
    """Предупреждение в журнал действий; сбой журнала не мешает обновлению."""
    try:
        from . import activity

        activity.log(text, kind="warn")
    except Exception:  # noqa: BLE001 - журнал не важнее обновления
        pass


def prepare(asset, on_progress=None) -> dict:
    """Скачать релизный архив и проверить его перед привилегированной заменой.

    ``asset`` — словарь из ``latest_release`` (с ``digest``) или готовая
    https-ссылка. Проверяются домен, предел размера, SHA256 опубликованного
    ассета и полный состав архива. Возвращает ``{path, verified, sha256,
    digest}``; ``verified`` всегда True — без опубликованного GitHub SHA256
    архив не ставится (отказ, план 4.1): elevated-замена непроверенного
    архива недопустима.
    """
    if isinstance(asset, dict):
        url = str(asset.get("url") or "")
        expected = int(asset.get("size") or 0)
        published = str(asset.get("digest") or "")
    else:
        url = str(asset or "")
        expected = 0
        published = ""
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

    actual = _sha256(target)
    expected_hex = _digest_hex(published)
    if not expected_hex:
        # GitHub публикует sha256 для ассетов релизов; отсутствие хеша —
        # непроверенный архив, elevated-замену не ставим (план 4.1).
        try:
            target.unlink()
        except OSError:
            pass
        raise ValueError(
            "GitHub не опубликовал SHA256 архива обновления — установка "
            "отклонена: непроверенный архив недопустим")
    if actual != expected_hex:
        try:
            target.unlink()
        except OSError:
            pass
        raise ValueError("артефакт не совпал с опубликованным хешем")

    missing = _archive_missing(target)
    if missing:
        try:
            target.unlink()
        except OSError:
            pass
        raise ValueError(
            "в архиве обновления нет: " + ", ".join(missing))
    return {"path": target, "verified": True, "sha256": actual,
            "digest": published}

