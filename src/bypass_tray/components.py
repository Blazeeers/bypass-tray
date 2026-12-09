"""Установка компонентов обхода: zapret и tg-ws-proxy.

Оба берутся из официальных релизов на GitHub, поэтому в репозитории не нужно
хранить чужие бинарники, а версии всегда свежие. Ставим в профиль пользователя
(`%LOCALAPPDATA%\\bypass-tray`) — права администратора для скачивания не нужны.
"""

from __future__ import annotations

import json
import os
import shutil
import threading
import time
import urllib.request
import zipfile
from pathlib import Path

from . import actions, runtime, zapret_core

ZAPRET_REPO = "Flowseal/zapret-discord-youtube"
TGWS_REPO = "Flowseal/tg-ws-proxy"

#: Какие файлы релиза подходят под нашу систему.
ZAPRET_SUFFIXES = (".zip",)
TGWS_ASSET = "TgWsProxy_windows.exe"


def base_dir() -> Path:
    """Постоянная папка приложения (переживает перезапуск и обновление .exe)."""
    return runtime.data_dir()


def zapret_dir() -> Path:
    return base_dir() / "zapret"


def tgws_dir() -> Path:
    return base_dir() / "tgws"


def tgws_exe() -> Path:
    return tgws_dir() / TGWS_ASSET


# ---- GitHub ---------------------------------------------------------------


def _api(url: str, timeout: int = 25) -> dict:
    request = urllib.request.Request(
        url, headers={"Accept": "application/vnd.github+json", "User-Agent": "bypass-tray"}
    )
    with urllib.request.urlopen(request, timeout=timeout) as response:
        return json.loads(response.read())


def _api_with_deadline(url: str, timeout: float) -> dict:
    """GET JSON с общим дедлайном, включая разрешение имени.

    ``urlopen(timeout=...)`` ограничивает только сокетные операции: зависший
    DNS (``getaddrinfo``) этим таймаутом не прерывается. Поэтому запрос идёт
    в отдельном потоке, а ждём его не дольше ``timeout`` — иначе обращение к
    GitHub вешает вызывающего на минуты.
    """
    result: dict = {}
    done = threading.Event()

    def worker() -> None:
        try:
            result["value"] = _api(url, timeout=max(1, int(timeout)))
        except Exception as exc:  # noqa: BLE001 - причину отдаём вызывающему
            result["error"] = exc
        finally:
            done.set()

    threading.Thread(target=worker, daemon=True,
                     name="github-api").start()
    if not done.wait(max(0.1, float(timeout))):
        raise TimeoutError(f"GitHub не ответил за {timeout:g} с")
    if "error" in result:
        raise result["error"]
    return result.get("value") or {}


def latest_asset(repo: str, suffixes: tuple[str, ...] | None = None,
                 exact: str | None = None) -> dict:
    """Находит нужный файл в последнем релизе репозитория."""
    release = _api(f"https://api.github.com/repos/{repo}/releases/latest")
    assets = release.get("assets") or []
    chosen = None
    if exact:
        chosen = next((a for a in assets if a.get("name") == exact), None)
    if chosen is None and suffixes:
        chosen = next(
            (a for a in assets if str(a.get("name", "")).lower().endswith(suffixes)), None
        )
    if chosen is None:
        raise LookupError(f"в релизе {repo} не найден подходящий файл")
    return {
        "name": chosen["name"],
        "url": chosen["browser_download_url"],
        "size": int(chosen.get("size") or 0),
        "tag": release.get("tag_name", ""),
        "repo": repo,
    }


def download(url: str, target: Path, progress=None) -> Path:
    """Скачивает файл, сообщая о ходе через ``progress(percent, mb_done, mb_total)``.

    Пишет рядом ``<target>.part`` и подменяет цель только после успешной
    загрузки: оборванный файл не должен выглядеть установленным.
    """
    target.parent.mkdir(parents=True, exist_ok=True)
    part = target.with_name(target.name + ".part")
    request = urllib.request.Request(url, headers={"User-Agent": "bypass-tray"})
    try:
        with urllib.request.urlopen(request, timeout=60) as response:
            total = int(response.headers.get("Content-Length") or 0)
            done = 0
            with open(part, "wb") as handle:
                while True:
                    chunk = response.read(262144)
                    if not chunk:
                        break
                    handle.write(chunk)
                    done += len(chunk)
                    if progress is not None and total:
                        progress(int(done * 100 / total), done // 1048576, total // 1048576)
        os.replace(part, target)
    except Exception:
        try:
            part.unlink(missing_ok=True)
        except OSError:
            pass
        raise
    return target


# ---- установка ------------------------------------------------------------


def _flatten(root: Path) -> None:
    """Если архив распаковался в одну вложенную папку — поднимаем содержимое."""
    entries = [p for p in root.iterdir()]
    if len(entries) == 1 and entries[0].is_dir():
        nested = entries[0]
        for item in nested.iterdir():
            shutil.move(str(item), str(root / item.name))
        nested.rmdir()


def install_zapret(progress=None, target: Path | None = None) -> dict:
    """Скачивает и распаковывает zapret, не задевая рабочую копию до проверки.

    Архив качается рядом и распаковывается во временную папку; только после
    проверки ``general*.bat`` каталог подменяется. При обрыве прежняя
    установка остаётся на месте.
    """
    asset: dict = {}
    explicit_target = target is not None
    target = Path(target) if target is not None else zapret_dir()
    parent = target.parent
    parent.mkdir(parents=True, exist_ok=True)
    staging = parent / f"zapret-new-{os.getpid()}"
    old = parent / f"zapret-old-{os.getpid()}"
    archive = parent / f"zapret-{os.getpid()}.zip"
    shutil.rmtree(staging, ignore_errors=True)
    shutil.rmtree(old, ignore_errors=True)
    try:
        # Windows не даст заменить каталог, пока служба держит bin\winws*.exe
        # (WinError 32). Проверяем до скачивания: качать полтораста мегабайт,
        # когда подмена всё равно упрётся в занятые файлы, незачем.
        if actions._pids("winws"):
            raise RuntimeError(
                "zapret запущен (winws/winws2) — остановите службу и повторите "
                "установку, иначе Windows не заменит занятые файлы (WinError 32)")

        asset = latest_asset(ZAPRET_REPO, suffixes=ZAPRET_SUFFIXES)
        download(asset["url"], archive, progress)
        staging.mkdir(parents=True)
        with zipfile.ZipFile(archive) as bundle:
            bundle.extractall(staging)
        _flatten(staging)

        bats = sorted(p.name for p in staging.glob("general*.bat"))
        if not bats:
            raise ValueError("в архиве нет general*.bat")
        core = zapret_core.detect(staging)
        if not core:
            raise ValueError("в архиве нет ядра winws.exe/winws2.exe")

        moved_old = False
        try:
            if target.exists():
                os.replace(target, old)
                moved_old = True
            os.replace(staging, target)
        except OSError:
            if moved_old and not target.exists():
                os.replace(old, target)
            raise
        shutil.rmtree(old, ignore_errors=True)
        if not explicit_target:
            # Тег нужен шагу «Компоненты»: без него установку не сравнить с
            # последним релизом и зелёный бейдж не доказать.
            _remember_tag(str(asset.get("tag") or ""))
        return {"ok": True, "dir": str(target), "version": asset["tag"],
                "bats": len(bats), "core": core, "error": ""}
    except Exception as exc:  # noqa: BLE001
        shutil.rmtree(staging, ignore_errors=True)
        return {"ok": False, "dir": str(target) if target.exists() else "",
                "version": asset.get("tag", ""), "bats": 0, "core": "",
                "error": f"{type(exc).__name__}: {exc}"}
    finally:
        try:
            archive.unlink(missing_ok=True)
        except OSError:
            pass


def install_tgws(progress=None, target: Path | None = None) -> dict:
    """Скачивает tg-ws-proxy и подменяет бинарник только после проверки.

    Скачивание идёт в ``.new``: битый или недокачанный файл не станет рабочим.
    """
    asset = latest_asset(TGWS_REPO, exact=TGWS_ASSET)
    target = Path(target) if target is not None else tgws_exe()
    target.parent.mkdir(parents=True, exist_ok=True)
    staged = target.with_name(target.name + ".new")
    try:
        download(asset["url"], staged, progress)
        size = staged.stat().st_size if staged.is_file() else 0
        if size <= 1024 * 1024:
            raise ValueError("файл не скачался или слишком мал")
        os.replace(staged, target)
        return {"ok": True, "exe": str(target), "version": asset["tag"], "error": ""}
    except Exception as exc:  # noqa: BLE001
        try:
            staged.unlink(missing_ok=True)
        except OSError:
            pass
        return {"ok": False, "exe": str(target), "version": asset.get("tag", ""),
                "error": f"{type(exc).__name__}: {exc}"}


def install_all(progress=None) -> dict:
    """Ставит оба компонента. ``progress(этап, текст, процент)``."""

    def say(stage: str, text: str, percent: int = 0) -> None:
        if progress is not None:
            progress(stage, text, percent)

    result: dict = {"ok": True, "components": {}}

    say("zapret", "Скачиваю zapret…", 0)
    try:
        zapret = install_zapret(
            lambda p, done, total: say("zapret", f"zapret: {done} из {total} МБ", p))
    except Exception as exc:  # noqa: BLE001
        zapret = {"ok": False, "error": f"{type(exc).__name__}: {exc}"}
    result["components"]["zapret"] = zapret

    say("tgws", "Скачиваю tg-ws-proxy…", 0)
    try:
        tgws = install_tgws(
            lambda p, done, total: say("tgws", f"tg-ws-proxy: {done} из {total} МБ", p))
    except Exception as exc:  # noqa: BLE001
        tgws = {"ok": False, "error": f"{type(exc).__name__}: {exc}"}
    result["components"]["tgws"] = tgws

    result["ok"] = bool(zapret.get("ok")) and bool(tgws.get("ok"))
    return result


def _result_items(result: dict) -> dict:
    """Разложить результат установки на элементы zapret/tgws.

    ``install_all`` отдаёт ``components``, а одиночные ``install_zapret``/
    ``install_tgws`` — плоский словарь: различаем по ключам ``dir``/``exe``.
    """
    components = (result or {}).get("components")
    if isinstance(components, dict) and components:
        return {
            "zapret": components.get("zapret") or {},
            "tgws": components.get("tgws") or {},
        }
    result = result or {}
    item = {key: result.get(key)
            for key in ("ok", "version", "dir", "exe", "core", "error")}
    if "exe" in result:
        return {"zapret": {}, "tgws": item}
    if "dir" in result:
        return {"zapret": item, "tgws": {}}
    return {"zapret": {}, "tgws": {}}


def remember_install(result: dict) -> dict:
    """Записать версии из результата установки в ``state["installed"]``.

    Без этой записи ``updates.check_all`` не понимает, что уже стоит: на
    чистой машине «Обновить всё» считало всё актуальным. Ошибка чтения или
    записи не должна ронять установку — тогда возвращается пустой словарь.
    """
    from . import config as config_module

    try:
        state = config_module.load_state()
        installed = state.get("installed")
        installed = dict(installed) if isinstance(installed, dict) else {}
        for name, item in _result_items(result).items():
            version = str(item.get("version") or "")
            if item.get("ok") and version:
                installed[name] = version
        installed.setdefault("xray", "")
        state["installed"] = installed
        if not config_module.save_state(state):
            return {}
        return state
    except Exception:  # noqa: BLE001
        return {}


def installed(cfg: dict | None = None) -> dict:
    """Что уже стоит (без обращения к сети)."""
    from . import config as config_module

    cfg = cfg or config_module.load_config()
    zapret_raw = str(cfg.get("zapret_dir") or "").strip()
    tgws_raw = str(cfg.get("tgws_exe") or "").strip()
    zapret_path = Path(zapret_raw) if zapret_raw else None
    tgws_path = Path(tgws_raw) if tgws_raw else None
    zapret_dir_ok = bool(zapret_path and zapret_path.is_dir())
    bats = (sorted(zapret_path.glob("general*.bat"))
            if zapret_dir_ok and zapret_path is not None else [])
    return {
        "zapret": bool(bats),
        "zapret_dir": str(zapret_path) if zapret_dir_ok else "",
        # Поколение ядра: по нему мастер отличает рабочую 2.0 от старой 1.x.
        # Ключ ``zapret`` остаётся прежним — его читают существующие вызовы.
        "zapret_core": (zapret_core.detect(zapret_path) if zapret_dir_ok
                        else zapret_core.CORE_UNKNOWN),
        "zapret_bats": len(bats),
        "tgws": bool(tgws_path and tgws_path.is_file()),
        "tgws_exe": str(tgws_path) if tgws_path and tgws_path.is_file() else "",
    }


# ---- последний релиз zapret ----------------------------------------------


RELEASE_CACHE_NAME = "release_cache.json"
#: Тег релиза меняется не чаще раза в пару месяцев: 6 часов кэша хватает,
#: чтобы не дёргать GitHub на каждый показ окна и при этом не врать сутками.
RELEASE_CACHE_TTL = 6 * 3600

#: Копия кэша в памяти: снимок дашборда спрашивается каждую секунду.
_RELEASE_MEM: dict | None = None


def _release_cache_path() -> Path:
    # config_dir() на Windows — это %APPDATA%\bypass-tray, рядом с state.json.
    from . import config as config_module

    return config_module.config_dir() / RELEASE_CACHE_NAME


def _read_release_cache() -> dict | None:
    try:
        data = json.loads(_release_cache_path().read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return None
    return data if isinstance(data, dict) else None


def _write_release_cache(data: dict) -> None:
    try:
        from . import config as config_module

        config_module.atomic_write(
            _release_cache_path(), json.dumps(data, ensure_ascii=False, indent=2))
    except (OSError, ValueError):
        pass


def latest_zapret_release(timeout: int = 6, force: bool = False,
                          blocking: bool = True) -> dict | None:
    """Последний релиз zapret: ``{tag, asset, url, checked_at, stale}``.

    ``blocking=False`` — только кэш (память/диск), без сети: так снимок
    дашборда не подвисает на медленном GitHub. Просроченный кэш при сетевой
    ошибке возвращается с ``stale=True``; полный провал — ``None``. Сеть
    ограничена общим дедлайном ``timeout`` (включая DNS).
    """
    global _RELEASE_MEM
    now = time.time()
    cached = _RELEASE_MEM if _RELEASE_MEM is not None else _read_release_cache()
    if _RELEASE_MEM is None and cached is not None:
        _RELEASE_MEM = cached
    age = RELEASE_CACHE_TTL + 1
    if cached is not None:
        try:
            age = now - float(cached.get("checked_at") or 0)
        except (TypeError, ValueError):
            age = RELEASE_CACHE_TTL + 1
        if not force and 0 <= age < RELEASE_CACHE_TTL:
            return {**cached, "stale": False}
    if not blocking:
        return {**cached, "stale": True} if cached is not None else None
    try:
        release = _api_with_deadline(
            f"https://api.github.com/repos/{ZAPRET_REPO}/releases/latest",
            timeout=timeout)
        tag = str(release.get("tag_name") or "").strip()
        if not tag:
            raise LookupError("GitHub вернул пустой тег")
        asset = next(
            (item for item in release.get("assets") or []
             if str(item.get("name", "")).lower().endswith(ZAPRET_SUFFIXES)),
            None)
        data = {
            "tag": tag,
            "asset": str((asset or {}).get("name") or ""),
            "url": str((asset or {}).get("browser_download_url") or ""),
            "checked_at": now,
        }
        _RELEASE_MEM = data
        _write_release_cache(data)
        return {**data, "stale": False}
    except Exception:  # noqa: BLE001 - сеть: честно отдаём кэш или None
        if cached is not None:
            return {**cached, "stale": True}
        return None


def _same_tag(left: str, right: str) -> bool:
    """Сравнение тегов без ``v`` и регистра: ``v2.0.0`` == ``2.0.0``."""
    return (str(left or "").strip().lower().lstrip("v")
            == str(right or "").strip().lower().lstrip("v"))


def zapret_release_tag(cfg: dict | None = None) -> str | None:
    """Тег установленного zapret из ``state["installed"]["zapret"]``."""
    from . import config as config_module

    try:
        state = config_module.load_state()
    except Exception:  # noqa: BLE001
        return None
    installed_map = state.get("installed") if isinstance(state, dict) else None
    if not isinstance(installed_map, dict):
        return None
    tag = str(installed_map.get("zapret") or "").strip()
    return tag or None


def zapret_state(cfg: dict | None = None, blocking: bool = True) -> dict:
    """Всё для шага «Компоненты»: что стоит и не вышло ли новее.

    ``update_available=None`` — не «актуально» и не «есть обновление», а
    «не удалось проверить»: сети нет или GitHub молчит.
    """
    state = installed(cfg)
    exists = bool(state.get("zapret"))
    core = str(state.get("zapret_core") or zapret_core.CORE_UNKNOWN)
    tag = zapret_release_tag(cfg)
    release = latest_zapret_release(blocking=blocking)
    latest = str(release.get("tag") or "") if release else None
    checked_at = 0.0
    stale = False
    if release:
        try:
            checked_at = float(release.get("checked_at") or 0)
        except (TypeError, ValueError):
            checked_at = 0.0
        stale = bool(release.get("stale"))
    if not latest:
        update_available: bool | None = None
    elif not exists or core != zapret_core.CORE_V2 or not tag:
        # Ядро не 2.0 или тег не записан — текущей версии не доказать.
        update_available = True
    else:
        update_available = not _same_tag(tag, latest)
    return {
        "installed": exists,
        "core": core,
        "tag": tag,
        "latest": latest,
        "update_available": update_available,
        "checked_at": checked_at,
        "stale": stale,
    }


def _remember_tag(tag: str) -> None:
    """Записать тег установленного zapret в ``state["installed"]["zapret"]``."""
    tag = str(tag or "").strip()
    if not tag:
        return
    try:
        from . import config as config_module

        state = config_module.load_state()
        installed_map = state.get("installed")
        installed_map = (dict(installed_map)
                         if isinstance(installed_map, dict) else {})
        installed_map["zapret"] = tag
        state["installed"] = installed_map
        config_module.save_state(state)
    except Exception:  # noqa: BLE001 - тег не стоит падения установки
        pass


# ---- единое обновление zapret --------------------------------------------


def _wait_process_gone(timeout: float = 15.0, prefix: str = "winws") -> bool:
    """Ждёт завершения ``winws*``: замена каталога падает на занятых файлах."""
    deadline = time.time() + max(0.0, timeout)
    while time.time() < deadline:
        if not actions._pids(prefix):
            return True
        time.sleep(0.3)
    return not actions._pids(prefix)


def _wait_process_up(timeout: float = 8.0, prefix: str = "winws") -> bool:
    deadline = time.time() + max(0.0, timeout)
    while time.time() < deadline:
        if actions._pids(prefix):
            return True
        time.sleep(0.25)
    return bool(actions._pids(prefix))


def _probe_streams(cfg: dict) -> dict:
    """Живая проба YouTube/Discord; отдельной функцией — её подменяют тесты."""
    from . import health

    return health.probe_streams(cfg, timeout=6.0)


_STREAM_NAMES = {"youtube": "YouTube", "discord": "Discord"}


def _streams_ok(streams: dict) -> dict:
    """Честный отчёт по пробам: ``{"ok": bool | None, "reason": str}``.

    ``ok is True`` — оба сервиса подтвердили работу. ``False`` — какой-то
    явно не отвечает, сервис назван в ``reason``. ``None`` — часть проб не
    выполнялась (например, Discord при ``--noproxy``): это не провал, но и
    не успех; что делать, решает вызывающий.
    """
    data = streams if isinstance(streams, dict) else {}
    failed: list[str] = []
    unchecked: list[str] = []
    for key, name in _STREAM_NAMES.items():
        value = data.get(key)
        if value is False:
            failed.append(name)
        elif value is not True:
            unchecked.append(name)
    if failed:
        reason = " и ".join(failed)
        reason += " не отвечает" if len(failed) == 1 else " не отвечают"
        return {"ok": False, "reason": reason}
    if unchecked:
        reason = " и ".join(unchecked)
        reason += (" не проверен" if len(unchecked) == 1
                   else " не проверены")
        return {"ok": None, "reason": reason}
    return {"ok": True, "reason": ""}


def _candidate_bats(root: Path, preferred: str = "") -> list[str]:
    """Стратегии для перебора: сначала прежняя, затем общие варианты."""
    existing = sorted(p.name for p in root.glob("general*.bat"))
    ordered: list[str] = []
    for name in (preferred, "general.bat", "general (ALT).bat",
                 "general (ALT14).bat"):
        if name and name in existing and name not in ordered:
            ordered.append(name)
    for name in existing:
        if name not in ordered:
            ordered.append(name)
    return ordered


def _service_binpath() -> str:
    from . import status as status_module

    try:
        return status_module.service_image_path()
    except Exception:  # noqa: BLE001
        return ""


def _stop_obhod(steps: list, emit) -> str:
    """Останавливает службу и winws; возвращает текст ошибки или пустую строку."""
    from . import status as status_module

    name = status_module.ZAPRET_SERVICE
    state = ""
    try:
        state = actions.service_state(name)
    except Exception:  # noqa: BLE001
        state = "absent"
    error = ""
    if state in ("running", "pending"):
        emit("останавливаю службу zapret…", 10, "stop")
        try:
            actions.control_service("stop")
        except Exception as exc:  # noqa: BLE001
            return f"служба не остановилась: {type(exc).__name__}: {exc}"
        state = actions._wait_services_stopped([name], 20.0).get(name, "")
        if state not in ("stopped", "absent"):
            return f"служба не перешла в STOPPED (сейчас «{state}»)"
    if actions._pids("winws"):
        emit("жду завершения winws…", 12, "stop")
        if not _wait_process_gone(15.0):
            actions.kill_process("winws")
            if not _wait_process_gone(5.0):
                return "процесс winws не завершился за 15 с"
    return error


def _rollback(target: Path, old: Path, moved_old: bool,
              old_binpath: str, emit) -> None:
    """Вернуть прежний каталог и binPath службы; ошибки только в шаги."""
    from . import status as status_module

    name = status_module.ZAPRET_SERVICE
    emit("откатываю к прежней установке…", 85, "rollback")
    try:
        actions.control_service("stop")
    except Exception:  # noqa: BLE001
        pass
    if moved_old and old.exists():
        try:
            if target.exists():
                shutil.rmtree(target, ignore_errors=True)
            os.replace(old, target)
        except OSError:
            shutil.move(str(old), str(target))
    if old_binpath:
        try:
            actions.run_elevated(
                ["sc.exe", "config", name, "binPath=", old_binpath])
        except Exception:  # noqa: BLE001
            pass
    elif not moved_old:
        # Службу создали мы — прежнего состояния у неё нет.
        try:
            actions.run_elevated(["sc.exe", "delete", name])
        except Exception:  # noqa: BLE001
            pass
    try:
        actions.control_service("start")
    except Exception:  # noqa: BLE001
        pass


def _update_zapret_isolated(target: Path, steps: list, emit) -> dict:
    """Обновление zapret в изолированном профиле: только скачивание и проверка.

    Ни ``_stop_obhod``, ни ``os.replace`` рабочего каталога, ни
    ``install_service``/``control_service`` здесь не вызываются: настоящая
    установка и служба принадлежат другому экземпляру. Архив и распаковка
    идут во временную папку своего каталога конфигурации и удаляются.
    ``downloaded`` — скачан ли и проверен ли архив (ядро 2.0 внутри).
    """
    from . import config as config_module

    error = "изолированный профиль: служба не меняется"
    downloaded = False
    emit(f"изолированный профиль: каталог {target}, служба не меняется",
         5, "inspect")
    workdir = config_module.config_dir() / "zapret-download"
    archive = workdir / f"zapret-{os.getpid()}.zip"
    staging = workdir / f"zapret-new-{os.getpid()}"
    asset: dict = {}
    try:
        emit("скачиваю релиз zapret (только для проверки)…", 20, "download")
        asset = latest_asset(ZAPRET_REPO, suffixes=ZAPRET_SUFFIXES)
        download(asset["url"], archive,
                 lambda p, done, total: emit(
                     f"zapret: {done} из {total} МБ", p, "download"))
        emit("распаковываю архив…", 55, "extract")
        shutil.rmtree(staging, ignore_errors=True)
        staging.mkdir(parents=True)
        with zipfile.ZipFile(archive) as bundle:
            bundle.extractall(staging)
        _flatten(staging)
        if (staging / "bin" / "winws2.exe").is_file() and (
                list(staging.glob("general*.bat"))):
            downloaded = True
        else:
            error += "; в архиве нет ядра 2.0 или general*.bat"
    except Exception as exc:  # noqa: BLE001 - скачать не вышло: это не установка
        error += f"; скачать не удалось: {type(exc).__name__}: {exc}"
    finally:
        shutil.rmtree(staging, ignore_errors=True)
        try:
            archive.unlink(missing_ok=True)
        except OSError:
            pass
    emit(error, 100, "blocked")
    return {"ok": False, "downloaded": downloaded,
            "core": zapret_core.detect(target), "dir": str(target),
            "strategy": "", "steps": steps, "error": error,
            "tag": str(asset.get("tag") or "")}


def update_zapret(cfg: dict | None = None, on_progress=None) -> dict:
    """Одно действие: погасить старое, поставить 2.0, поднять службу, откат.

    Возвращает ``{ok, core, dir, strategy, steps, error}``. Каждый шаг
    попадает в ``steps`` и, если задан, в ``on_progress(text, percent, step)``.
    ``streams`` и ``streams_note`` — честный итог проб YouTube/Discord:
    ``False`` по сервису отбраковывает стратегию, непроверенный сервис —
    оговорка в ``streams_note``, а не провал.
    """
    from . import config as config_module
    from . import strategy as strategy_module

    steps: list[dict] = []

    def emit(text: str, percent: int = 0, step: str = "update") -> None:
        item = {"step": str(step), "text": str(text), "percent": int(percent)}
        steps.append(item)
        if callable(on_progress):
            try:
                on_progress(text=item["text"], percent=item["percent"],
                            step=item["step"])
            except TypeError:
                try:
                    on_progress(item)
                except Exception:  # noqa: BLE001
                    pass
            except Exception:  # noqa: BLE001
                pass

    if not isinstance(cfg, dict):
        try:
            cfg = config_module.load_config()
        except Exception:  # noqa: BLE001
            cfg = {}
    raw_dir = str(cfg.get("zapret_dir") or "").strip()
    target = Path(raw_dir) if raw_dir else zapret_dir()

    if config_module.is_isolated():
        # Изолированный профиль: чужой экземпляр не вправе трогать настоящую
        # установку. Скачиваем и распаковываем архив в свой каталог, чтобы
        # проверить релиз, но ни службу, ни каталог zapret не меняем.
        return _update_zapret_isolated(target, steps, emit)

    core_before = zapret_core.detect(target)
    old_binpath = _service_binpath()

    def fail(error: str) -> dict:
        emit(str(error), 100, "failed")
        return {"ok": False, "core": zapret_core.detect(target),
                "core_old": core_before, "dir": str(target), "strategy": "",
                "steps": steps, "error": str(error)}

    service = ""
    try:
        service = actions.service_state()
    except Exception:  # noqa: BLE001
        service = "absent"
    emit(f"проверяю: каталог {target}, ядро {core_before or 'неизвестно'}, "
         f"служба {service}", 5, "inspect")

    error = _stop_obhod(steps, emit)
    if error:
        return fail(error)

    parent = target.parent
    parent.mkdir(parents=True, exist_ok=True)
    stamp = time.strftime("%Y%m%d-%H%M%S")
    staging = parent / f"zapret-new-{os.getpid()}"
    old = parent / f"{target.name}.old-{stamp}"
    archive = parent / f"zapret-{os.getpid()}.zip"
    shutil.rmtree(staging, ignore_errors=True)
    moved_old = False
    try:
        emit("скачиваю релиз zapret…", 20, "download")
        asset = latest_asset(ZAPRET_REPO, suffixes=ZAPRET_SUFFIXES)
        download(asset["url"], archive,
                 lambda p, done, total: emit(
                     f"zapret: {done} из {total} МБ", p, "download"))
        emit("распаковываю архив…", 55, "extract")
        staging.mkdir(parents=True)
        with zipfile.ZipFile(archive) as bundle:
            bundle.extractall(staging)
        _flatten(staging)
        if not (staging / "bin" / "winws2.exe").is_file():
            return fail("в архиве нет ядра 2.0 (bin\\winws2.exe) — каталог не тронут")
        bats = sorted(p.name for p in staging.glob("general*.bat"))
        if not bats:
            return fail("в архиве нет general*.bat — каталог не тронут")

        emit("заменяю каталог zapret…", 62, "swap")
        try:
            if target.exists():
                shutil.rmtree(old, ignore_errors=True)
                os.replace(target, old)
                moved_old = True
            os.replace(staging, target)
        except OSError as exc:
            if moved_old and not target.exists():
                os.replace(old, target)
            return fail(f"каталог не заменён: {type(exc).__name__}: {exc}")

        preferred = str(cfg.get("zapret_bat") or "")
        candidates = _candidate_bats(target, preferred)
        chosen = ""
        last_error = ""
        streams: dict = {}
        streams_note = ""
        attempts = 0
        for name in candidates:
            if attempts >= 3:
                break
            attempts += 1
            emit(f"пробую стратегию «{name}»…", 65 + attempts * 5, "service")
            try:
                command = strategy_module.extract_command(target / name)
                if not command:
                    last_error = f"«{name}»: команда не извлечена"
                    continue
                if not strategy_module.install_service(
                        command, zapret_dir=target):
                    last_error = f"«{name}»: служба не перенастроена"
                    continue
                state = actions.control_service("start")
                if state != "running":
                    last_error = f"«{name}»: служба не запустилась ({state})"
                    continue
                if not _wait_process_up(8.0, "winws"):
                    last_error = f"«{name}»: процесс winws2 не появился"
                    continue
                streams = _probe_streams(cfg)
                gate = _streams_ok(streams)
                if gate["ok"] is False:
                    last_error = f"«{name}»: {gate['reason']}"
                    continue
                chosen = name
                streams_note = str(gate["reason"] or "")
                if gate["ok"] is None:
                    emit(f"«{name}»: {streams_note} — принимаю с оговоркой",
                         90, "verify")
                break
            except Exception as exc:  # noqa: BLE001
                last_error = f"«{name}»: {type(exc).__name__}: {exc}"
            try:
                actions.control_service("stop")
            except Exception:  # noqa: BLE001
                pass

        if not chosen:
            _rollback(target, old, moved_old, old_binpath, emit)
            return fail(last_error or "ни одна стратегия не подошла")

        _remember_tag(str(asset.get("tag") or ""))
        shutil.rmtree(old, ignore_errors=True)
        emit(f"обход поднят: {chosen}", 95, "verify")
        return {"ok": True, "core": zapret_core.detect(target),
                "core_old": core_before, "dir": str(target),
                "strategy": chosen, "steps": steps, "error": "",
                "tag": str(asset.get("tag") or ""), "streams": streams,
                "streams_note": streams_note}
    except Exception as exc:  # noqa: BLE001
        if moved_old and not target.exists() and old.exists():
            try:
                os.replace(old, target)
            except OSError:
                pass
        return fail(f"{type(exc).__name__}: {exc}")
    finally:
        shutil.rmtree(staging, ignore_errors=True)
        try:
            archive.unlink(missing_ok=True)
        except OSError:
            pass
