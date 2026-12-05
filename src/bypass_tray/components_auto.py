"""Автоматическая установка и обновление компонентов обхода.

Снимок «Компоненты» без GUI и без сети: что стоит, что новее, чего не
хватает. Каталог последних тегов общий для zapret, tg-ws-proxy и ядра Xray,
лежит рядом с конфигом и живёт 6 часов — снимок дашборда не дёргает GitHub
на каждый показ. Сеть трогают только ``_release_tags`` (явная проверка) и
сама установка; ``status`` читает лишь диск.
"""

from __future__ import annotations

import concurrent.futures
import json
import os
import shutil
import time
import zipfile
from pathlib import Path

from . import activity, components, runtime, updates, xray, zapret_core
from . import status as status_module

#: Общий кэш тегов релизов рядом с state.json (%APPDATA%\bypass-tray).
CACHE_NAME = "components_release.json"
#: Теги меняются в лучшем случае раз в пару недель: 6 часов — компромисс
#: между свежестью и вежливостью к GitHub.
CACHE_TTL = 6 * 3600

IDS = ("zapret", "tgws", "xray")
TITLES = {"zapret": "zapret", "tgws": "tg-ws-proxy", "xray": "ядро Xray"}
REPOS = {
    "zapret": components.ZAPRET_REPO,
    "tgws": components.TGWS_REPO,
    "xray": "XTLS/Xray-core",
}
#: Компоненты, чья установка требует прав администратора (служба zapret).
NEEDS_ADMIN = {"zapret"}
DEFAULT_TGWS = "tgwsproxy.exe"

#: Копия кэша в памяти: снимок дашборда спрашивается каждую секунду.
_CACHE_MEM: dict | None = None
#: Версия ядра по (путь, mtime, размер): не запускаем процесс на каждый снимок.
_XRAY_VERSIONS: dict[str, tuple[tuple[str, int, int], str]] = {}


# ---- кэш тегов релизов ----------------------------------------------------


def _cache_path() -> Path:
    from . import config as config_module

    return config_module.config_dir() / CACHE_NAME


def _read_cache() -> dict | None:
    try:
        data = json.loads(_cache_path().read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return None
    return data if isinstance(data, dict) else None


def _write_cache(data: dict) -> None:
    try:
        from . import config as config_module

        config_module.atomic_write(
            _cache_path(), json.dumps(data, ensure_ascii=False, indent=2))
    except (OSError, ValueError):
        pass


def _cache_tags(data: dict | None) -> dict[str, str]:
    tags = (data or {}).get("tags")
    if not isinstance(tags, dict):
        return {}
    return {str(name): str(tag) for name, tag in tags.items() if str(tag or "")}


def _cache_age(data: dict | None) -> float | None:
    try:
        return time.time() - float((data or {}).get("checked_at") or 0)
    except (TypeError, ValueError):
        return None


def _tag(repo: str) -> str:
    """Последний тег релиза одного репозитория; исключение — честная ошибка."""
    payload = components._api(
        f"https://api.github.com/repos/{repo}/releases/latest")
    tag = str((payload or {}).get("tag_name") or "").strip()
    if not tag:
        raise LookupError("GitHub вернул пустой тег")
    return tag


def _release_tags(force: bool = False, blocking: bool = True) -> dict:
    """Последние теги компонентов: ``{tags, checked_at, stale, error}``.

    Свежий кэш (моложе 6 часов) отдаётся без сети. ``blocking=False`` —
    только кэш, даже просроченный: снимок не должен ждать GitHub. Частичный
    сбой оставляет прошлые теги сломанного репозитория, полный — записывает
    ``{"error": ...}``, чтобы следующий вызов знал, что проверка не удалась.
    """
    global _CACHE_MEM
    now = time.time()
    if _CACHE_MEM is None:
        _CACHE_MEM = _read_cache()
    cached = _CACHE_MEM
    age = _cache_age(cached)
    fresh = (not (cached or {}).get("error")
             and age is not None and 0 <= age < CACHE_TTL)
    if cached is not None and fresh and not force:
        return {"tags": _cache_tags(cached),
                "checked_at": float(cached.get("checked_at") or now),
                "stale": False, "error": ""}
    if not blocking:
        return {"tags": _cache_tags(cached),
                "checked_at": (float(cached.get("checked_at") or now)
                               if cached is not None else now),
                "stale": True, "error": ""}

    previous = _cache_tags(cached)
    fetched: dict[str, str] = {}
    failures: list[str] = []
    with concurrent.futures.ThreadPoolExecutor(max_workers=len(REPOS)) as pool:
        futures = {pool.submit(_tag, repo): name for name, repo in REPOS.items()}
        for future in concurrent.futures.as_completed(futures):
            name = futures[future]
            try:
                fetched[name] = future.result()
            except Exception as exc:  # noqa: BLE001 - сеть: собираем все ошибки
                failures.append(f"{name}: {type(exc).__name__}: {exc}")

    if not fetched:
        message = "; ".join(failures[:2]) or "нет ответа GitHub"
        _CACHE_MEM = {"error": message, "checked_at": now,
                      "tags": previous}
        _write_cache(_CACHE_MEM)
        return {"tags": previous, "checked_at": now, "stale": True,
                "error": message}

    merged = dict(previous)
    merged.update(fetched)
    data = {"tags": merged, "checked_at": now}
    _CACHE_MEM = data
    _write_cache(data)
    return {"tags": merged, "checked_at": now, "stale": bool(failures),
            "error": "; ".join(failures[:2])}


# ---- снимок ---------------------------------------------------------------


def _xray_version_cached(path: Path) -> str:
    """Версия ядра с мемо по (путь, mtime, размер) — без запуска на снимок."""
    try:
        stat = path.stat()
    except OSError:
        return ""
    key = (str(path), stat.st_mtime_ns, int(stat.st_size))
    cached = _XRAY_VERSIONS.get(str(path))
    if cached is not None and cached[0] == key:
        return cached[1]
    version = updates._xray_version()
    _XRAY_VERSIONS[str(path)] = (key, version)
    return version


def _tgws_target(cfg: dict) -> Path:
    raw = str((cfg or {}).get("tgws_exe") or "").strip()
    if raw:
        return Path(raw)
    return runtime.data_dir() / DEFAULT_TGWS


def _zapret_update_available(state: dict, latest: str | None) -> bool | None:
    """Как ``components.zapret_state``: ядро не v2 или тег не записан — новее."""
    if not latest:
        return None
    if (not state.get("installed")
            or str(state.get("core") or "") != zapret_core.CORE_V2
            or not str(state.get("tag") or "")):
        return True
    return not components._same_tag(str(state.get("tag") or ""), latest)


def _row(name: str, installed: bool, version: str, latest: str | None,
         update_available: bool | None, admin: bool) -> dict:
    needs_admin = name in NEEDS_ADMIN
    can_update = not needs_admin or admin
    reason = "" if can_update else "требуются права администратора"
    return {
        "id": name,
        "title": TITLES[name],
        "installed": bool(installed),
        "version": str(version or ""),
        "latest": latest,
        "update_available": update_available,
        "can_update": can_update,
        "needs_admin": needs_admin,
        "reason": reason,
    }


def _tag_or_none(tags: dict, name: str) -> str | None:
    tag = str(tags.get(name) or "").strip()
    return tag or None


def _version_update(version: str, latest: str | None,
                    installed: bool) -> bool | None:
    """``None`` без тега релиза: «не проверено» — не «актуально»."""
    if not latest:
        return None
    return updates._needs_update(version, latest, installed)


def status(cfg: dict) -> list[dict]:
    """Три записи о компонентах: без сети, только кэш тегов и диск."""
    cfg = cfg if isinstance(cfg, dict) else {}
    latest_tags = _release_tags(blocking=False).get("tags") or {}
    admin = status_module.is_admin()
    rows: list[dict] = []

    try:
        state = components.zapret_state(cfg, blocking=False)
    except Exception:  # noqa: BLE001 - снимок не должен падать из-за одного источника
        state = {"installed": False, "tag": "", "core": zapret_core.CORE_UNKNOWN}
    latest = _tag_or_none(latest_tags, "zapret")
    rows.append(_row(
        "zapret", bool(state.get("installed")), str(state.get("tag") or ""),
        latest, _zapret_update_available(state, latest), admin))

    tgws_path = _tgws_target(cfg)
    tgws_installed = tgws_path.is_file()
    tgws_version = updates._exe_version(str(tgws_path)) if tgws_installed else ""
    latest = _tag_or_none(latest_tags, "tgws")
    rows.append(_row(
        "tgws", tgws_installed, tgws_version, latest,
        _version_update(tgws_version, latest, tgws_installed), admin))

    try:
        xray_path = Path(xray.xray_path())
    except Exception:  # noqa: BLE001
        xray_path = Path("xray.exe")
    xray_installed = xray_path.is_file()
    xray_version = _xray_version_cached(xray_path) if xray_installed else ""
    latest = _tag_or_none(latest_tags, "xray")
    rows.append(_row(
        "xray", xray_installed, xray_version, latest,
        _version_update(xray_version, latest, xray_installed), admin))
    from . import config as config_module

    if config_module.is_isolated():
        for row in rows:
            if row.get("id") == "zapret":
                row["can_update"] = False
                row["reason"] = "изолированный профиль: служба не меняется"
    return rows


def check(cfg: dict, force: bool = False) -> list[dict]:
    """Обновляет кэш тегов (сеть — по TTL) и возвращает ``status(cfg)``."""
    _release_tags(force=force, blocking=True)
    return status(cfg)


# ---- установка ------------------------------------------------------------


def _emit(on_progress, stage: str, text: str, percent: int = 0) -> None:
    if not callable(on_progress):
        return
    try:
        on_progress(stage, text, percent)
    except TypeError:
        try:
            on_progress(text, percent)
        except Exception:  # noqa: BLE001 - прогресс не должен ломать установку
            pass
    except Exception:  # noqa: BLE001
        pass


def _download_progress(on_progress, stage: str):
    def report(percent: int, done: int, total: int) -> None:
        _emit(on_progress, stage,
              f"{TITLES.get(stage, stage)}: {done} из {total} МБ", percent)
    return report


def _zapret_progress(on_progress):
    def report(text: str = "", percent: int = 0, step: str = "update") -> None:
        _emit(on_progress, "zapret", str(text), int(percent))
    return report


def _download(url: str, target: Path, progress=None) -> Path:
    return components.download(url, target, progress)


def _leaf(root: Path, name: str) -> Path | None:
    wanted = name.lower()
    for item in root.rglob("*"):
        if item.is_file() and item.name.lower() == wanted:
            return item
    return None


def _install_xray(cfg: dict | None = None, on_progress=None) -> dict:
    """Ставит ядро Xray: архив во временный каталог, подмена после проверки.

    Битый или недокачанный архив оставляет прежние файлы нетронутыми:
    распаковка идёт в ``core-new-*``, а рабочие файлы заменяются только по
    одному, старые сохраняются рядом как ``*.old``.
    """
    try:
        target = Path(xray.xray_path())
    except Exception as exc:  # noqa: BLE001
        return {"ok": False, "version": "", "path": "", "error":
                f"{type(exc).__name__}: {exc}"}
    parent = target.parent
    archive = parent / f"core-{os.getpid()}.zip"
    staging = parent / f"core-new-{os.getpid()}"
    try:
        parent.mkdir(parents=True, exist_ok=True)
        _emit(on_progress, "xray", "скачиваю ядро Xray…", 5)
        _download(xray.CORE_URL, archive, _download_progress(on_progress, "xray"))
        _emit(on_progress, "xray", "распаковываю архив…", 55)
        shutil.rmtree(staging, ignore_errors=True)
        staging.mkdir(parents=True)
        with zipfile.ZipFile(archive) as bundle:
            bundle.extractall(staging)
        if _leaf(staging, "xray.exe") is None:
            raise ValueError("в архиве нет xray.exe")
        _emit(on_progress, "xray", "заменяю файлы ядра…", 75)
        for name in xray.CORE_FILES:
            source = _leaf(staging, name)
            if source is None:
                continue
            destination = parent / name
            if destination.is_file():
                os.replace(destination, destination.with_name(destination.name + ".old"))
            os.replace(source, destination)
        _XRAY_VERSIONS.pop(str(parent / "xray.exe"), None)
        version = updates._xray_version()
        return {"ok": True, "version": version, "path": str(parent / "xray.exe"),
                "error": ""}
    except Exception as exc:  # noqa: BLE001
        return {"ok": False, "version": "", "path": str(target),
                "error": f"{type(exc).__name__}: {exc}"}
    finally:
        shutil.rmtree(staging, ignore_errors=True)
        try:
            archive.unlink(missing_ok=True)
        except OSError:
            pass


def _ensure_zapret(cfg: dict, on_progress=None) -> dict:
    from . import config as config_module

    if config_module.is_isolated():
        # Служба и каталог zapret принадлежат настоящему экземпляру.
        return {"id": "zapret", "action": "skipped", "ok": True,
                "version": "", "message":
                "изолированный профиль: служба не меняется"}
    try:
        state = components.zapret_state(cfg, blocking=False)
    except Exception:  # noqa: BLE001
        state = {"installed": False, "core": zapret_core.CORE_UNKNOWN}
    core = str(state.get("core") or zapret_core.CORE_UNKNOWN)
    if state.get("installed") and core and core != zapret_core.CORE_UNKNOWN:
        return {"id": "zapret", "action": "skipped", "ok": True,
                "version": str(state.get("tag") or ""), "message": ""}
    raw = str(cfg.get("zapret_dir") or "").strip()
    target = Path(raw) if raw else None
    result = components.install_zapret(
        _download_progress(on_progress, "zapret"), target=target)
    ok = bool(result.get("ok"))
    if ok:
        cfg["zapret_dir"] = raw or str(result.get("dir") or "")
    return {"id": "zapret", "action": "installed" if ok else "failed",
            "ok": ok, "version": str(result.get("version") or ""),
            "message": str(result.get("error") or "")}


def _ensure_tgws(cfg: dict, on_progress=None) -> dict:
    target = _tgws_target(cfg)
    if target.is_file():
        return {"id": "tgws", "action": "skipped", "ok": True,
                "version": updates._exe_version(str(target)), "message": ""}
    result = components.install_tgws(
        _download_progress(on_progress, "tgws"), target=target)
    ok = bool(result.get("ok"))
    if ok:
        cfg["tgws_exe"] = str(target)
    return {"id": "tgws", "action": "installed" if ok else "failed",
            "ok": ok, "version": str(result.get("version") or ""),
            "message": str(result.get("error") or "")}


def _ensure_xray(cfg: dict, on_progress=None) -> dict:
    try:
        target = Path(xray.xray_path())
    except Exception as exc:  # noqa: BLE001
        return {"id": "xray", "action": "failed", "ok": False, "version": "",
                "message": f"{type(exc).__name__}: {exc}"}
    if target.is_file():
        return {"id": "xray", "action": "skipped", "ok": True,
                "version": _xray_version_cached(target), "message": ""}
    result = _install_xray(cfg, on_progress)
    ok = bool(result.get("ok"))
    return {"id": "xray", "action": "installed" if ok else "failed",
            "ok": ok, "version": str(result.get("version") or ""),
            "message": str(result.get("error") or "")}


def ensure(cfg: dict, on_progress=None) -> dict:
    """Доустанавливает то, чего нет: zapret без ядра, tgws, ядро Xray."""
    cfg = cfg if isinstance(cfg, dict) else {}
    results = [
        _ensure_zapret(cfg, on_progress),
        _ensure_tgws(cfg, on_progress),
        _ensure_xray(cfg, on_progress),
    ]
    return {"ok": all(item.get("ok") for item in results), "results": results}


# ---- обновление -----------------------------------------------------------

_WORDS = {
    "installed": "установлен",
    "updated": "обновлён",
    "skipped": "пропущен",
    "failed": "не обновился",
    "current": "актуален",
}


def _log_result(item: dict) -> None:
    words = _WORDS.get(str(item.get("action") or ""), str(item.get("action") or ""))
    text = f"{TITLES.get(item.get('id'), item.get('id'))}: {words}"
    message = str(item.get("message") or "").strip()
    if message:
        text += f" — {message}"
    activity.log(text, "ok" if item.get("ok") else "warn")


def _apply(cfg: dict, name: str, on_progress=None) -> dict:
    """Один компонент: обновление с честным итогом, исключения — в поле."""
    from . import config as config_module

    if name == "zapret" and config_module.is_isolated():
        # В изолированном профиле служба не меняется: не качаем впустую.
        return {"id": name, "action": "skipped", "ok": True,
                "version": "", "latest": "",
                "message": "изолированный профиль: служба не меняется"}
    try:
        if name == "zapret":
            result = components.update_zapret(
                cfg, on_progress=_zapret_progress(on_progress))
            ok = bool(result.get("ok"))
            version = str(result.get("tag") or "")
            message = str(result.get("error") or "")
        elif name == "tgws":
            target = _tgws_target(cfg)
            result = components.install_tgws(
                _download_progress(on_progress, "tgws"), target=target)
            ok = bool(result.get("ok"))
            if ok:
                cfg["tgws_exe"] = str(target)
            version = str(result.get("version") or "")
            message = str(result.get("error") or "")
        elif name == "xray":
            result = _install_xray(cfg, on_progress)
            ok = bool(result.get("ok"))
            version = str(result.get("version") or "")
            message = str(result.get("error") or "")
        else:
            raise ValueError(f"неизвестный компонент: {name}")
    except Exception as exc:  # noqa: BLE001 - сбой одного не рушит остальные
        ok = False
        version = ""
        message = f"{type(exc).__name__}: {exc}"
    return {"id": name, "action": "updated" if ok else "failed", "ok": ok,
            "version": version, "latest": "", "message": message}


def update(cfg: dict, target: str, on_progress=None) -> dict:
    """Обновляет ``zapret``, ``tgws``, ``xray`` или всё (``all``)."""
    cfg = cfg if isinstance(cfg, dict) else {}
    name = str(target or "").strip().lower()
    if name == "all":
        names = list(IDS)
    elif name in IDS:
        names = [name]
    else:
        raise ValueError(f"неизвестный компонент: {target}")
    results: list[dict] = []
    for component in names:
        item = _apply(cfg, component, on_progress)
        results.append(item)
        _log_result(item)
    return {"ok": all(item.get("ok") for item in results), "results": results}


def auto(cfg: dict, on_progress=None) -> dict:
    """Доустановка отсутствующего и обновление устаревшего.

    zapret меняется только с правами администратора: без них запись
    ``skipped`` с причиной, а не молчаливый провал. Сеть — через ``check``;
    сбой любого компонента остаётся в ``results``, наружу не летит.
    """
    cfg = cfg if isinstance(cfg, dict) else {}
    checked_at = time.time()
    results: list[dict] = []
    ensured: dict[str, dict] = {}
    try:
        ensured = {item["id"]: item
                   for item in ensure(cfg, on_progress).get("results") or []}
    except Exception:  # noqa: BLE001 - ensure сам ловит, но не доверяем молча
        ensured = {}
    try:
        entries = check(cfg)
    except Exception:  # noqa: BLE001
        entries = []

    if not entries:
        entries = [{"id": name, "installed": False, "version": "",
                    "latest": None, "update_available": None}
                   for name in IDS]

    admin = status_module.is_admin()
    for entry in entries:
        name = str(entry.get("id") or "")
        prior = ensured.get(name)
        if prior is not None and prior.get("action") == "installed":
            item = dict(prior)
            item["latest"] = entry.get("latest")
            results.append(item)
            _log_result(item)
            continue
        if prior is not None and not prior.get("ok"):
            item = dict(prior)
            item["latest"] = entry.get("latest")
            results.append(item)
            _log_result(item)
            continue
        if entry.get("update_available") is True:
            if name in NEEDS_ADMIN and not admin:
                item = {"id": name, "action": "skipped", "ok": True,
                        "version": str(entry.get("version") or ""),
                        "latest": entry.get("latest"),
                        "message": "требуются права администратора"}
            else:
                item = _apply(cfg, name, on_progress)
                item["latest"] = entry.get("latest")
        else:
            item = {"id": name, "action": "current", "ok": True,
                    "version": str(entry.get("version") or ""),
                    "latest": entry.get("latest"), "message": ""}
        results.append(item)
        _log_result(item)
    return {"ok": all(item.get("ok") for item in results),
            "results": results, "checked_at": checked_at}
