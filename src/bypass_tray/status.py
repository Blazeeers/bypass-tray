"""Сбор статусов: процессы winws/tg-ws-proxy, порты, стратегии zapret."""

from __future__ import annotations

import copy
import re
import socket
import subprocess
import sys
import time
from pathlib import Path

from .config import normalise_routing_mode, normalise_telegram_mode
from . import zapret_core

try:
    import psutil
except ImportError:  # pragma: no cover
    psutil = None

TGWS_RE = re.compile(r"tg[-_ ]?ws[-_ ]?proxy", re.I)

#: ``--dpi-desync=fake`` в .bat и ``--dpi-desync fake`` в образе службы.
DPI_DESYNC_RE = re.compile(r"--dpi-desync(?:=|\s+)([^\s\"]+)")

#: Любая опция ``--dpi-desync*`` вместе со значением (для отпечатка стратегии).
DPI_OPT_RE = re.compile(r"--(dpi-desync[\w-]*)(?:=|\s+)(\"[^\"]*\"|\S+)")
#: ``--lua-desync=fake:blob=...`` в .bat и ``--lua-desync fake`` в образе
#: службы zapret 2.0.
LUA_DESYNC_RE = re.compile(r"--lua-desync(?:=|\s+)([^\s\"]+)")
#: Опция ``--lua-desync*`` вместе со значением (отпечаток стратегии 2.0).
LUA_OPT_RE = re.compile(r"--(lua-desync[\w-]*)(?:=|\s+)(\"[^\"]*\"|\S+)")
#: Переменные .bat вида ``%BIN%``: их значения известны только при запуске.
BAT_VAR_RE = re.compile(r"%[A-Za-z_][A-Za-z0-9_]*%")
#: След переменной в значении опции (``...,%GameFilterTCP%`` → ``...,*``).
BAT_VAR_MARK = "*"

ZAPRET_SERVICE = "zapret"

#: Значение службы zapret, куда service.bat 2.0 пишет имя выбранного .bat
#: без расширения (``reg add ... /v zapret-discord-youtube``).
STRATEGY_VALUE = "zapret-discord-youtube"


def is_admin() -> bool:
    """Запущены ли мы с правами администратора."""
    if not sys.platform.startswith("win"):
        return True
    try:
        import ctypes

        return bool(ctypes.windll.shell32.IsUserAnAdmin())
    except Exception:  # noqa: BLE001
        return False


#: Оболочки-интерпретаторы, внутри которых tg-ws-proxy может запускаться
#: скриптом: их cmdline проверяем на TGWS_RE. У остальных процессов cmdline
#: в статусе не используется, а читать его у сотен процессов каждые 5 секунд —
#: главный фоновый расход (см. план M1).
_CMDLINE_WRAPPERS = frozenset({
    "python.exe", "pythonw.exe", "cmd.exe", "powershell.exe", "pwsh.exe",
    "wscript.exe", "cscript.exe",
})


def _needs_cmdline(name: str) -> bool:
    """Нужен ли cmdline процесса: winws (стратегия) или оболочка (tg-ws-proxy)."""
    low = (name or "").lower()
    return low.startswith("winws") or low in _CMDLINE_WRAPPERS


def _processes() -> list[tuple[str, str]]:
    if psutil is not None:
        result = []
        # Имя дешёвое и нужно всем; cmdline — только кандидатам (_needs_cmdline).
        for proc in psutil.process_iter(["name"]):
            name = proc.info.get("name") or ""
            cmdline = ""
            if _needs_cmdline(name):
                try:
                    cmdline = " ".join(proc.cmdline() or [])
                except (psutil.Error, OSError):
                    # Процесс успел завершиться или cmdline недоступен (SYSTEM):
                    # пустая строка — как и раньше, _collect возьмёт образ службы.
                    cmdline = ""
            result.append((name, cmdline))
        return result
    try:
        out = subprocess.run(
            ["tasklist", "/fo", "csv", "/nh"], capture_output=True, timeout=10
        ).stdout
    except OSError:
        return []
    # Вывод в OEM-кодировке консоли: text=True здесь падает с UnicodeDecodeError.
    for encoding in ("utf-8", "cp866", "cp1251"):
        try:
            text = (out or b"").decode(encoding)
            break
        except UnicodeDecodeError:
            continue
    else:
        text = (out or b"").decode("utf-8", errors="replace")
    procs = []
    for line in text.splitlines():
        parts = [p.strip('"') for p in line.split('","')]
        if parts:
            procs.append((parts[0], ""))
    return procs


def port_open(port: int) -> bool:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
        sock.settimeout(0.5)
        return sock.connect_ex(("127.0.0.1", port)) == 0


def _desync_values(text: str) -> tuple[str, ...]:
    return tuple(DPI_DESYNC_RE.findall(text or ""))


def strategy_digest(cmdline: str) -> str:
    """Краткий дайджест стратегии из командной строки ``winws(.2).exe``."""
    if zapret_core.from_cmdline(cmdline) == zapret_core.CORE_V2:
        # В 2.0 тактика задаётся --lua-desync; в дайджест идёт имя метода
        # до первого «:» — полное значение слишком длинное для панели.
        methods: list[str] = []
        for value in LUA_DESYNC_RE.findall(cmdline or ""):
            method = value.split(":", 1)[0].strip().lower()
            # wssize* — служебная часть профиля YouTube WS, а не тактика:
            # в панели нужны fake/multisplit/multidisorder.
            if not method or method.startswith("wssize"):
                continue
            if method not in methods:
                methods.append(method)
        return " ".join(methods[:3])
    modes: list[str] = []
    for mode in _desync_values(cmdline):
        if mode not in modes:
            modes.append(mode)
    return " ".join(modes[:3])


def strategy_name(name: str = ZAPRET_SERVICE) -> str:
    """Имя выбранного .bat из службы zapret (значение без расширения).

    service.bat 2.0 пишет имя при установке службы; у v1 значения нет.
    Пустая строка — службы или записи нет.
    """
    try:
        import winreg
    except ImportError:
        return ""
    try:
        with winreg.OpenKey(
            winreg.HKEY_LOCAL_MACHINE,
            rf"SYSTEM\CurrentControlSet\Services\{name}",
        ) as key:
            value = winreg.QueryValueEx(key, STRATEGY_VALUE)[0]
    except OSError:
        return ""
    return str(value or "").strip()


def service_image_path(name: str = ZAPRET_SERVICE) -> str:
    """Командная строка службы zapret из реестра.

    Читается **без** прав администратора — в отличие от командной строки
    процесса ``winws.exe``, которая принадлежит SYSTEM и обычному
    пользователю не видна.
    """
    if not sys.platform.startswith("win"):
        return ""
    try:
        import winreg

        with winreg.OpenKey(
            winreg.HKEY_LOCAL_MACHINE,
            rf"SYSTEM\CurrentControlSet\Services\{name}",
        ) as key:
            return str(winreg.QueryValueEx(key, "ImagePath")[0])
    except OSError:
        return ""


def _service_exe(image_path: str) -> str:
    """Путь exe из ``ImagePath`` службы без кавычек и аргументов."""
    text = (image_path or "").strip()
    if not text:
        return ""
    if text.startswith('"'):
        end = text.find('"', 1)
        return text[1:end] if end > 1 else ""
    match = re.match(r"(?i)(.+?\.exe)(?:\s|$)", text)
    return match.group(1) if match else ""


def service_bats_dir(image_path: str) -> Path | None:
    """Каталог с ``general*.bat`` рядом с exe службы zapret.

    Нужен, когда ``zapret_dir`` в конфиге пуст или неверен: служба знает,
    откуда запущена, и .bat лежат либо рядом с exe, либо уровнем выше
    (``bin\\winws.exe`` → корень установки).
    """
    exe = _service_exe(image_path)
    if not exe:
        return None
    try:
        start = Path(exe).parent
    except (OSError, ValueError):
        return None
    checked: list[Path] = []
    for candidate in (start, start.parent, start.parent.parent):
        if candidate in checked:
            break
        checked.append(candidate)
        try:
            if any(candidate.glob("general*.bat")):
                return candidate
        except OSError:
            continue
    return None


def _service_exists(name: str = ZAPRET_SERVICE) -> bool:
    if not sys.platform.startswith("win"):
        return False
    try:
        import winreg

        winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, rf"SYSTEM\CurrentControlSet\Services\{name}").Close()
        return True
    except OSError:
        return False


def _expand_bat_vars(text: str, name: str = "") -> str:
    """Раскрыть ``%~dp0``/``%~n0``/``%~f0``, прочие ``%VAR%`` заменить меткой.

    Глобальная чистка ``%...%`` съедала весь блок запуска: пара от ``%~dp0``
    до ``%~n0`` в строке ``start`` уносила с собой все опции, и отпечаток
    выходил пустым. Поэтому каждая процент-подстановка раскрывается
    по отдельности, а переменные, известные только в момент запуска
    (``%BIN%``, ``%GameFilterTCP%``), становятся меткой ``*``.
    """
    text = text or ""
    if not text:
        return ""
    directory = "C:\\zapret\\"
    base = name or "strategy.bat"
    text = re.sub(r"%~dp0", lambda _m: directory, text, flags=re.I)
    text = re.sub(r"%~f0", lambda _m: directory + base, text, flags=re.I)
    text = re.sub(r"%~n0", lambda _m: Path(base).stem, text, flags=re.I)
    return BAT_VAR_RE.sub(BAT_VAR_MARK, text)


def _fingerprint(text: str) -> tuple[tuple[str, str], ...]:
    """Отпечаток стратегии: пары (опция, значение) по порядку следования.

    Переменные ``%BIN%``/``%LISTS%`` из .bat вырезаются, пути сводятся к имени
    файла — так аргументы .bat и раскрытые аргументы службы становятся
    сопоставимыми.
    """
    normalised = _expand_bat_vars(text)
    result: list[tuple[str, str]] = []
    for option, raw in DPI_OPT_RE.findall(normalised):
        # В образе службы кавычки экранированы: --hostlist=\"...\".
        value = raw.strip().replace('\\"', '"').strip()
        value = value.strip('"').strip("'").rstrip("^").strip().lower()
        value = value.replace(BAT_VAR_MARK, "")
        value = value.replace("\\", "/").rstrip("/").split("/")[-1]
        result.append((option.lower(), value))
    return tuple(result)


def identify_strategy(bats: dict[str, str], cmdline: str) -> str:
    """Определяет, какой ``general*.bat`` соответствует запущенному winws.

    Сравнивается отпечаток опций ``--dpi-desync*``: он различает даже
    стратегии с одинаковой последовательностью ``--dpi-desync``, но разными
    fake-файлами. Возвращает имя файла либо пустую строку, если совпадение
    неоднозначно.
    """
    running = _fingerprint(cmdline)
    if not running:
        return ""
    best_name = ""
    best_score = 0
    second_score = 0
    for name, text in bats.items():
        candidate = _fingerprint(text)
        score = 0
        for a, b in zip(running, candidate, strict=False):
            if a != b:
                break
            score += 1
        if score > best_score:
            second_score = best_score
            best_name, best_score = name, score
        elif score > second_score:
            second_score = score
    # Требуем заметного отрыва, иначе стратегию считать неопределённой.
    if best_score >= 4 and best_score > second_score:
        return best_name
    return ""


#: Отличительные опции 2.0 помимо --lua-desync: списки хостов и полосы портов.
V2_FILTER_RE = re.compile(
    r"--(hostlist[\w-]*|wf-(?:tcp|udp)-out)(?:=|\s+)(\"[^\"]*\"|\S+)")


def _normalise_port_range(value: str) -> str:
    """Полоса портов ``--wf-*-out``: без пробелов и пустых элементов.

    Хвостовая запятая появляется в .bat от пустой переменной
    (``...,%GameFilterTCP%``), а в образе службы на её месте реальный
    диапазон. Поэтому метка ``*`` остаётся хвостом значения: при сравнении
    любое продолжение со стороны службы считается тем же хвостом.
    """
    value = "".join(value.split())
    items: list[str] = []
    tail_open = False
    for item in value.split(","):
        if not item:
            continue  # пустой элемент: хвостовая запятая за пустой переменной
        if BAT_VAR_MARK in item:
            tail_open = True
            item = item.replace(BAT_VAR_MARK, "")
            if item:
                items.append(item)
            continue
        if tail_open:
            # Хвост .bat после переменной — тоже неизвестная часть.
            continue
        items.append(item)
    return ",".join(items) + (BAT_VAR_MARK if tail_open else "")


def _fingerprint_v2(text: str, name: str = "") -> tuple[tuple[str, str], ...]:
    """Отпечаток стратегии 2.0: пары (опция, значение).

    Порядок пар: сначала все ``--lua-desync*``, затем ``--hostlist*`` и
    ``--wf-tcp-out``/``--wf-udp-out`` — так, а не в порядке текста .bat.
    Сначала раскрываются ``%~dp0``/``%~n0`` и переменные .bat; значения
    нормализуются поштучно, а не вырезаются из текста: пути hostlist
    сводятся к имени файла (в .bat ``%LISTS%...``, в образе службы полный
    путь), полосы портов чистятся от пробелов, пустых элементов и хвостовой
    запятой. Хвост, пришедший из ``%GameFilterTCP%``/``%GameFilterUDP%``,
    помечается ``*`` — в образе службы там подставлен реальный диапазон.
    """
    normalised = _expand_bat_vars(text, name)
    options = (*LUA_OPT_RE.findall(normalised),
               *V2_FILTER_RE.findall(normalised))
    result: list[tuple[str, str]] = []
    for option, raw in options:
        key = option.lower()
        # В образе службы service.bat экранирует кавычки: --hostlist=\"...\".
        value = raw.strip().replace('\\"', '"').strip()
        value = value.strip('"').strip("'").rstrip("^").strip().lower()
        if key.startswith("hostlist"):
            value = value.replace(BAT_VAR_MARK, "")
            value = value.replace("\\", "/").rstrip("/").split("/")[-1]
        elif key.startswith("wf-"):
            value = _normalise_port_range(value)
        result.append((key, value))
    return tuple(result)


def _port_ranges_match(left: str, right: str) -> bool:
    """Сравнить полосы портов, допуская неизвестный хвост (метка ``*``)."""
    left_open = left.endswith(BAT_VAR_MARK)
    right_open = right.endswith(BAT_VAR_MARK)
    left_items = [item for item in left.rstrip(BAT_VAR_MARK).split(",") if item]
    right_items = [item for item in right.rstrip(BAT_VAR_MARK).split(",")
                   if item]
    if not left_open and not right_open:
        return left_items == right_items
    if left_open and not right_open:
        return right_items[:len(left_items)] == left_items
    if right_open and not left_open:
        return left_items[:len(right_items)] == right_items
    # Обе стороны неизвестны: совпадает устойчивое начало.
    return (left_items == right_items[:len(left_items)]
            or right_items == left_items[:len(right_items)])


def _pair_matches(left: tuple[str, str], right: tuple[str, str]) -> bool:
    """Совпадают ли пары отпечатка (полосы портов — с допуском на хвост)."""
    if left[0] != right[0]:
        return False
    if left[0].startswith("wf-"):
        return _port_ranges_match(left[1], right[1])
    return left[1] == right[1]


def _score_v2(running: tuple[tuple[str, str], ...],
              candidate: tuple[tuple[str, str], ...]) -> int:
    """Сколько пар отпечатка совпало (каждая — не больше одного раза).

    Не «до первого расхождения», как у v1: при включённом YouTube WS
    служба получает лишние ``--lua-desync`` в начале, и префиксное
    сравнение дало бы ноль. Пары сопоставляются множеством, порядок
    профиля роли не играет — тактика видна по самим парам.
    """
    remaining = list(candidate)
    score = 0
    for pair in running:
        for index, other in enumerate(remaining):
            if _pair_matches(pair, other):
                score += 1
                del remaining[index]
                break
    return score


def identify_v2(bats: dict[str, str], cmdline: str) -> str:
    """Какой ``general*.bat`` соответствует запущенному ``winws2``.

    Сравнивается отпечаток ``--lua-desync`` плюс hostlist/wf-*-out: только
    он различает профили с одинаковым набором методов. Возвращает имя файла
    либо пустую строку, если совпадение неоднозначно.
    """
    running = _fingerprint_v2(cmdline)
    if not running:
        return ""
    best_name = ""
    best_score = 0
    second_score = 0
    for name, text in bats.items():
        candidate = _fingerprint_v2(text, name)
        score = _score_v2(running, candidate)
        if score > best_score:
            second_score = best_score
            best_name, best_score = name, score
        elif score > second_score:
            second_score = score
    # Как и у v1: без заметного отрыва стратегию считаем неопределённой.
    if best_score >= 4 and best_score > second_score:
        return best_name
    return ""


def _read_bats(zapret_dir: Path | None) -> dict[str, str]:
    if zapret_dir is None or not zapret_dir.is_dir():
        return {}
    result: dict[str, str] = {}
    try:
        for path in sorted(zapret_dir.glob("general*.bat")):
            try:
                result[path.name] = path.read_text(encoding="utf-8", errors="replace")
            except OSError:
                continue
    except OSError:
        return {}
    return result


def _strategy_v2(bats: dict[str, str], cmdline: str, source: str) -> str:
    """Имя .bat для zapret 2.0: реестр службы, иначе отпечаток lua-флагов.

    Для службы реестр — основной источник: service.bat пишет туда имя при
    установке. При прямом запуске .bat запись может быть устаревшей, поэтому
    ей верим только при совпадении с отпечатком; иначе имени не отдаём —
    лучше пустая строка, чем чужая стратегия.
    """
    registered = strategy_name()
    guessed = identify_v2(bats, cmdline)
    if source == "service":
        if not registered:
            return guessed
        if registered.lower().endswith(".bat"):
            return registered
        return f"{registered}.bat"
    if not registered:
        return guessed
    stem = Path(guessed).stem if guessed else ""
    if stem and stem.lower() == registered.lower():
        return guessed
    return ""


def _fingerprint_strategy(core: str, bats: dict[str, str],
                          cmdline: str) -> str:
    """Совпадение только по отпечатку — без доверия записи реестра."""
    if not bats:
        return ""
    if core == zapret_core.CORE_V2:
        return identify_v2(bats, cmdline)
    return identify_strategy(bats, cmdline)


def _identify(core: str, bats: dict[str, str], cmdline: str,
              source: str) -> str:
    """Имя стратегии по командной строке; у 2.0 учитывается запись службы."""
    if core == zapret_core.CORE_V2:
        return _strategy_v2(bats, cmdline, source)
    return _fingerprint_strategy(core, bats, cmdline)


def _weak_strategy(name: str) -> bool:
    """Имя пустое или обрезано: стратегия не определена.

    Короче трёх символов — уже не имя ``general*.bat``: такой обрывок
    появляется, когда путь с пробелом потерял кавычки.
    """
    return len((name or "").strip()) < 3


#: TTL кэша ``collect``: панель и проверки спрашивают состояние чаще, чем
#: нужно перечислять процессы и читать реестр службы.
CACHE_TTL = 1.5

#: (объект конфига, момент сборки, результат). Ссылка на ``cfg`` хранится
#: намеренно: ключ — именно тот словарь, живёт он в ``TrayApp`` всё время
#: работы, а другой словарь (тест, CLI) всегда даёт свежий сбор.
_CACHE: tuple[dict, float, dict] | None = None


def invalidate() -> None:
    """Сбросить кэш ``collect`` после действий со стороны приложения."""
    global _CACHE
    _CACHE = None


def collect(cfg: dict, force: bool = False) -> dict:
    """Собрать статус процессов; ``force`` — пересчитать, минуя кэш.

    Кэш на 1.5 с нужен частым опросам, а ``TrayApp.refresh`` идёт с
    ``force=True``: свежесть раз в 5 с и после действий.
    """
    global _CACHE
    cached = _CACHE
    if not force and cached is not None:
        cached_cfg, stamp, result = cached
        if cached_cfg is cfg and time.monotonic() - stamp < CACHE_TTL:
            # Копия: правка снимка не должна попадать в кэш следующего вызова.
            return copy.deepcopy(result)
    result = _collect(cfg)
    _CACHE = (cfg, time.monotonic(), result)
    return copy.deepcopy(result)


def _collect(cfg: dict) -> dict:
    procs = _processes()
    winws = [(name, cmd) for name, cmd in procs if name.lower().startswith("winws")]
    tgws = [
        (name, cmd)
        for name, cmd in procs
        if TGWS_RE.search(name or "") or TGWS_RE.search(cmd or "")
    ]
    try:
        port = int(cfg.get("tgws_port") or 1443)
    except (TypeError, ValueError):
        # Кривой порт в конфиге не должен ронять сбор статусов целиком.
        port = 1443
    try:
        xray_port = int(cfg.get("xray_port") or 10818)
    except (TypeError, ValueError):
        xray_port = 10818
    telegram_mode = normalise_telegram_mode(cfg.get("telegram_mode"))
    telegram_endpoint = (f"127.0.0.1:{xray_port}" if telegram_mode == "xray"
                         else f"127.0.0.1:{port}")

    raw_dir = cfg.get("zapret_dir") or ""
    # Пустой путь нельзя превращать в Path("") — это текущий каталог, и он
    # ложно выглядел бы как валидная папка zapret.
    zapret_dir = Path(raw_dir) if raw_dir else None
    valid_dir = zapret_dir is not None and zapret_dir.is_dir()
    bats = sorted(p.name for p in zapret_dir.glob("general*.bat")) if valid_dir else []

    # Командную строку winws нельзя прочитать без прав администратора, если
    # zapret установлен службой; тогда берём аргументы из реестра.
    process_cmd = winws[0][1] if winws else ""
    service_cmd = service_image_path() if _service_exists() else ""
    cmdline = process_cmd or service_cmd
    source = "process" if process_cmd else ("service" if service_cmd else "")
    # Каталог .bat: сначала из конфига, иначе — рядом с exe службы. Иначе при
    # пустом zapret_dir стратегия не определялась даже по образу службы.
    bats_dir = zapret_dir if valid_dir else service_bats_dir(service_cmd)
    bats_map = _read_bats(bats_dir)
    # Поколение: живой процесс > файлы каталога > запись службы. Служба могла
    # остаться от прежней установки, а каталог уже обновлён до 2.0, и наоборот.
    dir_core = (zapret_core.detect(zapret_dir) if valid_dir
                else zapret_core.CORE_UNKNOWN)
    core = (zapret_core.from_cmdline(process_cmd) or dir_core
            or zapret_core.from_cmdline(service_cmd))

    # psutil отдаёт аргументы процесса без кавычек: путь с пробелом рвётся на
    # первом пробеле (``C:\Program`` вместо имени файла), и отпечаток не
    # совпадает ни с одним .bat. Тогда повторяем по образу службы — там
    # кавычки сохранены. Если же отпечаток читается, но имя не подтверждено
    # реестром (устаревшая запись), остаёмся с пустой строкой, как раньше.
    attempts = [(cmdline, source)]
    if service_cmd and service_cmd != cmdline:
        attempts.append((service_cmd, "service"))
    strategy = ""
    used_source = source
    for text, attempt_source in attempts:
        guess = _identify(core, bats_map, text, attempt_source)
        if not _weak_strategy(guess):
            strategy, used_source = guess, attempt_source
            break
        if _fingerprint_strategy(core, bats_map, text):
            break

    # Режим маршрутизации и системный прокси: режим берём из уже прочитанного
    # конфига, остальное — дешёвым срезом Xray. ``xray.status()`` здесь не
    # годится: он при пустой записи о режиме зовёт ``config.load_config()``, а
    # тот на пустом ``zapret_dir`` обходит диск (~2 с), тогда как ``collect``
    # опрашивается каждые 5 секунд. Импорт внутри функции: ``xray`` сам зовёт
    # ``status.collect`` (через ``_desired_stream``), модульный импорт дал бы
    # цикл.
    routing_mode = str(cfg.get("routing_mode") or "")
    system_proxy = False
    bypass: list[str] = []
    try:
        from . import xray

        proxy = xray.coverage()
        routing_mode = routing_mode or str(proxy.get("routing_mode") or "")
        system_proxy = bool(proxy.get("system_proxy"))
        bypass = list(proxy.get("bypass") or [])
    except Exception:  # noqa: BLE001
        pass

    return {
        "zapret": {
            "running": bool(winws),
            "process": winws[0][0] if winws else "",
            "digest": strategy_digest(cmdline),
            "dir": str(zapret_dir) if valid_dir else "",
            "bats": bats,
            "bats_dir": str(bats_dir) if bats_dir else "",
            "strategy": strategy,
            "cmdline_source": used_source,
            "as_service": bool(service_cmd),
            # Честно: пусто — поколение не определить ни по процессу, ни по
            # каталогу, ни по службе. Подставлять v1 значило бы врать.
            "core": core,
        },
        "tgwsproxy": {"running": bool(tgws), "port": port, "listening": port_open(port)},
        # Выбранный маршрут Telegram и адрес, который нужно указать в клиенте.
        "telegram": {"mode": telegram_mode, "endpoint": telegram_endpoint},
        "admin": is_admin(),
        # Что реально покрыто прокси: режим, включён ли системный прокси и
        # какие домены из него исключены (ProxyOverride из реестра).
        "routing_mode": normalise_routing_mode(routing_mode),
        "system_proxy": system_proxy,
        "bypass": bypass,
    }
