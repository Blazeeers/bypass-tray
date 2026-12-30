# Покрытие контракта Bypass Tray

## Rust-клиент (P8): экраны 01–48 и модули

Разделы ниже — про C#-версию (заморожена). Актуальный Rust-клиент — этот раздел.

Экраны Атласа «01»…«48» (`apps/ui/src/fixtures.rs::SCREEN_IDS`). Статус:
реализован в модели (`apps/ui/src/model.rs`) и в оболочке (`apps/ui/ui/app.slint`),
есть захват `--capture <id>` (данные — фикстуры). Кадр снимается BitBlt, 1360×900 DIP.

| Экран | Название | Реализация | Capture |
|---|---|---|---|
| 01 | Схема (Главная) | да | да |
| 02 | Сеанс | да | да |
| 03 | Профили | да | да |
| 04 | Автоматика | да | да |
| 05 | Сервисы | да | да |
| 06 | Серверы VPN | да | да |
| 07 | Модули | да | да |
| 08 | Установка | да | да |
| 09 | Проверки | да | да |
| 10 | События | да | да |
| 11 | Маркеры (режим разработчика) | да | да |
| 12 | Испытания (режим разработчика) | да | да |
| 13 | Контракт (режим разработчика) | да | да |
| 14 | Общие (Настройки) | да | да |
| 15 | Сеть | да | да |
| 16 | Перенос | да | да |
| 17 | Обновления | да | да |
| 18 | О программе | да | да |
| 19–22 | Мастер «Создать профиль», шаги 1–4 | да | да |
| 23 | Расширенные правила | да | да |
| 24 | Настроить главную | да | да |
| 25 | Трафик | да | да |
| 26 | Активные потоки | да | да |
| 27 | Разбор маршрута | да | да |
| 28 | Сценарии | да | да |
| 29 | YouTube · почему через VPN? | да | да |
| 30 | Переход на игровой профиль | да | да |
| 31 | Профиль ожидает применения | да | да |
| 32 | Добавить сервер | да | да |
| 33 | Добро пожаловать | да | да |
| 34 | Выйти из Bypass Tray? | да | да |
| 35 | Связь с ядром потеряна | да | да |
| 36 | Разрешить VPN один раз? | да | да |
| 37 | Сравнение профилей | да | да |
| 38 | Добавить исключение | да | да |
| 39 | — | нет: id не входит в список `--capture`, в коде не реализован | нет |
| 40 | Подключение остановлено | да | да |
| 41 | Ручное управление | да | да |
| 42 | Автоматический резерв | да | да |
| 43 | Новое правило · предпросмотр | да | да |
| 44 | Создать сценарий | да | да |
| 45 | Проверка резервной копии | да | да |
| 46 | Обновление ядра | да | да |
| 47 | Добавить сайт | да | да |
| 48 | Уведомления | да | да |

Итого: 47 из 48 реализованы и снимаются; экран 39 не реализован (открыт для
следующего этапа). Оболочка — `--capture shell`, витрина компонентов —
`--capture components`.

Модули и тесты (прогон P8, 454 теста, 0 проваленных):

| Crate | Модули | Тесты |
|---|---|---|
| protocol | frame, rpc | 12 |
| core-client | client, endpoint, error | 16 |
| state | api, model, machine, commands, fake, live, gateway | 34 |
| ipc-bridge | protocol, session, bridge | 30 |
| graph | model, ingest, aggregate, geometry, csv | 13 |
| tray | app, args, menu, exit, win32, log | 34 |
| ui | model, nav, pipe, capture, fixtures, theme, traffic, home_layout, scenarios, first_run, single_instance, data, log, args | 315 |

---

Шаблон на этапе 0. Одна строка — один метод реестра `contracts/ipc/v1/registry.json` (79 методов, ядро 466daef) либо маркер.
Заполняется по мере реализации: источник в коде — файл и класс клиента; экран — экран интерфейса; тест — имя теста; наблюдение — факт вызова на реальном ядре.

Колонки: метод или маркер | источник в коде | условие появления | экран | тест | ожидаемое значение | наблюдение | результат | причина пропуска

## Сводка сдачи (этап 9)

Контракт IPC v1 (реестр `contracts/ipc/v1/registry.json`, ядро 466daef) — **79 методов**.

| Категория | Кол-во | Состав и причины |
|---|---|---|
| Обработчик есть в клиенте | 72 | в том числе 7 служебных (core.hello, events.subscribe, operations.get, jobs.list/get/cancel, state.get) |
| Вызвано на реальном ядре (интеграционные тесты на настоящем демоне) | 22 | core.hello, core.health, state.get, events.subscribe, settings.get, settings.patch, routing.state, connection.nodes, connection.start (BUSY с неполным профилем), panic.disable_all, panic.resume, profiles.list, quality.nodes, connections.list, reachability.status, modules.list, modules.plan, modules.runtime.status, health.get, networks.list, routes.list, routes.audit (dry_run) |
| Недоступно на Windows или этой сборке | 12 | guard.arm — платформенное ограничение (только Linux); droute.install/uninstall — адаптер DRoute не подключён в лабораторной сборке (FEATURE_UNAVAILABLE); updater.hello/status/check/install/rollback/policy.get/policy.set/modules.apply/modules.rollback (9) — bypass-updater.exe отсутствует в bin ядра на этой машине (есть в комплекте `bypass-manager\bin`) |
| Без обработчика | 7 | см. список ниже |
| Обработчик есть, но не вызывался на реальном ядре (условия среды) | 38 | 72 − 22 − 12: connection.select/restart (каталог узлов пуст), quality.test/history (цели quality_test_targets не настроены), routes.apply/rollback (изменение маршрутов машины запрещено условием), system.elevated (UAC не запрашивался), migration.tray.* (каталог трея ядром не задан), transfer.* (нет формата переноса на машине), service_catalog.import (нет издателя/ключей), core.prepare/commit/abort_update (ручная транзакция — отдельное действие), modules.* (модули не установлены), connection.start с полным профилем (профиль пуст) |

Проверка: 22 + 38 + 12 + 7 = 79.

**Без обработчика (7), причины по каждому:**

- `profiles.list`, `profiles.apply` — профили ядра (mode/active_profile/catalog/active_node) клиент не редактирует (решение этапа 4: пользовательские правила живут в routing_profiles/routing_active); profiles.list вызывался только интеграционным тестом «не сломан после патчей».
- `catalog.update` — источник каталога («source») не определён в UI-сценарии; импорт каталога сервисов покрыт `service_catalog.import` (этап 4).
- `zapret.sweep`, `zapret.set_strategy`, `zapret.restart` — сценарий сравнения zapret2 (ZapretCompareController, ModuleProbes.cs) использует `modules.runtime.stop/start` и `modules.profiles.select`; методы zapret.* в приложении не вызываются (таблица «Контракт» помечает их «нет обработчика»).
- `tgws.restart` — не вызывается подряд с `modules.runtime.restart` (один механизм перезапуска за раз); отдельного вызова в приложении нет.

**Маркеры** (docs/markers.md): описателей полей — **34**; наблюдались на этой машине — **27**; не наблюдались — 7 (executor.path_stale, executor.path_measured_at, событие routing.action_required, reachability.reason/proof/budget_bytes/reserve — цели не настроены/событие не публиковалось). Коды ошибок реестра — **17**, все с обработчиком (CoreErrorClassifier); наблюдались на реальном демоне — **3** (BUSY, STALE_REVISION, INVALID_PARAMS). job_states — 8 (терминальных 3).

**Проверки T01..T19** (таблица ниже): пройдено — **12** (T01–T07, T14–T17, T19 частично: 200 вызовов); «Не проверено» — **7** (T08–T13, T18: контролируемый стенд/ручной шаг недоступны на машине разработчика; причины по каждому — в таблице).

| Метод/маркер | Источник в коде | Условие появления | Экран | Тест | Ожидаемое значение | Наблюдение | Результат | Причина пропуска |
|---|---|---|---|---|---|---|---|---|
| core.hello | Ipc/Transport/HelloClient.cs; Application/Scenarios/CoreGateway.cs | подключение к ядру | Обзор, Система | RealDaemonTests | api_version, capabilities, instance_id | вызван на реальном демоне (этап 2) | проверено | — |
| core.health | Application/Scenarios/ReadinessModel.cs; CoreMonitor.cs; MarkerInspector.cs | после hello | Обзор, Система, Маркеры | ReadinessModelTests, RealDaemonGraphTests | readiness.*, executor.path | вызван на реальном демоне (этапы 2, 5) | проверено | — |
| state.get | CoreGateway.FetchSnapshotAsync; CoreMonitor.ReadStateDataAsync | после hello | все экраны | RealDaemonTests | revision, data, instance_id, event_seq | вызван на реальном демоне (этап 2) | проверено | — |
| events.subscribe | CoreGateway.SubscribeEventsAsync | после снимка | — | EventStoreTests, FakeCoreGatewayTests | события с seq | вызван на реальном демоне (этап 2) | проверено | — |
| connections.list | Application/Graph/GraphProvider.cs (постранично, курсор — позиция) | опрос графа при видимости | Обзор (граф) | GraphTests, GraphProviderTests, RealDaemonGraphTests | потоки relay: flow_id, target (маскированный), upstream, счётчики | вызван на реальном демоне (этап 5): пустой список без адаптивной сессии | проверено | — |
| quality.nodes | CoreMonitor.cs; GraphProvider.cs | опрос | Узлы VPN, Обзор (граф) | VpnNodesModelTests, RealDaemonGraphTests | узлы, rx_bps/tx_bps | вызван на реальном демоне (этап 3) | проверено | — |
| routing.state | CoreMonitor.cs; GraphProvider.cs; RoutingProfiles.cs | опрос | Профили, Обзор (граф) | RoutingProfilesTests, RealDaemonRoutingTests | routing_active, profile_pending, effective | вызван на реальном демоне (этап 4) | проверено | — |
| reachability.status | MainViewModel (панель «Режим»); GraphProvider.cs; MarkerInspector.cs | опрос | Профили, Обзор (граф), Маркеры | RoutingAutomationTests, RealDaemonGraphTests | effective_mode, reason, budget | вызван на реальном демоне (этап 4) | проверено | — |
| reachability.explain | MainViewModel.RunExplainDecisionAsync; карточка графа («Объяснить») | по действию пользователя | Профили, Обзор (граф) | Unit-форматирование | путь, причина, достоверность | на реальном демоне с настроенными целями не проверялся | не проверено | цели не настроены |
| modules.list | MarkerInspector.cs (вкладка «Маркеры») | обновление маркеров | Система (Маркеры) | RealDaemonGraphTests | список модулей | вызван на реальном демоне (этап 5): пустой список | проверено | — |
| jobs.list / jobs.get / jobs.cancel | CoreGateway (обёртки) | по действию | — | FakeCoreGatewayTests | задания | вызывались на фейковом сервере (этап 2) | проверено | — |
| остальные методы (settings.*, connection.*, profiles.*, panic.*, quality.test/history, service_catalog.import, operations.get, updater.*, transfer.*, routes.*, networks.*, zapret.*, tgws.*, droute.*, guard.*, migration.*, catalog.update, health.*) | см. этапы 1–4 в PROGRESS.md | — | — | — | — | — | — | — |

Сводка этапа 0: методов в реестре — 79; в каталоге намерений приложения — 79 (tools/SyncContract.ps1, расхождений 0); обработчиков в коде — 0; вызвано на реальном ядре из приложения — 0 (status/doctor получены обходом bypass-ctl).

Сводка этапа 5: новые использованные методы — connections.list (граф, постраничный опрос), modules.list (инспектор маркеров); reachability.status и quality.nodes используются раньше, теперь и в графе. Вызвано на реальном демоне из приложения: connections.list (пустой список — без адаптивной сессии), modules.list (пустой список). Не использовано: stats.updated (подписка events.subscribe со stats=true не оформляется — отдельный канал графа не нужен при опросе connections.list), guard.arm, droute.*, routes.* — см. docs/core-gaps.md.

## Сводка этапа 7 (обработчики и покрытие)

Полная таблица 79 методов с доступностью и последними вызовами — экран «Контракт» приложения (ContractTable.cs); здесь — обработчики этого этапа и оставшиеся без обработки.

Получили обработчик на этапе 7 (источник → экран):

| Метод | Источник в коде | Экран | Тест | Наблюдение на реальном ядре |
|---|---|---|---|---|
| checks.run | Application/Scenarios/ChecksModel.cs | Проверки (Задания) | ChecksModelTests | не вызывался (пробы требуют целей) |
| health.get | ChecksModel.cs | Проверки (Готовность) | ChecksModelTests, RealDaemonStage7Tests | вызван на реальном демоне |
| health.run | ChecksModel.cs | Проверки (Готовность) | ChecksModelTests | не вызывался (активный прогон — по кнопке) |
| reachability.status | ChecksModel.cs (ранее — панель «Режим», граф) | Проверки (Достижимость) | ChecksModelTests, RealDaemonStage7Tests | вызван на реальном демоне |
| reachability.explain | ChecksModel.cs (ранее — «Профили», карточка графа) | Проверки (Достижимость) | ChecksModelTests | не вызывался (цели не настроены) |
| reachability.reset | ChecksModel.cs | Проверки (Достижимость) | ChecksModelTests | не вызывался (требует подтверждения) |
| networks.list | Application/Scenarios/NetworkModel.cs | Сеть | NetworkModelTests, RealDaemonStage7Tests | вызван на реальном демоне |
| routes.list | NetworkModel.cs | Сеть | NetworkModelTests, RealDaemonStage7Tests | вызван на реальном демоне |
| routes.audit | NetworkModel.cs | Сеть | NetworkModelTests, RealDaemonStage7Tests | задание принято на реальном демоне (dry_run) |
| routes.apply | NetworkModel.cs | Сеть | NetworkModelTests | не вызывался (изменение маршрутов машины запрещено условием) |
| routes.rollback | NetworkModel.cs | Сеть | NetworkModelTests | не вызывался |
| system.elevated | NetworkModel.cs | Сеть | NetworkModelTests | не вызывался (UAC не запрашивался) |
| droute.install / droute.uninstall | NetworkModel.cs | Сеть | NetworkModelTests | не вызывался (адаптер DRoute не подключён) |
| guard.arm | NetworkModel.cs | Сеть | NetworkModelTests | не вызывался (только Linux) |
| migration.tray.plan / migration.tray.apply | Application/Scenarios/MigrationModel.cs | Перенос | MigrationModelTests | не вызывался (каталог трея ядром не задан) |
| transfer.analyze / export / import / restore | MigrationModel.cs | Перенос | MigrationModelTests | не вызывался |
| updater.hello / status / check / install / rollback / policy.get / policy.set / modules.apply / modules.rollback | Application/Scenarios/UpdaterClient.cs, UpdateModel.cs | Обновления | UpdateModelTests | не вызывался (bypass-updater.exe отсутствует в bin ядра на этой машине) |
| core.prepare_update / commit_update / abort_update | UpdateModel.cs (через ICoreGateway) | Обновления | UpdateModelTests | не вызывался (ручная транзакция — отдельное действие) |

Раньше обработанные методы этапов 1–6 не изменились (settings.get/patch, connection.*, profiles.*, panic.*, quality.*, modules.*, routing.*, service_catalog.import и др.) — см. этапы 1–6 в PROGRESS.md.

Без обработчика (осознанно, этап 7; причины — в сводке сдачи выше): catalog.update (источник «source» не определён в UI-сценарии; импорт каталога покрыт service_catalog.import на этапе 4), zapret.restart / zapret.set_strategy / zapret.sweep (сценарий сравнения zapret2 использует modules.runtime.stop/start и modules.profiles.select — методы zapret.* в приложении не вызываются), tgws.restart (не вызывается подряд с modules.runtime.restart — семантика этапа 6), profiles.list / profiles.apply (профили ядра клиент не редактирует). Служебные методы (core.hello, events.subscribe, operations.get, jobs.list/get/cancel, state.get) помечены «служебный — внутри сценария» и обработчиком экрана не являются.

## Сводка этапа 8 — испытания T01..T19

Исполняемые сценарии: `src/Application/Testing` (TestRunner, ScenarioCatalog, RunJournalStore, RunReport) + `tests/Unit/AutoScenarios.cs` (авто без сети) и `tests/Integration/RealDaemonScenarioTests.cs` (интеграционные). Отчёт-пример: `docs/report-sample/report.md` / `report.json` (генерирует `ScenarioReportTests`; прогон — `tools/run-tests.ps1`).

| ID | Сценарий | Режим | Статус | Источник доказательства | Причина «Не проверено» |
|---|---|---|---|---|---|
| T01 | Запуск без компонентов | интеграционный с демоном | пройден | integration-тест (RealDaemonScenarioTests) | — |
| T02 | Дроблёные кадры / неверный токен / несовместимая версия | авто без сети | пройден | unit-тест (FakeCoreServer) | — |
| T03 | Пропуск событий и перезапуск | авто без сети | пройден | unit-тест (FakeCoreServer) | — |
| T04 | Двойной start и потеря ответа | авто без сети | пройден | unit-тест (FakeGateway + SessionController) | — |
| T05 | Создать A и B, изменить A, перезапустить | авто без сети | пройден | unit-тест (FakeGateway, settings.patch) | — |
| T06 | Конкурентная правка | авто без сети | пройден | unit-тест (STALE_REVISION → черновик → повтор) | — |
| T07 | Manual → Profile → Automatic | авто без сети | пройден | unit-тест (RoutingAutomationEditor) | — |
| T08 | Остановка основного пути | контролируемый стенд | Не проверено | — | Требуется стенд (основной путь + резерв): на машине разработчика недоступен |
| T09 | Строгий VPN и недоступный узел | контролируемый стенд | Не проверено | — | Требуется стенд и выключенный узел: недоступен |
| T10 | TGWS: отключение и восстановление | контролируемый стенд | Не проверено | — | Модуль tg-ws-proxy не установлен на машине разработчика |
| T11 | Сравнение zapret2 | контролируемый стенд | Не проверено | — | Модуль zapret2 и цели quality_test_targets недоступны |
| T12 | Разные процессы и игровые порты | контролируемый стенд | Не проверено | — | Требуется стенд с двумя процессами и игровым портом |
| T13 | TUN, отказ UAC и штатная остановка | ручной | Не проверено | — | TUN без прав недоступен («operation not permitted», docs/lab-status.txt); UAC не запрашивался |
| T14 | Panic и resume | интеграционный с демоном | пройден | integration-тест (RealDaemonScenarioTests) | — |
| T15 | Перенос, неправильная подпись и откат | авто без сети | пройден | unit-тест (VERIFY_FAILED bad_signature) | — |
| T16 | Отмена задания и выход в трей | авто без сети | пройден | unit-тест (GraphProvider SetVisible + jobs.cancel) | — |
| T17 | Экспорт с контрольными секретами | авто без сети | пройден | unit-тест (RunReportTests, ScenarioReportTests) | — |
| T18 | Потеря сети, сон и пробуждение | ручной | Не проверено | — | Сон/пробуждение — ручной шаг; часть «обрыв → IsStale → переподключение» покрыта авто-тестами фейкового сервера |
| T19 | Длительная работа и нагрузка | авто без сети (короткий прогон) | пройден (частично) | unit-тест (200 вызовов через FakeCoreServer) | Длительная нагрузка (CPU, память, часы работы) — ручной шаг |

Категории (ТЗ этап 8): «пройден» — условие успеха выполнено; «Не проверено» — условия проверки нет (стенд/ручной шаг), причина конкретна; «Ошибка» — отказ доступной функции (в прогоне не встречалось); «Не поддерживается» — неприменимость к ОС (TUN без прав — T13).