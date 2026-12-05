"""Фасад для WebView2-UI: чтение состояния и белый список действий.

Модуль не тянет tkinter/pystray: UI может подняться отдельным процессом или
быть проверен без графики. Все методы чтения берут уже собранные данные
(TrayApp.status/proxy/health_report), не ходя в сеть и не перечитывая
подписку. Действия идут через методы TrayApp либо через фоновые задачи
``jobs``; исключения не выходят наружу — только ``accepted=False``.

Сценарии и профили чистые (``presets``/``profiles``): фасад сохраняет их
конфиг тем же путём, что и TrayApp (``config.save_config``), пишет файлы
``utils\\*.enabled`` и запускает перезапуски через существующие методы.
"""

from __future__ import annotations

import copy
import math
import sys
import threading
import time
import types
from pathlib import Path

from . import (actions, activity, blocked, components, config, diagnostics,
               health, presets, profiles, routes, secrets, status, strategy,
               traffic, transfer, tun, wizard, xray, zapret_core)
from .jobs import JobRunner

#: Публичные методы фасада. Список заморожен: ``test_api_contract`` сверяет
#: его с фактическим набором, чтобы фронт не разошёлся с бэкендом молча.
PUBLIC_METHODS = (
    "action",
    "attach",
    "fix",
    "get_activity",
    "get_config",
    "get_diagnostics",
    "get_jobs",
    "get_profiles",
    "get_scenarios",
    "get_servers",
    "get_wizard",
    "probe_destinations",
    "resample_traffic",
    "snapshot",
    "wizard_status",
)

#: Белый список действий ``action(name, args)``.
ACTIONS = (
    "proxy_connect",
    "proxy_disconnect",
    "proxy_restart",
    "select_server",
    "pick_best_server",
    "zapret_start",
    "zapret_stop",
    "zapret_restart",
    "zapret_set",
    "set_strategy",
    "sweep_strategies",
    "tun_set",
    "droute_set",
    "telegram_mode",
    "set_youtube_via_vpn",
    "set_system_proxy",
    "set_discord_via",
    "scenario_apply",
    "scenario_preview",
    "profile_apply",
    "profile_remove",
    "health_check",
    "check_target",
    "install_components",
    "updates_check",
    "update_all",
    "update_zapret",
    "zapret_recheck",
    "set_theme",
    "set_autostart",
    "set_quiet",
    "export_settings",
    "import_settings",
    "wizard_install",
    "wizard_test",
    "wizard_finish",
    "wizard_skip",
    "wizard_next",
    "wizard_back",
    "relaunch_elevated",
    "set_youtube_ws",
    "set_game_filter",
)

#: Действия, которые выполняются фоновой задачей, а не в вызове.
JOB_ACTIONS = (
    "sweep_strategies",
    "health_check",
    "check_target",
    "install_components",
    "update_all",
    "update_zapret",
    "zapret_recheck",
    "wizard_install",
    "wizard_test",
)

#: Вердикт health → трёхцветный уровень (как ``ui.report_level``, но без Tk).
_VERDICT_LEVELS = {"ok": "ok", "warn": "degraded", "fail": "down"}


def _copy(value):
    """Глубокая копия безопасно: несериализуемое остаётся как есть."""
    try:
        return copy.deepcopy(value)
    except Exception:  # noqa: BLE001
        return value


def _clone(value):
    """Структурная копия dict/list/tuple; скаляры остаются по ссылке.

    Для снимка панели этого достаточно: заменить объект можно только внутри
    контейнера, а строки и числа неизменяемы. ``deepcopy`` на 500 тиков
    стоил дороже, чем весь остальной снимок.
    """
    return _clone_into(value, {})


def _clone_into(value, seen: dict):
    if isinstance(value, dict):
        marker = id(value)
        if marker in seen:
            return seen[marker]
        out: dict = {}
        seen[marker] = out
        for key, item in value.items():
            out[key] = _clone_into(item, seen)
        return out
    if isinstance(value, list):
        marker = id(value)
        if marker in seen:
            return seen[marker]
        out = []
        seen[marker] = out
        for item in value:
            out.append(_clone_into(item, seen))
        return out
    if isinstance(value, tuple):
        # Цикл через tuple невозможен без изменяемого звена: повтор отдаём
        # как есть, чтобы не строить бесконечную копию.
        if id(value) in seen:
            return value
        seen[id(value)] = value
        return tuple(_clone_into(item, seen) for item in value)
    return value


def _redact(payload):
    """Маскировать секреты. Сбой маскировки — отказ, а не сырое значение."""
    redact = getattr(secrets, "redact_obj", None)
    if not callable(redact):
        return payload
    try:
        return redact(payload)
    except Exception as exc:  # noqa: BLE001 - fail-closed
        try:
            activity.log(f"маскировка секретов упала: {exc}", kind="warn")
        except Exception:  # noqa: BLE001 - журнал не должен ломать ответ
            pass
        if isinstance(payload, dict):
            return {}
        return str(getattr(secrets, "MASK", "***"))


def _level_of(report: dict) -> str:
    report = report if isinstance(report, dict) else {}
    level = str(report.get("level") or "")
    if level:
        return level
    return _VERDICT_LEVELS.get(str(report.get("verdict") or ""), "")


def _links_count(value) -> int:
    if isinstance(value, str):
        return 1 if value.strip() else 0
    if isinstance(value, (list, tuple)):
        return sum(1 for item in value if str(item or "").strip())
    return 0


def _profiles_payload(cfg) -> dict:
    """Профили для UI: каталог с описанием, маршрутами и статусом."""
    cfg = cfg if isinstance(cfg, dict) else {}
    return {"profiles": profiles.list_profiles(cfg),
            "enabled": profiles.enabled(cfg)}


#: Границы числовых аргументов действий: остальное — мусор из WebView.
ARGS_RANGES = {"timeout": (1, 30), "limit": (1, 500)}


def _arg_number(value):
    """Число из аргумента; ``None``/нечисловое/строка-не-цифра — ``None``."""
    if isinstance(value, bool):
        return None
    if isinstance(value, (int, float)):
        number = float(value)
    elif isinstance(value, str):
        try:
            number = float(value.strip())
        except ValueError:
            return None
    else:
        return None
    if not math.isfinite(number):
        return None
    return int(number) if number.is_integer() else number


def _sanitize_args(args: dict | None) -> dict:
    """Аргументы действия без мусора: ``None`` и границы числовых полей.

    ``timeout``/``limit`` приходят из HTML произвольным значением; вне
    диапазона они ломают проверку (окно в 0 с) или грузят лишнее.
    """
    clean = {}
    for key, value in dict(args or {}).items():
        if value is None:
            continue
        bounds = ARGS_RANGES.get(key)
        if bounds is None:
            clean[key] = value
            continue
        number = _arg_number(value)
        if number is None:
            continue
        low, high = bounds
        clean[key] = min(high, max(low, number))
    return clean


class LiveChecks:
    """Фоновые пробы для схемы: снимок читает только готовый кэш.

    Панель опрашивает снимок каждую секунду, поэтому проба не выполняется
    внутри ``snapshot``: она ставится в отдельный поток, а результат живёт
    ``FRESH`` секунд. Устаревший ответ отдаётся как отсутствие данных —
    иначе схема показывала бы старый провал после того, как сеть ожила.
    """

    #: Как часто повторять пробу, пока экран открыт.
    TTL = 30.0
    #: Сколько секунд результат считается свежим доказательством.
    FRESH = 60.0

    def __init__(self, spawn=None) -> None:
        self._spawn = spawn or self._thread
        self._lock = threading.Lock()
        self._done: dict[str, tuple[float, dict]] = {}
        self._running: set[str] = set()

    @staticmethod
    def _thread(run) -> None:
        threading.Thread(target=run, daemon=True, name="live-probe").start()

    def get(self, key: str, probe):
        """Свежий результат пробы или ``None``; устаревший обновляется в фоне.

        ``None`` — не сбой, а «ещё не знаем»: вызывающий подставит ``unknown``
        или свежий health-отчёт. Проба не дублируется, пока предыдущая идёт.
        """
        now = time.monotonic()
        with self._lock:
            record = self._done.get(key)
            if record is not None and now - record[0] <= self.FRESH:
                return _copy(record[1])
            if key in self._running or (record is not None
                                        and now - record[0] < self.TTL):
                return None
            self._running.add(key)
        self._spawn(lambda: self._run(key, probe))
        return None

    def result(self, key: str, probe, force: bool = False) -> dict:
        """Состояние пробы для кнопки «Проверить», а не ``None``.

        В отличие от ``get`` панель должна отличать «идёт проверка» от «ещё
        не начинали», поэтому отдаём словарь с ``running``. ``force``
        запускает пробу заново, не дожидаясь ``TTL``; пока прошлая идёт,
        вторую не ставим — иначе двойной клик порождает два запроса.
        """
        now = time.monotonic()
        started = False
        with self._lock:
            record = self._done.get(key)
            running = key in self._running
            fresh = record is not None and now - record[0] <= self.FRESH
            if not force and fresh:
                return self._payload(record, now, False)
            stale = record is None or now - record[0] >= self.TTL
            if not running and (force or stale):
                self._running.add(key)
                running = True
                started = True
        if started:
            self._spawn(lambda: self._run(key, probe))
        with self._lock:
            record = self._done.get(key)
            # Быстрая (или синхронная в тестах) проба уже могла закончиться:
            # ``running`` берём по факту, иначе бейдж вечно показывал «проверяю…».
            running = key in self._running
        return self._payload(record, time.monotonic(), running)

    def peek(self, key: str, max_age: float | None = None) -> dict | None:
        """Свежий готовый результат без запуска пробы.

        Снимок показывает только уже доказанное и не начинает сетевую
        проверку сам: схему опрашивают каждую секунду, проба сюда не влезает.
        ``max_age`` — свой срок жизни для адресатов (``Api.DEST_FRESH``);
        без него действует ``FRESH`` самой пробы.
        """
        limit = self.FRESH if max_age is None else float(max_age)
        with self._lock:
            record = self._done.get(key)
        if record is None or time.monotonic() - record[0] > limit:
            return None
        return self._payload(record, time.monotonic(), False)

    @staticmethod
    def _payload(record, now: float, running: bool) -> dict:
        data = _copy(record[1]) if record is not None else {}
        data["state"] = str(data.get("state") or "")
        data["detail"] = str(data.get("detail") or "")
        data["age"] = (round(max(0.0, now - record[0]), 1)
                       if record is not None else None)
        data["running"] = bool(running)
        return data

    def _run(self, key: str, probe) -> None:
        try:
            result = probe()
        except Exception:  # noqa: BLE001 - сбой пробы не должен ронять UI
            result = {"state": "unknown", "detail": "проверка не удалась"}
        result = result if isinstance(result, dict) else {}
        with self._lock:
            self._done[key] = (time.monotonic(), result)
            self._running.discard(key)


class Api:
    """Фасад над ``TrayApp`` для HTML-интерфейса."""

    #: TTL кэша ``tun.status``: файл состояния не перечитывается на каждый
    #: тик панели (500 снимков — 500 чтений диска ни к чему).
    TUN_TTL = 1.5
    #: TTL кэша числа доменов в VPN-списке: ``blocked.info`` разбирает geosite
    #: (~1 МБ) и не должен стоить этого на каждый тик панели.
    DEST_DOMAINS_TTL = 60.0
    #: URL живой пробы адресата для кнопки «Проверить» на Главной.
    PROBE_URLS = {
        "youtube": "https://www.youtube.com/",
        "discord": "https://discord.com/api/v9/gateway",
    }
    #: Таймаут одной попытки пробы, секунд (в деталь уходит как «за N с»).
    PROBE_TIMEOUT = 6.0

    def __init__(self, app, jobs=None, bridge=None, live=None) -> None:
        self.app = app
        self.jobs = jobs if jobs is not None else JobRunner()
        self.bridge = bridge
        # Живые пробы нужны экрану, а не офлайн-чтению: фасад без моста
        # (CLI, тесты) остаётся снимком без сети. Переданный ``live`` важнее.
        self.live = live if live is not None else (
            LiveChecks() if bridge is not None else None)
        self._tun_cache: tuple[float, dict] | None = None
        self._domains_cache: tuple[float, int, tuple[str, ...]] | None = None
        self._traffic = traffic.Rates()
        self._shutting_down = False
        setter = getattr(self.jobs, "set_listener", None)
        if callable(setter):
            setter(self._job_event)
        self._handlers = {
            "proxy_connect": self._a_proxy_connect,
            "proxy_disconnect": self._a_proxy_disconnect,
            "proxy_restart": self._a_proxy_restart,
            "select_server": self._a_select_server,
            "pick_best_server": self._a_pick_best_server,
            "zapret_start": self._a_zapret_start,
            "zapret_stop": self._a_zapret_stop,
            "zapret_restart": self._a_zapret_restart,
            "zapret_set": self._a_zapret_set,
            "set_strategy": self._a_set_strategy,
            "sweep_strategies": self._a_sweep_strategies,
            "tun_set": self._a_tun_set,
            "droute_set": self._a_droute_set,
            "telegram_mode": self._a_telegram_mode,
            "set_youtube_via_vpn": self._a_set_youtube_via_vpn,
            "set_system_proxy": self._a_set_system_proxy,
            "set_discord_via": self._a_set_discord_via,
            "scenario_apply": self._a_scenario_apply,
            "scenario_preview": self._a_scenario_preview,
            "profile_apply": self._a_profile_apply,
            "profile_remove": self._a_profile_remove,
            "health_check": self._a_health_check,
            "check_target": self._a_check_target,
            "install_components": self._a_install_components,
            "updates_check": self._a_updates_check,
            "update_all": self._a_update_all,
            "update_zapret": self._a_update_zapret,
            "zapret_recheck": self._a_zapret_recheck,
            "set_theme": self._a_set_theme,
            "set_autostart": self._a_set_autostart,
            "set_quiet": self._a_set_quiet,
            "export_settings": self._a_export_settings,
            "import_settings": self._a_import_settings,
            "wizard_install": self._a_wizard_install,
            "wizard_test": self._a_wizard_test,
            "wizard_finish": self._a_wizard_finish,
            "wizard_skip": self._a_wizard_skip,
            "wizard_next": self._a_wizard_next,
            "wizard_back": self._a_wizard_back,
            "relaunch_elevated": self._a_relaunch_elevated,
            "set_youtube_ws": self._a_set_youtube_ws,
            "set_game_filter": self._a_set_game_filter,
        }

    # ---- подключение моста -------------------------------------------------
    def attach(self, bridge):
        """Подключить ``WebBridge`` для событий UI (позднее связывание)."""
        self.bridge = bridge
        return self

    def public_api(self):
        """Обёртка для фронта: только методы из ``PUBLIC_METHODS``.

        pywebview берёт у объекта все публичные атрибуты; ``SimpleNamespace``
        с явным списком не даёт странице добраться до ``app``, ``jobs`` и
        прочих внутренностей фасада.
        """
        return types.SimpleNamespace(
            **{name: getattr(self, name) for name in PUBLIC_METHODS})

    def shutdown(self) -> None:
        """Остановить фасад: новые вызовы отказывают, задачи отменяются."""
        if self._shutting_down:
            return
        self._shutting_down = True
        self._tun_cache = None
        try:
            self.jobs.shutdown()
        except Exception:  # noqa: BLE001 - выход не должен падать
            pass

    # ---- конфиг под замком -------------------------------------------------
    def _cfg_locked(self, copy_value: bool = False) -> dict:
        """Текущий конфиг приложения; ссылка или копия — под ``_cfg_lock``."""
        lock = getattr(self.app, "_cfg_lock", None)
        if lock is None:
            cfg = getattr(self.app, "cfg", None)
            cfg = cfg if isinstance(cfg, dict) else {}
            return dict(cfg) if copy_value else cfg
        with lock:
            cfg = getattr(self.app, "cfg", None)
            cfg = cfg if isinstance(cfg, dict) else {}
            return dict(cfg) if copy_value else cfg

    # ---- события -----------------------------------------------------------
    def _emit(self, event: str, payload) -> None:
        bridge = self.bridge
        if bridge is None:
            return
        try:
            bridge.emit(event, payload)
        except Exception:  # noqa: BLE001
            pass

    def _job_event(self, snapshot: dict) -> None:
        self._emit("job", _redact(snapshot))

    def _changed(self) -> None:
        # Состояние TUN могло измениться действием — кэш снимка устарел.
        self._tun_cache = None
        self._emit("state", self.snapshot())

    def _toast(self, text: str, kind: str = "info") -> None:
        self._emit("toast", {"text": str(text), "kind": str(kind)})

    # ---- чтение ------------------------------------------------------------
    #: Свежесть результата пробы адресата, секунд: старше — не доказательство.
    #: 10 минут, чтобы бейдж не гас через минуту после единственной проверки.
    DEST_FRESH = 600.0

    def _tun_state(self) -> dict:
        """``tun.status()`` с коротким кэшем: чтение state-файла не на каждый тик."""
        cached = self._tun_cache
        now = time.monotonic()
        if cached is not None and now - cached[0] < self.TUN_TTL:
            return cached[1]
        try:
            state = tun.status()
        except Exception:  # noqa: BLE001
            state = {}
        state = state if isinstance(state, dict) else {}
        self._tun_cache = (now, state)
        return state

    def resample_traffic(self) -> dict:
        """Принудительный опрос счётчиков трафика мимо кэша ``MIN_INTERVAL``."""
        return _copy(self._traffic.update(force=True))

    @staticmethod
    def _guarded(value, redact: bool):
        """Копия поля снимка; ``redact`` — прогнать через маску секретов."""
        value = value if value is not None else {}
        if redact:
            cleaned = _redact(value)
            if cleaned is not value:
                return cleaned
        return _clone(value)

    def _vpn_sources(self, cfg: dict) -> tuple[int, tuple[str, ...]]:
        """Домены, реально уходящие в VPN: ``(сколько, какие)``.

        ``blocked.info`` разбирает geosite (~1 МБ), а файл оверрайдов читается
        с диска — поэтому кэш на ``DEST_DOMAINS_TTL``: снимок опрашивается
        каждую секунду, а списки меняются редко. Без установленного списка
        считаем домены аудита (``routes.proxy_domains``) — они тоже через VPN.
        """
        cached = self._domains_cache
        now = time.monotonic()
        if cached is not None and now - cached[0] < self.DEST_DOMAINS_TTL:
            return cached[1], cached[2]
        proxied: tuple[str, ...] = ()
        try:
            proxied = tuple(str(d) for d in routes.proxy_domains() if d)
        except Exception:  # noqa: BLE001 - нет файла маршрутов — пусто
            proxied = ()
        count = 0
        try:
            info = blocked.info(cfg)
            if info.get("enabled", True) and info.get("installed"):
                count = int(info.get("count") or 0)
        except Exception:  # noqa: BLE001 - нет списка — считаем по оверрайдам
            count = 0
        if count <= 0:
            count = len(proxied)
        self._domains_cache = (now, count, proxied)
        return count, proxied

    @staticmethod
    def _probe_items(report: dict) -> dict[str, dict]:
        """Пункты health-отчёта по id: только то, что уже проверено."""
        items: dict[str, dict] = {}
        for item in (report or {}).get("items") or []:
            if isinstance(item, dict) and item.get("id"):
                items[str(item["id"])] = item
        return items

    @staticmethod
    def _route_has_service(entries, service: str) -> bool:
        """Есть ли домены сервиса (или ``geosite:<service>``) в списке правил."""
        wanted = set(routes.SERVICE_DOMAINS.get(service, ()))
        for raw in entries or ():
            entry = str(raw or "").strip().lower()
            if not entry:
                continue
            if entry == f"geosite:{service}":
                return True
            base = entry.split(":", 1)[-1] if ":" in entry else entry
            base = base[2:] if base.startswith("*.") else base
            if base in wanted:
                return True
        return False

    @staticmethod
    def _report_fresh(report: dict) -> bool:
        """Отчёт моложе ``DEST_FRESH`` секунд; часы из будущего — не свежий."""
        try:
            checked = float((report or {}).get("checked") or 0)
        except (TypeError, ValueError):
            return False
        age = time.time() - checked
        return 0.0 <= age <= Api.DEST_FRESH

    @staticmethod
    def _telegram_probe(proxy: dict):
        """Проба Telegram: Bot API тем же путём, что и в ``health.collect``."""
        proxy = proxy or {}
        try:
            port = int(proxy.get("port") or 0)
        except (TypeError, ValueError):
            port = 0
        if not proxy.get("running"):
            port = 0

        def probe() -> dict:
            item = health._check_telegram(port or None, 4.0)
            state = str(item.get("state") or "")
            if state == "ok":
                return {"state": "ok", "detail": "Bot API отвечает"}
            if state == "bad":
                return {"state": "fail",
                        "detail": str(item.get("detail") or "Bot API недоступен")}
            # off — прокси выключен; это факт только что снятой пробы.
            return {"state": "fail" if not port else "unknown",
                    "detail": "нужен VPN" if not port else "не проверено"}

        return probe

    def _media_paths(self, cfg: dict, tun_state: dict,
                     status_state: dict) -> dict:
        """Фактический путь YouTube/Discord и факты, на которых он держится.

        Один расчёт на карточку схемы и на живую пробу: иначе кнопка
        «Проверить» проверяет не тот путь, который нарисован.
        """
        status_state = status_state if isinstance(status_state, dict) else {}
        proxy = getattr(self.app, "proxy", None)
        proxy = proxy if isinstance(proxy, dict) else {}
        proxy_up = bool(proxy.get("running"))
        tun_up = bool((tun_state or {}).get("running"))
        zapret_up = bool((status_state.get("zapret") or {}).get("running"))
        youtube_via_vpn = bool(cfg.get("youtube_via_vpn"))
        domains, proxied = self._vpn_sources(cfg)

        if youtube_via_vpn:
            youtube_path, youtube_rule = "vpn", "youtube_via_vpn"
        elif zapret_up:
            youtube_path, youtube_rule = "zapret", "zapret"
        else:
            youtube_path, youtube_rule = "direct", "direct"

        manual = cfg.get("xray_routes") or ()
        discord_proxy_flag = bool(proxy.get("discord_proxy"))
        discord_listed = self._route_has_service(manual, "discord") or \
            self._route_has_service(proxied, "discord")
        discord_rule = ""
        # Явный выбор пользователя сильнее аудита: при discord_via=zapret
        # домены не попадают в прокси-правила, даже если старые оверрайды
        # эскалации ещё лежат в route_overrides.json.
        if config.normalise_discord_via(cfg.get("discord_via")) == "zapret" \
                and zapret_up:
            discord_path, discord_rule = "zapret", "discord_via"
        elif discord_proxy_flag or discord_listed or bool(cfg.get("droute_enabled")):
            discord_path = "vpn"
            if discord_proxy_flag:
                discord_rule = "discord_proxy"
            elif discord_listed:
                discord_rule = "discord-домены в прокси"
            else:
                discord_rule = "droute_enabled"
        elif zapret_up:
            discord_path, discord_rule = "zapret", "zapret"
        else:
            discord_path, discord_rule = "direct", "direct"

        return {
            "proxy_up": proxy_up, "tun_up": tun_up, "zapret_up": zapret_up,
            "youtube_via_vpn": youtube_via_vpn, "domains": domains,
            "proxied": proxied, "discord_proxy_flag": discord_proxy_flag,
            "youtube": (youtube_path, youtube_rule),
            "discord": (discord_path, discord_rule),
        }

    def _dest_probe(self, item: str, path: str | None = None,
                    cfg: dict | None = None, proxy: dict | None = None):
        """Ключ кэша и проба адресата по его фактическому маршруту.

        ``path`` — та же линия, что на схеме (``_media_paths``): ``zapret``
        идёт прямым HTTP (обход DPI работает на уровне системы, прокси тут
        ни при чём), ``vpn`` — через локальный прокси. Иначе карточка
        показывала бы один путь, а проба проверяла другой.
        """
        if cfg is None:
            cfg = self._cfg_locked(copy_value=True)
        if proxy is None:
            proxy = getattr(self.app, "proxy", None)
        proxy = proxy if isinstance(proxy, dict) else {}
        if item == "telegram":
            # Ключ стабилен: результат пробы не должен теряться из-за того,
            # что сменился порт прокси. Чтение в ``_destinations`` — тот же ключ.
            return "probe:telegram", self._telegram_probe(proxy)
        url = self.PROBE_URLS.get(item)
        if not url:
            return None, None
        if path is None:
            paths = self._media_paths(cfg, self._tun_state(),
                                      getattr(self.app, "status", None))
            path = paths.get(item, ("direct", ""))[0]
        port = None
        proxied = path == "vpn"
        if proxied and proxy.get("running"):
            try:
                port = int(proxy.get("port") or cfg.get("xray_port") or 0) or None
            except (TypeError, ValueError):
                port = None
        timeout = self.PROBE_TIMEOUT
        where = "через VPN · " if proxied else "напрямую · "
        # Ключ не зависит от пути: проба, снятая при ``zapret``, остаётся
        # видна, когда схема уже показывает ``vpn``. Фактический путь проба
        # записывает в ``probe_path``, и карточка честно отметит расхождение.
        key = f"probe:{item}"

        def probe() -> dict:
            stamp = round(time.time())
            if proxied and port is None:
                return {"state": "fail", "detail": "нужен VPN",
                        "probe_path": path, "probe_at": stamp}
            result = health._http_retry(url, port if proxied else None, timeout)
            base = {"probe_path": path, "probe_at": stamp}
            if result.get("ok"):
                # ok только по реальному HTTP-ответу младше 500.
                return {"state": "ok",
                        "detail": where + f"страница отвечает, {result['status']}",
                        **base}
            if result.get("error"):
                return {"state": "fail",
                        "detail": where + f"нет ответа за {timeout:g} с",
                        **base}
            return {"state": "fail",
                    "detail": where + f"ответ {result.get('status')}",
                    **base}

        return key, probe

    def probe_destinations(self, ids=None, force=False) -> dict:
        """Живая проба YouTube, Discord и Telegram для кнопки «Проверить».

        Сеть уходит в фоновый поток ``LiveChecks``: ``snapshot`` сюда не
        обращается. По каждому id отдаём ``state``/``detail`` либо
        ``running: true`` — панель опрашивает повторно, пока проверка идёт.
        ``ok`` ставится только по реальному ответу, таймаут — ``fail``.
        """
        if isinstance(ids, str):
            wanted = [ids]
        elif isinstance(ids, (list, tuple)):
            wanted = [str(item) for item in ids]
        else:
            wanted = list(self.PROBE_URLS) + ["telegram"]
        out: dict[str, dict] = {}
        for item in wanted:
            if item not in self.PROBE_URLS and item != "telegram":
                continue
            key, probe = self._dest_probe(item)
            if self.live is None or key is None:
                out[item] = {"state": "", "detail": "проба недоступна",
                             "running": False, "age": None}
                continue
            try:
                out[item] = self.live.result(key, probe, force=bool(force))
            except Exception:  # noqa: BLE001 - кнопка не должна ронять панель
                out[item] = {"state": "", "detail": "проба не запустилась",
                             "running": False, "age": None}
        return out

    def _destinations(self, cfg: dict, report: dict, tun_state: dict,
                      status_state: dict) -> list[dict]:
        """Второй уровень схемы: куда реально ведёт каждый путь.

        ``path`` считается из фактов — флагов конфига и живого статуса
        процессов, — а не зашит: сняли ``youtube_via_vpn`` или остановили
        прокси, и линия на схеме честно переезжает.

        Статусы берутся только из свежих данных, и живая проба сильнее
        отчёта: результат «Проверить» моложе ``LiveChecks.FRESH`` перекрывает
        ``health.json``, а сам отчёт учитывается, только если моложе
        ``DEST_FRESH``. Старый ``health.json`` (например, ``vpn: off`` с
        прошлого запуска) статусом не считается — иначе карточка показывала бы
        провал при живом прокси. Нет ни того, ни другого — ``unknown``, а не
        ``fail``.
        """
        fresh = self._report_fresh(report)
        items = self._probe_items(report) if fresh else {}
        status_state = status_state if isinstance(status_state, dict) else {}
        proxy = getattr(self.app, "proxy", None)
        proxy = proxy if isinstance(proxy, dict) else {}
        media = self._media_paths(cfg, tun_state, status_state)
        proxy_up = media["proxy_up"]
        tun_up = media["tun_up"]
        zapret_up = media["zapret_up"]
        youtube_via_vpn = media["youtube_via_vpn"]
        domains = media["domains"]
        discord_proxy_flag = media["discord_proxy_flag"]
        youtube_path, youtube_rule = media["youtube"]
        discord_path, discord_rule = media["discord"]
        tgws_info = status_state.get("tgwsproxy") or {}
        tgws_up = bool(tgws_info.get("running") or tgws_info.get("listening"))

        def live_status(item_id: str,
                        path: str) -> tuple[str, str, float | None, str] | None:
            """Свежий результат кнопки «Проверить»: он перекрывает кэш.

            Третьим элементом — возраст пробы в секундах: карточка пишет по
            нему «проверено N мин назад», не заводя свой таймер. Четвёртым —
            путь, по которому проба шла: ключ больше не кодирует путь, и без
            него нельзя отличить «проверено здесь» от «проверено не здесь».
            """
            if self.live is None:
                return None
            try:
                key, _probe = self._dest_probe(item_id, path, cfg=cfg,
                                               proxy=proxy)
                live = (self.live.peek(key, max_age=self.DEST_FRESH)
                        if key else None)
            except Exception:  # noqa: BLE001 - проба не должна ронять схему
                return None
            if not isinstance(live, dict):
                return None
            state = str(live.get("state") or "")
            if state not in ("ok", "fail", "bad"):
                return None
            try:
                age = max(0.0, float(live.get("age")))
            except (TypeError, ValueError):
                age = None
            detail = str(live.get("detail") or "")
            probe_path = str(live.get("probe_path") or "")
            if state == "ok":
                return "ok", detail or "работает", age, probe_path
            return "fail", detail or "не работает", age, probe_path

        def stream_status(item_id: str,
                          path: str) -> tuple[str, str, str, float | None, str]:
            live = live_status(item_id, path)
            if live is not None:
                state, detail, age, probe_path = live
                if probe_path and probe_path != path:
                    detail = f"{detail} · проверено по пути {probe_path}"
                return state, detail, "live", age, probe_path
            # Только свежий отчёт: bad из устаревшего — не приговор.
            state = str((items.get(item_id) or {}).get("state") or "")
            if state == "ok":
                return "ok", "открывается", "health", None, ""
            if state == "bad":
                return "fail", "не открывается", "health", None, ""
            return "unknown", "не проверено", "health", None, ""

        youtube_status, youtube_detail, youtube_from, youtube_age, \
            youtube_probe_path = stream_status("youtube", youtube_path)
        if youtube_status == "ok" and youtube_from == "health":
            # health качает поток, а не только страницу — «видео» точнее.
            youtube_detail = "видео открывается"

        discord_status, discord_detail, _, discord_age, discord_probe_path = \
            stream_status("discord", discord_path)

        def probe_fields(age: float | None) -> dict:
            """Время живой пробы для карточки: unix-момент и возраст в секундах."""
            if age is None:
                return {"probe_at": None, "probe_age": None}
            return {"probe_at": round(time.time() - age),
                    "probe_age": round(age, 1)}

        if proxy_up or tun_up:
            blocked_path, blocked_status = "vpn", "ok"
            blocked_detail = f"{domains} доменов через VPN"
        else:
            # Прокси выключен: список ведёт напрямую, часть сайтов не откроется.
            blocked_path, blocked_status = "direct", "fail"
            blocked_detail = "идёт напрямую — часть сайтов может не открыться"

        mode = config.normalise_telegram_mode(cfg.get("telegram_mode"))
        telegram_probe_age: float | None = None
        telegram_probe_path = ""
        if mode == "tgws":
            telegram_path = "tgws"
            try:
                tgws_port = int(tgws_info.get("port")
                                or cfg.get("tgws_port") or 1443)
            except (TypeError, ValueError):
                tgws_port = 1443
            service_detail = f"через tg-ws-proxy · порт {tgws_port} слушает"
            if not tgws_up:
                telegram_status = "fail"
                telegram_detail = "не отвечает: служба не запущена"
            else:
                telegram_status = "ok"
                telegram_detail = service_detail
            # Свежая проба Bot API сильнее факта службы: она говорит, отвечает
            # ли Telegram по существу. Факт службы не подменяем — обе части
            # остаются в detail, иначе пропадёт «порт слушает».
            live = live_status("telegram", telegram_path)
            if live is not None:
                live_state, live_detail, telegram_probe_age, \
                    telegram_probe_path = live
                telegram_detail = f"{live_detail} · {telegram_detail}"
                if tgws_up:
                    telegram_status = "ok" if live_state == "ok" else live_state
        else:
            telegram_path = "vpn" if proxy_up else "direct"
            where = "через VPN" if telegram_path == "vpn" else "напрямую"
            telegram_status, telegram_detail = "unknown", f"{where} · не проверено"
            live = None
            if self.live is not None:
                live = self.live.get("probe:telegram",
                                     self._telegram_probe(proxy))
            if live is not None:
                telegram_status = str(live.get("state") or "unknown")
                telegram_detail = (f"{where} · {live.get('detail')}"
                                   if live.get("detail")
                                   else f"{where} · не проверено")
                # Путь и возраст пробы — для карточки, как у youtube/discord:
                # ``get`` отдаёт только результат, время берём из кэша проб.
                telegram_probe_path = telegram_path
                stamp = self.live.peek("probe:telegram",
                                       max_age=self.DEST_FRESH)
                if stamp is not None:
                    try:
                        telegram_probe_age = max(0.0,
                                                 float(stamp.get("age")))
                    except (TypeError, ValueError):
                        telegram_probe_age = None
            elif fresh:
                state = str((items.get("telegram") or {}).get("state") or "")
                if state == "ok":
                    telegram_status = "ok"
                    telegram_detail = f"{where} · отвечает"
                elif state in ("bad", "off"):
                    telegram_status = "fail"
                    telegram_detail = f"{where} · " + (
                        "нужен VPN" if state == "off" else "не отвечает")

        telegram_node = {
            "id": "telegram", "title": "Telegram", "path": telegram_path,
            "status": telegram_status, "detail": telegram_detail,
            "rule": ("tgws" if telegram_path == "tgws"
                     else "proxy" if telegram_path == "vpn" else "direct"),
            "flags": {"telegram_mode": mode, "tgws_running": tgws_up,
                      "proxy_running": proxy_up},
        }
        if mode in ("tgws", "xray"):
            # Кнопка «Проверить» и возраст пробы — как у youtube/discord:
            # даже без пробы карточка даёт кнопку и не прячет статус службы
            # (в xray-ветке — прежний факт «через VPN»/«напрямую»).
            telegram_node["probe"] = True
            telegram_node["probe_path"] = telegram_probe_path or None
            telegram_node.update(probe_fields(telegram_probe_age))

        return [
            {"id": "youtube", "title": "YouTube", "path": youtube_path,
             "status": youtube_status, "detail": youtube_detail,
             "rule": youtube_rule, "probe": True,
             "probe_path": youtube_probe_path or None,
             **probe_fields(youtube_age),
             "flags": {"youtube_via_vpn": youtube_via_vpn,
                       "zapret_running": zapret_up,
                       "proxy_running": proxy_up}},
            {"id": "discord", "title": "Discord", "path": discord_path,
             "status": discord_status, "detail": discord_detail,
             "rule": discord_rule, "probe": True,
             "probe_path": discord_probe_path or None,
             **probe_fields(discord_age),
             "flags": {"droute_enabled": bool(cfg.get("droute_enabled")),
                       "discord_proxy": discord_proxy_flag,
                       "zapret_running": zapret_up,
                       "proxy_running": proxy_up}},
            {"id": "blocked", "title": "Заблокированные сайты",
             "path": blocked_path, "status": blocked_status,
             "detail": blocked_detail,
             "rule": "proxy" if blocked_path == "vpn" else "direct",
             "flags": {"proxy_running": proxy_up, "tun_running": tun_up}},
            telegram_node,
            {"id": "other", "title": "Остальные сайты", "path": "direct",
             "status": "ok", "detail": "напрямую", "rule": "direct",
             "flags": {}},
        ]


    def snapshot(self) -> dict:
        """Снимок состояния для дашборда: без сети; диск — только через кэш."""
        app = self.app
        cfg = self._cfg_locked(copy_value=True)
        # Секреты живут только в путях конфига и серверов (status/proxy) и в
        # текстах отчётов (updates/sweep). Остальные поля снимка заведомо
        # безопасны: гонять по ним re.sub в 500 тиков — это секунды впустую.
        report = _clone(getattr(app, "health_report", None) or {})
        report = report if isinstance(report, dict) else {}
        level = str(getattr(app, "_level", "") or "") or _level_of(report)
        try:
            admin = bool(status.is_admin())
        except Exception:  # noqa: BLE001
            admin = False
        tun_state = self._tun_state()
        status_state = getattr(app, "status", None)
        status_state = status_state if isinstance(status_state, dict) else {}
        status_payload = self._guarded(status_state, True)
        if not isinstance(status_payload, dict):
            status_payload = {}
        # Четвёртая ветка схемы: tg-ws-proxy. ``mode`` — куда сейчас ведёт
        # Telegram; ``enabled`` — включён ли режим, ``running`` — живой процесс.
        tgws_info = status_state.get("tgwsproxy") or {}
        mode = config.normalise_telegram_mode(cfg.get("telegram_mode"))
        status_payload["tgws"] = {
            "enabled": mode == "tgws",
            "running": bool(tgws_info.get("running")
                            or tgws_info.get("listening")),
            "mode": mode,
            "port": tgws_info.get("port"),
        }
        payload = {
            "status": status_payload,
            "proxy": self._guarded(getattr(app, "proxy", None), True),
            "tun": _clone(tun_state),
            # Счётчики трафика: не чаще раза в ``traffic.MIN_INTERVAL``,
            # остальные вызовы отдают последний снимок.
            "traffic": _copy(self._traffic.update()),
            "health": report,
            # Второй уровень схемы «куда ведут пути»: только уже снятый отчёт.
            "destinations": self._destinations(cfg, report, tun_state,
                                               status_state),
            "level": level,
            "verdict": str(report.get("verdict") or ""),
            "busy": _clone(getattr(app, "busy", None) or {}),
            "admin": admin,
            "updates": self._guarded(getattr(app, "updates_report", None), True),
            "sweep": self._guarded(getattr(app, "sweep", None), True),
            # Только кэш релиза: снимок опрашивается каждую секунду, сеть здесь
            # недопустима. Полную проверку делает wizard_status/zapret_recheck.
            "zapret_state": self._zapret_state(cfg, blocking=False),
            "updated_at": float(getattr(app, "updated_at", 0.0) or 0.0),
            "servers_loading": bool(getattr(app, "_servers_loading", False)),
            "ui_engine": config.normalise_ui_engine(cfg.get("ui_engine")),
        }
        return payload

    def get_config(self) -> dict:
        """Конфиг без секретов: подписка → флаг, ссылки → счётчик."""
        cfg = self._cfg_locked(copy_value=True)
        if "xray_subscription" in cfg:
            raw = cfg.pop("xray_subscription")
            cfg["has_subscription"] = bool(str(raw or "").strip())
        if "xray_links" in cfg:
            raw = cfg.pop("xray_links")
            cfg["links_count"] = _links_count(raw)
        else:
            cfg["links_count"] = 0
        cfg["zapret_state"] = self._zapret_state(cfg)
        return _redact(cfg)

    @staticmethod
    def _zapret_state(cfg: dict, blocking: bool = True) -> dict:
        """Состояние zapret для UI; ошибка чтения не должна ронять снимок."""
        try:
            return _clone(components.zapret_state(cfg, blocking=blocking))
        except Exception:  # noqa: BLE001
            return {"installed": False, "core": "", "tag": None, "latest": None,
                    "update_available": None, "checked_at": 0.0, "stale": False}

    def get_scenarios(self) -> dict:
        """Каталог сценариев и состояние выбранного."""
        cfg = getattr(self.app, "cfg", None)
        cfg = cfg if isinstance(cfg, dict) else {}
        return _redact({
            "scenarios": _copy(presets.SCENARIOS),
            "presets": _copy(presets.PRESETS),
            "state": presets.scenario_state(cfg),
            "preset": presets.active(cfg),
        })

    def get_profiles(self) -> dict:
        """Каталог профилей с включённостью, описанием, маршрутами и статусом."""
        cfg = getattr(self.app, "cfg", None)
        return _redact(_profiles_payload(cfg))

    def get_diagnostics(self) -> list:
        """Список найденных проблем с готовыми действиями исправления."""
        app = self.app
        cfg = getattr(app, "cfg", None)
        cfg = cfg if isinstance(cfg, dict) else {}
        report = getattr(app, "health_report", None) or {}
        try:
            admin = bool(status.is_admin())
        except Exception:  # noqa: BLE001
            admin = False
        try:
            items = diagnostics.diagnose(
                cfg,
                status_state=getattr(app, "status", None) or None,
                proxy=getattr(app, "proxy", None) or None,
                state={"health": report},
                admin=admin,
            )
        except Exception:  # noqa: BLE001
            items = []
        return _redact(items)

    def get_wizard(self) -> dict:
        """Состояние мастера первого запуска."""
        return self.wizard_status()

    def wizard_status(self) -> dict:
        state = getattr(self.app, "state", None)
        handle = wizard.Wizard.load(state)
        data = handle.data
        slice_ = {"wizard": data}
        done = wizard.is_done(slice_)
        cfg = getattr(self.app, "cfg", None)
        cfg = cfg if isinstance(cfg, dict) else {}
        try:
            needs = wizard.needs_run(slice_, cfg)
        except Exception:  # noqa: BLE001
            needs = True
        try:
            installed_now = components.installed(cfg)
        except Exception:  # noqa: BLE001
            installed_now = {}
        return {
            "step": handle.current_step(),
            "raw": str(data.get("step") or ""),
            "done": bool(done),
            "needs_run": bool(needs),
            "steps": list(wizard.STEPS),
            "skippable": list(wizard.SKIPPABLE),
            "skipped": list(data.get("skipped") or []),
            "results": _copy(data.get("results") or {}),
            "done_at": float(data.get("done_at") or 0.0),
            # Для шага «Компоненты»: установлено ли и какое ядро.
            "components": {
                "zapret": bool(installed_now.get("zapret")),
                "core": str(installed_now.get("zapret_core") or ""),
                "tgws": bool(installed_now.get("tgws")),
            },
            # Полное состояние с проверкой последнего релиза (с кэшем).
            "zapret_state": self._zapret_state(cfg),
        }

    def get_activity(self, limit: int = 50) -> list:
        """Последние записи журнала (новые сверху)."""
        try:
            count = max(0, int(limit))
        except (TypeError, ValueError):
            count = 50
        try:
            return _redact(activity.recent(count))
        except Exception:  # noqa: BLE001
            return []

    def get_servers(self) -> list:
        """Список серверов без ссылок: только имя, хост, порт, задержка."""
        result = []
        for row in getattr(self.app, "servers", None) or []:
            if not isinstance(row, dict):
                continue
            result.append({
                "name": str(row.get("name") or ""),
                "host": str(row.get("host") or ""),
                "port": row.get("port"),
                "latency": row.get("latency", -1),
            })
        return _redact(result)

    def get_jobs(self) -> list:
        """Копии задач ``JobRunner`` (новые сверху), результат замаскирован."""
        try:
            return _redact(self.jobs.list())
        except Exception:  # noqa: BLE001
            return []

    # ---- действия ----------------------------------------------------------
    def action(self, name: str, args: dict | None = None) -> dict:
        """Выполнить действие по белому списку. Никогда не бросает."""
        try:
            handler = self._handlers.get(str(name))
            if handler is None:
                return {"accepted": False, "job": None,
                        "error": f"неизвестное действие: {name}"}
            result = handler(_sanitize_args(args))
            return self._normalise(result)
        except Exception as exc:  # noqa: BLE001
            return {"accepted": False, "job": None,
                    "error": f"{type(exc).__name__}: {exc}"}

    @staticmethod
    def _normalise(value) -> dict:
        if isinstance(value, dict) and any(
                key in value for key in ("accepted", "job", "error", "ok")):
            out = {
                "accepted": bool(value.get("accepted", value.get("ok", True))),
                "job": value.get("job"),
                "error": value.get("error"),
            }
            for key in ("reason", "result", "steps", "warnings", "preview",
                        "value", "restarted"):
                if key in value:
                    out[key] = value[key]
            return out
        if value is False:
            return {"accepted": False, "job": None, "error": "занято"}
        return {"accepted": True, "job": None, "error": None}

    def _invoke(self, name: str, *args) -> tuple[bool, str]:
        """Вызвать метод ``app``; ``(ok, error)`` без выброса наружу."""
        if self._shutting_down:
            return False, "приложение закрывается"
        method = getattr(self.app, name, None)
        if not callable(method):
            return False, f"у приложения нет метода {name}"
        try:
            value = method(*args)
        except Exception as exc:  # noqa: BLE001
            return False, f"{type(exc).__name__}: {exc}"
        if isinstance(value, dict) and "ok" in value:
            return bool(value.get("ok")), str(value.get("error") or "")
        if value is False:
            return False, "занято"
        return True, ""

    def _submit(self, kind: str, fn, title: str) -> dict:
        if self._shutting_down:
            return {"accepted": False, "job": None,
                    "error": "приложение закрывается"}
        try:
            return self.jobs.submit(kind, fn, title=title)
        except Exception as exc:  # noqa: BLE001
            return {"accepted": False, "job": None,
                    "error": f"{type(exc).__name__}: {exc}"}

    def _wait(self, predicate, progress=None, timeout: float = 900.0,
              text: str = "") -> bool:
        """Дождаться условия, изредка обновляя сообщение задачи."""
        if self._shutting_down:
            return False
        deadline = time.monotonic() + max(0.0, float(timeout))
        while time.monotonic() < deadline:
            try:
                if predicate():
                    return True
            except Exception:  # noqa: BLE001
                return False
            if progress is not None:
                progress(text=text or None)
            time.sleep(0.2)
        return False

    # ---- конфиг и план -----------------------------------------------------
    def _save_cfg(self, cfg: dict) -> bool:
        """Сохранить конфиг существующим способом (app.save_config или config)."""
        save = getattr(self.app, "save_config", None)
        if callable(save):
            try:
                return bool(save(cfg))
            except Exception:  # noqa: BLE001
                return False
        try:
            return bool(config.save_config(cfg))
        except Exception:  # noqa: BLE001
            return False

    def _store_cfg(self, cfg: dict) -> bool:
        """Заменить ``app.cfg`` целиком и записать файл."""
        target = getattr(self.app, "cfg", None)
        merged = dict(target) if isinstance(target, dict) else {}
        merged.update(dict(cfg))
        # Новый словарь вместо правки старого: читатели со ссылкой не увидят
        # наполовину обновлённый конфиг.
        lock = getattr(self.app, "_cfg_lock", None)
        if lock is None:
            self.app.cfg = merged
        else:
            with lock:
                self.app.cfg = merged
        # Конфиг изменился: собранный статус (маршрут, Telegram, порты) устарел.
        status.invalidate()
        return self._save_cfg(merged)

    def _prepare_plan(self, plan: dict) -> dict:
        """Синхронная часть плана: конфиг и файлы zapret."""
        merged = plan.get("cfg")
        if not isinstance(merged, dict) or merged is getattr(self.app, "cfg", None):
            return {"ok": False, "error": "план не применён", "steps": []}
        steps: list[dict] = []
        if not self._store_cfg(merged):
            return {"ok": False, "error": "конфиг не сохранён", "steps": steps}
        files = plan.get("files") or {}
        zapret_dir = str((getattr(self.app, "cfg", None) or {}).get("zapret_dir")
                         or "").strip()
        if zapret_dir and files:
            if files.get("youtube_ws"):
                ok = bool(config.set_youtube_ws(zapret_dir, files["youtube_ws"]))
                steps.append({"step": "files.youtube_ws", "ok": ok})
            if files.get("game_filter"):
                ok = bool(config.set_game_filter(
                    zapret_dir, files["game_filter"],
                    merged.get("game_filter_tcp"),
                    merged.get("game_filter_udp")))
                steps.append({"step": "files.game_filter", "ok": ok})
        failed = [step for step in steps if not step.get("ok")]
        return {"ok": not failed,
                "error": "" if not failed else "файлы zapret не записаны",
                "steps": steps}

    def _restart_steps(self, plan: dict, progress) -> dict:
        """Перезапуски плана — тело задачи; каждый шаг виден в ``job``."""
        merged = plan.get("cfg") or {}
        restart = tuple(plan.get("restart") or ())
        total = max(1, len(restart))
        steps: list[dict] = []
        for index, item in enumerate(restart):
            if self._shutting_down:
                return {"ok": False, "error": "приложение закрывается",
                        "steps": steps}
            percent = 10 + int(85 * index / total)
            if item == "tun":
                ok, error = self._invoke(
                    "set_tun_enabled", bool(merged.get("tun_enabled")))
                label = "полный туннель"
            elif item == "zapret":
                if merged.get("tun_enabled"):
                    # TUN сам гасит zapret: перезапуск вернул бы конфликт.
                    steps.append({"step": "zapret", "ok": True,
                                  "message": "пропущен: включён TUN"})
                    continue
                ok, error = self._invoke("restart_zapret")
                label = "zapret"
            elif item == "xray":
                ok, error = self._invoke("restart_proxy")
                label = "Xray"
            else:
                continue
            step = {"step": item, "ok": bool(ok)}
            if not ok and error:
                step["error"] = error
            steps.append(step)
            progress(text=f"перезапуск: {label}", percent=percent,
                     step="restart")
        failed = [step for step in steps if not step.get("ok")]
        return {"ok": not failed,
                "error": "" if not failed else "часть шагов не удалась",
                "steps": steps}

    def _start_plan(self, plan: dict, kind: str, title: str) -> dict:
        """Сохранить конфиг/файлы и запустить перезапуски фоновой задачей."""
        prepared = self._prepare_plan(plan)
        if not prepared.get("ok"):
            return {"accepted": False, "job": None,
                    "error": prepared.get("error"),
                    "steps": prepared.get("steps"), "warnings": []}
        warnings = list(plan.get("warnings") or [])
        if not tuple(plan.get("restart") or ()):
            return {"accepted": True, "job": None, "error": None,
                    "steps": prepared.get("steps"), "warnings": warnings}
        submitted = self._submit(
            kind, lambda progress: self._restart_steps(plan, progress), title)
        submitted["steps"] = prepared.get("steps")
        submitted["warnings"] = warnings
        return submitted

    # ---- действия: прокси и маршруты --------------------------------------
    def _a_proxy_connect(self, args: dict) -> bool:
        self.app.set_proxy(True)
        self._changed()
        self._toast("подключаю VPN…")
        return True

    def _a_proxy_disconnect(self, args: dict) -> bool:
        self.app.set_proxy(False)
        self._changed()
        self._toast("отключаю VPN…")
        return True

    def _a_proxy_restart(self, args: dict) -> bool:
        ok, error = self._invoke("restart_proxy")
        self._changed()
        if not ok:
            return {"accepted": False, "error": error}
        self._toast("перезапускаю Xray…")
        return True

    def _a_select_server(self, args: dict) -> dict:
        name = str(args.get("name") or args.get("server") or "").strip()
        if not name:
            return {"accepted": False, "error": "не указан сервер"}
        self.app.select_server(name)
        self._changed()
        return True

    def _a_pick_best_server(self, args: dict) -> dict:
        ok, error = self._invoke("pick_best_server")
        self._changed()
        if not ok:
            return {"accepted": False, "error": error}
        return True

    def _a_zapret_start(self, args: dict) -> dict:
        ok, error = self._invoke("start_zapret")
        self._changed()
        return True if ok else {"accepted": False, "error": error}

    def _a_zapret_stop(self, args: dict) -> dict:
        ok, error = self._invoke("stop_zapret")
        self._changed()
        return True if ok else {"accepted": False, "error": error}

    def _a_zapret_restart(self, args: dict) -> dict:
        ok, error = self._invoke("restart_zapret")
        self._changed()
        return True if ok else {"accepted": False, "error": error}

    def _a_zapret_set(self, args: dict) -> dict:
        enabled = bool(args.get("enabled", args.get("value", True)))
        ok, error = self._invoke("set_zapret", enabled)
        self._changed()
        if not ok:
            return {"accepted": False, "error": error}
        self._toast("zapret включён" if enabled else "zapret выключен")
        return True

    def _a_set_strategy(self, args: dict) -> dict:
        name = str(args.get("name") or args.get("strategy") or "").strip()
        if not name:
            return {"accepted": False, "error": "не указана стратегия"}
        try:
            # Проверка до записи конфига: путь вне папки zapret — отказ,
            # а не попытка запустить чужой .bat.
            actions.resolve_bat(getattr(self.app, "cfg", None) or {}, name)
            self.app.set_strategy(name)
        except (ValueError, FileNotFoundError) as exc:
            return {"accepted": False,
                    "error": str(exc) or "стратегия не принята"}
        self._changed()
        return True

    def _a_tun_set(self, args: dict) -> dict:
        enabled = bool(args.get("enabled", args.get("value", False)))
        ok, error = self._invoke("set_tun_enabled", enabled)
        self._changed()
        if not ok:
            return {"accepted": False, "error": error}
        self._toast("полный туннель включён" if enabled
                    else "полный туннель выключен")
        return True

    def _a_droute_set(self, args: dict) -> dict:
        enabled = bool(args.get("enabled", args.get("value", False)))
        ok, error = self._invoke("set_droute_enabled", enabled)
        self._changed()
        return True if ok else {"accepted": False, "error": error}

    def _a_telegram_mode(self, args: dict) -> dict:
        mode = str(args.get("mode") or "").strip()
        if not mode:
            return {"accepted": False, "error": "не указан режим Telegram"}
        ok, error = self._invoke("set_telegram_mode", mode)
        self._changed()
        return True if ok else {"accepted": False, "error": error}

    def _a_set_youtube_via_vpn(self, args: dict) -> dict:
        value = bool(args.get("value", args.get("enabled", False)))
        ok, error = self._invoke("set_youtube_via_vpn", value)
        self._changed()
        return True if ok else {"accepted": False, "error": error}

    def _a_set_youtube_ws(self, args: dict) -> dict:
        """Режим YouTube WS (4 варианта) в файле zapret и в конфиге."""
        mode = config.normalise_youtube_ws_mode(args.get("mode"))
        cfg = dict(self._cfg_of())
        zapret = str(cfg.get("zapret_dir") or "").strip()
        # Перезапуск нужен, только если разошлось хоть одно из двух мест:
        # конфиг и utils\youtube_ws.enabled (без файла действует умолчание).
        file_mode = config.youtube_ws_status(zapret)["mode"] if zapret else mode
        if cfg.get("youtube_ws_mode") == mode and file_mode == mode:
            return True
        cfg["youtube_ws_mode"] = mode
        plan = {
            "cfg": cfg,
            "files": {"youtube_ws": mode} if zapret else {},
            "restart": ("zapret",) if zapret else (),
            "warnings": [],
        }
        outcome = self._start_plan(plan, "youtube_ws", "YouTube WS")
        self._changed()
        return outcome

    def _a_set_game_filter(self, args: dict) -> dict:
        """Игровой фильтр: режим и диапазоны портов TCP/UDP."""
        mode = config.normalise_game_filter_mode(args.get("mode"))
        raw_tcp = str(args.get("tcp") or "").strip()
        raw_udp = str(args.get("udp") or "").strip()
        tcp = config.normalise_game_filter(raw_tcp)
        udp = config.normalise_game_filter(raw_udp)
        if raw_tcp and not tcp:
            return {"accepted": False, "error": "TCP: только цифры, запятые и дефисы"}
        if raw_udp and not udp:
            return {"accepted": False, "error": "UDP: только цифры, запятые и дефисы"}
        cfg = dict(self._cfg_of())
        cfg["game_filter_mode"] = mode
        # Пустая строка — осознанный сброс к 1024-65535 (так её понимает
        # config.set_game_filter), поэтому присваиваем всегда, а не только
        # непустое значение: иначе сброс из UI молча не доходил бы.
        cfg["game_filter_tcp"] = tcp
        cfg["game_filter_udp"] = udp
        zapret = str(cfg.get("zapret_dir") or "").strip()
        plan = {
            "cfg": cfg,
            "files": {"game_filter": mode} if zapret else {},
            "restart": ("zapret",) if zapret else (),
            "warnings": [],
        }
        outcome = self._start_plan(plan, "game_filter", "Игровой фильтр")
        self._changed()
        return outcome

    def _a_set_system_proxy(self, args: dict) -> dict:
        value = bool(args.get("value", args.get("enabled", False)))
        cfg = dict(getattr(self.app, "cfg", None) or {})
        cfg["xray_system_proxy"] = value
        if not self._store_cfg(cfg):
            return {"accepted": False, "error": "конфиг не сохранён"}
        proxy = getattr(self.app, "proxy", None) or {}
        if proxy.get("running"):
            try:
                port = int(proxy.get("port") or cfg.get("xray_port")
                           or xray.DEFAULT_PORT)
            except (TypeError, ValueError):
                port = xray.DEFAULT_PORT
            result = xray.set_system_proxy(value, port)
            if isinstance(result, dict) and result.get("ok") is False:
                return {"accepted": False,
                        "error": str(result.get("error") or "системный прокси")}
        self._changed()
        return True

    def _a_set_discord_via(self, args: dict) -> dict:
        """Маршрут Discord: обход DPI (zapret) или VPN (Xray)."""
        value = config.normalise_discord_via(args.get("value"))
        cfg = self._cfg_locked(copy_value=True)
        changed = config.normalise_discord_via(cfg.get("discord_via")) != value
        if changed:
            cfg["discord_via"] = value
            if not self._store_cfg(cfg):
                return {"ok": False, "value": value, "restarted": False,
                        "accepted": False, "error": "конфиг не сохранён"}
        # Перезапуск Xray нужен только при смене значения и живом прокси:
        # в простое новое значение применится при следующем подключении.
        proxy = getattr(self.app, "proxy", None) or {}
        restarted = False
        if changed and proxy.get("running"):
            ok, error = self._invoke("restart_proxy")
            restarted = bool(ok)
            if not ok:
                self._changed()
                return {"ok": False, "value": value, "restarted": False,
                        "accepted": False, "error": error}
        self._changed()
        return {"ok": True, "value": value, "restarted": restarted}

    # ---- действия: сценарии и профили -------------------------------------
    def _cfg_of(self) -> dict:
        """Живой конфиг приложения (пустой dict не подменяем новым)."""
        return self._cfg_locked()

    def _a_scenario_apply(self, args: dict) -> dict:
        scenario_id = str(args.get("id") or args.get("scenario") or "").strip()
        plan = presets.apply_scenario(self._cfg_of(), scenario_id)
        if plan["cfg"] is getattr(self.app, "cfg", None):
            return {"accepted": False,
                    "error": f"неизвестный сценарий: {scenario_id}"}
        outcome = self._start_plan(plan, f"scenario:{scenario_id}",
                                   f"Сценарий: {scenario_id}")
        self._changed()
        if not outcome.get("accepted"):
            self._toast("сценарий не применён", kind="warn")
        else:
            self._toast("сценарий применён")
        return {"accepted": bool(outcome.get("accepted")),
                "job": outcome.get("job"),
                "error": outcome.get("error"),
                "steps": outcome.get("steps"),
                "warnings": outcome.get("warnings")}

    def _a_scenario_preview(self, args: dict) -> dict:
        scenario_id = str(args.get("id") or args.get("scenario") or "").strip()
        plan = presets.apply_scenario(self._cfg_of(), scenario_id)
        if plan["cfg"] is getattr(self.app, "cfg", None):
            return {"accepted": False,
                    "error": f"неизвестный сценарий: {scenario_id}"}
        return {"accepted": True, "job": None, "error": None, "preview": {
            "changed": list(plan["changed"]),
            "files": dict(plan["files"]),
            "restart": list(plan["restart"]),
            "warnings": list(plan["warnings"]),
            "values": dict(plan["cfg"].get("scenario_snapshot") or {}),
        }}

    def _a_profile_apply(self, args: dict) -> dict:
        profile_id = str(args.get("id") or args.get("profile") or "").strip()
        plan = profiles.apply_profile(self._cfg_of(), profile_id)
        if plan["cfg"] is getattr(self.app, "cfg", None):
            return {"accepted": False,
                    "error": f"неизвестный профиль: {profile_id}"}
        outcome = self._start_plan(plan, f"profile:{profile_id}",
                                   f"Профиль: {profile_id}")
        self._changed()
        return {"accepted": bool(outcome.get("accepted")),
                "job": outcome.get("job"),
                "error": outcome.get("error"),
                "steps": outcome.get("steps"),
                "result": {"routes_add": plan.get("routes_add"),
                           "routes_remove": plan.get("routes_remove"),
                           "warnings": outcome.get("warnings")}}

    def _a_profile_remove(self, args: dict) -> dict:
        profile_id = str(args.get("id") or args.get("profile") or "").strip()
        if not profile_id:
            return {"accepted": False, "error": "не указан профиль"}
        plan = profiles.remove_profile(self._cfg_of(), profile_id)
        outcome = self._start_plan(plan, f"profile:{profile_id}",
                                   f"Профиль: {profile_id}")
        self._changed()
        return {"accepted": bool(outcome.get("accepted")),
                "job": outcome.get("job"),
                "error": outcome.get("error"),
                "steps": outcome.get("steps"),
                "result": {"routes_remove": plan.get("routes_remove"),
                           "warnings": outcome.get("warnings")}}

    # ---- действия: фоновые задачи -----------------------------------------
    def _a_install_components(self, args: dict) -> dict:
        def fn(progress) -> dict:
            progress(text="скачиваю компоненты…", percent=0, step="download")
            result = components.install_all(
                lambda stage, text, percent: progress(
                    text=text, percent=percent, step=str(stage)))
            components.remember_install(result)
            items = result.get("components") or {}
            cfg = dict(getattr(self.app, "cfg", None) or {})
            changed = False
            for item, key, field in (
                    (items.get("zapret") or {}, "zapret_dir", "dir"),
                    (items.get("tgws") or {}, "tgws_exe", "exe")):
                if item.get("ok") and item.get(field):
                    cfg[key] = str(item[field])
                    changed = True
            if changed:
                self._store_cfg(cfg)
            progress(text="компоненты готовы", percent=100, step="done")
            if result.get("ok"):
                return {"ok": True, "result": result}
            errors = [str(item.get("error") or "ошибка")
                      for item in items.values() if not item.get("ok")]
            return {"ok": False,
                    "error": "; ".join(errors)[:200] or "компоненты не установлены",
                    "result": result}

        return self._submit("install_components", fn, "Установка компонентов")

    def _a_sweep_strategies(self, args: dict) -> dict:
        def fn(progress) -> dict:
            start = getattr(self.app, "start_sweep", None)
            if not callable(start):
                return {"ok": False, "error": "перебор недоступен"}
            if not start():
                sweep = getattr(self.app, "sweep", None) or {}
                return {"ok": False, "error": str(sweep.get("message")
                                                  or "перебор не запустился")}

            def finished() -> bool:
                sweep = getattr(self.app, "sweep", None) or {}
                return not bool(sweep.get("running"))

            progress(text="перебираю стратегии…", percent=5, step="sweep")
            done = self._wait(finished, progress, timeout=900.0,
                              text="перебираю стратегии…")
            sweep = getattr(self.app, "sweep", None) or {}
            message = str(sweep.get("message") or "")
            if not done:
                return {"ok": False, "error": "перебор не завершился",
                        "message": message}
            progress(text=message or "перебор завершён", percent=100,
                     step="done")
            return {"ok": True, "message": message}

        return self._submit("sweep_strategies", fn, "Перебор стратегий")

    def _a_health_check(self, args: dict) -> dict:
        def fn(progress) -> dict:
            progress(text="проверяю сервисы…", percent=5, step="health")
            run = getattr(self.app, "run_health", None)
            if callable(run):
                started = run()
                if started is False:
                    return {"ok": False, "error": "проверка уже идёт"}

                def finished() -> bool:
                    return not bool(getattr(self.app, "health_running", False))

                if not self._wait(finished, progress, timeout=180.0,
                                  text="проверяю сервисы…"):
                    return {"ok": False, "error": "проверка не завершилась"}
                report = getattr(self.app, "health_report", None) or {}
            else:
                report = health.collect(
                    getattr(self.app, "cfg", None) or {},
                    getattr(self.app, "status", None) or None,
                    getattr(self.app, "proxy", None) or None)
                self.app.health_report = report
            report = report if isinstance(report, dict) else {}
            progress(text="проверка завершена", percent=100, step="done")
            return {"ok": True, "verdict": str(report.get("verdict") or ""),
                    "items": len(report.get("items") or []),
                    "level": _level_of(report)}

        return self._submit("health_check", fn, "Проверка сервисов")

    def _a_check_target(self, args: dict) -> dict:
        target = str(args.get("target") or args.get("url") or "").strip()
        if not target:
            return {"accepted": False, "error": "не указана цель"}
        url = target if "://" in target else "https://" + target
        try:
            timeout = float(args.get("timeout") or 6.0)
        except (TypeError, ValueError):
            timeout = 6.0

        def fn(progress) -> dict:
            progress(text=f"проверяю {target}…", percent=10, step="probe")
            result = strategy.probe_url(url, timeout=timeout)
            progress(text="готово", percent=100, step="done")
            ok = bool(result.get("ok"))
            return {"ok": ok, "error": "" if ok else str(result.get("error")
                                                         or "нет ответа"),
                    "result": result}

        return self._submit("check_target", fn, f"Проверка {target}")

    def _a_updates_check(self, args: dict) -> dict:
        check = getattr(self.app, "check_all", None)
        if not callable(check):
            return {"accepted": False, "error": "проверка обновлений недоступна"}
        try:
            ok = check(notify=False)
        except Exception as exc:  # noqa: BLE001
            return {"accepted": False, "error": str(exc)}
        self._changed()
        return True if ok else {"accepted": False, "error": "проверка уже идёт"}

    def _a_update_all(self, args: dict) -> dict:
        def fn(progress) -> dict:
            update = getattr(self.app, "update_all", None)
            if callable(update):
                if update() is False:
                    return {"ok": False, "error": "обновление уже идёт"}

                def finished() -> bool:
                    return not bool(getattr(self.app, "updates_running", False))

                progress(text="обновляю компоненты…", percent=5, step="updates")
                if not self._wait(finished, progress, timeout=1800.0,
                                  text="обновляю компоненты…"):
                    return {"ok": False, "error": "обновление не завершилось"}
                progress(text="готово", percent=100, step="done")
                return {"ok": True}
            from . import updates  # тяжёлый импорт только для запасного пути
            result = updates.update_all(
                getattr(self.app, "cfg", None) or {},
                getattr(self.app, "state", None) or {},
                progress=lambda stage, text, percent: progress(
                    text=text, percent=percent, step=str(stage)))
            return result if isinstance(result, dict) else {"ok": True}

        return self._submit("update_all", fn, "Обновление компонентов")

    def _a_update_zapret(self, args: dict) -> dict:
        def fn(progress) -> dict:
            cfg = self._cfg_locked(copy_value=True)
            progress(text="обновляю zapret до 2.0…", percent=1, step="zapret")
            result = components.update_zapret(cfg, on_progress=progress)
            if result.get("ok"):
                merged = dict(getattr(self.app, "cfg", None) or {})
                if result.get("dir"):
                    merged["zapret_dir"] = str(result["dir"])
                if result.get("strategy"):
                    merged["zapret_bat"] = str(result["strategy"])
                self._store_cfg(merged)
                self._changed()
            return result

        return self._submit("update_zapret", fn, "Обновление zapret")

    def _a_zapret_recheck(self, args: dict) -> dict:
        def fn(progress) -> dict:
            progress(text="проверяю последний релиз zapret…", percent=10,
                     step="zapret")
            release = components.latest_zapret_release(force=True)
            cfg = self._cfg_locked(copy_value=True)
            state = self._zapret_state(cfg, blocking=False)
            progress(text="готово", percent=100, step="done")
            if release is None:
                return {"ok": False, "error": "GitHub не ответил", "result": state}
            return {"ok": True, "result": state}

        return self._submit("zapret_recheck", fn, "Проверка релиза zapret")

    def _a_wizard_install(self, args: dict) -> dict:
        def fn(progress) -> dict:
            handle = self._wizard()
            step = handle.current_step()
            if step not in ("components", "strategy"):
                return {"ok": True, "step": step,
                        "message": "мастер уже дальше установки"}
            if step == "components":
                progress(text="проверяю компоненты…", percent=5,
                         step="components")
                cfg = self._cfg_locked(copy_value=True)
                state = components.installed(cfg)
                core_old = str(state.get("zapret_core") or "")
                current = self._zapret_state(cfg)
                # 2.0 и только последний релиз: старая 1.x и отставший тег —
                # повод обновляться, а не пройти шаг «зелёным».
                need_zapret = (not state.get("zapret")
                               or core_old != zapret_core.CORE_V2
                               or current.get("update_available") is True)
                need_tgws = not state.get("tgws")
                merged = dict(cfg)
                errors: list[str] = []
                core_new = core_old
                if need_zapret:
                    if state.get("zapret"):
                        progress(text="обновляю zapret…", percent=10,
                                 step="zapret")
                        result = components.update_zapret(
                            cfg, on_progress=progress)
                        if result.get("ok"):
                            merged["zapret_dir"] = str(result.get("dir") or "")
                            if result.get("strategy"):
                                merged["zapret_bat"] = str(result["strategy"])
                        else:
                            errors.append(str(result.get("error")
                                              or "zapret не обновился"))
                        core_new = str(result.get("core") or "")
                    else:
                        result = components.install_zapret(
                            lambda percent, done, total: progress(
                                text=f"zapret: {done} из {total} МБ",
                                percent=percent, step="zapret"))
                        if result.get("ok"):
                            merged["zapret_dir"] = str(result.get("dir") or "")
                            components.remember_install(result)
                        else:
                            errors.append(str(result.get("error")
                                              or "zapret не установился"))
                        core_new = str(result.get("core") or "")
                if need_tgws:
                    progress(text="скачиваю tg-ws-proxy…", percent=50,
                             step="tgws")
                    result = components.install_tgws(
                        lambda percent, done, total: progress(
                            text=f"tg-ws-proxy: {done} из {total} МБ",
                            percent=percent, step="tgws"))
                    if result.get("ok"):
                        merged["tgws_exe"] = str(result.get("exe") or "")
                        components.remember_install(
                            {"components": {"tgws": result}})
                    else:
                        errors.append(str(result.get("error")
                                          or "tg-ws-proxy не установился"))
                if merged != cfg:
                    self._store_cfg(merged)
                if errors:
                    text = "; ".join(errors)[:200] or "не установились"
                    handle.fail("components", text)
                    self._save_wizard(handle)
                    return {"ok": False, "error": text,
                            "core_old": core_old, "core_new": core_new}
                handle.advance({"components": "установлены"})
                self._save_wizard(handle)
                progress(text="компоненты готовы", percent=40,
                         step="components")
            else:
                core_old = core_new = ""
            if handle.current_step() == "strategy":
                progress(text="перебираю стратегии…", percent=50,
                         step="strategy")
                start = getattr(self.app, "start_sweep", None)
                if callable(start):
                    if not start():
                        sweep = getattr(self.app, "sweep", None) or {}
                        text = str(sweep.get("message") or "не запустился")
                        handle.fail("strategy", text)
                        self._save_wizard(handle)
                        return {"ok": False, "error": text}

                    def finished() -> bool:
                        sweep = getattr(self.app, "sweep", None) or {}
                        return not bool(sweep.get("running"))

                    if not self._wait(finished, progress, timeout=900.0,
                                      text="перебираю стратегии…"):
                        handle.fail("strategy", "перебор не завершился")
                        self._save_wizard(handle)
                        return {"ok": False, "error": "перебор не завершился"}
                handle.advance({"strategy": "выбрана"})
                self._save_wizard(handle)
                progress(text="стратегия выбрана", percent=75, step="strategy")
            return {"ok": True, "step": handle.current_step(),
                    "core_old": core_old, "core_new": core_new}

        return self._submit("wizard_install", fn, "Мастер: установка")

    def _a_wizard_test(self, args: dict) -> dict:
        def fn(progress) -> dict:
            handle = self._wizard()
            if handle.current_step() != "verify":
                return {"ok": False,
                        "error": f"сейчас шаг «{handle.current_step()}»"}
            progress(text="проверяю сервисы…", percent=20, step="verify")
            cfg = getattr(self.app, "cfg", None)
            cfg = cfg if isinstance(cfg, dict) else {}
            report = health.collect(
                cfg, getattr(self.app, "status", None) or None,
                getattr(self.app, "proxy", None) or None)
            progress(text="проверяю YouTube и Discord…", percent=60,
                     step="verify")
            streams = health.probe_streams(cfg, timeout=6.0)
            self.app.health_report = report
            handle.advance({"verify": {
                "verdict": str((report or {}).get("verdict") or ""),
                "youtube": streams.get("youtube"),
                "discord": streams.get("discord"),
            }})
            self._save_wizard(handle)
            progress(text="проверка пройдена", percent=100, step="done")
            return {"ok": True, "verdict": str((report or {}).get("verdict")
                                               or ""),
                    "streams": streams}

        return self._submit("wizard_test", fn, "Мастер: проверка")

    def _a_wizard_finish(self, args: dict) -> dict:
        handle = self._wizard()
        step = handle.current_step()
        if step in ("components", "strategy"):
            return {"accepted": False,
                    "error": f"сначала пройдите шаг «{step}»"}
        autostart = bool(args.get("autostart", True))
        if step == "verify":
            handle.advance({"verify": "пропущено при завершении"})
        if handle.current_step() == "autostart":
            ok, error = self._invoke("set_autostart", autostart)
            if not ok:
                return {"accepted": False, "error": error}
            handle.advance({"autostart": autostart})
        self._save_wizard(handle)
        self._changed()
        self._toast("мастер завершён", kind="ok")
        return {"accepted": True, "result": self.wizard_status()}

    def _a_wizard_skip(self, args: dict) -> dict:
        handle = self._wizard()
        step = str(args.get("step") or "").strip() or None
        try:
            handle.skip(step)
        except ValueError as exc:
            return {"accepted": False, "error": str(exc)}
        self._save_wizard(handle)
        self._changed()
        return {"accepted": True, "result": self.wizard_status()}

    def _a_wizard_next(self, args: dict) -> dict:
        """«Далее» без установки: перейти на следующий шаг мастера.

        С «Компонентов» — только когда zapret установлен: без него обход не
        работает. «Стратегия» и «Проверка» пускают вперёд сразу — выбор уже
        сделан. С «Автозапуска» (его закрывает «Завершить») и с «done», а
        также после ошибки шага — отказ.
        """
        handle = self._wizard()
        raw = str(handle.data.get("step") or "")
        step = handle.current_step()
        if raw.startswith("failed:"):
            return {"accepted": False,
                    "error": f"шаг «{step}» завершился ошибкой — повторите его"}
        if step not in ("components", "strategy", "verify"):
            return {"accepted": False,
                    "error": f"на шаге «{step}» кнопки «Далее» нет"}
        if step == "components":
            cfg = self._cfg_locked(copy_value=True)
            try:
                installed = components.installed(cfg)
            except Exception:  # noqa: BLE001
                installed = {}
            if not installed.get("zapret"):
                return {"accepted": False,
                        "error": "zapret не установлен — сначала установите компоненты"}
        try:
            handle.next()
        except ValueError as exc:
            return {"accepted": False, "error": str(exc)}
        self._save_wizard(handle)
        self._changed()
        return {"accepted": True, "result": self.wizard_status()}

    def _a_wizard_back(self, args: dict) -> dict:
        """«Назад»: вернуться на предыдущий шаг, ничего не отменяя."""
        handle = self._wizard()
        try:
            handle.back()
        except ValueError as exc:
            return {"accepted": False, "error": str(exc)}
        self._save_wizard(handle)
        self._changed()
        return {"accepted": True, "result": self.wizard_status()}

    # ---- действия: настройки ----------------------------------------------
    def _a_set_theme(self, args: dict) -> dict:
        mode = config.normalise_theme_mode(
            args.get("mode") or args.get("theme") or "auto")
        cfg = dict(getattr(self.app, "cfg", None) or {})
        cfg["theme_mode"] = mode
        if not self._store_cfg(cfg):
            return {"accepted": False, "error": "конфиг не сохранён"}
        apply = getattr(self.app, "apply_theme", None)
        if callable(apply):
            try:
                apply(mode)
            except Exception:  # noqa: BLE001
                pass
        self._changed()
        return True

    def _a_set_autostart(self, args: dict) -> dict:
        value = bool(args.get("value", args.get("enabled", False)))
        ok, error = self._invoke("set_autostart", value)
        self._changed()
        return True if ok else {"accepted": False, "error": error}

    def _a_set_quiet(self, args: dict) -> dict:
        value = bool(args.get("value", args.get("enabled", False)))
        ok, error = self._invoke("set_quiet", value)
        self._changed()
        return True if ok else {"accepted": False, "error": error}

    def _a_export_settings(self, args: dict) -> dict:
        path = str(args.get("path") or "").strip()
        if not path:
            return {"accepted": False, "error": "не указан путь экспорта"}
        result = transfer.export_settings(
            dict(getattr(self.app, "cfg", None) or {}), Path(path),
            include_secrets=bool(args.get("include_secrets", False)))
        ok = bool(result.get("ok"))
        return {"accepted": ok,
                "error": None if ok else str(result.get("error") or ""),
                "result": result}

    def _a_import_settings(self, args: dict) -> dict:
        path = str(args.get("path") or "").strip()
        if not path:
            return {"accepted": False, "error": "не указан путь импорта"}
        result = transfer.import_settings(Path(path))
        ok = bool(result.get("ok"))
        if ok:
            try:
                loaded = config.load_config()
            except Exception:  # noqa: BLE001
                pass
            else:
                lock = getattr(self.app, "_cfg_lock", None)
                if lock is None:
                    self.app.cfg = loaded
                else:
                    with lock:
                        self.app.cfg = loaded
            self._changed()
        return {"accepted": ok,
                "error": None if ok else str(result.get("error") or ""),
                "result": result}

    def _a_relaunch_elevated(self, args: dict) -> dict:
        from . import actions  # только здесь: в чтении модуль не нужен

        try:
            ok = actions.run_elevated([sys.executable, "-m", "bypass_tray"])
        except Exception as exc:  # noqa: BLE001
            return {"accepted": False, "error": str(exc)}
        if not ok:
            return {"accepted": False, "error": "UAC отменён"}
        self._toast("перезапуск с правами администратора…")
        return {"accepted": True}

    # ---- мастер: служебное -------------------------------------------------
    def _wizard(self) -> wizard.Wizard:
        return wizard.Wizard.load(getattr(self.app, "state", None))

    def _save_wizard(self, handle: wizard.Wizard) -> None:
        state = dict(getattr(self.app, "state", None) or {})
        state.update(handle.to_state())
        try:
            config.save_state(state)
        except Exception:  # noqa: BLE001
            pass
        self.app.state = state

    # ---- исправления диагностики ------------------------------------------
    def fix(self, diag_id: str) -> dict:
        """Запустить исправление из ``diagnostics.FIX_ACTIONS``. Не бросает."""
        try:
            action_name = diagnostics.FIX_ACTIONS.get(str(diag_id))
            if action_name is None and str(diag_id) in diagnostics.FIX_ACTIONS.values():
                action_name = str(diag_id)
            if not action_name:
                return {"accepted": False, "job": None,
                        "error": f"неизвестное исправление: {diag_id}"}
            if action_name in ("relaunch_elevated", "install_components"):
                return self.action(action_name)
            if action_name == "check_all":
                return self.action("health_check")
            if action_name == "disable_tun":
                return self.action("tun_set", {"enabled": False})
            if action_name == "reinstall_zapret":
                return self._fix_reinstall_zapret()
            if action_name == "reinstall_service":
                return self._fix_reinstall_service()
            if action_name == "open_settings_vpn":
                self._toast("откройте настройки VPN", kind="info")
                return {"accepted": True, "job": None, "error": None,
                        "result": {"open": "settings_vpn"}}
            return {"accepted": False, "job": None,
                    "error": f"исправление не поддержано: {action_name}"}
        except Exception as exc:  # noqa: BLE001
            return {"accepted": False, "job": None,
                    "error": f"{type(exc).__name__}: {exc}"}

    def _fix_reinstall_zapret(self) -> dict:
        def fn(progress) -> dict:
            progress(text="переустанавливаю zapret…", percent=5, step="zapret")
            result = components.install_zapret(
                lambda percent, done, total: progress(
                    text=f"zapret: {done} из {total} МБ", percent=percent,
                    step="zapret"))
            components.remember_install(result)
            if result.get("ok") and result.get("dir"):
                cfg = dict(getattr(self.app, "cfg", None) or {})
                cfg["zapret_dir"] = str(result["dir"])
                self._store_cfg(cfg)
            ok = bool(result.get("ok"))
            return {"ok": ok,
                    "error": "" if ok else str(result.get("error") or ""),
                    "result": result}

        return self._submit("reinstall_zapret", fn, "Переустановка zapret")

    def _fix_reinstall_service(self) -> dict:
        def fn(progress) -> dict:
            cfg = getattr(self.app, "cfg", None)
            cfg = cfg if isinstance(cfg, dict) else {}
            directory = str(cfg.get("zapret_dir") or "").strip()
            if not directory:
                return {"ok": False, "error": "папка zapret не задана"}
            bat = str(cfg.get("zapret_bat") or "").strip()
            if not bat:
                return {"ok": False, "error": "стратегия не выбрана"}
            bat_path = Path(directory) / bat
            if not bat_path.is_file():
                return {"ok": False, "error": "файл стратегии не найден"}
            progress(text="читаю команду стратегии…", percent=10, step="service")
            command = strategy.extract_command(bat_path)
            if not command:
                return {"ok": False, "error": "команда стратегии пуста"}
            progress(text="устанавливаю службу…", percent=60, step="service")
            ok = bool(strategy.install_service(command, zapret_dir=directory))
            return {"ok": ok,
                    "error": "" if ok else "служба не установлена"}

        return self._submit("reinstall_service", fn, "Переустановка службы")
