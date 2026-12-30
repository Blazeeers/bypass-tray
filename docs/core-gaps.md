# Пробелы ядра: данные без публичного API

Шаблон на этапе 0. Сюда заносятся поля и сущности, которые существуют только в реализациях ответов и событий,
а также состояния, для которых нет метода реестра. Для каждого пробела — воспроизводимый пример (метод/событие,
каталог ядра, версия) и как клиент обходит пробел.

На этапе 0 пробелы не зафиксированы: сверка registry.json с Приложением А расхождений не дала
(79/79 методов, обязательные поля совпадают, docs/contract-report.md).

## Этап 5 — пробелы, зафиксированные при построении графа

| Пробел | Источник (метод/событие, ядро 466daef) | Обход клиентом |
|---|---|---|
| `connections.list.upstream` — свободный тег relay; перечень возможных значений в контракте не зафиксирован (в коде ядра тег — строка: "direct", "proxy", теги узлов/alternate-exit) | connections.list; internal/daemon/quality_rpc.go (connectionView) | Известные теги отображаются в колонки графа; неизвестный тег — вершина «путь неизвестен» с показом тега; вымышленные узлы не приписываются |
| Список connections.list — только активные потоки relay, НЕ все сокеты процесса; имя процесса недоступно (target маскируется ядром) | docs/api.md (пассивная аналитика) | Подписи графа и UI явно говорят «активные потоки relay»; фильтр «приложение» не показывается как рабочий |
| События потоков (открытие/закрытие/ошибка потока) в контракте не документированы — задокументированы только stats.updated, node.changed, routing.action_required, update.committed/aborted/resume_failed | docs/api.md; contracts/ipc/v1/event.schema.json (произвольная тема) | Обновление графа — опросом (≥2 с, один запрос в полёте); события используются только для журнала и ErrorCode (routing.action_required.blocked_by) |
| Семантика `cursor`/`next_cursor` в api.md не описана (только «строка») | internal/daemon/quality_rpc.go: курсор — кодированная позиция flow_id, сортировка по flow_id, next_cursor пуст на последней странице | Пагинация по next_cursor до пустого курсора (не более 5 страниц по 500) |
| `modules.list` на свежем профиле возвращает пустой список; полей модулей в контракте для «установка/разрешение/запуск/готовность/поколение/lease/ошибка» нет — это группы инспектора, а не поля ответа | modules.list (этап 5, реальный демон) | Инспектор показывает «поля нет»; группы заполняются по мере появления данных |
| reachability.status.reason/proof/reserve на свежем профиле отсутствуют (цели не настроены) | reachability.status (этап 5) | Маркеры «поля нет»; в карточке графа — «нет данных», не «ошибок нет» |
| Метода записи узла в контракте нет: `connection.nodes` — только чтение (params: catalog_rev); каталог узлов готовится оператором локальным файлом (`nodes.json` в data-dir, формат `{rev, nodes:[{id,name,endpoint?}]}`) и обновляется `catalog.update` (operation_id, expected_config_rev, source — путь к файлу; опциональные probe/probe2/data_probe) | registry.json (connection.nodes: op_type=read; catalog.update: op_type=long, masking=[source]); docs/api.md (схема узла nodes.json) | UI-5: вместо неработающей кнопки «Добавить» — инструкция (какой файл/каталог, формат, catalog.update, «Перечитать»); пустой каталог — «Серверов нет» + инструкция, не «ошибка» |
| Состояние процесса файлового компонента (xray/sing-box) в контракте нет: `modules.runtime.status` даёт observed только для сервисных модулей ядра | modules.runtime.status (этап 5–6); ComponentCatalog (xray/sing-box — не сервисные модули) | UI-5: три РАЗДЕЛЬНЫХ факта компонента (файлы/процесс/доступность), каждый — да/нет/нет данных; процесс файлового компонента — «нет данных», не «остановлен» |

## Этап 6 — пробелы, зафиксированные при построении экрана «Модули»

| Пробел | Источник (метод/событие, ядро 466daef) | Обход клиентом |
|---|---|---|
| «Последняя успешная проба» модуля в контракте нет: `modules.runtime.status` отдаёт last_transition/last_error, но не момент успешной проверки | modules.runtime.status; internal/daemon/module_runtime.go (snapshot) | Клиент фиксирует время последнего успешного чтения карточки локально (LastCheckedAt); подпись «проверено» — время чтения, не проба ядра |
| `modules.plan` при пустом наборе модулей отдаёт `plan: null` (nil-слайс в Go) | internal/daemon/modules.go (handleModulesPlan) | Клиент трактует null/пустой массив как честное состояние «модулей нет», не ошибку |
| `modules.settings.get` возвращает поля, вложенные в `settings`; launch_policy живёт там же | internal/daemon/module_ipc.go (handleModulesSettingsGet) | Карточка читает settings.settings.launch_policy; запасной источник — autostart из runtime-снимка |
| tg-ws-proxy не поддерживает движковые профили: `modules.profiles.list` — пустой каталог (ValidateProfile — явный отказ) | internal/service/tgwsproxy/tgwsproxy.go (Profiles/ValidateProfile) | Цикл «Проверить» пропускает шаги профиля с причиной «локальный сервис»; карточка не предлагает профиль |
| zapret2 readiness всегда degraded: «подтверждение перехвата трафика сервисом не заявляется» | internal/service/zapret2/zapret2.go (managedReadiness) | Клиент честно показывает degraded, не ready; «готовность адаптера» — факт подключения адаптера, не готовность перехвата |
| `updater.modules.apply` требует kit_dir; метода поиска подписанных комплектов в контракте нет | registry.json (updater.modules.apply: kit_dir required) | Шаг «Обновление модуля» в цикле «Проверить» пропускается с явной причиной; kit_dir — только явное действие пользователя |
| `modules.credentials.get` требует токен локального сеанса (сверка с токеном демона) | internal/daemon/module_ipc.go (handleModulesCredentialsGet) | Токен подставляется шлюзом из endpoint.json (CoreGateway); секрет не передаётся в VM/журнал |
| Матрица VPN: контрольные цели и узлы не настроены на этой машине (quality_test_targets пуст, nodes.json не подготовлен); TUN без прав | reachability/routing.state (этап 3, lab-status.txt) | Ячейки «Не проверено»/«Не поддерживается» с причиной; пробы не выполняются молча |

## Этап 7 — пробелы, зафиксированные при построении экранов «Проверки», «Сеть», «Перенос», «Обновления»

| Пробел | Источник (метод/событие, ядро 466daef) | Обход клиентом |
|---|---|---|
| `networks.list` возвращает запомненные решения о сетях (`{networks: {key: Remembered}, current}`), а не таблицу адаптеров ОС (имя/тип/состояние/IP-адреса) — адаптеров в ответе нет | internal/daemon/network.go (handleNetworksList) | Экран «Сеть» показывает фактический ответ (current + ключи/стратегии/заметки); адаптеры ОС не выдумываются; расхождение с ожиданием ТЗ зафиксировано здесь |
| `routes.list` возвращает слои маршрутизации (домен → путь: overrides/effective/last_audit_ms/snapshots), а не маршруты ОС (dest/gateway/interface/metric) | internal/daemon/routes.go (handleRoutesList) | Показываются фактические слои; таблица маршрутов ОС не строится (метода в контракте нет) |
| `checks.run` требует непустой список targets (http/https URL); «проверок по умолчанию» в docs/api.md нет | internal/daemon/checks.go (handleChecksRun: len(targets)==0 → INVALID_PARAMS) | Пустой список отклоняется на клиенте с объяснением; имена проверок вне документации не выдумываются |
| Состав теряемых данных при `reachability.reset` (scope, какие цели/записи сбрасываются) в api.md/registry не описан | registry.json (reachability.reset: scope?, expected_config_rev) | Диалог подтверждения прямо говорит: «состав теряемых данных ядро не описывает»; после сброса — повторный status |
| Формы ответов `migration.tray.plan/apply` и `updater.*` в docs/api.md не задокументированы (только registry: параметры) | internal/daemon/migration_tray.go, updater.go, updater_kit.go | Клиент показывает поля, реально присутствующие в ответе (patch/notes/conflicts; policy/status/check/install/rollback); отсутствующие — «нет данных» |
| Адаптер DRoute не подключён в лабораторной сборке: `droute.install/uninstall` → FEATURE_UNAVAILABLE | internal/daemon/server.go (Adapters.DRoute пуст) | Показ «не поддерживается этой сборкой» с причиной; установка/откат не предлагаются как выполнимые |
| `system.elevated` на Windows требует помощник UAC; форма ответа (status) в api.md не описана | internal/daemon/server.go (handleSystemElevated) | PERMISSION_DENIED → «нужны права администратора» с инструкцией; права GUI не повышаются |
| `updater.install` выполняет смену комплекта сам (блокировка профиля, демон остановлен); prepare/commit_update — отдельная ручная транзакция ядра, updater их не дублирует | internal/daemon/updater_kit.go (handleUpdaterInstall), updater.go (transitionUpdate) | UI разводит два пути: установка комплекта (updater.install) и ручная транзакция (core.prepare/commit/abort) — без двойного вызова prepare/commit |

## Миграция на Rust — пробел, зафиксированный при построении экрана 41 «Ручное управление»

| Пробел | Источник (метод/событие, ядро 69307ae) | Обход клиентом |
|---|---|---|
| Ручной выбор путей в контракте не описан: `routes.apply` есть в белом списке шлюза, но params — только `operation_id`/`expected_config_rev`; поля «какой путь переключить» в registry нет | registry.json (routes.apply: op_type=mutate, params operation_id/expected_config_rev); gateway allow-list (crates/state/src/gateway.rs) | Тумблер переключает локально (оптимистично); если в `capabilities` `core.hello` есть `routes` — один Call `routes.apply` с полями `path`/`on` в params (форма — соглашение UI); без capability — тост «Изменение маршрута будет доступно после обновления ядра», состояние сбрасывается на следующем снимке; StaleRevision — баннер и перечитывание без слепого повтора |

## Миграция на Rust — пробел, зафиксированный при построении экрана 27 «Разбор маршрута»

| Пробел | Источник (метод/событие, ядро 69307ae) | Обход клиентом |
|---|---|---|
| Поля шагов разбора (номер/заголовок/подпись/статус) в контракте не описаны: `reachability.explain` — параметры host/port/transport, схема ответа не задокументирована; в `routing.state` шагов нет | registry.json (reachability.explain: op_type=read); docs/api.md | Если ответ содержит `explain`/`steps` — модель мапит их; иначе фикстура `fixtures::screen_27`, пустой разбор — «Ядро не прислало разбор», выдуманные шаги не показываются |

## Миграция на Rust — пробел, зафиксированный при построении экрана 47 «Добавить сайт»

| Пробел | Источник (метод/событие, ядро 69307ae) | Обход клиентом |
|---|---|---|
| Метода «добавить правило сайта» в контракте нет: `settings.patch` есть (routing_profiles), но форма правила нового сайта (name/domains/method) в registry не описана; списка правил экрана 05 в контракте нет (`routing.state` отдаёт только число правил) | registry.json (settings.patch: op_type=mutate, params operation_id/patch/expected_config_rev); gateway allow-list (crates/state/src/gateway.rs); fixtures::screen_05 | «Применить» шлёт один Call `settings.patch` с правилом в форме R38 (name/domains/method — соглашение UI); список экрана 05 — FIXTURE; конфликт (домен с другим способом) считается по фикстура-списку |

## Миграция на Rust — пробел, зафиксированный при построении экрана 43 «Новое правило · предпросмотр»

| Пробел | Источник (метод/событие, ядро 69307ae) | Обход клиентом |
|---|---|---|
| Создание копии профиля в контракте не описано: есть `profiles.apply` (применить существующий id) и `profiles.list`, метода `profiles.create`/`profiles.copy` в реестре нет | registry.json (profiles.apply: op_type=mutate, params operation_id/expected_config_rev/profile_id); gateway allow-list (crates/state/src/gateway.rs) | «Создать копию» шлёт один Call `profiles.apply` с новым `profile_id` (копия) и `copy_of` — источник (соглашение UI); встроенный шаблон не перезаписывается вслепую; при отсутствии метода в живом ядре команда вернёт ошибку, UI покажет баннер |

## Миграция на Rust — пробел, зафиксированный при построении экрана 45 «Проверка резервной копии»

| Пробел | Источник (метод/событие, ядро 69307ae) | Обход клиентом |
|---|---|---|
| Формат ответа `transfer.analyze` не задокументирован (registry: params `path`; схема ответа в docs/api.md нет): полей «профили/оформление/отсутствующий сервер/неразрешённые ссылки» в контракте нет | registry.json (transfer.analyze: op_type=read, params path); docs/api.md; docs/contract-report.md | Модель мапит известные поля ответа, отсутствующие берёт из фикстуры 45; ответ без ключей отчёта — целиком фикстура; путь файла и содержимое копии в UI не показываются и не логируются |
| `transfer.restore` требует `import_id`, но в потоке UI (analyze → restore) шага `transfer.import` нет; источник `import_id` не описан | registry.json (transfer.restore: params import_id/operation_id/expected_config_rev); gateway allow-list (crates/state/src/gateway.rs) | `import_id` берётся из ответа `transfer.analyze`, если поле есть; иначе пустой; команда шлётся один раз с operation_id и ревизией снимка |
| Выбор файла копии: файловый диалог в инфраструктуре UI отсутствует, метода контракта под него нет | apps/ui (файловых диалогов нет); registry.json (transfer.analyze: path обязателен) | «Выбрать файл...» использует путь-соглашение фикстуры 45 (`transfer-backup.bypasstray`); чтение `transfer.analyze` шлётся с этим путём в params |

## P5 graph — пробелы, зафиксированные при построении модуля графа

| Пробел | Источник | Обход клиентом |
|---|---|---|
| Точный формат `connections.list` в контракте ядра не описан (состав полей потока, имя поля пути, формат счётчиков) | registry.json (connections.list: op_type=read); docs/api.md (пассивная аналитика) | Нормализация `crates/graph` принимает соглашение UI (как R35 `apps/ui/src/traffic.rs`): id/target/service/path/накопленные байты/готовые скорости; неизвестный тег пути — `PathKind::Other`, без вывода маршрута по домену или тегу |
| Единицы скорости в ответе ядра не зафиксированы (байты/с против Мбит/с; готовы ли скорости в записи) | docs/api.md; contracts/ipc/v1 | Модуль хранит f64 Мбит/с; счётчики трактуются как накопленные байты (`Δ×8/Δсек/1e6`); поле готовой скорости допустимо и не дифференцируется повторно |
| Поле пути потока и его допустимые значения в контракте не описаны (свободный тег relay) | internal/daemon/quality_rpc.go (connectionView); docs/core-gaps (этап 5) | Известные теги (`direct`/`dpi`/`vpn`/`tgws`) мапятся в `PathKind`; остальные — `Other(строка)`; VPN по догадке не назначается |
| Счётчики потоков: момент сброса, семантика поколений и монотонность в контракте не описаны | docs/api.md | Накопитель `Ingest` сам защищается: смена поколения/уменьшение счётчика/Δt ≤ 0 — новая база без всплеска; поздний ответ (generation/seq) игнорируется целиком |

## Сводка (P8)

Пробелы зафиксированы на этапах C#-версии (0, 5, 6, 7) и Rust-миграции (экраны
27, 32, 41, 43, 45, 47; P5 graph). Общие принципы обхода, действующие для всех:

1. **Контракт важнее догадки.** Если поля/формата в registry.json и docs/api.md
   нет — клиент показывает факт ответа или фикстуру с явной пометкой; отсутствующие
   данные — «нет данных», не «ошибок нет» и не выдуманные значения.
2. **Метода в контракте нет — команда не выдумывается.** UI-соглашения (формы
   `settings.patch`, `profiles.apply` с копией, `routes.apply` с `path`/`on`)
   помечены как соглашение UI; без capability в `core.hello` команда не шлётся,
   пользователь видит причину («после обновления ядра»).
3. **Секреты не проходят через модель и журнал.** Токен из `endpoint.json`
   подставляет шлюз; пути и адреса в UI-модели и экспорте маскируются.
4. **Счётчики и поколения защищены на клиенте.** `Ingest` и `AppState` отбрасывают
   поздние ответы и смены поколения без всплеска; клиент не догадывается о сбросе.
5. **Живое ядро не проверено на этой машине.** Пробелы, зафиксированные по коду
   ядра (466daef/69307ae), остаются открытыми до интеграционного прогона на
   реальном демоне (docs/lab-status.txt, docs/coverage.md).

Открытые для следующего этапа: точный формат `connections.list` и единицы
скоростей (нужен ответ ядра), состав `transfer.analyze`/`reachability.reset`
(нужна документация ядра), экран 39 (см. docs/coverage.md).