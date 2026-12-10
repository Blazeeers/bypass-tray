# Справочник модулей

Назначение и ключевой публичный API каждого модуля пакета `bypass_tray`
(54 модуля, ~40 000 строк). Версия 2.0.4. Модули сгруппированы по подсистемам;
внутри группы — по алфавиту.

Обозначения: «Вход» — точка входа/жизненный цикл; «Ядро» — механизмы обхода;
«UI» — интерфейс; «Данные» — конфиг/состояние/журналы; «Система» — интеграция
с Windows.

---

## Вход и жизненный цикл

### `__init__.py`
Пакет. Задаёт версию пакета (читается `updates.widget_version()` из
`pyproject.toml`).

### `__main__.py` — вход
Точка входа `python -m bypass_tray` и `Обходы.exe`. Разбор аргументов
(`argparse`), singleton (мьютекс + PID-файл), изолированный профиль
(`--config-dir`), CLI-режимы (`--status`, `--health`, `--diagnose`,
`--route-audit`, `--updates`, `--export`, `--import`, `--check`, `--history`,
`--setup`, `--sweep-strategies`), запуск трея (`_run_tray`). Ключевое:
`main()`, `_build_parser()`, `_apply_config_dir()`, `_acquire_single_instance()`.

### `runtime.py` — Система
Среда выполнения: `is_frozen()` (PyInstaller), `data_dir()` (постоянная папка
в `%LOCALAPPDATA%`), `module_argv()` (запуск себя отдельным процессом),
`ensure_streams()` (stdout/stderr для `console=False`), событие «показать окно»
(`create_show_event`/`signal_show_event`/`wait_show_event`),
`enable_dpi_awareness()` (намеренно не включается — см. план C2).

### `app_paths.py` — Система
Пути установки: `app_dir()` (папка exe/исходников), `is_frozen()`, различение
`bin`/`data` рядом с программой и в `_MEIPASS`. Используется деинсталлятором и
сборкой.

### `startup_log.py` — Данные
Журнал запуска (`startup.log`): `install_hooks()` (ловит даже падения импорта),
`write()`, `tail()`, `version()`, `log_file()`. Ставится до всех импортов в
`main()`.

---

## Ядро приложения и мост UI

### `app.py` — ядро (3990 строк)
Класс `TrayApp` — сердце приложения. Иконка трея (`pystray`), меню, главное
окно (WebView2 или Tk), фоновый цикл `_loop` (статусы каждые `refresh_seconds`),
тумблеры (zapret, TUN, Telegram, Droute), действия (`start/stop/restart`),
переключение серверов, проверки (`run_health`, `run_guard`), обновления,
перебор стратегий, паника. Управляет `busy`-состояниями и потоками.
Ключевое: `start()`, `stop()`, `refresh()`, `set_zapret()`, `set_tun()`,
`set_telegram_mode()`, `run_health()`, `run_guard()`, `_run_action_busy()`.

### `api.py` — UI (3672 строк)
Фасад команд для WebView2. Класс `Api`: белый список действий (`ACTIONS`),
публичные методы (`public_api()` → `status`, `actions`, `jobs`, `snapshot`,
`get_config`, `get_wizard`, `get_jobs`, `get_activity`, `get_servers`,
`get_profiles`, `get_scenarios`, `get_diagnostics`, `action`), диспетчер
`action()` (никогда не бросает), маскирование секретов, живые проверки
(`LiveChecks`). Единственная точка входа команд UI.

### `bridge.py` — UI
`WebBridge`: мост бэкенд → WebView2. `emit()` из любого потока кладёт событие
в очередь; единственный поток `web-bridge` вызывает `evaluate_js` →
`window.__bypassEmit(...)`. Секреты маскируются до JS, события `state`
дросселируются по подписи.

### `web_window.py` — UI
`WebPanel` и фабрика `make_panel`. Окно `pywebview` + локальный статический
сервер `StaticServer` на свободном порту `127.0.0.1`: путь со случайным
токеном `/t/<token>/`, без него 404; защита от path traversal; CSP/nosniff.
Откат на Tk при отсутствии WebView2. `webview_available()`.

### `jobs.py` — UI
`JobRunner`: длинные задачи в daemon-потоках с прогрессом, отменой и
shutdown. Отказ `accepted=False, reason="busy"` при наложении. Лимит реестра
задач, копии наружу.

---

## Интерфейс (Tk-запасной и общие виджеты)

### `ui.py` — UI (2735 строк)
Запасная панель на Tkinter (`ui.Panel`): шапка, карточки VPN/сервисов/обновлений,
журнал, тумблеры, кнопки. Используется при `ui_engine="tk"` или отсутствии
WebView2.

### `settings_ui.py` — UI (2640 строк)
Окно/страница настроек (Tk): «Соединение», «Обход DPI», «Интерфейс»,
«Автозапуск», «Программа», «Расширенные» (TUN, Droute, маршруты, компоненты,
удаление). Правила `xray_routes`, свои проверки `health_items`.

### `widgets.py` — UI
Canvas-виджеты: карточки, кнопки, тумблеры, прокрутка (`ScrollBody`),
раскрывающиеся секции. Без анимаций (переключение одним кадром).

### `wizard.py` — UI
Мастер первого запуска (`Wizard`): шаги `transfer → components → vpn →
telegram → profiles → strategy → verify → autostart → done`, состояние в
файле мастера, `needs_run()`, `is_done()`.

### `theme.py` — UI
Светлая/тёмная схема (`theme_mode`: auto/light/dark), палитра, шрифты.
`is_dark()` читает системную тему из реестра.

### `icons.py` — UI
Рисование иконок трея и панели (Pillow, 4× суперсэмплинг + LANCZOS):
`make_icon(state, color)`, `make_app_icon()`. Глифы: галочка, «!», щит, стрелки.

---

## Механизмы обхода

### `xray.py` — ядро (3303 строки)
Клиент Xray: разбор ссылок (`parse_vless/vmess/trojan/ss`), подписки
(`fetch_subscription`, `collect_links`), ранжирование серверов (`rank_servers`,
`pick_server`), сборка конфига ядра (`build_config`), запуск/остановка
(`start`/`stop`/`restart`), системный прокси в HKCU (`set_system_proxy`),
переключение серверов (`switch_server`), проверка туннеля (`verify`),
антипетля, `ensure_core()` (своё ядро из `bin` или скачивание релиза).
Общий `RLock` вокруг start/stop/restart/switch.

### `tun.py` — ядро (883 строки)
Полный туннель: tun2socks + wintun. `start()`/`stop()`/`set_enabled()` с полным
откатом, адрес адаптера, маршрут `0.0.0.0/0`, антипетля /32 через физшлюз,
обход приватных подсетей, DNS, `watchdog()` (если tun2socks умер — снять
маршруты), отличение чужого pid (`_process_is_ours`).

### `zapret_core.py` — ядро
Определение версии zapret: v1 (`winws.exe`) или 2.0 (`winws2.exe`), чтение
стратегий и файлов `utils\*.enabled`.

### `strategy.py` — ядро (740 строк)
Автоподбор стратегий zapret: `extract_command()` (раскрытая команда из `.bat`),
`probe_url()`/`measure()` (замеры с порогом байт), `sweep()` (последовательный
перебор всех `general*.bat`, установка лучшей через `install_service()`),
`run_sweep()` (точка входа процесса с UAC). Контрольный адрес для отличия
«стратегия не работает» от «интернета нет».

### `blocked.py` — ядро
Встроенный список заблокированных доменов Re:filter
(`data/geosite-refilter.dat`, категория REFILTER): `ensure()` (офлайн-копия в
`bin`), `update()` (скачивание + проверка GeoSiteList + `xray.exe -test`),
`info()`. Правило `ext:geosite-refilter.dat:REFILTER` через прокси.

### `droute.py` — ядро
Droute — отдельный SOCKS-inbound для голоса Discord и игр (WARNO подменяет
`version.dll`, чтобы TCP+UDP шли через SOCKS). Установка/удаление в папку игры,
реестр HKCU\Software\droute, `uninstall_from()`.

### `networks.py` — ядро
Ключ сети (MAC шлюза → адрес шлюза → SSID → `default`) и память стратегии
zapret по сетям (`networks.json`): `current()`, `remember()`, `strategy_for()`.
Смена сети раз в минуту применяет сохранённую стратегию.

---

## Telegram и VPN-импорт

### `telegram.py` — ядро
Применение маршрута Telegram (`apply(cfg, mode)`): `xray` (SOCKS5 Xray) или
`tgws` (tg-ws-proxy). Остановка/запуск tg-ws-proxy, снимок endpoint.

### `telegram_config.py` — ядро
Генерация конфига tg-ws-proxy и ссылки `tg://proxy`; адрес прослушивания
(`_listen_host`).

### `vpn_subscription.py` — Данные
Скачивание и разбор VPN-подписки (ссылки/JSON/base64) с кэшем и обработкой
ошибок.

### `vpn_import.py` — Данные
Импорт серверов из ссылок/подписки/JSON в конфиг (`xray_links`), разбор и
нормализация.

---

## Здоровье, мониторинг, маршруты

### `health.py` — ядро (1414 строк)
Проверки сервисов: `_http`/`_fetch_direct`/`_fetch_via_proxy` (напрямую мимо
системного прокси или через локальный прокси), видео-проба YouTube
(`_youtube_video`, `probe_youtube_video`), пункты `zapret/youtube/discord/
deepseek/telegram/tgwsproxy/vpn/tun`, `collect()` (параллельно, до 4 потоков,
вердикт ok/warn/fail), кэш в `health.json`. Защита от gzip-бомб, лимиты тела.

### `guard.py` — ядро
«Надзиратель»: `heal()` без UAC из фона — поднимает tg-ws-proxy, перезапускает
TUN при падении tun2socks, эскалация VPN (до 5 серверов, бэкофф 15/30/60 мин,
затем оверрайд маршрута), сброс при смене сети. Ошибки → warnings, троттлинг
журнала раз в час.

### `status.py` — ядро
Сбор статусов (`collect(cfg)`): процессы (psutil), порт прокси, служба zapret
(реестр HKLM), стратегия (отпечаток командной строки), tg-ws-proxy, admin.
TTL-кэш 1.5 с, `invalidate()`. `is_admin()`, `port_open()`.

### `routes.py` — ядро (1264 строки)
Маршруты доменов: `clean_domain`/`normalize_user_domain`/`is_valid_domain`,
`audit()` (прямые и через прокси, ThreadPoolExecutor), `decide_route`
(трёхзначная логика), оверрайды в `route_overrides.json` (RLock на
read-modify-write), `apply_audit()`/`apply_now()`, обработка TLS-ошибок
(отличение ТСПУ от локального доверия к сертификату).

### `history.py` — Данные
История здоровья (`health_history.json`): компактные записи отчётов, окно 48
часов, до 2000 записей, `summary()` (uptime, сбои, смены серверов, автолечение).

### `activity.py` — Данные
Журнал действий (`activity.json`, последние 60): `log(text, kind)`, `recent()`.
Секреты маскируются при чтении.

### `diagnostics.py` — ядро
Диагностика окружения и подсказки исправлений: `diagnose()` возвращает список
проблем с готовыми действиями (служба не установлена, ядро устарело, WinDivert
заблокирован, нет подписанного VPN, TUN конфликтует).

### `diagnose.py` — Данные
Диагноз по последнему отчёту (`diagnose()`): одна причина и одно действие из
отчёта, состояния прокси, режима и истории.

---

## Действия и интеграция с Windows

### `actions.py` — Система (1206 строк)
Действия с UAC и окнами консоли: `start_zapret`/`stop_zapret`/`restart_zapret`,
`control_service()` (`sc stop|start|restart` + UAC через `ShellExecuteW`),
`start_tgws`/`stop_tgws`, `kill_process()` (`{killed, denied}`),
`resolve_bat()` (защита от path traversal), `_elevate_batch()`, `_decode()`
(OEM-кодировки cp866/cp1251), `service_state()`, `is_admin()`.

### `scheduled_task.py` — Система
Планировщик задач Windows для планового перебора стратегий: регистрация задачи
через XML (base64 в `-EncodedCommand`), проверка владельца каталога ProgramData
(S-1-5-32-544/S-1-5-18), защита от TOCTOU, `wait_registered()` (сверяет
действие + RunLevel), `task_signature()`.

### `autostart.py` — Система
Автозапуск: ярлык `.lnk` в папке «Автозагрузка» через PowerShell WScript.Shell.
`enable()` (атомарная подмена, экранирование кавычек `_ps_quote`), `disable()`,
`is_enabled()` (ярлык ведёт на текущую цель), `current_target()`.

### `panic.py` — ядро
Аварийный выключатель: `disable_all()` гасит всё по порядку (proxy → TUN → VPN
→ zapret → Droute → tg-ws-proxy), каждый шаг изолирован; `restore_system_proxy()`
возвращает прокси (только свой, по бэкапу или метке), `probe_internet()` —
проба прямого интернета.

---

## Установка и обновления

### `components.py` — Система (886 строк)
Установка zapret и tg-ws-proxy из официальных релизов (атомарно: `.part` +
`os.replace`), `install_all()`, `zapret_state()`, `remember_install()`,
`latest_zapret_release()`. Проверка состава и версий.

### `components_auto.py` — Система
Автообновление компонентов: `status(cfg)` (кэш тегов без сети), автоустановка
отсутствующих при `auto_update_components`.

### `updates.py` — Система (1081 строка)
Проверка и установка обновлений: `REPOS` (zapret, tg-ws-proxy, Xray-core),
`check_all()`, `update_all()` (останавливает прокси, атомарные загрузки),
`widget_version()`, `_safe_url()` (белый список доменов GitHub), `extract_zip()`
(защита от zip-slip и zip-бомб), `_member_parts()`.

### `self_update.py` — Система
Самообновление программы: `start(release)` — скачивание архива, проверка,
запись скрипта обновления и запуск с UAC; ожидает завершения текущего процесса.

### `app_update.py` — Система (560 строк)
Проверка релиза программы: `latest_release()`, `current_version()`,
`_is_newer()`, `prepare()` (скачивание + проверка SHA256 опубликованного
digest + лимит размера + проверка состава), `_sha256()`, `cached()`.
В исходниках самообновление недоступно.

### `uninstall.py` — Система
Деинсталляция: `build_script()` (пишет `uninstall.ps1` в
`%TEMP%\bypass-tray-uninstall\`), `manifest()` (свои файлы), `is_own_entry()`,
`foreign_entries()` (чужие не трогает), `start()` (запуск с UAC), `launch()`.

---

## Конфиг, данные, перенос

### `config.py` — Данные (1295 строк)
Конфиг и состояние: `load_config()`/`save_config()` (атомарная запись, битый
JSON → `.bak`, read-error latch), `DEFAULTS`, нормализация всех типов, миграции
(`xray_routes`, тема, health_items), `atomic_write()`, пути (`config_dir()`,
`config_path()`), изолированный профиль (`set_config_dir`/`is_isolated`),
автопоиск путей zapret/tg-ws-proxy.

### `secrets.py` — Данные
Модуль маскирования секретов: `redact_obj()`/`redact()` — ссылки, UUID, ключи
REALITY; fail-closed (сбой маски → `{}`/`***`), обработка циклов через `id()`,
идемпотентность, ambivalent keys. Структура и хост остаются читаемыми.

### `transfer.py` — Данные
Перенос настроек: `export_settings()` (без секретов или с `--with-secrets`),
`import_settings()` (проверка типов по `DEFAULTS`, резервная копия, отчёт
`applied`/`skipped`/`dropped`).

### `traffic.py` — Данные
Счётчики трафика через StatsService Xray (`xray api statsquery`):
`update()` с `MIN_INTERVAL`, uplink/downlink по инбаундам.

### `xraystats.py` — Данные
Обёртка над StatsService Xray: чтение накопительных счётчиков трафика.

### `profiles.py` — Данные (878 строк)
20 готовых профилей игр/стримов (Steam, Discord, YouTube, Twitch, Roblox, Epic,
Battle.net, Valorant, Apex, OBS и др.): описания, маршруты (`direct`/`proxy`),
бейджи «нужен VPN»/«нужен аккаунт региона», `verify`-списки.

### `presets.py` — Данные
Четыре сценария мастера (`just`/`games`/`streams`/`max`): меняют только
`routing_mode`, `youtube_via_vpn`, `blocked_list_enabled`. `SCENARIOS`,
`PRESETS`, `scenario_state()`, `active()`.

### `profile_templates.py` — Данные
10 шаблонов своих профилей (CS2, Dota 2, Valorant, Roblox, Warframe, Minecraft,
Steam-загрузки, Twitch-стрим, OBS, голос Discord).

### `custom_profiles.py` — Данные
Сборка своих профилей из шаблонов: `import_text()`, валидация, сохранение в
`profiles`/`profile_routes`.

---

## Сводная таблица зависимостей (упрощённо)

```
__main__ → app → {api, bridge, web_window, ui, settings_ui, wizard}
                → {status, health, guard, routes, networks}
                → {xray, tun, zapret_core, strategy, blocked, droute}
                → {actions, scheduled_task, autostart, panic}
                → {components, updates, self_update, app_update, uninstall}
                → {config, secrets, transfer, traffic, history, activity}
api → jobs, profiles, presets, vpn_import, vpn_subscription, telegram, diagnostics
config → app_paths, runtime
```

Полный граф зависимостей см. в [ARCHITECTURE.md](ARCHITECTURE.md).