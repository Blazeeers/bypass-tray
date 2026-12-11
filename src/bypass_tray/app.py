"""Трей-приложение: иконка, меню, фоновое обновление статусов."""

from __future__ import annotations

import json
import os
import subprocess
import sys
import threading
import time
import traceback
import urllib.error
import urllib.request
from pathlib import Path

try:
    import pystray
except ImportError:  # pragma: no cover
    pystray = None

from . import (
    actions, activity, app_update, autostart, components_auto, config,
    diagnose, droute, guard, health, history, icons, networks, routes,
    runtime, scheduled_task, secrets, status, startup_log, strategy, telegram,
    tun, updates, xray,
)
from .theme import STATE_COLORS
from .ui import clean_server_name, report_level
from .web_window import make_panel



#: После автосмены сервера не трогаем его 10 минут: частые перезапуски
#: Xray рвут уже установленные соединения (в том числе YouTube).
AUTO_SWITCH_COOLDOWN = 600.0

#: Не чаще раза в минуту поднимаем упавший tg-ws-proxy: каждый запуск ждёт
#: порт до 4 с, а частые перезапуски только мешают.
TGWS_RESTART_COOLDOWN = 60.0

#: Резервный маршрут по health-проверке (zapret запущен, но видео мёртвое):
#: перезапуск Xray рвёт соединения, поэтому не чаще раза в 15 минут.
FALLBACK_HEALTH_COOLDOWN = 900.0

#: Список серверов обновляем раз в сутки; неудачную попытку повторяем не чаще
#: раза в час, чтобы не долбить подписку при сетевом сбое.
SERVER_REFRESH_HOURS = 24.0
SERVER_RETRY_SECONDS = 3600.0

#: Подписи пунктов для подсказки иконки (как в панели).
_LEVEL_LABELS = {
    "zapret": "zapret",
    "youtube": "YouTube",
    "discord": "Discord",
    "deepseek": "DeepSeek",
    "vpn": "VPN",
    "telegram": "Telegram",
    "tgwsproxy": "tg-ws-proxy",
}
#: Второстепенные пункты: их bad деградирует, а не красит в красный.
_SECONDARY_LABELS = {"telegram", "tgwsproxy"}
#: Подписи действий меню, ушедших в фоновый поток (ключ — имя функции).
_ACTION_TEXTS = {
    "start_zapret": "запускаю zapret…",
    "stop_zapret": "останавливаю zapret…",
    "restart_zapret": "перезапускаю zapret…",
    "control_service": "служба zapret…",
    "open_service_bat": "открываю стратегию службы…",
    "start_tgws": "запускаю tg-ws-proxy…",
    "stop_tgws": "останавливаю tg-ws-proxy…",
}

#: Предел записей в кэшах «о чём уже сказали». Ключи там — причины сбоев,
#: число которых не растёт бесконечно; предел нужен на случай, если причина
#: включает меняющееся имя сервера или адрес, и словарь копил бы их вечно.
THROTTLE_LIMIT = 200

#: Задержка перед первым показом окна: к этому моменту ``panel.run()`` уже
#: создал окно, а ``panel.open()`` не возвращается вхолостую.
WINDOW_SHOW_DELAY = 0.3

#: Сколько раз поднимаем иконку трея после падения и пауза между попытками.
TRAY_RUN_ATTEMPTS = 3
TRAY_RETRY_DELAY = 2.0

#: Ждём подтверждения статуса после тумблера zapret: UAC-элевация асинхронна,
#: служба поднимается не сразу. Пока ждём, тумблер остаётся занятым; по
#: истечении таймаута busy снимаем и пишем предупреждение в журнал.
ZAPRET_CONFIRM_TIMEOUT = 15.0
ZAPRET_CONFIRM_INTERVAL = 1.0


def should_show_on_start(argv=None, state: dict | None = None) -> bool:
    """Показывать ли окно сразу после старта.

    Показываем при первом запуске (``state.json`` ещё без ``shown_once``) и
    при обычном ручном запуске. Автозапуск окно не открывает — иначе оно
    всплывало бы поверх работы при каждом входе в Windows. ``--hidden`` гасит
    показ всегда; признак автозапуска — аргумент ``--autostart``.
    """
    args = [str(item) for item in (sys.argv if argv is None else argv)]
    if "--hidden" in args:
        return False
    if not bool((state or {}).get("shown_once")):
        return True
    return "--autostart" not in args


def _trim_throttle(mapping: dict, limit: int = THROTTLE_LIMIT) -> None:
    """Вытесняет самые давние записи: словарь хранит порядок добавления."""
    while len(mapping) > limit:
        mapping.pop(next(iter(mapping)))


class TrayApp:
    def __init__(self, ui_engine: str | None = None):
        # Конфиг читают UI-поток, задачи и API; заменяем его только под замком,
        # чтобы снимок не поймал наполовину собранный dict.
        self._cfg_lock = threading.RLock()
        #: Что не прочиталось на старте: в урезанном режиме окно покажем сами.
        self._startup_failed: list[str] = []
        with self._cfg_lock:
            self.cfg = self._init_default("конфиг", config.load_config, {})
        self.state = self._init_default("состояние", config.load_state, {})
        self.status: dict = {}
        self.last_check = 0.0
        #: Когда приложение последний раз само спрашивало GitHub о релизе.
        self._app_update_at = 0.0
        #: Когда в последний раз сама проверяла и обновляла компоненты.
        self._components_auto_at = 0.0
        self.sweep: dict = {"running": False, "message": ""}
        self.proxy: dict = {"running": False, "server": "", "port": xray.DEFAULT_PORT}
        self._stream_since: float | None = None
        self._health_fallback_at: float = 0.0
        self.servers: list = self._init_default(
            "список серверов", xray.cached_servers, [])
        self.server_selected: str = ""
        #: Итог последнего автоподбора: экран VPN ждёт его в ``connect_best``,
        #: иначе «подключено» показывалось бы до реального ответа Xray.
        self.pick_result: dict = {}
        self._servers_loading = False
        self._failed_servers: set[str] = set()
        self._proxy_failures = 0
        self._health_checking = False
        self._health_tick = 0
        self._last_auto_switch = 0.0
        # --- сторож tg-ws-proxy ---
        self._last_tgws_restart = 0.0
        # Ручная остановка из меню: пока флаг стоит, сами не поднимаем.
        self._tgws_user_off = False
        # Пользователь выключил zapret сам: надзиратель не должен спорить.
        # Флаг переживает перезапуск приложения (state.json).
        self._zapret_user_off = bool((self.state or {}).get("zapret_user_off"))
        self._zapret_off_pending = self._zapret_user_off
        self._droute_checked = False
        self._droute_warned = False
        self._game_checked = False
        self._game_warned = False
        self._tun_checked = False
        # Мы уже сказали «упал»: вернуть ok, когда процесс снова слушает.
        self._tgws_down = False
        # Маршрут Telegram применяется один раз после старта, когда стихнут
        # автоподключение и обновления.
        self._telegram_applied = False
        self._telegram_next_try = 0.0
        self._started_at = time.time()
        # Движок UI: флаг командной строки важнее конфига. Недоступный
        # WebView2 откатывает make_panel на Tk с причиной в web_fallback_reason.
        self.ui_engine = config.normalise_ui_engine(
            ui_engine if ui_engine is not None else self.cfg.get("ui_engine"))
        self.panel = make_panel(self, self.ui_engine)
        self._icon = None
        self._signature = None
        self._checking = False
        # Таймер автоподключения и флаг выхода: после stop() ничего не поднимаем.
        self._autoconnect_timer: threading.Timer | None = None
        # Первый показ окна и событие «показать» от второго экземпляра.
        self._show_timer: threading.Timer | None = None
        self._show_event: int | None = None
        self._shutting_down = False

        # --- данные проверок и фоновых действий ---
        self.health_report: dict = {}
        self.health_at: float = 0.0
        self.health_running = False
        self.guard_at: float = 0.0
        self.guard_running = False
        self.route_report: dict = {}
        self.route_running = False
        #: Отчёт, который показан в диалоге подтверждения: применяем ровно его.
        self.route_plan_report: dict | None = None
        self.updates_report: dict = {}
        self.updates_running = False
        self.activity_items: list = []
        self.busy: dict[str, str] = {}
        self.updated_at: float = 0.0
        self._prev_verdict = ""
        # --- трёхцветный уровень иконки и гистерезис ---
        self._level: str = "off"
        self._level_candidate: str = ""
        self._level_hits = 0
        self._level_at = 0.0
        self._user_off = False
        cached = self._init_default(
            "кэш проверок", lambda: health.load_cache(self.cfg), None)
        if cached:
            # Свежий отчёт с прошлого запуска: не показываем «нет данных».
            self.health_report = cached
            try:
                self.health_at = float(cached.get("checked") or 0)
            except (TypeError, ValueError):
                self.health_at = 0.0
            self._level = report_level(cached) or "ok"
            self._level_at = time.time()
        self._net_key = ""
        self._net_checked = 0.0
        # Последние отправленные авто-тосты: (время, текст) по ключу.
        self._notified: dict[str, tuple[float, str]] = {}
        # Последние предупреждения в журнал: (время, текст) по ключу.
        self._logged: dict[str, tuple[float, str]] = {}

    def _init_default(self, what: str, call, default):
        """Чтение на старте: сбой пишем в журнал, а не роняем приложение.

        Настройки с чужими правами, повреждённый файл кэша или WinAPI без
        доступа не повод исчезать; запоминаем, что старт урезан, — окно
        тогда покажем сами.
        """
        try:
            return call()
        except Exception as exc:  # noqa: BLE001
            startup_log.write(
                "init", f"{what} не прочитан: {type(exc).__name__}: {exc}")
            self._startup_failed.append(what)
            return default

    # ---- прокси Xray -------------------------------------------------------
    def set_proxy(self, enable: bool) -> None:
        """Поднимает или гасит собственный прокси Xray."""
        # Действие меняет состояние: кэшированный статус больше не верен.
        status.invalidate()
        if self.proxy.get("busy"):
            return
        self._user_off = not enable
        self._reset_health()
        self.proxy = {**self.proxy, "busy": True,
                      "message": "подключаю…" if enable else "отключаю…"}
        self._signature = None

        def worker() -> None:
            try:
                if enable:
                    result = xray.start(self.cfg)
                else:
                    # Активный TUN без Xray оставляет 0.0.0.0/0 в мёртвый
                    # туннель: сначала снимаем TUN, потом гасим ядро.
                    tun_error = self._release_tun("перед отключением VPN")
                    result = ({"ok": False, "error": "TUN не снят: " + tun_error}
                              if tun_error else xray.stop())
            except Exception as exc:  # noqa: BLE001
                result = {"ok": False, "error": str(exc)}
            if not isinstance(result, dict):
                result = {"ok": False, "error": str(result)}
            # Хвост целиком в try/finally: исключение здесь не должно оставить
            # ``busy`` включённым — иначе кнопки залипают до перезапуска.
            try:
                if result.get("ok"):
                    if enable:
                        # ``server`` приходит строкой в ветке «уже запущен»:
                        # один ``.get`` по строке убил бы поток.
                        srv = result.get("server")
                        if isinstance(srv, dict):
                            name = str(srv.get("name") or "")
                            host = str(srv.get("host") or "")
                            latency = srv.get("latency", -1)
                        else:
                            name, host, latency = str(srv or ""), "", -1
                        self.proxy = {
                            "running": True, "busy": False,
                            "message": f"подключено · {name}",
                            "server": name,
                            "host": host,
                            "latency": latency,
                            "port": result.get("port", xray.DEFAULT_PORT),
                        }
                        self.server_selected = name
                        activity.log(f"подключил VPN: {name or 'сервер'}", kind="ok")
                    else:
                        self.proxy = {"running": False, "busy": False,
                                      "message": "отключено",
                                      "server": "", "port": xray.DEFAULT_PORT}
                        activity.log("отключил VPN")
                    self.refresh_activity()
                    self.notify(self.proxy["message"])
                else:
                    error = str(result.get("error", "не удалось"))
                    self.proxy = {**self.proxy, "busy": False,
                                  "message": "не удалось: " + error}
                    self.notify(error)
            except Exception as exc:  # noqa: BLE001
                activity.log(f"подключение сорвалось: {exc}", kind="warn")
                self.notify(f"Подключение не удалось: {type(exc).__name__}")
            finally:
                self.proxy = {**self.proxy, "busy": False}
                self._signature = None
                self.refresh()

        threading.Thread(target=worker, daemon=True).start()

    def restart_proxy(self) -> bool:
        """Последовательно гасит и поднимает Xray — без таймера-догадки.

        Подписка заново не качается: берём сохранённый сервер, а `switch_to`
        сохраняет режим потока и extra из ``xray-state.json``. Флаги занятости
        снимаются в ``finally``, чтобы кнопка не залипла при исключении.
        """
        status.invalidate()
        if self.proxy.get("busy") or self.busy.get("proxy"):
            return False
        self._reset_health()
        self.proxy = {**self.proxy, "busy": True, "message": "перезапускаю прокси…"}
        self.busy["proxy"] = "перезапускаю прокси…"
        self._signature = None
        self.update_icon()

        def worker() -> None:
            try:
                tun_error = self._release_tun("перед перезапуском Xray")
                if tun_error:
                    result = {"ok": False,
                              "error": "TUN не снят: " + tun_error}
                else:
                    if self.cfg.get("tun_enabled"):
                        # TUN снят: конфиг не должен считать его включённым.
                        self.cfg["tun_enabled"] = False
                        config.save_config(self.cfg)
                    saved = xray.saved_server()
                    xray.stop(port=int(self.proxy.get("port") or 10818))
                    time.sleep(0.5)
                    if saved is not None:
                        result = xray.switch_to(saved, self.cfg)
                    else:
                        result = xray.start(self.cfg)
            except Exception as exc:  # noqa: BLE001
                result = {"ok": False, "error": str(exc)}
            try:
                if result.get("ok"):
                    server = result.get("server") or {}
                    name = str(server.get("name") or server.get("host") or "")
                    self.proxy = {
                        "running": True, "busy": False,
                        "message": f"подключено · {name}",
                        "server": name,
                        "host": server.get("host", ""),
                        "latency": server.get("latency", -1),
                        "port": result.get("port", xray.DEFAULT_PORT),
                    }
                    self.server_selected = name
                    activity.log(f"перезапустил VPN: {name}", kind="ok")
                    self.refresh_activity()
                    self.notify(f"Прокси перезапущен · {name}" if name else "Прокси перезапущен")
                else:
                    error = str(result.get("error") or "неизвестная ошибка")
                    self.proxy = {**self.proxy, "running": False, "busy": False,
                                  "message": f"не удалось: {error}"}
                    self.notify("Прокси не перезапустился: " + error)
            finally:
                self.proxy = {**self.proxy, "busy": False}
                self.busy.pop("proxy", None)
                self._signature = None
                self.refresh()

        threading.Thread(target=worker, daemon=True, name="proxy-restart").start()
        return True

    def _notify_throttled(self, key: str, message: str, hours: float = 1.0) -> None:
        """Авто-тост не чаще раза в час; при ``quiet_icon`` не показываем вовсе."""
        if self.cfg.get("quiet_icon", True) or not message:
            return
        now = time.time()
        last = self._notified.get(key)
        if last and last[1] == message and now - last[0] < hours * 3600:
            return
        self._notified[key] = (now, message)
        _trim_throttle(self._notified)
        self.notify(message)

    def _log_throttled(self, key: str, message: str, hours: float = 1.0) -> None:
        """Предупреждение в журнал не чаще раза в ``hours`` на ту же причину.

        В отличие от ``_notify_throttled`` пишет всегда, даже при ``quiet_icon``:
        сбой, о котором пользователь узнает только по отсутствию прокси, обязан
        оставить след.
        """
        if not message:
            return
        now = time.time()
        last = self._logged.get(key)
        if last and last[1] == message and now - last[0] < hours * 3600:
            return
        self._logged[key] = (now, message)
        _trim_throttle(self._logged)
        activity.log(message, kind="warn")

    def load_servers(self, force: bool = False) -> None:
        """Обновляет список серверов в фоне (сеть + проверка доступности)."""
        if self.servers and not force:
            return
        if self._servers_loading:
            return
        self._servers_loading = True
        self.busy["servers"] = "обновляю список…"
        self._signature = None

        def worker() -> None:
            try:
                rows = xray.scan_servers()
                if rows:
                    self.servers = rows
            except Exception as exc:  # noqa: BLE001
                # Молчать нельзя: список остаётся пустым без объяснения.
                activity.log(f"список серверов не обновился: {exc}", kind="warn")
            finally:
                self._servers_loading = False
                self.busy.pop("servers", None)
                self._signature = None
                self.update_icon()

        threading.Thread(target=worker, daemon=True).start()

    def select_server(self, name: str) -> None:
        """Переключает прокси на выбранный сервер.

        Панель показывает имя без флагов, поэтому принимаем и «сырое» имя, и
        очищенное: сравниваем оба варианта.
        """
        if self.proxy.get("busy") or self.busy.get("proxy"):
            return
        wanted = clean_server_name(name)
        row = next(
            (candidate for candidate in self.servers
             if candidate.get("name") == name
             or clean_server_name(candidate.get("name") or "") == wanted),
            None,
        )
        if row is None:
            self.notify("Сервер не найден — обновите список")
            return
        raw_name = str(row.get("name") or name)
        self._reset_health()
        self.proxy = {**self.proxy, "busy": True, "message": f"переключаю на {raw_name}…"}
        self.busy["proxy"] = "переключаю сервер…"
        self._signature = None

        def worker() -> None:
            try:
                server = xray.parse_link(row["link"])
                server["latency"] = row.get("latency", -1)
                if self._tun_live():
                    # Ручной выбор в TUN: сначала /32 нового сервера, иначе
                    # Xray пойдёт к нему через собственный туннель.
                    updated = tun.refresh_anti_loop(server, self.cfg)
                    if not updated.get("ok"):
                        raise RuntimeError(
                            "антипетля не обновлена: "
                            + str(updated.get("error") or "?"))
                result = xray.switch_to(server, self.cfg)
            except Exception as exc:  # noqa: BLE001
                result = {"ok": False, "error": str(exc)}
            if result.get("ok"):
                self.proxy = {**self.proxy, "busy": False,
                              "message": f"подключено · {raw_name}"}
                self.server_selected = raw_name
                activity.log(f"выбрал сервер: {raw_name}", kind="ok")
                self.refresh_activity()
                self._remember_network_server(raw_name)
                self.notify(f"Сервер: {raw_name}")
            else:
                self.proxy = {**self.proxy, "busy": False,
                              "message": "не удалось: " + str(result.get("error", "?"))}
            self.busy.pop("proxy", None)
            self.refresh()

        threading.Thread(target=worker, daemon=True).start()

    def check_proxy_health(self) -> None:
        """Проверяет туннель и меняет сервер при устойчивом отказе.

        Раз в 60 секунд (каждый 12-й тик), запрос идёт через VPN на
        ``api.telegram.org`` — он стабильнее Instagram. Сервер меняется
        только после трёх неудач подряд; успех сбрасывает счётчик. После
        любой попытки смены — кулдаун 10 минут, иначе перезапуски Xray рвут
        соединения YouTube.
        """
        # Сторож tg-ws-proxy смотрит только процесс и локальный порт, без сети,
        # поэтому идёт на каждом тике — и при выключенном VPN тоже.
        self._watch_tgws()
        if self._tun_live():
            # В TUN автоматически сервер не меняем: switch_server не умеет
            # пересчитывать антипетлю, и Xray замкнулся бы сам на себя.
            self._proxy_failures = 0
            return
        if self.updates_running or (self.busy or {}).get("updates"):
            self._proxy_failures = 0
            return
        if self.proxy.get("busy") or not self.proxy.get("running"):
            self._proxy_failures = 0
            return
        if self._health_checking:
            return
        now = time.time()
        if now - getattr(self, "_last_auto_switch", 0.0) < AUTO_SWITCH_COOLDOWN:
            self._proxy_failures = 0
            return
        self._health_tick = getattr(self, "_health_tick", 0) + 1
        if self._health_tick % 12 != 0:      # примерно раз в 60 секунд
            return
        self._health_checking = True

        def worker() -> None:
            try:
                result = xray.verify(target=xray.TUNNEL_VERIFY_TARGET, timeout=10)
            except Exception:  # noqa: BLE001
                result = {"ok": False}
            finally:
                self._health_checking = False
            if result.get("ok"):
                self._proxy_failures = 0
                self._apply_tunnel_level(0)
                return
            self._proxy_failures += 1
            self._apply_tunnel_level(self._proxy_failures)
            if self._proxy_failures < 3:
                return
            # Пока шла проверка, мог начаться кулдаун или смена сервера.
            if time.time() - getattr(self, "_last_auto_switch", 0.0) < AUTO_SWITCH_COOLDOWN:
                self._proxy_failures = 0
                return
            if self.proxy.get("busy") or not self.proxy.get("running"):
                self._proxy_failures = 0
                return
            self._proxy_failures = 0
            failed = self.proxy.get("host") or ""
            if failed:
                self._failed_servers.add(failed)
            self.proxy = {**self.proxy, "busy": True, "message": "сервер не отвечает, меняю…"}
            self._signature = None
            try:
                switched = xray.switch_server(self._failed_servers, self.cfg)
            except Exception as exc:  # noqa: BLE001
                switched = {"ok": False, "error": str(exc)}
            # Кулдаун ставим и при провале: иначе будем долбить смену каждую
            # минуту. ``failed_servers`` не сбрасываем, чтобы не выбрать тот же.
            self._last_auto_switch = time.time()
            if switched.get("ok"):
                # Новое подключение — старый вердикт к нему не относится.
                self._reset_health()
                server = switched.get("server") or {}
                name = str(server.get("name") or server.get("host") or "другой")
                self.proxy = {**self.proxy, "busy": False, **xray.status()}
                self.server_selected = str(server.get("name") or "")
                activity.log(f"переключил сервер: {name}", kind="ok")
                self.refresh_activity()
                self._notify_throttled("vpn-switch", f"Сервер заменён: {name}")
            else:
                self.proxy = {**self.proxy, "busy": False,
                              "message": "нет доступных серверов"}
                activity.log("не удалось переключить сервер", kind="warn")
                self.refresh_activity()
                self._notify_throttled("vpn-switch", "Не удалось найти рабочий сервер")
            self.refresh()

        threading.Thread(target=worker, daemon=True, name="tunnel-check").start()

    def _watch_tgws(self) -> None:
        """Быстрый сторож tg-ws-proxy: процесс и локальный порт, без сети.

        Отчёт health собирается раз в ``health_minutes`` (10 минут по
        умолчанию), и до него мёртвый прокси выглядел зелёным: порт 1443
        закрыт, а в ``health.json`` написано «слушает». Здесь падение
        замечается за тик (5 с): пункт помечается ``bad``, прокси
        перезапускается, итог уходит в журнал. Ручная остановка
        (``_tgws_user_off``) сторожа выключает — с пользователем не воюем.
        """
        if (self._tgws_user_off or self._shutting_down
                or (self.cfg or {}).get("tgws_manual_off")):
            return
        # В режиме xray tg-ws-proxy выключен намеренно: сторож не должен
        # возвращать 1443 против выбора пользователя.
        if self._telegram_mode() != "tgws":
            return
        if (self.busy or {}).get("telegram"):
            return
        # Эти проходы сами поднимают tgws (надзиратель, обновление, кнопка):
        # второй параллельный запуск нам не нужен.
        if self.health_running or self.guard_running:
            return
        if self.updates_running or (self.busy or {}).get("updates"):
            return
        if (self.busy or {}).get("tgws"):
            return
        exe = str(self.cfg.get("tgws_exe") or "").strip()
        if not exe or not Path(exe).is_file():
            return
        port = actions.tgws_port(self.cfg)
        if actions.tgws_running():
            # Процесс вернулся (его подняли вручную или надзиратель).
            if self._tgws_down and status.port_open(port):
                self._tgws_down = False
                self._mark_service("tgwsproxy", "ok", f"порт {port} слушает")
            return
        now = time.time()
        if now - self._last_tgws_restart < TGWS_RESTART_COOLDOWN:
            return
        # Кулдаун ставим до запуска: он ждёт порт до 4 с, и следующий тик не
        # должен стартовать второй процесс.
        self._last_tgws_restart = now
        self._tgws_down = True
        self._mark_service("tgwsproxy", "bad",
                           f"порт {port} не слушает, перезапускаю")
        try:
            started = actions.start_tgws(self.cfg)
        except Exception as exc:  # noqa: BLE001
            activity.log(f"tg-ws-proxy упал — перезапустить не удалось: {exc}",
                         kind="warn")
            self.refresh_activity()
            return
        if started:
            self._tgws_down = False
            activity.log("tg-ws-proxy упал — перезапустил", kind="ok")
            self._mark_service("tgwsproxy", "ok", f"порт {port} слушает")
        else:
            activity.log("tg-ws-proxy упал — перезапустить не удалось", kind="warn")
            # Причина уже не «перезапускаю»: попытка была и не удалась.
            self._mark_service("tgwsproxy", "bad", f"порт {port} не слушает")
        self.refresh_activity()

    def _stream_groups(self, state: dict | None = None) -> tuple[bool, bool]:
        """Фактические маршруты YouTube/Discord: (через VPN?, через VPN?).

        Новое состояние ядра хранит флаги по группам. Старая запись знает
        только общий ``stream`` — тогда он, как и раньше, означал обе группы.
        """
        state = self.proxy if state is None else state
        stream = bool(state.get("stream"))
        return (bool(state.get("youtube_proxy", stream)),
                bool(state.get("discord_proxy", stream)))

    def sync_proxy_state(self) -> None:
        """Синхронизирует состояние прокси и наш системный прокси."""
        try:
            state = xray.status()
        except Exception:  # noqa: BLE001
            return
        if not self.proxy.get("busy"):
            self.proxy = {**self.proxy, **state, "running": state.get("running", False)}
        try:
            port = int(state.get("port") or self.cfg.get("xray_port") or 10818)
        except (TypeError, ValueError):
            port = 10818
        youtube_proxy, discord_proxy = self._stream_groups(state)
        if state.get("running"):
            if self.cfg.get("xray_system_proxy", True):
                try:
                    enabled = xray.system_proxy_enabled()
                    server = xray.system_proxy_server()
                    own = f"127.0.0.1:{port}"
                    if not enabled:
                        outcome = xray.set_system_proxy(
                            True, port, youtube_proxy, discord_proxy)
                        outcome = outcome if isinstance(outcome, dict) else {}
                        if outcome.get("ok"):
                            self.proxy["system_proxy_owned"] = "ours"
                        else:
                            self._log_throttled(
                                "system-proxy-on",
                                "системный прокси не включился: "
                                + str(outcome.get("error") or "нет ответа"))
                    elif server.strip() == own:
                        self.proxy["system_proxy_owned"] = "ours"
                        # Прокси уже наш, но список обхода мог остаться от
                        # старой версии. Сверяем с фактическим маршрутом групп
                        # и пишем только при реальном расхождении.
                        try:
                            outcome = xray.refresh_system_proxy_bypass(
                                youtube_proxy, discord_proxy, self.cfg)
                            outcome = outcome if isinstance(outcome, dict) else {}
                            if not outcome.get("ok"):
                                self._log_throttled(
                                    "system-proxy-bypass",
                                    "список обхода не обновился: "
                                    + str(outcome.get("error") or "нет ответа"))
                        except Exception as exc:  # noqa: BLE001
                            self._log_throttled(
                                "system-proxy-bypass",
                                f"список обхода не обновился: {type(exc).__name__}")
                    else:
                        # Чужой прокси не перезаписываем, только отмечаем.
                        self.proxy["system_proxy_owned"] = "foreign"
                        self.proxy["system_proxy_server"] = server
                except Exception as exc:  # noqa: BLE001
                    self._log_throttled(
                        "system-proxy-on",
                        f"системный прокси не включился: {type(exc).__name__}")
        else:
            try:
                if xray.system_proxy_enabled():
                    outcome = xray.set_system_proxy(False, port)
                    outcome = outcome if isinstance(outcome, dict) else {}
                    if not outcome.get("ok"):
                        self._log_throttled(
                            "system-proxy-off",
                            "системный прокси не выключился: "
                            + str(outcome.get("error") or "нет ответа"))
            except Exception as exc:  # noqa: BLE001
                self._log_throttled(
                    "system-proxy-off",
                    f"системный прокси не выключился: {type(exc).__name__}")

    # ---- журнал действий ---------------------------------------------------
    def refresh_activity(self) -> None:
        """Обновляет журнал панели с учётом ``activity_hours``."""
        try:
            hours = float(self.cfg.get("activity_hours") or 3)
        except (TypeError, ValueError):
            hours = 3.0
        self.activity_items = activity.recent(5, hours=hours)

    # ---- проверки сервисов, надзиратель, обновления ------------------------
    def run_health(self, heal: bool = False) -> bool:
        """Проверяет сервисы в фоне; ``heal`` — заодно дать надзирателю поработать."""
        if self.health_running or (self.busy or {}).get("zapret"):
            return False
        try:
            if strategy.trial_active():
                # Идёт перебор стратегий: winws намеренно гасится, проверки
                # записали бы ложные сбои. Следующий тик попробует снова.
                return False
        except Exception:  # noqa: BLE001
            pass
        # Надзирателя занимаем синхронно, до старта потока: иначе плановый
        # проход и heal могли пойти параллельно и дважды запустить tgws/zapret.
        if heal and self.guard_running:
            heal = False
        self.health_running = True
        if heal:
            self.guard_running = True
        self.busy["health"] = "проверяю сервисы…"
        self._signature = None
        snapshot_status = self.status
        snapshot_proxy = dict(self.proxy)
        zapret_off = self._zapret_user_off

        def worker() -> None:
            ok = False
            try:
                report = health.collect(self.cfg, snapshot_status, snapshot_proxy,
                                        zapret_off=zapret_off)
                self.health_report = report
                ok = True
                self._apply_level(report)
            except Exception as exc:  # noqa: BLE001
                activity.log(f"проверка сервисов не удалась: {exc}", kind="warn")
            try:
                # Лечим только по свежим данным: упавшая проверка — не отчёт.
                if heal and ok:
                    done = guard.heal(self.cfg, snapshot_status, snapshot_proxy,
                                      self.health_report, zapret_off=zapret_off)
                    self._report_guard(done)
            except Exception as exc:  # noqa: BLE001
                activity.log(f"лечение не удалось: {exc}", kind="warn")
            finally:
                if heal:
                    self.guard_running = False
                    if ok:
                        # Отметка только за реальный проход надзирателя.
                        self.guard_at = time.time()
                if ok:
                    # Время ставим только после успешной проверки, иначе сбой
                    # выглядит как свежий успех и проверка откладывается.
                    self.health_at = time.time()
                self.health_running = False
                self.busy.pop("health", None)
                self.refresh_activity()
                # Свежая запись уже в истории: кэш сводки не должен показывать
                # старое до истечения TTL.
                history.reset_summary_cache()
                self._signature = None
                self.update_icon()

        threading.Thread(target=worker, daemon=True, name="health").start()
        return True

    def run_guard(self) -> bool:
        """Даёт надзирателю один проход (только в фоне)."""
        if (self.guard_running or not self.cfg.get("guard_enabled", True)
                or (self.busy or {}).get("zapret")):
            return False
        try:
            if strategy.trial_active():
                # Во время перебора надзиратель не должен трогать winws/Xray.
                return False
        except Exception:  # noqa: BLE001
            pass
        self.guard_running = True
        self.busy["guard"] = "надзиратель…"
        snapshot_status = self.status
        snapshot_proxy = dict(self.proxy)
        zapret_off = self._zapret_user_off
        # Старый отчёт не повод переключать сервер: лечим по свежим данным.
        try:
            health_minutes = max(1, int(self.cfg.get("health_minutes") or 10))
        except (TypeError, ValueError):
            health_minutes = 10
        fresh = bool(self.health_report) and (
            time.time() - self.health_at <= 2 * health_minutes * 60)
        report = self.health_report if fresh else None

        def worker() -> None:
            try:
                done = guard.heal(self.cfg, snapshot_status, snapshot_proxy,
                                  report, zapret_off=zapret_off)
                self._report_guard(done)
            except Exception as exc:  # noqa: BLE001
                # Падение надзирателя раньше пропадало бесследно: без записи
                # в журнал «тишина» неотличима от «всё хорошо».
                self._log_throttled(
                    "guard-error:" + type(exc).__name__,
                    f"надзиратель не отработал: {type(exc).__name__}")
            finally:
                self.guard_at = time.time()
                self.guard_running = False
                self.busy.pop("guard", None)
                self.refresh_activity()
                self._signature = None
                self.update_icon()

        threading.Thread(target=worker, daemon=True, name="guard").start()
        return True

    def _note_verdict(self, verdict: str) -> None:
        """Уведомляет о переходах между ok, warn и fail."""
        previous = self._prev_verdict
        self._prev_verdict = verdict
        if not previous or previous == verdict or self.cfg.get("quiet_icon", True):
            return
        if verdict in ("warn", "fail") and previous == "ok":
            self.notify("Проверка: " + ("есть сбой" if verdict == "fail" else "есть замечания"))
        elif verdict == "fail" and previous == "warn":
            self.notify("Проверка: появился сбой")
        elif verdict == "warn" and previous == "fail":
            self.notify("Проверка: сбой снят, остались замечания")
        elif verdict == "ok" and previous == "fail":
            self.notify("Снова всё работает")

    # ---- уровень иконки ----------------------------------------------------
    _LEVEL_RANK = {"ok": 0, "degraded": 1, "down": 2}
    _LEVEL_WORDS = {"ok": "всё работает", "degraded": "требует внимания",
                    "down": "есть сбой"}

    def _reset_health(self) -> None:
        """Забывает отчёт: устаревший вердикт не переезжает на новое подключение.

        Уровень обнуляется, чтобы первая проба нового подключения применилась
        сразу, без гистерезиса и кулдауна от прежнего состояния.
        """
        self.health_report = {}
        self.health_at = 0.0
        self._level = ""
        self._level_candidate = ""
        self._level_hits = 0
        self._level_at = 0.0

    def _apply_tunnel_level(self, failures: int) -> None:
        """Быстрый уровень по отказу туннеля, не дожидаясь ``health.collect``.

        Две неудачи подряд — деградация, три — сбой; успех возвращает уровень
        свежего отчёта. Гистерезис остаётся в ``_apply_level``, здесь только
        повод пересчитать.
        """
        if failures >= 3:
            level, verdict = "down", "fail"
        elif failures >= 2:
            level, verdict = "degraded", "warn"
        else:
            report = self.health_report or {}
            try:
                minutes = max(1, int(self.cfg.get("health_minutes") or 10))
            except (TypeError, ValueError):
                minutes = 10
            if not report or time.time() - self.health_at > 2 * minutes * 60:
                return
            level = report_level(report) or "ok"
            verdict = str(report.get("verdict") or "ok")
        self._apply_level({"level": level, "verdict": verdict, "items": []})

    def _mark_service(self, item_id: str, state: str, detail: str = "") -> None:
        """Правит пункт последнего отчёта и пересчитывает уровень иконки.

        Отчёт живёт до следующего ``health.collect`` (10 минут по умолчанию),
        поэтому наблюдение сторожа (порт закрылся или снова слушает) пишется
        в него сразу: иначе панель и иконка показывают устаревшее «слушает».
        Уровень считается по всем пунктам заново и применяется через
        ``_apply_level`` — гистерезис и кулдаун остаются его заботой, поэтому
        красный VPN не позеленеет от того, что Telegram ожил.
        """
        report = dict(self.health_report or {})
        items = [dict(item) if isinstance(item, dict) else item
                 for item in (report.get("items") or [])]
        target = next((item for item in items
                       if isinstance(item, dict)
                       and str(item.get("id") or "") == item_id), None)
        if target is None:
            # Отчёта нет или в нём нет такого пункта: полный отчёт не выдумываем.
            return
        target["state"] = state
        target["detail"] = detail
        report["items"] = items
        report["verdict"] = health.verdict(items)
        report["level"] = health.level(items, self.cfg, dict(self.proxy or {}))
        self.health_report = report
        self._apply_level(report)

    def _apply_level(self, report: dict) -> None:
        """Уровень иконки с гистерезисом, чтобы одиночная проба не мигала.

        Смена не чаще раза в 60 с. Ухудшение принимается после двух одинаковых
        результатов, ``down`` — после трёх; улучшение — сразу.
        """
        self._note_verdict(str((report or {}).get("verdict") or "ok"))
        candidate = str((report or {}).get("level") or "ok")
        if candidate not in self._LEVEL_RANK:
            candidate = "ok"
        now = time.time()
        if self._level not in self._LEVEL_RANK:
            # Первый отчёт после старта показываем сразу, без накопления.
            self._level = candidate
            self._level_at = now
            self._level_candidate = ""
            self._level_hits = 0
            return
        if candidate == self._level:
            self._level_candidate = ""
            self._level_hits = 0
            return
        if candidate == self._level_candidate:
            self._level_hits += 1
        else:
            self._level_candidate = candidate
            self._level_hits = 1
        previous = self._level
        worse = self._LEVEL_RANK[candidate] > self._LEVEL_RANK[previous]
        need = (3 if candidate == "down" else 2) if worse else 1
        if self._level_at and now - self._level_at < 60:
            return
        if self._level_hits < need:
            return
        self._level = candidate
        self._level_at = now
        self._level_candidate = ""
        self._level_hits = 0
        reasons = self._level_reasons(candidate)
        text = "состояние: " + self._LEVEL_WORDS.get(candidate, candidate)
        if reasons:
            text += f" — {reasons}"
        activity.log(text, kind="ok" if candidate == "ok" else "warn")

    def _level_reasons(self, level: str) -> str:
        """Короткий список пунктов, из-за которых уровень не ``ok``."""
        items = list((self.health_report or {}).get("items") or [])
        names: list[str] = []
        for item in items:
            if not isinstance(item, dict):
                continue
            item_id = str(item.get("id") or "")
            state = str(item.get("state") or "")
            if item_id not in _LEVEL_LABELS or state not in ("bad", "warn"):
                continue
            if level == "down" and state != "bad":
                continue
            if (level != "down" and state == "bad"
                    and item_id not in _SECONDARY_LABELS):
                continue
            names.append(_LEVEL_LABELS[item_id])
        return ", ".join(names[:3])

    def _diagnose_note(self) -> str:
        """Строка диагноза для подсказки иконки: коротко и без секретов.

        Кэш живёт в ``diagnose`` (``CACHE_TTL``): второй, свой, здесь только
        добавлял бы рассинхрон. При ``ok`` строки нет — подсказка не должна
        повторять «всё работает».
        """
        try:
            data = diagnose.diagnose(
                self.health_report, dict(self.proxy or {}), self.cfg,
                history.summary())
        except Exception:  # noqa: BLE001
            # Диагноз — украшение подсказки: его сбой не должен ломать трей.
            data = {}
        if str(data.get("level") or "ok") != "ok":
            return str(data.get("title") or "")
        return ""

    def _level_title(self, level: str) -> str:
        """Подсказка уровня: причина и время последней проверки."""
        title = self._LEVEL_WORDS.get(level, "всё работает")
        reasons = self._level_reasons(level)
        if reasons:
            title = f"{title}: {reasons}"
        if self.health_at:
            try:
                stamp = time.strftime("%H:%M", time.localtime(self.health_at))
            except (ValueError, OSError, OverflowError):
                stamp = ""
            if stamp:
                title += f" · {stamp}"
        return title

    def _report_guard(self, done: list) -> None:
        """Сообщает о предупреждениях надзирателя; остальное он пишет в журнал."""
        if not done:
            return
        warning = next((item for item in done if item.get("kind") == "warn"), None)
        if warning is not None:
            text = str(warning.get("text") or "Надзиратель: замечание")
            self._notify_throttled("guard:" + text, text)

    def _maybe_health(self) -> None:
        if (self.updates_running or (self.busy or {}).get("updates")
                or (self.busy or {}).get("zapret")):
            return
        try:
            minutes = max(1, int(self.cfg.get("health_minutes") or 10))
        except (TypeError, ValueError):
            minutes = 10
        if not self.health_running and time.time() - self.health_at >= minutes * 60:
            # heal вместе с проверкой: надзиратель получает СВЕЖИЙ отчёт, а не
            # кэш двадцатиминутной давности (иначе переключал по устаревшим данным).
            self.run_health(heal=True)

    def _maybe_guard(self) -> None:
        if not self.cfg.get("guard_enabled", True):
            return
        if (self.busy or {}).get("zapret"):
            return
        try:
            minutes = max(1, int(self.cfg.get("guard_minutes") or 10))
        except (TypeError, ValueError):
            minutes = 10
        if not self.guard_running and time.time() - self.guard_at >= minutes * 60:
            self.run_guard()

    @staticmethod
    def _component_names(names) -> str:
        return ", ".join(updates.label(str(name)) for name in names)

    @staticmethod
    def _version_note(report: dict) -> str:
        """«Доступна версия X» — если у самой программы есть свежий релиз."""
        block = (report or {}).get("app") or {}
        latest = str(block.get("latest") or "")
        if not block.get("outdated") or not latest:
            return ""
        installed = str(block.get("installed") or "")
        return (f"Доступна версия {latest}"
                + (f" (установлена {installed})" if installed else ""))

    def open_release(self) -> bool:
        """Открывает страницу релиза в браузере. Exe сам не подменяем."""
        import webbrowser

        block = (self.updates_report or {}).get("app") or {}
        url = str(block.get("url") or updates.APP_RELEASES_URL)
        if not url.startswith("https://"):
            return False
        try:
            return bool(webbrowser.open(url))
        except Exception:  # noqa: BLE001
            return False

    def _update_message(self, result: dict, network_error: str = "") -> str:
        """Человеческий итог установки: что поставил, что обновил, что не вышло."""
        installed = list(result.get("installed") or [])
        updated = list(result.get("updated") or [])
        errors = list(result.get("errors") or [])
        warnings = list(result.get("warnings") or [])
        parts: list[str] = []
        if installed:
            parts.append("Установил: " + self._component_names(installed))
        if updated:
            parts.append("Обновил: " + self._component_names(updated))
        if errors:
            prefix = "Нет связи с GitHub: " if network_error else "Не удалось: "
            parts.append(prefix + "; ".join(errors)[:140])
        elif network_error and not (installed or updated):
            parts.append("нет связи с GitHub — обновления не проверены")
        elif not installed and not updated:
            parts.append("Всё уже актуально")
        message = ". ".join(parts)
        if warnings:
            message += " (" + "; ".join(warnings)[:160] + ")"
        return message

    def check_all(self, notify: bool = False) -> bool:
        """Проверяет обновления через GitHub (в фоне).

        С ``notify`` проверка не обрывается сообщением: если нашлись
        устаревшие/отсутствующие компоненты, сразу запускается установка
        (``update_everything``) — так же, как кнопка обновления в панели.
        """
        if self.updates_running:
            return False
        self.updates_running = True
        self.busy["updates"] = "проверяю обновления…"
        self._signature = None
        follow_up = False

        def worker() -> None:
            nonlocal follow_up
            try:
                report = updates.check_all(self.cfg, self.state)
                self.updates_report = report
                outdated = list(report.get("outdated") or [])
                missing = list(report.get("missing") or [])
                network_error = str(report.get("network_error") or "")
                version_note = self._version_note(report)
                parts: list[str] = []
                if outdated or missing:
                    parts.append("Обновления: "
                                 + self._component_names(outdated or missing))
                if version_note:
                    parts.append(version_note)
                if parts:
                    self.state["updates_note"] = ". ".join(parts)
                elif network_error:
                    self.state["updates_note"] = "нет связи с GitHub"
                else:
                    self.state.pop("updates_note", None)
                config.save_state(self.state)
                if notify:
                    if parts:
                        text = ". ".join(parts)
                        if outdated or missing:
                            text += ". Запускаю обновление…"
                            follow_up = True
                        self.notify(text)
                    elif network_error:
                        self.notify("нет связи с GitHub — обновления не проверены")
                    else:
                        self.notify("Обновлений нет")
            except Exception:  # noqa: BLE001
                pass
            finally:
                self.updates_running = False
                self.busy.pop("updates", None)
                self._signature = None
                self.update_icon()
                if follow_up:
                    # Флаги уже сняты — update_everything начнёт новую работу.
                    self.update_everything()

        threading.Thread(target=worker, daemon=True, name="updates").start()
        return True

    def _maybe_app_update(self) -> None:
        """Автопроверка релиза программы: раз в сутки и только в фоне.

        ``auto_check`` сам держит сутки по кэшу ``app_release.json``; часовая
        проверка здесь — чтобы долго работающий процесс не читал файл каждые
        5 секунд. UI не трогаем: снимок возьмёт блок из кэша.
        """
        now = time.time()
        if now - self._app_update_at < 3600:
            return
        self._app_update_at = now
        try:
            app_update.auto_check(on_result=self._note_app_update)
        except Exception:  # noqa: BLE001 - проверка версии не роняет цикл
            pass

    def _note_app_update(self, block: dict) -> None:
        """Итог автопроверки в журнал; тосты и панель не трогаем."""
        if not isinstance(block, dict) or not block.get("update_available"):
            return
        version = str(block.get("latest") or "").strip() or "?"
        activity.log(f"доступно обновление программы {version}", kind="ok")

    def _maybe_components_auto(self) -> None:
        """Проверка и обновление компонентов: раз в час и только в фоне.

        Доустанавливает отсутствующее и обновляет устаревшее; сеть и установка
        идут в отдельном потоке, чтобы цикл панели не ждал GitHub. Итог —
        одной строкой в журнал, сбой не роняет цикл.
        """
        if not self.cfg.get("auto_update_components", True):
            return
        if config.is_isolated():
            # В изолированном профиле автообновление не запускаем: даже
            # безопасная ветка скачивает в чужой каталог и логирует то, чего
            # этот экземпляр не устанавливал.
            self._log_throttled(
                "components-auto-isolated",
                "изолированный профиль: автообновление компонентов отключено")
            return
        now = time.time()
        if now - self._components_auto_at < 3600:
            return
        self._components_auto_at = now

        def worker() -> None:
            try:
                result = components_auto.auto(self.cfg)
                line = self._components_auto_line(result)
                kind = "ok" if line.startswith("компоненты обновлены") else "info"
                activity.log(line, kind=kind)
            except Exception as exc:  # noqa: BLE001 - фон не роняет цикл
                activity.log(
                    "компоненты: автообновление не удалось — "
                    f"{type(exc).__name__}: {exc}", kind="warn")

        threading.Thread(target=worker, daemon=True,
                         name="components-auto").start()

    @staticmethod
    def _components_auto_line(result: dict) -> str:
        """Одна строка итога: «компоненты обновлены: …» или «актуальны»."""
        items = [item for item in (result or {}).get("results") or []
                 if isinstance(item, dict)]
        changed = [item for item in items
                   if item.get("action") in ("updated", "installed")]
        if changed:
            parts: list[str] = []
            for item in changed:
                title = components_auto.TITLES.get(
                    str(item.get("id") or ""), str(item.get("id") or ""))
                version = str(item.get("version") or "").strip()
                latest = str(item.get("latest") or "").strip()
                if version and latest and version != latest:
                    parts.append(f"{title} {version} → {latest}")
                elif latest or version:
                    parts.append(f"{title} {latest or version}")
                else:
                    parts.append(title)
            return "компоненты обновлены: " + ", ".join(parts)
        failed = [item for item in items if not item.get("ok")]
        if failed:
            names = ", ".join(
                components_auto.TITLES.get(str(item.get("id") or ""),
                                           str(item.get("id") or ""))
                for item in failed)
            return "компоненты: не удалось обновить " + names
        return "компоненты актуальны"

    def update_everything(self) -> bool:
        """Проверяет обновления и ставит всё отсутствующее/устаревшее (в фоне)."""
        if self.updates_running:
            return False
        self.updates_running = True
        self.busy["updates"] = "проверяю обновления…"
        self._signature = None
        self.update_icon()

        def progress(stage: str, text: str, percent: int) -> None:
            self.busy["updates"] = text or "обновляю…"

        def worker() -> None:
            try:
                report = updates.check_all(self.cfg, self.state)
                self.updates_report = report
                outdated = list(report.get("outdated") or [])
                missing = list(report.get("missing") or [])
                network_error = str(report.get("network_error") or "")
                version_note = self._version_note(report)
                if outdated or missing:
                    self.busy["updates"] = "устанавливаю компоненты…"
                    result = updates.update_all(self.cfg, self.state, progress=progress)
                    message = self._update_message(
                        result, network_error or str(result.get("network_error") or ""))
                    try:
                        self.updates_report = updates.check_all(self.cfg, self.state)
                        version_note = self._version_note(self.updates_report)
                    except Exception:  # noqa: BLE001
                        pass
                    if version_note:
                        message += ". " + version_note
                elif network_error:
                    message = "нет связи с GitHub — обновления не проверены"
                elif version_note:
                    message = version_note + " — откройте страницу релиза"
                else:
                    message = "Обновления не найдены"
                activity.log(message)
                self.notify(message)
            except Exception as exc:  # noqa: BLE001
                self.notify(f"Обновление не удалось: {type(exc).__name__}")
            finally:
                self.updates_running = False
                self.busy.pop("updates", None)
                self.refresh_activity()
                config.save_state(self.state)
                self._signature = None
                self.update_icon()

        threading.Thread(target=worker, daemon=True, name="update-everything").start()
        return True

    def update_all(self) -> bool:
        """Обновляет компоненты и ядро Xray (в фоне)."""
        if self.updates_running:
            return False
        self.updates_running = True
        self.busy["updates"] = "обновляю компоненты…"
        self._signature = None

        def worker() -> None:
            try:
                result = updates.update_all(self.cfg, self.state)
                message = self._update_message(
                    result, str(result.get("network_error") or ""))
                self.notify(message)
                try:
                    self.updates_report = updates.check_all(self.cfg, self.state)
                except Exception:  # noqa: BLE001
                    pass
            except Exception as exc:  # noqa: BLE001
                self.notify(f"Обновление не удалось: {type(exc).__name__}")
            finally:
                self.updates_running = False
                self.busy.pop("updates", None)
                self.refresh_activity()
                self._signature = None
                self.refresh()

        threading.Thread(target=worker, daemon=True, name="update-all").start()
        return True

    # ---- обновление самой программы ------------------------------------------
    def app_update_status(self) -> dict:
        """Есть ли новый релиз программы: ``{available, current, latest}``."""
        block = (self.updates_report or {}).get("app") or {}
        return {
            "available": bool(block.get("outdated")),
            "current": updates.widget_version(),
            "latest": str(block.get("latest") or ""),
        }

    def update_app(self) -> bool:
        """Скачивает и применяет новый релиз, затем перезапускает трей (в фоне).

        Настройки и серверы в ``%APPDATA%\\bypass-tray`` не трогаются: архив
        накладывается на рабочее дерево, а перезапуск делает ``restart.ps1``.
        Выход штатный — тот же ``stop()``, что у пункта «Выход».
        """
        if self.updates_running:
            return False
        self.updates_running = True
        self.busy["updates"] = "обновление программы…"
        self._signature = None
        self.update_icon()

        def progress(stage: str, text: str, percent: int) -> None:
            self.busy["updates"] = text or "обновление программы…"

        def worker() -> None:
            restart = False
            try:
                result = updates.apply_app_update(progress)
                if result.get("ok"):
                    version = str(result.get("latest") or "")
                    activity.log("программа обновлена: " + (version or "новая версия"),
                                 kind="ok")
                    self.notify("Обновлено, перезапуск…")
                    helper = updates.write_restart_helper()
                    subprocess.Popen(
                        ["powershell", "-NoProfile", "-ExecutionPolicy",
                         "Bypass", "-File", str(helper),
                         "-ProcessId", str(os.getpid())],
                        creationflags=(subprocess.DETACHED_PROCESS
                                       | subprocess.CREATE_NEW_PROCESS_GROUP),
                        close_fds=True,
                    )
                    restart = True
                else:
                    message = ("Обновление не удалось: "
                               + str(result.get("error") or "?"))
                    activity.log(message, kind="warn")
                    self.notify(message)
            except Exception as exc:  # noqa: BLE001
                message = f"Обновление не удалось: {type(exc).__name__}"
                activity.log(message, kind="warn")
                self.notify(message)
            finally:
                self.updates_running = False
                self.busy.pop("updates", None)
                self._signature = None
                self.update_icon()
                if restart:
                    # Штатный выход: helper ждёт этот pid и запускает run.bat.
                    try:
                        self.stop()
                    except Exception:  # noqa: BLE001
                        pass

        threading.Thread(target=worker, daemon=True,
                         name="update-app").start()
        return True

    # ---- маршруты и подписка ----------------------------------------------
    def audit_routes(self) -> bool:
        """Аудит маршрутов: оверрайды сохраняются, живой туннель не рвётся."""
        if self.route_running:
            return False
        self.route_running = True
        self.busy["routes"] = "проверяю маршруты…"
        self._signature = None

        def worker() -> None:
            try:
                report = routes.audit(self.cfg)
                self.route_report = report
                applied = routes.apply_audit(report, self.cfg, reason="manual")
                changed = applied.get("changed") or []
                if changed:
                    activity.log("маршруты обновлены — применятся при следующем подключении")
                    self.notify(f"Маршруты: изменено {len(changed)}")
                elif applied.get("saved") is False:
                    # Запись не состоялась (например, файл повреждён): «нет
                    # изменений» здесь было бы неправдой.
                    self.notify(f"Маршруты не сохранены: {applied.get('error') or '?'}")
                else:
                    self.notify("Маршруты: изменений нет")
            except Exception as exc:  # noqa: BLE001
                self.notify(f"Аудит маршрутов не удался: {type(exc).__name__}")
            finally:
                self.route_running = False
                self.busy.pop("routes", None)
                self.refresh_activity()
                self._signature = None
                self.update_icon()

        threading.Thread(target=worker, daemon=True, name="routes").start()
        return True

    def plan_routes(self) -> dict:
        """Сухой прогон для диалога: что изменится. Ничего не пишет и не рвёт.

        Отчёт запоминается: если человек подтвердит, применяется именно он, а
        не результат второго аудита (сеть за это время могла ответить иначе).
        """
        report = routes.audit(self.cfg)
        self.route_report = report
        self.route_plan_report = report
        return routes.plan(self.cfg, result=report)

    def rollback_routes(self) -> bool:
        """Откат последнего изменения маршрутов — из панели."""
        if self.route_running:
            return False
        self.route_running = True
        self.busy["routes"] = "откатываю маршруты…"
        self._signature = None

        def worker() -> None:
            try:
                outcome = routes.rollback_last(self.cfg)
                if not outcome.get("ok"):
                    self.notify(f"Откат не удался: {outcome.get('error') or '?'}")
                else:
                    message = f"Маршруты откатил: {int(outcome.get('changed') or 0)}"
                    if outcome.get("restarted"):
                        message += " (прокси перезапущен)"
                    self.notify(message)
            except Exception as exc:  # noqa: BLE001
                self.notify(f"Откат не удался: {type(exc).__name__}")
            finally:
                self.route_running = False
                self.busy.pop("routes", None)
                self.refresh_activity()
                self._signature = None
                self.refresh()

        threading.Thread(target=worker, daemon=True, name="route-rollback").start()
        return True

    def apply_routes(self) -> bool:
        """Аудит и немедленное применение — с перезапуском Xray."""
        if self.route_running:
            return False
        self.route_running = True
        self.busy["routes"] = "применяю маршруты…"
        self._signature = None
        # Отчёт подтверждённого плана одноразовый.
        report = self.route_plan_report
        self.route_plan_report = None

        def worker() -> None:
            try:
                outcome = routes.apply_now(self.cfg, result=report)
                changed = int(outcome.get("changed") or 0)
                if changed:
                    message = f"Маршруты применены: {changed}"
                    if outcome.get("restarted"):
                        message += " (прокси перезапущен)"
                    activity.log(message)
                    self.notify(message)
                    if outcome.get("need_restart") and not outcome.get("restarted"):
                        # Оверрайды сохранены, но туннель остался прежним —
                        # применится при следующем подключении.
                        self._notify_throttled(
                            "routes",
                            "Маршруты сохранены, но прокси не перезапустился",
                        )
                elif outcome.get("saved") is False:
                    self.notify(f"Маршруты не применены: {outcome.get('error') or '?'}")
                else:
                    self.notify("Маршруты: изменений нет")
            except Exception as exc:  # noqa: BLE001
                self.notify(f"Маршруты не применились: {type(exc).__name__}")
            finally:
                self.route_running = False
                self.busy.pop("routes", None)
                self.refresh_activity()
                self._signature = None
                self.refresh()

        threading.Thread(target=worker, daemon=True, name="route-apply").start()
        return True

    def refresh_subscription(self) -> bool:
        """Перепроверяет серверы: свои конфиги и подписка, если она задана."""
        if self.busy.get("subscription"):
            return False
        self.busy["subscription"] = "обновляю серверы…"
        self._signature = None

        def worker() -> None:
            try:
                rows = xray.scan_servers()
                if rows:
                    self.servers = rows
                    activity.log(f"обновил список серверов: {len(rows)}", kind="ok")
                    self.refresh_activity()
                    self.notify(f"Серверы обновлены: {len(rows)}")
                else:
                    self.notify("Серверы не найдены: проверьте свои конфиги")
            except ValueError as exc:
                # Текст наш собственный («нет конфигов: …»): секретов в нём нет.
                self.notify(str(exc))
            except Exception as exc:  # noqa: BLE001
                self.notify(f"Серверы недоступны: {type(exc).__name__}")
            finally:
                self.busy.pop("subscription", None)
                self._signature = None
                self.update_icon()

        threading.Thread(target=worker, daemon=True, name="subscription").start()
        return True

    def refresh_servers(self, notify: bool = True) -> bool:
        """Обновляет список серверов из подписки (в фоне).

        В отличие от ``load_servers``, который лишь перечитывает кэш, здесь
        подписка скачивается заново. Ошибка сети/разбора не затирает старый
        ``xray-servers.json``; активный сервер не сбрасывается.
        """
        if self._servers_loading or self.busy.get("servers"):
            return False
        self._servers_loading = True
        self.busy["servers"] = "обновляю список серверов…"
        self._signature = None
        self.update_icon()

        def worker() -> None:
            ok = False
            try:
                # last_try фиксируем до запроса: неудача тоже считается
                # попыткой и не повторяется чаще раза в час.
                self.state["servers_last_try"] = time.time()
                result = xray.refresh_servers(self.cfg)
                if result.get("ok"):
                    rows = xray.cached_servers()
                    self.servers = rows
                    count = int(result.get("count") or len(rows))
                    activity.log(f"список серверов обновлён: {count}", kind="ok")
                    if notify:
                        self.notify(f"Серверы обновлены: {count}")
                    ok = True
                else:
                    message = ("список серверов не обновлён: "
                               + str(result.get("error") or "?"))
                    activity.log(message, kind="warn")
                    if notify:
                        self.notify(message)
            except Exception as exc:  # noqa: BLE001
                message = f"список серверов не обновлён: {type(exc).__name__}"
                activity.log(message, kind="warn")
                if notify:
                    self.notify(message)
            finally:
                self._servers_loading = False
                self.busy.pop("servers", None)
                config.save_state(self.state)
                self._signature = None
                self.refresh_activity()
                self.update_icon()
                if ok:
                    self.refresh()

        threading.Thread(target=worker, daemon=True,
                         name="servers-refresh").start()
        return True

    def _maybe_refresh_servers(self) -> None:
        """Раз в сутки обновляет список серверов; при ошибке — не чаще часа."""
        if self._servers_loading or self.busy.get("servers"):
            return
        now = time.time()
        age = now - xray.servers_at()
        if age < SERVER_REFRESH_HOURS * 3600:
            return
        try:
            last_try = float(self.state.get("servers_last_try") or 0.0)
        except (TypeError, ValueError):
            last_try = 0.0
        if last_try and now - last_try < SERVER_RETRY_SECONDS:
            return
        # Фоновый запуск без тоста: это плановая операция, не действие.
        self.refresh_servers(notify=False)

    def pick_best_server(self) -> bool:
        """Подбирает и включает лучший сервер."""
        if self._tun_live():
            # Автоподбор не знает, какой сервер выберет switch_server, и не
            # сможет заранее обновить антипетлю. В TUN — выбор из списка.
            self.notify("В режиме TUN выберите сервер в списке")
            return False
        if self.busy.get("servers") or self.busy.get("proxy"):
            return False
        self.busy["servers"] = "подбираю сервер…"
        self.pick_result = {"pending": True, "at": time.time()}
        self._signature = None

        def worker() -> None:
            try:
                result = xray.switch_server(set(), self.cfg)
                if result.get("ok"):
                    server = result.get("server") or {}
                    name = str(server.get("name") or server.get("host") or "")
                    self.server_selected = name
                    self.proxy = {**self.proxy, "busy": False, **xray.status()}
                    activity.log(f"подобрал лучший сервер: {name}", kind="ok")
                    self.notify(f"Сервер: {name}")
                    self.pick_result = {"ok": True, "server": name,
                                        "at": time.time()}
                else:
                    self.notify("Не удалось подобрать сервер")
                    self.pick_result = {
                        "ok": False,
                        "error": str(result.get("error")
                                     or "не удалось подобрать сервер"),
                        "at": time.time(),
                    }
            except Exception as exc:  # noqa: BLE001
                self.notify(f"Сервер не выбран: {type(exc).__name__}")
                self.pick_result = {
                    "ok": False,
                    "error": f"сервер не выбран: {type(exc).__name__}",
                    "at": time.time(),
                }
            finally:
                self.busy.pop("servers", None)
                self.refresh_activity()
                self._signature = None
                self.refresh()

        threading.Thread(target=worker, daemon=True, name="pick-server").start()
        return True

    # ---- поведение ---------------------------------------------------------
    def apply_theme(self, mode: str | None = None) -> None:
        """Применяет режим темы к открытой панели без перезапуска.

        Конфиг уже записан вызывающим (страница настроек) или читается здесь;
        сама панель перестраивается на месте.
        """
        mode = config.normalise_theme_mode(
            self.cfg.get("theme_mode") if mode is None else mode)
        self.panel.set_theme_mode(mode)

    def set_quiet(self, value: bool) -> None:
        """Тихий режим — только уведомления; цвет иконки от него не зависит."""
        self.cfg["quiet_icon"] = bool(value)
        config.save_config(self.cfg)
        self._signature = None
        self.update_icon()

    def set_guard(self, value: bool) -> None:
        self.cfg["guard_enabled"] = bool(value)
        config.save_config(self.cfg)
        self._signature = None

    def set_youtube_via_vpn(self, value: bool) -> None:
        """Включает/выключает принудительный YouTube/Discord через VPN."""
        value = bool(value)
        self.cfg["youtube_via_vpn"] = value
        config.save_config(self.cfg)
        applied = True
        if self.proxy.get("running"):
            applied = self.restart_proxy() is not False
        if not applied:
            message = ("YouTube через VPN: сохранено, применится при следующем "
                       "подключении")
        elif value:
            message = "YouTube/Discord: через VPN"
        else:
            message = "YouTube/Discord: напрямую под zapret"
        activity.log(message, kind="info")
        self.refresh_activity()
        self.notify(message)
        self._signature = None

    # ---- Droute ------------------------------------------------------------
    def _droute_port(self) -> int:
        try:
            return int(self.cfg.get("droute_socks_port") or 10819)
        except (TypeError, ValueError):
            return 10819

    def _droute_branch(self) -> str:
        value = str(self.cfg.get("droute_branch") or "stable").lower()
        return value if value in ("stable", "canary", "ptb") else "stable"

    def _droute_base(self) -> Path | None:
        branch = self._droute_branch()
        try:
            for base in droute.discord_bases():
                if droute.discord_branch(base) == branch:
                    return base
        except Exception:  # noqa: BLE001
            return None
        return None

    def _droute_report(self, result: dict, *, enabling: bool = True) -> None:
        result = result or {}
        action = str(result.get("action") or "")
        if result.get("ok"):
            if action == "present":
                text = "Droute: уже установлен"
            elif action == "uninstalled":
                text = "Droute: удалён"
            else:
                version = str(result.get("version") or "")
                text = "Droute: установлен" + (f" ({version})" if version else "")
            activity.log(text, kind="ok")
        elif action == "discord_absent":
            activity.log("Droute: Discord не установлен", kind="warn")
        else:
            activity.log(
                f"Droute: {action or 'ошибка'} — "
                f"{result.get('error') or 'неизвестная причина'}", kind="warn")
        self.refresh_activity()
        self._signature = None

    def set_droute_enabled(self, value: bool) -> bool:
        """Тумблер Droute: установить/удалить и сохранить намерение."""
        status.invalidate()
        value = bool(value)
        self._signature = None
        port = self._droute_port()
        branch = self._droute_branch()
        if not value:
            # Выключение — намерение пользователя фиксируем сразу.
            self.cfg["droute_enabled"] = False
            config.save_config(self.cfg)

        def close() -> None:
            actions.stop_discord()

        def reopen() -> None:
            actions.restart_discord(False, port)

        def action() -> dict:
            if value:
                result = droute.ensure(
                    port, branch, close_discord_cb=close, reopen_cb=reopen)
            else:
                result = droute.uninstall(
                    branch, close_discord_cb=close, reopen_cb=reopen)
            if value:
                # Флаг включаем только по факту успешной установки.
                self.cfg["droute_enabled"] = bool(result.get("ok"))
                config.save_config(self.cfg)
            self._droute_report(result, enabling=value)
            return result

        text = "включаю Droute…" if value else "выключаю Droute…"
        return self._run_action_busy("droute", text, action)

    def install_droute(self) -> bool:
        """Ручная установка/переустановка Droute."""
        port = self._droute_port()
        branch = self._droute_branch()

        def close() -> None:
            actions.stop_discord()

        def reopen() -> None:
            actions.restart_discord(False, port)

        def action() -> dict:
            result = droute.install(
                branch, port, close_discord_cb=close, reopen_cb=reopen)
            self._droute_report(result)
            return result

        return self._run_action_busy("droute", "устанавливаю Droute…", action)

    def remove_droute(self) -> bool:
        """Ручное удаление Droute."""
        port = self._droute_port()
        branch = self._droute_branch()

        def close() -> None:
            actions.stop_discord()

        def reopen() -> None:
            actions.restart_discord(False, port)

        def action() -> dict:
            result = droute.uninstall(
                branch, close_discord_cb=close, reopen_cb=reopen)
            if result.get("ok"):
                self.cfg["droute_enabled"] = False
                config.save_config(self.cfg)
            self._droute_report(result)
            return result

        return self._run_action_busy("droute", "удаляю Droute…", action)

    def _droute_startup_check(self) -> None:
        """Тихая проверка установки Droute при старте (без повторов ошибок)."""
        if not (self.cfg or {}).get("droute_enabled"):
            return
        if self.busy.get("droute"):
            return
        base = self._droute_base()
        if base is None:
            return
        port = self._droute_port()
        try:
            if (droute.installed(base)
                    and droute.configured_port() == port):
                return
            result = droute.ensure(
                port, self._droute_branch(),
                close_discord_cb=lambda: actions.stop_discord(),
                reopen_cb=lambda: actions.restart_discord(False, port))
        except Exception as exc:  # noqa: BLE001
            if not self._droute_warned:
                self._droute_warned = True
                activity.log(f"Droute: стартовая проверка не удалась: {exc}",
                             kind="warn")
            return
        if result.get("ok"):
            activity.log("Droute: установлен при старте", kind="info")
            self.refresh_activity()
            self._signature = None
        elif not self._droute_warned:
            self._droute_warned = True
            activity.log(
                f"Droute: не установлен — "
                f"{result.get('error') or result.get('action') or '?'}",
                kind="warn")

    def _maybe_droute_startup(self) -> None:
        if self._droute_checked:
            return
        if config.is_isolated():
            # Droute ставит файлы в каталог игры и значения в реестр.
            self._droute_checked = True
            return
        if self.busy.get("droute"):
            # Не запускаем второй ensure параллельно ручному действию.
            return
        self._droute_checked = True
        if not (self.cfg or {}).get("droute_enabled"):
            return
        threading.Thread(target=self._droute_startup_check, daemon=True,
                         name="droute-startup").start()

    # ---- игра (WARNO) через Droute -----------------------------------------
    def _game_dirs(self) -> list[Path]:
        """Каталоги боевого WARNO.exe; пусто — игра не найдена."""
        try:
            return actions.game_build_dirs(self.cfg)
        except Exception:  # noqa: BLE001
            return []

    def _game_backup(self) -> dict:
        """Бэкап прежних значений реестра Droute, снятый при включении."""
        try:
            value = config.load_state().get("droute_game_backup")
        except Exception:  # noqa: BLE001
            return {}
        return value if isinstance(value, dict) else {}

    def _save_game_backup(self, backup: dict) -> None:
        try:
            state = config.load_state()
            state["droute_game_backup"] = backup if isinstance(backup, dict) else {}
            config.save_state(state)
        except Exception:  # noqa: BLE001
            pass

    def _rebuild_xray_for_game(self) -> bool:
        """Пересобирает Xray: флаг ``droute_game_enabled`` читает ``_start``."""
        if not isinstance(getattr(self, "proxy", None), dict):
            return False
        if self.proxy.get("busy") or not self.proxy.get("running"):
            return False
        try:
            result = xray.restart(self.cfg)
        except Exception as exc:  # noqa: BLE001
            activity.log(f"Xray не пересобрался для игры: {exc}", kind="warn")
            self.refresh_activity()
            return False
        if not result.get("ok"):
            activity.log(
                "Xray не пересобрался для игры: "
                + str(result.get("error") or "?"), kind="warn")
            self.refresh_activity()
            return False
        try:
            self.proxy = {**self.proxy, **xray.status()}
        except Exception:  # noqa: BLE001
            pass
        return True

    def _install_game_pair(self, dirs: list[Path], port: int) -> dict:
        """Кладёт пару Droute в каждый каталог игры; при сбое убирает всё."""
        source = droute.ensure_pair_source(port, self._droute_branch())
        if not source.get("ok"):
            return {"ok": False,
                    "error": str(source.get("error") or "нет пары Droute")}
        pair_dir = str(source.get("dir") or "") or None
        failed: list[str] = []
        for directory in dirs:
            result = droute.install_into(directory, pair_dir)
            if not result.get("ok"):
                failed.append(f"{directory}: {result.get('error')}")
        if failed:
            # Половинчатая пара не даёт игре запуститься — убираем целиком.
            for directory in dirs:
                droute.uninstall_from(directory)
            return {"ok": False, "error": "; ".join(failed)}
        return {"ok": True, "version": str(source.get("version") or "")}

    def set_game_enabled(self, value: bool) -> bool:
        """Тумблер «игра через VPN»: пара Droute в игру + правило proxy."""
        value = bool(value)
        self._signature = None
        port = self._droute_port()
        if value and not self.proxy.get("running"):
            # Без живого туннеля файлы в игру не кладём: игра пойдёт в мёртвый
            # SOCKS и зависнет на коннектах.
            text = "игра через VPN: сначала подключите VPN"
            activity.log(text, kind="warn")
            self.refresh_activity()
            self.notify(text)
            return False
        dirs = self._game_dirs()
        if value and not dirs:
            text = ("игра через VPN: WARNO не найдена — задайте путь "
                    "в настройках (game_exe)")
            activity.log(text, kind="warn")
            self.refresh_activity()
            self.notify(text)
            return False

        def action() -> dict:
            if value:
                return self._enable_game(port, dirs)
            return self._disable_game(dirs, port)

        text = ("включаю игру через VPN…" if value
                else "выключаю игру через VPN…")
        return self._run_action_busy("droute_game", text, action)

    def _enable_game(self, port: int, dirs: list[Path]) -> dict:
        """Ставит пару в игру, пишет реестр Droute и пересобирает Xray."""
        actions.stop_game()
        installed = self._install_game_pair(dirs, port)
        if not installed.get("ok"):
            activity.log("игра через VPN: " + str(installed.get("error") or "?"),
                         kind="warn")
            self.refresh_activity()
            return installed
        settings = droute.write_settings("127.0.0.1", port)
        if not settings.get("ok"):
            for directory in dirs:
                droute.uninstall_from(directory)
            activity.log(
                "игра через VPN: реестр не записан — "
                + str(settings.get("error") or "?"), kind="warn")
            self.refresh_activity()
            return {"ok": False, "error": str(settings.get("error") or "")}
        self._save_game_backup(settings.get("backup") or {})
        self.cfg["droute_game_enabled"] = True
        config.save_config(self.cfg)
        rebuilt = self._rebuild_xray_for_game()
        text = (f"игра через VPN: пара Droute в {len(dirs)} каталог(ах), "
                f"порт {port}")
        if not rebuilt:
            text += " (Xray пересоберётся при следующем подключении)"
        activity.log(text, kind="ok")
        self.refresh_activity()
        self._signature = None
        return {"ok": True, "version": installed.get("version", "")}

    def _disable_game(self, dirs: list[Path], port: int) -> dict:
        """Убирает пару из игры и возвращает прежние настройки Droute."""
        actions.stop_game()
        for directory in dirs:
            droute.uninstall_from(directory)
        restored = droute.restore_settings(self._game_backup() or None)
        self._save_game_backup({})
        self.cfg["droute_game_enabled"] = False
        config.save_config(self.cfg)
        rebuilt = self._rebuild_xray_for_game()
        text = "игра через VPN: выключено"
        if not restored.get("ok"):
            text += (" (реестр не восстановлен: "
                     + str(restored.get("error") or "?") + ")")
        elif not rebuilt:
            text += " (Xray пересоберётся при следующем подключении)"
        activity.log(text, kind="info" if restored.get("ok") else "warn")
        self.refresh_activity()
        self._signature = None
        return {"ok": bool(restored.get("ok"))}

    def update_game_files(self) -> bool:
        """Ручное обновление пары Droute в каталогах игры."""
        dirs = self._game_dirs()
        if not dirs:
            text = "игра через VPN: WARNO не найдена"
            activity.log(text, kind="warn")
            self.refresh_activity()
            self.notify(text)
            return False

        def action() -> dict:
            actions.stop_game()
            result = self._install_game_pair(dirs, self._droute_port())
            if result.get("ok"):
                version = str(result.get("version") or "")
                activity.log("игра через VPN: файлы обновлены"
                             + (f" ({version})" if version else ""), kind="ok")
            else:
                activity.log(
                    "игра через VPN: обновление не удалось — "
                    + str(result.get("error") or "?"), kind="warn")
            self.refresh_activity()
            self._signature = None
            return result

        return self._run_action_busy("droute_game", "обновляю файлы игры…",
                                     action)

    def _game_startup_check(self) -> None:
        """Тихая проверка при старте: пара на месте и порт тот, что нужен."""
        dirs = self._game_dirs()
        if not dirs:
            return
        port = self._droute_port()
        missing = [directory for directory in dirs
                   if not droute.installed_into(directory)]
        try:
            port_ok = droute.settings_port() == port
        except Exception:  # noqa: BLE001
            port_ok = False
        if not missing and port_ok:
            return
        if missing:
            cached = droute.cached_pair()
            if cached is None:
                if not self._game_warned:
                    self._game_warned = True
                    activity.log("игра через VPN: кэш Droute пропал — "
                                 "включите режим заново", kind="warn")
                    self.refresh_activity()
                return
            restored = 0
            for directory in missing:
                if droute.install_into(directory, cached).get("ok"):
                    restored += 1
            if restored:
                activity.log(
                    f"игра через VPN: файлы восстановлены в {restored} "
                    "каталог(ах)", kind="info")
                self.refresh_activity()
                self._signature = None
        if not port_ok:
            result = droute.write_settings("127.0.0.1", port)
            if result.get("ok"):
                if not self._game_backup():
                    self._save_game_backup(result.get("backup") or {})
                activity.log(f"игра через VPN: порт Droute → {port}",
                             kind="info")
                self.refresh_activity()

    def _maybe_game_startup(self) -> None:
        if self._game_checked:
            return
        if config.is_isolated():
            # Игра через Droute — снова файлы в каталоге игры и реестр.
            self._game_checked = True
            return
        if self.busy.get("droute_game"):
            # Ручное действие идёт — не трогаем файлы параллельно.
            return
        self._game_checked = True
        if not (self.cfg or {}).get("droute_game_enabled"):
            return
        threading.Thread(target=self._game_startup_check, daemon=True,
                         name="game-startup").start()

    # ---- полный туннель (TUN) ----------------------------------------------
    def _tun_snapshot(self) -> dict:
        """Что было с zapret и системным прокси до включения TUN."""
        try:
            value = config.load_state().get("tun_snapshot")
        except Exception:  # noqa: BLE001
            return {}
        return value if isinstance(value, dict) else {}

    def _save_tun_snapshot(self, snapshot: dict) -> None:
        try:
            state = config.load_state()
            state["tun_snapshot"] = snapshot if isinstance(snapshot, dict) else {}
            config.save_state(state)
        except Exception:  # noqa: BLE001
            pass

    def _restore_tun_snapshot(self, snapshot: dict) -> None:
        """Возвращает системный прокси и zapret, какими они были до TUN."""
        if not snapshot:
            return
        try:
            port = int(snapshot.get("proxy_port")
                       or self.cfg.get("xray_port") or xray.DEFAULT_PORT)
        except (TypeError, ValueError):
            port = xray.DEFAULT_PORT
        if snapshot.get("proxy"):
            try:
                if not xray.system_proxy_enabled():
                    xray.set_system_proxy(True, port)
            except Exception as exc:  # noqa: BLE001
                activity.log(f"TUN: системный прокси не восстановлен: {exc}",
                             kind="warn")
        if snapshot.get("zapret"):
            try:
                self.refresh()
                if not (self.status.get("zapret") or {}).get("running"):
                    if (self.status.get("zapret") or {}).get("as_service"):
                        actions.control_service("start")
                    else:
                        actions.start_zapret(self.cfg)
                    activity.log("TUN: zapret снова запущен", kind="info")
            except Exception as exc:  # noqa: BLE001
                activity.log(f"TUN: zapret не восстановлен: {exc}", kind="warn")

    def set_tun_enabled(self, enabled: bool) -> bool:
        """Тумблер «Полный туннель»: порядок старта/стопа и откат.

        Включение: остановить zapret (WinDivert конфликтует с wintun) →
        снять системный прокси → поднять Xray с правилом DNS из TUN →
        запустить tun2socks. Любая неудача возвращает прокси и zapret.
        Выключение: снять TUN, затем вернуть прокси/zapret из снимка.
        """
        status.invalidate()
        enabled = bool(enabled)
        if self.busy.get("tun"):
            return False
        active = bool(tun.status().get("running"))
        if enabled == active:
            # Состояние уже нужное: только запоминаем намерение.
            if bool(self.cfg.get("tun_enabled")) != enabled:
                self.cfg["tun_enabled"] = enabled
                config.save_config(self.cfg)
            return True
        if enabled and not status.is_admin():
            text = ("Полный туннель требует прав администратора. "
                    "Перезапустите bypass-tray от имени администратора.")
            activity.log(text, kind="warn")
            self.refresh_activity()
            self.notify(text)
            return False
        snapshot = {
            "zapret": bool((self.status.get("zapret") or {}).get("running")),
            "proxy": bool(xray.system_proxy_enabled()),
            "proxy_port": int(self.proxy.get("port")
                              or self.cfg.get("xray_port")
                              or xray.DEFAULT_PORT),
        }

        def action() -> dict:
            if enabled:
                return self._enable_tun(snapshot)
            return self._disable_tun()

        text = ("включаю полный туннель…" if enabled
                else "выключаю полный туннель…")
        return self._run_action_busy("tun", text, action)

    def _restore_normal_xray(self) -> None:
        """Пересобирает Xray в обычном режиме, чтобы TUN-конфиг не залип.

        После выключения TUN или неудачного включения в ``xray-config.json``
        не должен остаться ``first_outbound=proxy``: иначе при
        ``tun_enabled=False`` весь трафик всё равно уйдёт в VPN.
        """
        self.cfg["tun_enabled"] = False
        try:
            if not xray.is_running() or not xray.config_is_full_tunnel():
                return
            result = xray.restart(self.cfg)
            if not result.get("ok"):
                activity.log(
                    "TUN: обычный конфиг Xray не пересобран: "
                    + str(result.get("error") or "?"), kind="warn")
        except Exception as exc:  # noqa: BLE001
            activity.log(f"TUN: обычный конфиг Xray не пересобран: {exc}",
                         kind="warn")

    def _enable_tun(self, snapshot: dict) -> dict:
        """Тело включения TUN — выполняется в фоновом потоке.

        Сначала сервер обязан пройти глубокую проверку через обычный прокси.
        Только после этого трогаем zapret, системный прокси и ядро: иначе
        мёртвый сервер оставлял весь ПК без сети.
        """
        self.cfg["tun_enabled"] = False
        try:
            if not xray.is_running() or xray.config_is_full_tunnel():
                result = (xray.restart(self.cfg) if xray.is_running()
                          else xray.start(self.cfg))
                if not result.get("ok"):
                    raise RuntimeError(
                        "Xray не запустился в обычном режиме: "
                        + str(result.get("error") or "?"))
                xray.wait_ready(timeout=6.0)
        except RuntimeError:
            raise
        except Exception as exc:  # noqa: BLE001
            raise RuntimeError(
                f"не пересобрать Xray в обычном режиме: {exc}") from exc

        server, info = xray.pick_verified_server(self.cfg, timeout=8.0)
        if server is None:
            self.cfg["tun_enabled"] = False
            text = "нет доступных серверов, TUN не включён"
            detail = str(info.get("error") or "").strip()
            activity.log(text + (f": {detail}" if detail else ""), kind="warn")
            self.notify(text)
            raise RuntimeError(text)

        try:
            actions.stop_zapret(self.cfg)
        except Exception as exc:  # noqa: BLE001
            raise RuntimeError(f"не остановить zapret: {exc}") from exc
        try:
            xray.set_system_proxy(False, int(snapshot.get("proxy_port")
                                             or xray.DEFAULT_PORT))
        except Exception as exc:  # noqa: BLE001
            activity.log(f"TUN: системный прокси не снят: {exc}", kind="warn")
        # Правило «порт 53 → dns» собирается по cfg, поэтому флаг ставим до
        # запуска ядра; в файл он попадёт только после успеха.
        self.cfg["tun_enabled"] = True
        if xray.is_running():
            result = xray.restart(self.cfg)
        else:
            result = xray.start(self.cfg)
        if not result.get("ok"):
            self.cfg["tun_enabled"] = False
            self._restore_tun_snapshot(snapshot)
            self._restore_normal_xray()
            raise RuntimeError("Xray не запустился: "
                               + str(result.get("error") or "?"))
        try:
            self.proxy = {**self.proxy, **xray.status()}
        except Exception:  # noqa: BLE001
            pass
        started = tun.start(self.cfg)
        if not started.get("ok"):
            self.cfg["tun_enabled"] = False
            self._restore_tun_snapshot(snapshot)
            self._restore_normal_xray()
            raise RuntimeError(str(started.get("error") or "TUN не включился"))
        # Даём маршрутам/ядру прогреться: сразу после старта verify может
        # упасть по таймауту, хотя туннель уже поднят.
        time.sleep(2.0)
        try:
            engine_alive = bool(tun.status().get("running"))
        except Exception:  # noqa: BLE001
            engine_alive = False

        def rollback(message: str) -> None:
            try:
                tun.stop()
            except Exception:  # noqa: BLE001
                pass
            self.cfg["tun_enabled"] = False
            self._restore_tun_snapshot(snapshot)
            self._restore_normal_xray()
            activity.log(message, kind="warn")
            self.notify(message)
            raise RuntimeError(message)

        if not engine_alive:
            rollback("tun2socks не запустился после старта")
        # Мягкая контрольная проверка: до трёх попыток.
        probe: dict = {"ok": False}
        for attempt in range(3):
            probe = xray.verify(timeout=6.0)
            if probe.get("ok"):
                break
            if attempt < 2:
                time.sleep(2.0)
        if not probe.get("ok"):
            # verify мог не пройти из-за прогрева/маршрута проверки. Грубая
            # проверка связи через локальный прокси: любой HTTP-статус значит,
            # что туннель реально работает — тогда TUN не откатываем.
            if self._tun_proxy_alive():
                activity.log("контрольная передача не прошла, но туннель поднят",
                             kind="warn")
            else:
                rollback("TUN не отвечает: "
                         + str(probe.get("error")
                               or "проверка передачи не прошла"))
        self._save_tun_snapshot(snapshot)
        if not config.save_config(self.cfg):
            activity.log("TUN включён, но флаг не сохранён в config.json",
                         kind="warn")
        activity.log("полный туннель включён: zapret и системный прокси "
                     "сняты", kind="ok")
        self.refresh_activity()
        self._signature = None
        # Сразу пересобираем отчёт: в режиме TUN zapret и tgws намеренно
        # выключены, и старый вердикт в панели не должен пугать «требует
        # внимания». Без этого панель показывала бы снимок до включения.
        self._reset_health()
        self.run_health()
        return started

    def _tun_proxy_alive(self, timeout: float = 8.0) -> bool:
        """Грубая проверка связи через локальный прокси: любой HTTP-статус.

        Нужна, когда глубокая передача после старта TUN не прошла: если
        прокси отвечает, туннель рабочий, и откатывать его нельзя.
        """
        try:
            port = int(self.proxy.get("port")
                       or self.cfg.get("xray_port") or xray.DEFAULT_PORT)
        except (TypeError, ValueError):
            port = xray.DEFAULT_PORT
        proxy = f"http://127.0.0.1:{port}"
        opener = urllib.request.build_opener(urllib.request.ProxyHandler({
            "http": proxy, "https": proxy}))
        try:
            with opener.open("https://example.com", timeout=timeout) as response:
                response.read(64)
            return True
        except urllib.error.HTTPError:
            return True
        except Exception:  # noqa: BLE001
            return False

    def _disable_tun(self) -> dict:
        """Тело выключения: снять TUN и вернуть прежние прокси/zapret."""
        result = tun.stop()
        if not result.get("ok"):
            detail = "; ".join(
                str(item) for item in (result.get("failures") or []) if item
            ) or str(result.get("error") or "неизвестная причина")
            text = "TUN не снят: " + detail
            activity.log(text, kind="warn")
            self.refresh_activity()
            # Флаг оставляем включённым: маршруты/адаптер ещё на месте, и
            # повтор/надзиратель должны иметь право доделать снятие.
            self._signature = None
            raise RuntimeError(text)
        snapshot = self._tun_snapshot()
        self._restore_tun_snapshot(snapshot)
        self._save_tun_snapshot({})
        self.cfg["tun_enabled"] = False
        if not config.save_config(self.cfg):
            activity.log("TUN выключен, но флаг не сохранён в config.json",
                         kind="warn")
        # Ядро осталось собрано в TUN-стиле: пересобираем обычный конфиг,
        # иначе first_outbound=proxy сохраняется при tun_enabled=False.
        self._restore_normal_xray()
        activity.log("полный туннель выключен", kind="info")
        self.refresh_activity()
        self._signature = None
        # Перепроверяем сервисы под обычный режим: снимок из TUN больше не
        # соответствует реальности (zapret/прокси снова включены).
        self._reset_health()
        self.run_health()
        return result

    def _maybe_tun_startup(self) -> None:
        """Один раз после старта поднимает TUN, если он включён в конфиге."""
        if self._tun_checked:
            return
        if config.is_isolated():
            # TUN меняет системные маршруты и адаптер — общее состояние машины.
            self._tun_checked = True
            return
        if self.busy.get("tun"):
            return
        self._tun_checked = True
        if not (self.cfg or {}).get("tun_enabled"):
            return
        if tun.status().get("running"):
            return
        if not status.is_admin():
            text = ("TUN включён в настройках, но приложение запущено без прав "
                    "администратора — туннель не поднят")
            activity.log(text, kind="warn")
            self.refresh_activity()
            self._notify_throttled("tun-admin", text, hours=6.0)
            return
        self.set_tun_enabled(True)

    def is_autostart(self) -> bool:
        try:
            return autostart.is_enabled()
        except Exception:  # noqa: BLE001
            return False

    def set_autostart(self, value: bool) -> bool:
        """Включает/выключает автозапуск; конфиг меняется оптимистично.

        Ярлык создаёт PowerShell, а это медленно. Тумблер не должен отскакивать:
        cfg пишем сразу, а при отказе PowerShell откатываем и сообщаем.
        """
        if self.busy.get("autostart"):
            return False
        value = bool(value)
        previous = bool(self.cfg.get("autoconnect"))
        self.cfg["autoconnect"] = value
        config.save_config(self.cfg)
        self.busy["autostart"] = "меняю автозапуск…"
        self._signature = None

        def worker() -> None:
            try:
                ok = autostart.enable() if value else autostart.disable()
            except Exception:  # noqa: BLE001
                ok = False
            if ok:
                activity.log(("включил" if value else "выключил") + " автозапуск")
                self.refresh_activity()
            else:
                self.cfg["autoconnect"] = previous
                config.save_config(self.cfg)
                self.notify("Не удалось изменить автозапуск")
            self.busy.pop("autostart", None)
            self._signature = None
            self.update_icon()

        threading.Thread(target=worker, daemon=True, name="autostart").start()
        return True

    # ---- запуск компонентов из панели -------------------------------------
    def _run_action_busy(self, key: str, text: str, fn, *args,
                         after=None, silent_errors: bool = False) -> bool:
        if self.busy.get(key):
            return False
        self.busy[key] = text
        self._signature = None

        def worker() -> None:
            ok = True
            try:
                try:
                    fn(*args)
                except Exception as exc:  # noqa: BLE001
                    ok = False
                    # Отказ UAC/службы должен остаться в журнале панели: тост
                    # Windows молча подавляется фокус-ассистом.
                    activity.log(f"{text} не удалось: {exc}", kind="warn")
                    self.refresh_activity()
                    if not silent_errors:
                        self.notify(str(exc))
                if ok and after is not None:
                    # busy не снимаем до конца after(): глубокая проба и
                    # перезапуск Xray не должны пускать второй тумблер.
                    self.refresh()
                    try:
                        after()
                    except Exception as exc:  # noqa: BLE001
                        activity.log(f"{text} проверка не удалась: {exc}",
                                     kind="warn")
            finally:
                self.busy.pop(key, None)
                self._signature = None
                self.refresh()

        threading.Thread(target=worker, daemon=True, name=f"action-{key}").start()
        return True

    def _direct_stream_states(self) -> dict[str, str]:
        """Проверяет YouTube/Discord напрямую, без учёта VPN-режима."""
        timeout = 5.0
        return {
            "youtube": str(health._check_youtube(
                {}, {"running": False}, timeout).get("state") or ""),
            "discord": str(health._check_discord(
                {}, {"running": False}, timeout).get("state") or ""),
        }

    def _refresh_after_route_change(self) -> None:
        self._signature = None
        proxy = getattr(self, "proxy", None)
        if isinstance(proxy, dict):
            try:
                self.proxy = {**proxy, **xray.status()}
            except Exception:  # noqa: BLE001
                pass
        refresh = getattr(self, "refresh_activity", None)
        if callable(refresh):
            refresh()
        update = getattr(self, "update_icon", None)
        if callable(update):
            update()

    def _discord_proxy_port(self) -> int:
        try:
            return int(self.proxy.get("port") or 10818)
        except (TypeError, ValueError):
            return 10818

    def _switch_discord(self, via_proxy: bool) -> None:
        """Перезапускает Discord с прокси (или без) при переключении zapret."""
        if strategy.trial_active() or bool(
                (getattr(self, "sweep", None) or {}).get("running")):
            # Перебор сам гасит/поднимает zapret: рестарт Discord здесь дал бы
            # второй обрыв, в том числе голосового звонка.
            return
        if not (self.cfg or {}).get("discord_switch_on_zapret", False):
            return
        port = self._discord_proxy_port()
        try:
            if not actions.discord_pids():
                return
            forced = actions.discord_forced_proxy()
            if via_proxy == forced:
                return
            result = actions.restart_discord(via_proxy, port)
        except Exception as exc:  # noqa: BLE001
            activity.log(f"Discord не перезапустился: {exc}", kind="warn")
            return
        if result.get("ok"):
            text = ("Discord перезапущен через VPN (zapret выключен)"
                    if via_proxy else
                    "Discord перезапущен напрямую (zapret включён)")
            activity.log(text, kind="ok")
        elif result.get("action") != "absent":
            activity.log(
                f"Discord не перезапустился: {result.get('action') or '?'}",
                kind="warn")
        self.refresh_activity()

    def _verify_tunnel_after_restart(self, result: dict, reason: str) -> None:
        """После рестарта Xray проверяет туннель и меняет мёртвый сервер.

        ``restart`` поднимает ядро на том же сервере: если он проходит TCP, но
        REALITY-хендшейк оборван, порт открыт, а туннель мёртв. Поэтому — запрос
        через прокси, а при провале — ``switch_server``: он выбирает сервер,
        который доказал живость тем же запросом (TCP-открытый не в счёт).
        Без ``port`` в ответе (заглушка/сбой) проверять нечего.

        Текущий сервер берём из ``result`` (``restart``/``_start`` отдают
        фактический ``server``), ``xray.status()`` — только запасной источник:
        ``self.proxy`` мог устареть, и тогда исключение не сработало бы.
        Бюджет здесь короткий (2 кандидата, без повторного чтения подписки):
        это реакция на рестарт, а не полный перебор.
        """
        if not isinstance(result, dict) or not result.get("ok") or not result.get("port"):
            return
        if self._tun_live():
            # В TUN автосмена запрещена: антипетля под новый сервер не
            # обновится, и выход Xray попадёт в собственный туннель.
            return
        try:
            probe = xray.verify(target=xray.TUNNEL_VERIFY_TARGET, timeout=5.0)
        except Exception as exc:  # noqa: BLE001
            probe = {"ok": False, "error": type(exc).__name__}
        if probe.get("ok"):
            return
        failed = set(getattr(self, "_failed_servers", set()))
        current_server = result.get("server")
        if not isinstance(current_server, dict) or not current_server:
            try:
                current_server = xray.status()
            except Exception:  # noqa: BLE001
                current_server = {}
        current = {str(current_server.get(key) or "")
                   for key in ("host", "name", "server")} - {""}
        try:
            switched = xray.switch_server(failed | current, self.cfg,
                                          limit=2, rescan=False, timeout=5.0)
        except Exception as exc:  # noqa: BLE001
            switched = {"ok": False, "error": str(exc)}
        if switched.get("ok"):
            server = switched.get("server") or {}
            name = str(server.get("name") or server.get("host") or "другой")
            self.server_selected = str(server.get("name") or "")
            self._reset_health()
            activity.log(f"{reason}: сервер заменён на проверенный ({name})",
                         kind="ok")
            self.proxy = {**self.proxy, "busy": False, **xray.status()}
        else:
            activity.log(
                f"{reason}: туннель не поднялся, рабочий сервер не найден: "
                + str(switched.get("error") or "?"), kind="warn")
        self.refresh_activity()

    def _rebuild_xray_for_discord(self, via_proxy: bool) -> bool:
        """Пересобирает конфиг Xray ради правила droute (proxy/direct)."""
        if self.proxy.get("busy") or not self.proxy.get("running"):
            return False
        try:
            result = xray.restart(self.cfg, discord_via_proxy=via_proxy)
        except Exception as exc:  # noqa: BLE001
            activity.log(f"Xray не пересобрался для Droute: {exc}", kind="warn")
            return False
        if not result.get("ok"):
            activity.log(
                "Xray не пересобрался для Droute: "
                + str(result.get("error") or "?"), kind="warn")
            return False
        self._verify_tunnel_after_restart(result, "перезапуск Xray")
        return True

    def _after_zapret_stopped(self) -> None:
        """B: после ручного выключения zapret уводит сломанные сервисы в VPN."""
        if not isinstance(getattr(self, "proxy", None), dict):
            return
        if self.proxy.get("busy") or not self.proxy.get("running"):
            # VPN ещё не поднят: попробуем позже, когда туннель появится.
            self._zapret_off_pending = True
            activity.log(
                "zapret остановлен, VPN не поднят — YouTube/Discord остаются напрямую",
                kind="warn")
            self._refresh_after_route_change()
            return
        states = self._direct_stream_states()
        # Только явный сбой: warn/off — неопределённость, не повод менять
        # маршрут и рвать Xray.
        broken = sorted(name for name, state in states.items() if state == "bad")
        self._zapret_off_pending = False
        if not broken:
            activity.log("zapret остановлен: YouTube и Discord работают напрямую",
                         kind="info")
            self._rebuild_xray_for_discord(True)
            self._switch_discord(True)
            self._refresh_after_route_change()
            return
        applied = routes.enable_service_proxy(
            broken, self.cfg, source="zapret_off")
        if not applied.get("ok"):
            activity.log(
                "zapret остановлен, маршрут через VPN не записан: "
                + str(applied.get("error") or applied.get("status") or "?"),
                kind="warn")
            self._rebuild_xray_for_discord(True)
            self._switch_discord(True)
            self._refresh_after_route_change()
            return
        if not applied.get("changed"):
            activity.log(
                f"zapret остановлен: {', '.join(broken)} уже настроены вручную",
                kind="info")
            self._rebuild_xray_for_discord(True)
            self._switch_discord(True)
            self._refresh_after_route_change()
            return
        result = xray.restart(self.cfg, discord_via_proxy=True)
        if result.get("ok"):
            activity.log(
                f"zapret остановлен: {', '.join(broken)} через VPN", kind="ok")
            self._verify_tunnel_after_restart(
                result, "zapret остановлен: перезапуск Xray")
        else:
            routes.remove_by_source("zapret_off", broken)
            activity.log(
                "zapret остановлен, но Xray не перезапустился: "
                + str(result.get("error") or "?"), kind="warn")
        self._switch_discord(True)
        self._refresh_after_route_change()

    def _maybe_zapret_off_routes(self) -> None:
        """M5: повтор маршрутов zapret_off, когда VPN наконец поднялся."""
        if not getattr(self, "_zapret_user_off", False):
            return
        if not getattr(self, "_zapret_off_pending", False):
            return
        if (self.status.get("zapret") or {}).get("running"):
            self._zapret_off_pending = False
            return
        if self.busy or self.proxy.get("busy") or not self.proxy.get("running"):
            return
        # Снимаем флаг до попытки: неудачная запись не должна спамить каждый
        # тик. Следующее выключение/включение выставит его заново.
        self._zapret_off_pending = False
        try:
            self._after_zapret_stopped()
        except Exception as exc:  # noqa: BLE001
            activity.log(f"повтор маршрутов zapret_off не удался: {exc}",
                         kind="warn")
            self.refresh_activity()

    def _after_zapret_started(self) -> None:
        """C: после включения снимает только оверрайды сценария zapret_off."""
        self._zapret_off_pending = False
        if not isinstance(getattr(self, "proxy", None), dict):
            return
        removed = routes.remove_by_source("zapret_off", ("youtube", "discord"))
        if not removed.get("ok"):
            activity.log(
                "zapret включён, но снять маршруты zapret_off не удалось: "
                + str(removed.get("error") or removed.get("status") or "?"),
                kind="warn")
            self._rebuild_xray_for_discord(False)
            self._switch_discord(False)
            self._refresh_after_route_change()
            return
        if not removed.get("removed"):
            self._rebuild_xray_for_discord(False)
            self._switch_discord(False)
            return
        if self.proxy.get("busy") or not self.proxy.get("running"):
            activity.log(
                "zapret включён: маршруты zapret_off сняты, применятся при подключении",
                kind="info")
            self._switch_discord(False)
            self._refresh_after_route_change()
            return
        result = xray.restart(self.cfg, discord_via_proxy=False)
        if result.get("ok"):
            activity.log("zapret включён: YouTube/Discord снова напрямую",
                         kind="ok")
            self._verify_tunnel_after_restart(
                result, "zapret включён: перезапуск Xray")
        else:
            activity.log(
                "zapret включён, но Xray не перезапустился: "
                + str(result.get("error") or "?"), kind="warn")
        self._switch_discord(False)
        self._refresh_after_route_change()

    def _persist_zapret_off(self, value: bool) -> None:
        """m7: флаг ручного выключения переживает перезапуск приложения."""
        if not isinstance(getattr(self, "state", None), dict):
            # Лёгкие тестовые контроллеры без state не должны писать APPDATA.
            return
        try:
            state = dict(self.state)
            state["zapret_user_off"] = bool(value)
            if config.save_state(state):
                self.state = state
        except Exception:  # noqa: BLE001
            # Состояние — вспомогательное: его сбой не отменяет действие.
            pass

    def _zapret_running(self) -> bool:
        """Работает ли winws/служба zapret по последнему снимку статуса."""
        return bool(((self.status or {}).get("zapret") or {}).get("running"))

    def _confirm_zapret(self, enabled: bool) -> None:
        """Ставит/снимает флаг ручного выключения только по подтверждённому статусу.

        UAC-элевация асинхронна: в момент возврата действия служба могла ещё
        не подняться, и единственное чтение показало бы старый ``running`` —
        подтверждение молча делало бы ничего, и тумблер пришлось бы жать
        заново. Поэтому статус опрашиваем с таймаутом: пока ждём, тумблер
        держит busy, а если
        целевое состояние не подтвердилось к дедлайну — busy снимаем и пишем
        предупреждение в журнал.
        """
        deadline = time.monotonic() + ZAPRET_CONFIRM_TIMEOUT
        running = self._zapret_running()
        while running != enabled:
            if time.monotonic() >= deadline:
                activity.log("zapret: статус не подтвердил "
                             + ("запуск" if enabled else "остановку"),
                             kind="warn")
                self.refresh_activity()
                return
            # Текст busy меняем: видно, что ждём UAC/службу, а не «залипла»
            # кнопка. busy есть, пока after() не вернулась (см. _run_action_busy).
            busy = getattr(self, "busy", None)
            if isinstance(busy, dict) and busy.get("zapret"):
                busy["zapret"] = "ждём подтверждения UAC/службы…"
            self._signature = None
            # Не ждём 5-секундного тика: кэш сбрасываем и пересчитываем
            # снимок сразу — и для UI, и для следующей итерации опроса.
            status.invalidate()
            refresh = getattr(self, "refresh", None)
            if callable(refresh):
                refresh()
            time.sleep(ZAPRET_CONFIRM_INTERVAL)
            running = self._zapret_running()
        if enabled:
            self._zapret_user_off = False
            self._zapret_off_pending = False
            self._persist_zapret_off(False)
            self._after_zapret_started()
        else:
            self._zapret_user_off = True
            self._persist_zapret_off(True)
            self._after_zapret_stopped()

    def start_zapret(self) -> bool:
        status.invalidate()
        if (self.status.get("zapret") or {}).get("as_service"):
            return self._run_action_busy("zapret", "запускаю службу…",
                                         actions.control_service, "start",
                                         after=lambda: self._confirm_zapret(True))
        return self._run_action_busy("zapret", "запускаю zapret…",
                                     actions.start_zapret, self.cfg,
                                     after=lambda: self._confirm_zapret(True))

    def restart_zapret(self) -> bool:
        status.invalidate()
        if (self.status.get("zapret") or {}).get("as_service"):
            return self._run_action_busy("zapret", "перезапускаю службу…",
                                         actions.control_service, "restart",
                                         after=lambda: self._confirm_zapret(True))
        return self._run_action_busy("zapret", "перезапускаю zapret…",
                                     actions.restart_zapret, self.cfg,
                                     after=lambda: self._confirm_zapret(True))

    def stop_zapret(self) -> bool:
        """Ручная остановка: флаг ставится, только если winws реально остановлен."""
        status.invalidate()
        result: dict = {}

        def action() -> dict:
            result.update(actions.stop_zapret(self.cfg))
            if str(result.get("windivert") or "") in ("failed", "denied"):
                activity.log(
                    "zapret остановлен, но драйвер WinDivert не погашен — "
                    "CoD/Ricochet могут блокироваться", kind="warn")
                self.refresh_activity()
            return result

        return self._run_action_busy("zapret", "останавливаю zapret…", action,
                                     after=lambda: self._confirm_zapret(False))

    def set_zapret(self, enabled: bool) -> bool:
        """Тумблер на дашборде: включает/выключает zapret тем же путём, что меню.

        Состояние берётся из статуса (реальный winws/служба), а не из конфига:
        иначе переключатель спорил бы с тем, что видно в строке сервиса.
        """
        # Решение «уже включён/выключен» должно опираться на свежий статус,
        # а не на снимок из TTL-кэша.
        status.invalidate()
        enabled = bool(enabled)
        if enabled and tun.status().get("running"):
            text = ("zapret не включается, пока работает полный туннель (TUN): "
                    "WinDivert конфликтует с wintun")
            activity.log(text, kind="warn")
            self.refresh_activity()
            self.notify(text)
            return False
        if enabled == bool((self.status.get("zapret") or {}).get("running")):
            return True
        return self.start_zapret() if enabled else self.stop_zapret()

    def _set_tgws_manual_off(self, flag: bool) -> None:
        """Фиксирует ручную остановку tg-ws-proxy в конфиге.

        Флаг переживает перезапуск: сторож и авто-логика не поднимают
        прокси, который пользователь погасил сам или аварийно.
        """
        if bool((self.cfg or {}).get("tgws_manual_off")) == bool(flag):
            return
        self.cfg["tgws_manual_off"] = bool(flag)
        config.save_config(self.cfg)

    def start_tgws(self) -> bool:
        # Ручной запуск снимает запрет, поставленный «Остановить».
        if self._telegram_mode() != "tgws":
            activity.log("tg-ws-proxy запущен вручную: режим Telegram остаётся Xray",
                         kind="warn")
            self.refresh_activity()
        self._tgws_user_off = False
        self._tgws_down = False
        self._set_tgws_manual_off(False)
        return self._run_action_busy("tgws", "запускаю tg-ws-proxy…",
                                     actions.start_tgws, self.cfg)

    def stop_tgws(self) -> bool:
        """Ручная остановка: авто-перезапуск выключается до следующего запуска."""
        if self._telegram_mode() == "tgws":
            activity.log("tg-ws-proxy остановлен вручную: режим Telegram "
                         "остаётся tg-ws-proxy", kind="warn")
            self.refresh_activity()
        self._tgws_user_off = True
        self._set_tgws_manual_off(True)
        return self._run_action_busy("tgws", "останавливаю tg-ws-proxy…",
                                     actions.stop_tgws)

    def restart_tgws(self) -> bool:
        self._tgws_user_off = False
        self._tgws_down = False
        self._set_tgws_manual_off(False)

        def action() -> None:
            actions.stop_tgws()
            time.sleep(0.6)
            actions.start_tgws(self.cfg)

        return self._run_action_busy("tgws", "перезапускаю tg-ws-proxy…", action)

    # ---- маршрут Telegram ---------------------------------------------------
    def _telegram_mode(self) -> str:
        return config.normalise_telegram_mode(self.cfg.get("telegram_mode"))

    def set_telegram_mode(self, mode: str) -> bool:
        """Пункт трея: применяет режим, и только затем сохраняет его.

        При отказе конфиг не меняется: приложение остаётся на прежнем
        маршруте, а причина уходит в тост и журнал.
        """
        # Переключение меняет процессы и системный прокси: кэш статуса неверен.
        status.invalidate()
        mode = config.normalise_telegram_mode(mode)
        if self.busy.get("telegram") or self.proxy.get("busy"):
            return False
        text = ("переключаю Telegram на Xray…" if mode == "xray"
                else "переключаю Telegram на tg-ws-proxy…")

        def action() -> dict:
            result = self._apply_telegram_mode(mode)
            updated = {**self.cfg, "telegram_mode": mode,
                       "tgws_manual_off": False}
            if not config.save_config(updated):
                raise RuntimeError("не удалось сохранить режим в config.json")
            self.cfg["telegram_mode"] = mode
            self.cfg["tgws_manual_off"] = False
            self._signature = None
            return result

        return self._run_action_busy("telegram", text, action)

    def _apply_telegram_mode(self, mode: str, notify: bool = True,
                             start_xray: bool = True) -> dict:
        result = telegram.apply(self.cfg, mode, start_xray=start_xray)
        if not result.get("ok"):
            raise RuntimeError(str(result.get("error") or "не удалось"))
        changed = bool(result.get("changed"))
        if result.get("stopped_tgws"):
            activity.log("Telegram: tg-ws-proxy остановлен — маршрут через Xray",
                         kind="ok")
        elif changed:
            endpoint = str(result.get("endpoint") or "")
            label = "Xray" if result.get("mode") == "xray" else "tg-ws-proxy"
            activity.log(f"Telegram: маршрут через {label} ({endpoint})", kind="ok")
        if changed:
            self.refresh_activity()
        if notify:
            hint = str(result.get("hint") or "")
            if hint:
                self.notify(hint)
        return result

    def _maybe_apply_telegram(self) -> None:
        """Однократно приводит маршрут Telegram к сохранённому режиму.

        Ждёт, пока стихнут автоподключение и обновления. В режиме xray сам
        Xray не поднимает: это делает автоподключение, а трей не должен
        включать VPN против воли пользователя. При ошибке повторяет попытку
        не чаще раза в минуту.
        """
        if self._telegram_applied or self._shutting_down:
            return
        if time.time() - getattr(self, "_started_at", 0.0) < 8.0:
            return
        if time.time() < getattr(self, "_telegram_next_try", 0.0):
            return
        if self.busy or self.proxy.get("busy") or self.updates_running:
            return
        if self.health_running or self.guard_running:
            return
        self._telegram_next_try = time.time() + 60.0
        mode = self._telegram_mode()
        if mode == "tgws" and (self.cfg or {}).get("tgws_manual_off"):
            # Пользователь погасил tg-ws-proxy сам (или аварийно): стартовая
            # синхронизация не должна возвращать его против воли.
            self._telegram_applied = True
            return

        def done() -> None:
            self._telegram_applied = True

        self._run_action_busy(
            "telegram", "применяю маршрут Telegram…",
            lambda: self._apply_telegram_mode(mode, notify=False,
                                              start_xray=False),
            after=done, silent_errors=True)

    # ---- сеть --------------------------------------------------------------
    def _release_tun(self, reason: str) -> str:
        """Снимает активный TUN перед остановкой Xray.

        Возвращает пустую строку, когда TUN не активен или снят, иначе —
        причину отказа, которую вызывающий обязан показать, а не «успех».
        """
        try:
            state = tun.status()
        except Exception as exc:  # noqa: BLE001
            detail = f"{type(exc).__name__}: {exc}"
            activity.log(f"TUN не снят: {detail}", kind="warn")
            return detail
        if not (state.get("enabled") or state.get("running")):
            return ""
        try:
            result = tun.set_enabled(False)
        except Exception as exc:  # noqa: BLE001
            detail = f"{type(exc).__name__}: {exc}"
            activity.log(f"TUN не снят: {detail}", kind="warn")
            return detail
        if result.get("ok"):
            activity.log(f"TUN снят {reason}", kind="ok")
            return ""
        detail = "; ".join(
            str(item) for item in (result.get("failures") or []) if item
        ) or str(result.get("error") or "неизвестная причина")
        activity.log(f"TUN не снят: {detail}", kind="warn")
        return detail

    def _tun_live(self) -> bool:
        """Идёт ли сейчас полный туннель (живой tun2socks или флаг)."""
        try:
            if tun.status().get("running"):
                return True
        except Exception:  # noqa: BLE001
            pass
        return bool(self.cfg.get("tun_enabled"))

    @staticmethod
    def _is_tun_network(net: dict) -> bool:
        """Наш TUN-адаптер — не «новая сеть» и не повод менять сервер."""
        gateway = str((net or {}).get("gateway") or "")
        name = str((net or {}).get("name") or "").lower()
        return (gateway.startswith("192.168.123.")
                or "bypass-tray" in name)

    def check_network(self) -> None:
        """Раз в минуту сверяет сеть и вспоминает стратегию для неё."""
        now = time.time()
        if now - self._net_checked < 60:
            return
        self._net_checked = now
        if config.is_isolated():
            # Смена сети перезапускает Xray и меняет стратегию маршрутов —
            # это состояние настоящего экземпляра, а не этого профиля.
            return
        try:
            net = networks.current()
        except Exception:  # noqa: BLE001
            return
        # Адаптер bypass-tray 192.168.123.1 — это наш же TUN. Воспринимать его
        # как новую сеть нельзя: авто-выбор сервера перезапускал Xray под TUN,
        # антипетля оставалась от прежнего сервера, и трафик замыкался.
        if self._is_tun_network(net):
            return
        key = str(net.get("key") or "")
        if not key or key == self._net_key:
            return
        self._net_key = key
        saved = networks.strategy_for(key)
        if saved and saved != self.cfg.get("zapret_bat"):
            self.cfg["zapret_bat"] = saved
            config.save_config(self.cfg)
            activity.log(f"сеть {net.get('name') or key}: стратегия {saved}")
            self.refresh_activity()
            self._signature = None
        self._apply_network_server(key, net)

    def _remember_network_server(self, name: str) -> None:
        """Запоминает сервер за текущей сетью — его применит смена сети."""
        if not name:
            return
        try:
            net = networks.current()
            if not net.get("key"):
                return
            networks.remember(str(net["key"]), str(self.cfg.get("zapret_bat") or ""),
                              net, server=name)
        except OSError:
            activity.log("не запомнил сервер для сети", kind="warn")

    def _apply_network_server(self, key: str, net: dict) -> None:
        """Переключает на сервер, запомненный за этой сетью.

        Сервер берётся из списка, который уже есть у панели, — сеть не
        опрашивается. Переключение перезапускает Xray, поэтому идёт через
        ``select_server`` (он работает в своём потоке). Сервер, которого нет
        в списке, не трогаем: иначе смена сети уводила бы туннель на пустое
        имя. Об этом одно предупреждение в час.
        """
        name = networks.server_for(key)
        if not name or name == str(self.proxy.get("server") or ""):
            return
        if self._tun_live():
            # В TUN автосмена сервера запрещена: антипетля не обновится,
            # и Xray уйдёт к новому серверу через собственный туннель.
            return
        if self.proxy.get("busy") or self.busy.get("proxy"):
            return
        rows = self.servers or xray.cached_servers()
        if not any(str(row.get("name") or "") == name for row in rows):
            self._notify_throttled(
                "net-server",
                f"сеть {net.get('name') or key}: сервер «{name}» не найден",
                hours=1.0)
            return
        activity.log(f"сеть {net.get('name') or key}: сервер {name}", kind="auto")
        self.refresh_activity()
        self.select_server(name)

    def _broken_stream_services(self) -> set[str]:
        """Сломанные YouTube/Discord по свежему отчёту проверок."""
        report = self.health_report or {}
        if not report:
            return set()
        try:
            minutes = max(1, int(self.cfg.get("health_minutes") or 10))
        except (TypeError, ValueError):
            minutes = 10
        if not self.health_at or time.time() - self.health_at > 2 * minutes * 60:
            return set()
        states = {
            str(item.get("id") or ""): str(item.get("state") or "")
            for item in report.get("items") or [] if isinstance(item, dict)
        }
        # Только явный bad: warn («не проверено»/неопределённость) не повод
        # перезапускать Xray и менять маршрут — риск ложного переключения.
        # «Видео сорвано» health отдаёт именно как bad.
        return {name for name in ("youtube", "discord")
                if states.get(name) == "bad"}

    def check_stream_fallback(self) -> None:
        """Уводит YouTube/Discord в прокси, если zapret не работает.

        Обычно их закрывает zapret, и через сервер они не идут. Но когда
        ``winws.exe`` не запущен, напрямую они уже не откроются — тогда
        включается резервный режим, а после восстановления zapret выключается.

        Второй случай — формально работающий winws, который не обходит
        (``health`` показывает ``youtube``/``discord`` как bad; ``warn`` —
        неопределённость, он триггером не считается): тогда проблемный сервис
        уводится через VPN оверрайдом маршрута, а не всем потоком. Ручные
        правила ``xray_routes`` не перебиваются.
        """
        try:
            if strategy.trial_active():
                # Перебор гасит winws сам: резервный режим ему только помешает.
                self._stream_since = None
                return
        except Exception:  # noqa: BLE001
            pass
        if getattr(self, "_zapret_user_off", False):
            # Пользователь выключил zapret вручную: маршрутами занимается
            # сценарий zapret_off, глобальный stream-fallback не дублируем.
            self._stream_since = None
            return
        if not self.cfg.get("xray_stream_fallback", True):
            return
        if self.proxy.get("busy") or not self.proxy.get("running"):
            # Туннеля нет — fallback некуда включать.
            self._stream_since = None
            return

        zapret_ok = bool(((self.status or {}).get("zapret") or {}).get("running"))
        youtube_proxy, discord_proxy = self._stream_groups()
        broken = self._broken_stream_services() if zapret_ok else set()
        # Сервис, который уже ведётся через VPN, лечить оверрайдом не нужно:
        # у групп свои флаги, и «сломан» может быть только Discord.
        broken = {name for name in broken
                  if not (youtube_proxy if name == "youtube" else discord_proxy)}
        if broken:
            # zapret запущен, но сервис не работает — уже не «после
            # восстановления», а честный повод увести только проблемные
            # домены. Перезапуск Xray — не чаще кулдауна.
            self._stream_since = None
            now = time.time()
            if now - self._health_fallback_at < FALLBACK_HEALTH_COOLDOWN:
                return
            self._health_fallback_at = now
            applied = routes.enable_service_proxy(sorted(broken), self.cfg)
            if not applied.get("ok"):
                # Сбой записи/снимка/битый файл — ядро не перезапускаем.
                activity.log(
                    "резервный маршрут не записан: "
                    + str(applied.get("error") or applied.get("status") or "?"),
                    kind="warn")
                return
            if not applied.get("changed"):
                # Ручные правила уже ведут эти домены — не перебиваем и не
                # перезапускаем ядро.
                return
            result = xray.restart(self.cfg)
            if result.get("ok"):
                self.proxy = {**self.proxy, **xray.status()}
                says = "YouTube/Discord: через VPN (проверка показала сбой)"
                activity.log(says, kind="ok")
                self.refresh_activity()
                self._notify_throttled("stream-health", says, hours=1.0)
            else:
                # Ядро не поднялось: оставлять оверрайды «в воздухе» нельзя —
                # откатываем к снимку, сделанному перед записью.
                rolled = False
                try:
                    rolled = bool(routes.rollback_last(self.cfg).get("ok"))
                except Exception:  # noqa: BLE001
                    rolled = False
                activity.log(
                    "резервный маршрут не применился: "
                    + str(result.get("error") or "?")
                    + (" (маршруты откатаны)" if rolled else ""), kind="warn")
            self._signature = None
            return

        need = not zapret_ok
        # fallback переводит в VPN обе группы; если одна уже там по своему
        # флагу, сравнение идёт по факту «обе группы в VPN».
        if need == (youtube_proxy and discord_proxy):
            self._stream_since = None
            return

        now = time.time()
        if self._stream_since is None:
            self._stream_since = now
            return
        if now - self._stream_since < 45:
            return
        self._stream_since = None
        result = xray.restart_with_stream(need, self.cfg)
        if result.get("ok"):
            self.proxy = {**self.proxy, "stream": need, **xray.status()}
            says = "YouTube/Discord: через VPN (zapret не работает)" if need else \
                "YouTube/Discord: снова напрямую"
            activity.log(says)
            self.refresh_activity()
            self._notify_throttled("stream", says, hours=1.0)
        self._signature = None

    # ---- статусы -----------------------------------------------------------
    def refresh(self) -> None:
        # Свежесть раз в 5 с: кэш ``collect`` для частых опросов обходим.
        self.status = status.collect(self.cfg, force=True)
        self.sync_proxy_state()
        if self.proxy.get("server"):
            self.server_selected = str(self.proxy.get("server") or "")
        self.refresh_activity()
        self.updated_at = time.time()
        self.update_icon()
        hours = float(self.cfg.get("update_check_hours") or 24)
        if time.time() - self.last_check > hours * 3600:
            self.last_check = time.time()
            self.check_all(notify=False)
        self.check_network()
        self._maybe_app_update()
        self._maybe_components_auto()

    def tray_state(self) -> tuple[str, str, str]:
        """(вид иконки, цвет, подсказка) — трёхцветный уровень проверки.

        ``busy`` — модификатор: цвет и глиф уровня сохраняются, меняется только
        подсказка. Синий спиннер — лишь пока данных проверки ещё нет.
        """
        busy = bool(self.busy) or self.health_running
        if self._user_off or not self.proxy.get("running"):
            key, color, title = "off", STATE_COLORS["idle"], "VPN выключен"
        elif not self.health_report:
            key, color, title = "idle", STATE_COLORS["idle"], "нет данных проверки"
        else:
            level = (self._level if self._level in self._LEVEL_WORDS
                     else (report_level(self.health_report) or "ok"))
            key, color = {
                "down": ("down", STATE_COLORS["bad"]),
                "degraded": ("degraded", STATE_COLORS["warn"]),
            }.get(level, ("ok", STATE_COLORS["ok"]))
            title = self._level_title(level)
            # Строка диагноза — только при уже показанном не-ok уровне: так она
            # не спорит со сглаживанием (зелёная иконка не получает «есть сбой»).
            # Базовый текст режем заранее, чтобы обрезка [:110] не съела её.
            if level != "ok" and not busy:
                note = self._diagnose_note()
                if note and note.casefold() not in title.casefold():
                    room = 110 - len(note) - 3
                    title = f"{title[:max(20, room)]} · {note}"
        if busy:
            if key == "idle":
                key, color = "busy", STATE_COLORS["busy"]
            # Словарь меняют фоновые потоки: итерация по живому dict падает
            # с RuntimeError, поэтому берём снимок значений.
            title = next((str(text) for text in list(self.busy.values()) if text),
                         "проверяю…")
        # Игровой полный туннель показываем отдельной иконкой: по ней сразу
        # видно, что весь трафик идёт через VPN, а не обычный split.
        if not busy and self.proxy.get("running"):
            try:
                tun_state = tun.status()
            except Exception:  # noqa: BLE001
                tun_state = {}
            if tun_state.get("running"):
                key, color = "tun", STATE_COLORS["tun"]
                adapter = tun_state.get("adapter") or tun.ADAPTER_NAME
                title = f"Общий TUN для игр · {adapter}"
        # szTip Windows — около 127 символов, префикс «bypass-tray · » тоже там.
        return key, color, title[:110]

    def update_icon(self) -> None:
        if self._icon is None:
            return
        key, color, title = self.tray_state()
        signature = (key, color, title, self._menu_signature())
        if signature == self._signature:
            return
        try:
            self._icon.icon = icons.make_icon(key, color)
            self._icon.title = f"bypass-tray · {title}"
            self._icon.menu = self.build_menu()
            self._icon.update_menu()
        except Exception:  # noqa: BLE001
            # Подпись запоминаем только после успешной отрисовки: иначе
            # неудачная попытка залипнет и иконка не обновится.
            return
        self._signature = signature

    def _menu_signature(self) -> tuple:
        state = self.status or {}
        zapret = state.get("zapret") or {}
        tgws = state.get("tgwsproxy") or {}
        return (
            zapret.get("running"),
            zapret.get("strategy"),
            tuple(zapret.get("bats") or ()),
            tgws.get("listening"),
            self.cfg.get("telegram_mode"),
            self.proxy.get("running"),
            self.proxy.get("busy"),
            self.proxy.get("server"),
            self.state.get("updates_note"),
            (self.updates_report or {}).get("app") or {},
            tuple(self.updates_report.get("outdated") or ()),
            tuple(self.updates_report.get("missing") or ()),
            bool(self.busy),
            self._prev_verdict,
            bool(self.cfg.get("quiet_icon")),
            bool(self.cfg.get("youtube_via_vpn")),
            bool(self.cfg.get("tun_enabled")),
            bool(tun.status().get("running")),
        )

    # ---- обновления --------------------------------------------------------
    def check_updates(self, notify: bool = True, background: bool = False) -> None:
        """Совместимость со старым вызовом: проверка идёт через ``check_all``."""
        self.check_all(notify=notify)

    def notify(self, message: str, title: str = "bypass-tray") -> None:
        """Уведомление трея с запасным вариантом.

        Штатный ``icon.notify`` на Windows молча подавляется режимом «Не
        беспокоить» и фокус-ассистом, поэтому при ошибке мигаем иконкой;
        подсказка и строка «Обновления» в панели видны в любом случае.
        """
        message = secrets.redact_text(message)
        icon = self._icon
        if icon is None:
            return
        try:
            icon.notify(message, title)
            return
        except Exception:  # noqa: BLE001
            pass
        self.flash()

    def flash(self, times: int = 3) -> None:
        """Мигание иконки — резервное оповещение."""
        icon = self._icon
        if icon is None:
            return

        def worker() -> None:
            for _ in range(times):
                for state, color in (("update", STATE_COLORS["warn"]), ("ok", STATE_COLORS["ok"])):
                    try:
                        icon.icon = icons.make_icon(state, color)
                        time.sleep(0.4)
                    except Exception:  # noqa: BLE001
                        return
            self._signature = None
            self.update_icon()

        threading.Thread(target=worker, daemon=True).start()

    # ---- меню --------------------------------------------------------------
    def build_menu(self):
        state = self.status or {}
        zapret = state.get("zapret") or {}
        zapret_text = "запущен" if zapret.get("running") else "выключен"
        # Свежий релиз программы: отдельный пункт меню и кнопка в панели.
        app_block = (self.updates_report or {}).get("app") or {}
        version = (str(app_block.get("latest") or "")
                   if app_block.get("outdated") else "")
        strategy = zapret.get("strategy") or zapret.get("digest") or ""
        if strategy:
            zapret_text = f"{zapret_text} · {strategy}"
        tgws = state.get("tgwsproxy") or {}
        tgws_text = f"слушает :{tgws.get('port', 1443)}" if tgws.get("listening") else "не слушает"
        tun_state = tun.status()
        tun_running = bool(tun_state.get("running"))
        if tun_running:
            tun_text = f"включён · {tun_state.get('adapter') or tun.ADAPTER_NAME}"
        elif self.cfg.get("tun_enabled"):
            tun_text = "включён в настройках, не работает"
        else:
            tun_text = "выключен"
        bats = zapret.get("bats") or []
        service_mode = bool(zapret.get("as_service"))

        def make_strategy_action(name):
            def action(icon, item):
                self.set_strategy(name)
            return action

        strategy_items = [
            pystray.MenuItem(
                name,
                make_strategy_action(name),
                radio=True,
                checked=lambda item, n=name: self.cfg.get("zapret_bat") == n,
            )
            for name in bats
        ] or [pystray.MenuItem("(стратегии не найдены)", None, enabled=False)]

        if service_mode:
            zapret_items = [
                pystray.MenuItem("Перезапустить службу", lambda icon, item: self.restart_zapret()),
                pystray.MenuItem("Остановить службу", lambda icon, item: self.stop_zapret()),
                pystray.MenuItem("Запустить службу", lambda icon, item: self.start_zapret()),
                pystray.Menu.SEPARATOR,
                pystray.MenuItem("Сменить стратегию службы…", lambda icon, item: self.run_action(actions.open_service_bat, self.cfg)),
            ]
        else:
            zapret_items = [
                pystray.MenuItem("Запустить", lambda icon, item: self.start_zapret()),
                pystray.MenuItem("Остановить", lambda icon, item: self.stop_zapret()),
            ]

        proxy_running = bool(self.proxy.get("running"))
        proxy_busy = bool(self.proxy.get("busy"))
        if proxy_running:
            proxy_text = f"подключён · {self.proxy.get('server') or 'сервер'}"
        else:
            proxy_text = self.proxy.get("message") or "выключен"

        telegram_busy = bool(self.busy.get("telegram") or self.proxy.get("busy"))
        telegram_items = [
            pystray.MenuItem(
                f"через Xray (SOCKS5 {telegram.xray_port(self.cfg)})",
                lambda icon, item: self.set_telegram_mode("xray"),
                radio=True,
                checked=lambda item: self._telegram_mode() == "xray",
                enabled=not telegram_busy,
            ),
            pystray.MenuItem(
                f"через tg-ws-proxy ({telegram.tgws_port(self.cfg)})",
                lambda icon, item: self.set_telegram_mode("tgws"),
                radio=True,
                checked=lambda item: self._telegram_mode() == "tgws",
                enabled=not telegram_busy,
            ),
        ]

        return pystray.Menu(
            pystray.MenuItem(f"zapret: {zapret_text}", None, enabled=False),
            pystray.MenuItem(f"tg-ws-proxy: {tgws_text}", None, enabled=False),
            pystray.MenuItem(f"Прокси Xray: {proxy_text}", None, enabled=False),
            pystray.MenuItem(f"Общий TUN для игр: {tun_text}", None,
                             enabled=False),
            pystray.Menu.SEPARATOR,
            pystray.MenuItem("Открыть панель", lambda icon, item: self.panel.open(), default=True),
            pystray.MenuItem("Настройки…", lambda icon, item: self.panel.show_settings()),
            pystray.Menu.SEPARATOR,
            pystray.MenuItem(
                "Общий TUN для игр: "
                + ("выключить" if tun_running else "включить"),
                lambda icon, item: self.set_tun_enabled(not tun_running),
                enabled=not self.busy.get("tun"),
            ),
            pystray.Menu.SEPARATOR,
            pystray.MenuItem("zapret", pystray.Menu(*zapret_items)),
            pystray.MenuItem("Стратегия zapret", pystray.Menu(*strategy_items)),
            pystray.MenuItem(
                "Подобрать лучшую стратегию…",
                lambda icon, item: threading.Thread(
                    target=self.start_sweep, daemon=True,
                    name="sweep-start").start(),
                enabled=not self.sweep.get("running"),
            ),
            pystray.Menu.SEPARATOR,
            pystray.MenuItem("Проверить всё", lambda icon, item: self.run_health(heal=True)),
            pystray.MenuItem("Аудит маршрутов", lambda icon, item: self.audit_routes()),
            pystray.Menu.SEPARATOR,
            pystray.MenuItem(
                "Прокси Xray: подключить",
                lambda icon, item: self.set_proxy(True),
                enabled=not proxy_running and not proxy_busy,
            ),
            pystray.MenuItem(
                "Прокси Xray: отключить",
                lambda icon, item: self.set_proxy(False),
                enabled=proxy_running and not proxy_busy,
            ),
            pystray.Menu.SEPARATOR,
            pystray.MenuItem("Telegram", pystray.Menu(*telegram_items)),
            pystray.Menu.SEPARATOR,
            pystray.MenuItem("tg-ws-proxy: запустить", lambda icon, item: self.start_tgws()),
            pystray.MenuItem("tg-ws-proxy: остановить", lambda icon, item: self.stop_tgws()),
            pystray.Menu.SEPARATOR,
            pystray.MenuItem("Обновить список серверов",
                             lambda icon, item: self.refresh_servers()),
            pystray.MenuItem("Проверить обновления",
                             lambda icon, item: self.check_all(notify=True)),
            *([pystray.MenuItem("Обновить всё",
                                lambda icon, item: self.update_everything())]
              if (self.updates_report.get("outdated")
                  or self.updates_report.get("missing")) else []),
            *([pystray.MenuItem("Обновить программу",
                                lambda icon, item: self.update_app())]
              if version else []),
            *([pystray.MenuItem(
                    f"Открыть страницу релиза {version}",
                    lambda icon, item: self.open_release())]
              if version else []),
            pystray.Menu.SEPARATOR,
            pystray.MenuItem(
                "Тихая иконка",
                lambda icon, item: self.set_quiet(not self.cfg.get("quiet_icon", True)),
                checked=lambda item: bool(self.cfg.get("quiet_icon", True)),
            ),
            pystray.MenuItem(
                "Подключаться при входе",
                lambda icon, item: self.set_autostart(not self.cfg.get("autoconnect")),
                checked=lambda item: bool(self.cfg.get("autoconnect")),
            ),
            pystray.MenuItem(
                "YouTube через VPN",
                lambda icon, item: self.set_youtube_via_vpn(
                    not self.cfg.get("youtube_via_vpn")),
                checked=lambda item: bool(self.cfg.get("youtube_via_vpn")),
            ),
            pystray.Menu.SEPARATOR,
            pystray.MenuItem("Выход", lambda icon, item: self.stop()),
        )

    def set_strategy(self, name: str) -> None:
        # Имя приходит из меню/конфига: пусть чужой путь отсекается здесь,
        # а не превращается в запуск файла из постороннего каталога.
        try:
            actions.resolve_bat(self.cfg, name)
        except (OSError, ValueError) as exc:
            raise ValueError(f"стратегия не принята: {exc}") from exc
        status.invalidate()
        self.cfg["zapret_bat"] = name
        config.save_config(self.cfg)
        self._signature = None
        self.update_icon()

    # ---- автоподбор стратегии ---------------------------------------------
    def sweep_files(self) -> tuple:
        return scheduled_task.sweep_files()

    def _confirm_sweep_discord(self) -> bool:
        """Спрашивает про Discord перед перебором — в UI-потоке панели."""
        ask = getattr(getattr(self, "panel", None), "ask_yesno", None)
        if not callable(ask):
            return True
        return bool(ask(
            "Тест стратегий",
            "Discord запущен. Тест стратегий остановит обход и может "
            "оборвать голосовой звонок. Продолжить?",
        ))

    def start_sweep(self) -> bool:
        """Запускает перебор стратегий без повторных запросов UAC.

        Задача Планировщика с ``/rl HIGHEST`` регистрируется через UAC один
        раз; дальше перебор запускается из неё молча. Если регистрация не
        удалась, откатываемся к прежнему запуску дочернего процесса с UAC,
        чтобы не сломать основной сценарий.
        """
        if self.sweep.get("running"):
            return False
        if config.is_isolated():
            # Перебор гасит службу и меняет binPath настоящего экземпляра.
            self.sweep = {"running": False,
                          "message": "изолированный профиль: перебор не "
                                     "запускается"}
            activity.log("изолированный профиль: перебор стратегий не "
                         "запускается", kind="warn")
            self._signature = None
            return False
        # Маркер перебора ставит сам процесс (pid + heartbeat): он ловит и
        # вторую копию трея, о которой ``self.sweep`` ничего не знает.
        if strategy.trial_active():
            self.sweep = {"running": False, "message": "Перебор уже идёт"}
            activity.log("перебор уже идёт — второй не запускаю", kind="warn")
            return False
        if actions.discord_pids() and not self._confirm_sweep_discord():
            self.sweep = {"running": False,
                          "message": "Тест отменён: запущен Discord"}
            activity.log("Тест стратегий отменён: запущен Discord", kind="warn")
            self._signature = None
            return False
        result_path, progress_path = self.sweep_files()
        for path in (result_path, progress_path):
            try:
                path.unlink()
            except OSError:
                pass

        self.sweep = {"running": True, "message": "Запускаю перебор…", "index": 0}
        self.busy["sweep"] = "подбираю стратегию…"
        self._signature = None

        command = scheduled_task.task_command()

        def launch() -> None:
            # UAC и ожидание регистрации задачи блокируют поток, поэтому
            # уводим их из message-loop трея.
            try:
                outcome = scheduled_task.launch(command)
            except Exception as exc:  # noqa: BLE001
                activity.log(f"автоподбор не запустился: {exc}", kind="warn")
                outcome = "failed"
            if outcome == "failed":
                self.sweep = {"running": False,
                              "message": scheduled_task.last_error()
                              or "Не удалось запустить перебор"}
                self.busy.pop("sweep", None)
                self._signature = None
                self.update_icon()
                return
            threading.Thread(
                target=self._watch_sweep, args=(result_path, progress_path),
                daemon=True, name="sweep-watch",
            ).start()

        threading.Thread(target=launch, daemon=True, name="sweep-launch").start()
        return True

    def _watch_sweep(self, result_path, progress_path) -> None:
        deadline = time.time() + 900
        try:
            while time.time() < deadline:
                time.sleep(1.5)
                if progress_path.exists():
                    try:
                        data = json.loads(progress_path.read_text(encoding="utf-8"))
                    except (OSError, ValueError):
                        data = {}
                    self.sweep.update(data)
                    self.sweep["running"] = not data.get("done")
                    self._signature = None
                    self.update_icon()
                if result_path.exists():
                    # Отчёт с skipped — не результат: чужой перебор ещё идёт,
                    # ждём свой отчёт или дедлайн.
                    seen = strategy.read_report(result_path)
                    if seen and not seen.get("skipped"):
                        break

            report = strategy.read_report(result_path)
            self.sweep["running"] = False
            if report.get("best"):
                self.cfg["zapret_bat"] = report["best"]
                config.save_config(self.cfg)
                self.state["last_sweep"] = {
                    "at": report.get("finished", time.time()),
                    "best": report["best"],
                    "installed": report.get("installed", False),
                }
                config.save_state(self.state)
                try:
                    net = networks.current()
                    if net.get("key"):
                        networks.remember(str(net["key"]), report["best"], net)
                except Exception:  # noqa: BLE001
                    pass
                activity.log(f"подобрал стратегию: {report['best']}", kind="ok")
                self.refresh_activity()
                message = f"Лучшая стратегия: {report['best']}"
                if report.get("installed"):
                    message += " (установлена)"
                self.sweep["message"] = message
                self.notify(message)
            else:
                self.sweep["hint"] = ""
                if report.get("network_issue"):
                    # Цели не прошли из-за среды (сеть/системный DNS): это не
                    # провал стратегий — говорим прямо и даём подсказку.
                    self.sweep["hint"] = str(report.get("hint") or "")
                    self.sweep["message"] = (
                        "Стратегии не при чём: цели не отвечают из-за сети "
                        "или системного DNS")
                else:
                    self.sweep["message"] = report.get("results") and "Рабочая стратегия не найдена" or "Перебор не завершён"
                self.notify("Автоподбор: " + self.sweep["message"])
        except Exception:  # noqa: BLE001
            self.sweep["running"] = False
        finally:
            self.sweep["running"] = False
            self.busy.pop("sweep", None)
            self._signature = None
            self.refresh()

    def run_action(self, fn, *args) -> bool:
        """Пункт меню: действие уходит в поток, а не в message-loop pystray.

        ``sc.exe`` живёт 10–30 с, а ``ShellExecuteW`` с runas блокирует до
        ответа на UAC: в потоке трея это «приложение не отвечает». Поэтому
        идём через ``_run_action_busy`` — как панель.
        """
        key = getattr(fn, "__name__", "") or "action"
        text = _ACTION_TEXTS.get(key, "выполняю…")
        return self._run_action_busy(key, text, fn, *args)

    # ---- жизненный цикл ----------------------------------------------------
    def start(self) -> None:
        if pystray is None:
            raise RuntimeError("pystray не установлен — выполните install.bat")
        # Наличие ярлыка автозапуска — источник истины для «Подключаться при входе».
        try:
            enabled = autostart.is_enabled()
            if bool(self.cfg.get("autoconnect")) != enabled:
                self.cfg["autoconnect"] = enabled
                config.save_config(self.cfg)
        except Exception:  # noqa: BLE001
            pass
        try:
            self.sync_proxy_state()
        except Exception as exc:  # noqa: BLE001 - старт важнее синхронизации
            startup_log.write(
                "start", f"прокси не синхронизирован: "
                         f"{type(exc).__name__}: {exc}")
        icon = icons.make_icon("off", STATE_COLORS["dim"])
        self._icon = pystray.Icon("bypass-tray", icon, "bypass-tray",
                                  menu=self._start_menu())
        threading.Thread(target=self._loop, daemon=True).start()
        if self.cfg.get("autoconnect") and not self.proxy.get("running"):
            timer = threading.Timer(3.0, self._autoconnect)
            timer.daemon = True
            timer.name = "autoconnect"
            self._autoconnect_timer = timer
            timer.start()
        if getattr(self.panel, "is_web", False):
            # pywebview требует webview.start() из главного потока: его цикл
            # занимает main, а трей уходит в фоновый поток.
            self._run_tray_in_thread()
            self._start_show_watch()
            self.panel.run()
            if self._shutting_down:
                return
            # Цикл вернулся сам, без нашего выхода: окно не создалось, движок
            # не поднялся или цикл упал. Молча выходить нельзя — трей уже
            # работает; откатываемся на Tk и остаёмся живыми.
            reason = (getattr(self.panel, "last_error", "")
                      or "цикл WebView2 завершился без выхода")
            startup_log.write("web", f"окно WebView2 не удержалось: {reason}")
            self._switch_to_tk(reason)
            self._open_panel_safely()
            self._hold_main()
            return
        try:
            self._icon.run()
        except Exception as exc:  # noqa: BLE001 - значок не поднялся
            startup_log.write(
                "tray", f"цикл значка упал: {type(exc).__name__}: {exc}")
            self._open_panel_safely()
        else:
            if not self._shutting_down:
                # Иконка исчезла сама, выхода не просили: без окна приложение
                # стало бы невидимым.
                startup_log.write("tray", "цикл значка завершился без выхода")
                self._open_panel_safely()
        self._hold_main()

    def _switch_to_tk(self, reason: str) -> None:
        """Откат на Tk-панель после сбоя WebView2; трей продолжает работать."""
        from .web_window import tk_or_failsafe

        try:
            self.panel.close()
        except Exception:  # noqa: BLE001
            pass
        self.panel = tk_or_failsafe(self, f"WebView2: {reason}")
        startup_log.write(
            "web", f"панель переключена на {type(self.panel).__name__}")
        try:
            if self._icon is not None:
                self._icon.menu = self._start_menu()
                self._icon.update_menu()
        except Exception as exc:  # noqa: BLE001 - старое меню тоже рабочее
            startup_log.write("web", f"меню не обновлено: {type(exc).__name__}")

    def _start_menu(self):
        """Меню трея; сбой статусов не должен оставить пользователя без входа."""
        try:
            return self.build_menu()
        except Exception as exc:  # noqa: BLE001
            startup_log.write(
                "start", f"меню не собрано: {type(exc).__name__}: {exc}")
            return pystray.Menu(
                pystray.MenuItem("Открыть панель",
                                 lambda icon, item: self._open_panel_safely(),
                                 default=True),
                pystray.Menu.SEPARATOR,
                pystray.MenuItem("Выход", lambda icon, item: self.stop()),
            )

    def _hold_main(self) -> None:
        """Держать процесс, пока окно и трей живут в своих потоках."""
        while not self._shutting_down:
            time.sleep(0.5)

    def _run_tray_in_thread(self) -> None:
        """Трей в фоновом потоке, пока main занят циклом WebView2.

        ``pystray`` поднимает message-loop в вызывающем потоке. Раньше
        исключение здесь глоталось, иконка исчезала, а окно оставалось
        скрытым — пользователь был заперт. Теперь падение видно в журнале,
        иконка поднимается заново, а при полном провале открывается окно.
        """
        threading.Thread(target=self._tray_worker, daemon=True,
                         name="tray").start()

    def _tray_worker(self) -> None:
        """Держит иконку: перезапуск после падения, не больше трёх попыток."""
        icon = self._icon
        for attempt in range(1, TRAY_RUN_ATTEMPTS + 1):
            if self._shutting_down:
                return
            try:
                icon.run()
                return
            except Exception:  # noqa: BLE001 - трей обязан подняться снова
                startup_log.write(
                    "tray",
                    f"иконка упала (попытка {attempt} из {TRAY_RUN_ATTEMPTS}):\n"
                    + traceback.format_exc().strip())
                if attempt < TRAY_RUN_ATTEMPTS:
                    time.sleep(TRAY_RETRY_DELAY)
        startup_log.write(
            "tray",
            "иконка не поднялась после трёх попыток — открываю окно, "
            "чтобы приложение не осталось без управления")
        self._open_panel_safely()
        # Окно могло ещё создаваться: повторяем показ чуть позже.
        timer = threading.Timer(TRAY_RETRY_DELAY, self._open_panel_safely)
        timer.daemon = True
        timer.name = "tray-fallback-show"
        timer.start()

    # ---- окно при старте и по просьбе второго экземпляра -------------------
    def _start_show_watch(self) -> None:
        """Поднимает первый показ окна и слушает событие второго экземпляра."""
        handle = runtime.create_show_event()
        self._show_event = handle
        if handle is None:
            startup_log.write("show", "событие показа не создано")
        else:
            threading.Thread(target=self._watch_show_event, args=(handle,),
                             daemon=True, name="show-event").start()
        if not self._should_show_at_start():
            startup_log.write("show", "окно при старте не показываю "
                                      "(автозапуск или --hidden)")
            return
        timer = threading.Timer(WINDOW_SHOW_DELAY, self._initial_show)
        timer.daemon = True
        timer.name = "first-show"
        self._show_timer = timer
        timer.start()

    def _should_show_at_start(self) -> bool:
        try:
            state = config.load_state()
        except Exception as exc:  # noqa: BLE001 - решение не должно падать
            startup_log.write("show", f"state.json не прочитан: {exc}")
            state = {}
        if self._startup_failed:
            # Старт урезан (конфиг, кэш, серверы): окно показываем всегда,
            # чтобы человек видел приложение, а не только мигнувший значок.
            return True
        return should_show_on_start(sys.argv, state)

    def _initial_show(self) -> None:
        """Первый показ: окно уже создано ``panel.run()`` в главном потоке."""
        if self._shutting_down:
            return
        startup_log.write("show", "показываю окно при старте")
        self._open_panel_safely()
        self._mark_shown_once()

    def _mark_shown_once(self) -> None:
        """Помнит, что окно уже показывали: автозапуск больше его не откроет."""
        try:
            state = config.load_state()
            if state.get("shown_once") is True:
                return
            state["shown_once"] = True
            config.save_state(state)
        except Exception as exc:  # noqa: BLE001
            startup_log.write("show", f"shown_once не записан: {exc}")

    def _watch_show_event(self, handle) -> None:
        """Ждёт событие от второго экземпляра и открывает окно."""
        if runtime.wait_show_event(
                handle, should_stop=lambda: self._shutting_down):
            startup_log.write("show", "второй экземпляр просит показать окно")
            self._open_panel_safely()

    def _open_panel_safely(self) -> None:
        try:
            self.panel.open()
        except Exception as exc:  # noqa: BLE001 - без окна остаётся трей
            startup_log.write("show", f"окно не открылось: {exc}")

    def _autoconnect(self) -> None:
        """Подключение при входе; если ядро уже живёт — только прокси."""
        if self._shutting_down:
            # Пользователь вышел раньше, чем сработал таймер: поднимать Xray и
            # включать системный прокси на мёртвый порт нельзя.
            return
        try:
            if xray.is_running():
                self.sync_proxy_state()
            else:
                activity.log("подключаюсь при входе")
                self.set_proxy(True)
        except Exception:  # noqa: BLE001
            pass

    def _loop(self) -> None:
        last_loop_error = 0.0
        while not self._shutting_down:
            try:
                self.refresh()
                self._maybe_droute_startup()
                self._maybe_game_startup()
                self._maybe_tun_startup()
                self.check_proxy_health()
                self._maybe_apply_telegram()
                # Во время обновления/лечения не трогаем режим потока и не
                # лечим повторно: иначе можно оборвать чужой перезапуск Xray.
                if not self.busy and not self.updates_running:
                    self._maybe_refresh_servers()
                    self.check_stream_fallback()
                    self._maybe_zapret_off_routes()
                    self._maybe_guard()
                # Проверку не прячем в блок занятости: иначе во время долгой
                # операции отчёт стареет, и guard лечит по кэшу. run_health(
                # heal=True) сам лечит уже по свежему отчёту.
                self._maybe_health()
            except Exception as exc:  # noqa: BLE001
                # Цикл не роняем, но и не глотаем молча: раз в 5 минут пишем
                # причину в журнал, чтобы баг не прятался (план 5.7/C1).
                now = time.time()
                if now - last_loop_error >= 300.0:
                    last_loop_error = now
                    try:
                        activity.log(
                            f"фоновый цикл: {type(exc).__name__}: {exc}",
                            kind="warn")
                    except Exception:  # noqa: BLE001
                        pass
            # Мусор в config.json не должен убивать цикл: интервал считаем в
            # try, держим в разумных пределах.
            try:
                interval = float(self.cfg.get("refresh_seconds") or 5)
            except (TypeError, ValueError):
                interval = 5.0
            time.sleep(min(600.0, max(1.0, interval)))

    def stop(self) -> None:
        # Сначала гасим отложенные действия: иначе автоподключение сработает
        # после остановки Xray и включит прокси на мёртвый порт.
        self._shutting_down = True
        # API и задачи гасим первыми: новые вызовы из окна должны получить
        # отказ, пока мы ещё не остановили Xray.
        api = getattr(self, "api", None)
        if api is not None:
            shutdown = getattr(api, "shutdown", None)
            if callable(shutdown):
                try:
                    shutdown()
                except Exception:  # noqa: BLE001 - выход не должен падать
                    pass
        jobs = getattr(self, "jobs", None)
        if jobs is not None:
            shutdown = getattr(jobs, "shutdown", None)
            if callable(shutdown):
                try:
                    shutdown()
                except Exception:  # noqa: BLE001
                    pass
        timer = self._autoconnect_timer
        if timer is not None:
            timer.cancel()
            self._autoconnect_timer = None
        # Первый показ и событие от второго экземпляра больше не нужны.
        show_timer = self._show_timer
        if show_timer is not None:
            show_timer.cancel()
            self._show_timer = None
        if self._show_event is not None:
            runtime.close_show_event(self._show_event)
            self._show_event = None
        # Не оставляем мёртвый системный прокси после выхода.
        # Сначала снимаем TUN: иначе 0.0.0.0/0 остаётся в туннеле с уже
        # погашенным Xray, и машина выходит из сети.
        self._release_tun("при выходе")
        try:
            xray.stop(port=int(self.proxy.get("port") or 10818))
        except Exception:  # noqa: BLE001
            pass
        self.panel.close()
        if self._icon is not None:
            self._icon.stop()
