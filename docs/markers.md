# Инспектор маркеров — словарь полей и кодов

Источник реестра: `contracts/ipc/v1/registry.json` ядра `bypass-manager-deepseek` (Main, 466daef).
Реализация: `src/Application/Scenarios/MarkerInspector.cs`. Экран: «Система» → вкладка «Маркеры».

Колонки «обработчик» и «наблюдалось»:
- **обработчик** — код/поле разбирается в коде клиента (error_codes — `CoreErrorClassifier.KindByCode`, все 17 кодов реестра);
- **наблюдалось** — код встречался на этой машине в реальном прогоне (журнал `MarkerInspector.ObserveErrorCode`; фактически — этапы 2–4: BUSY, STALE_REVISION, INVALID_PARAMS на настоящем демоне; остальные коды — только фейковый сервер/Unit).

## Поля маркеров (реестр инспектора)

| Поле | Путь JSON | Группа | Источник | Обработчик | Наблюдалось |
|---|---|---|---|---|---|
| Версия API канала | `core.hello.api_version` | IPC | core.hello | да | да (этап 2) |
| Версия ядра | `core.hello.core_version` | IPC | core.hello | да | да (этап 2) |
| instance_id (hello) | `core.hello.instance_id` | IPC | core.hello | да | да (этап 2) |
| Ревизия состояния | `state.get.revision` | IPC | state.get | да | да (этап 2) |
| instance_id (снимок) | `state.get.instance_id` | IPC | state.get | да | да (этап 2) |
| Курсор событий | `state.get.event_seq` | IPC | state.get | да | да (этап 2) |
| Хранилище готово | `core.health.readiness.storage` | Готовность | core.health | да | да (этап 0, lab-status) |
| Worker готов | `core.health.readiness.worker` | Готовность | core.health | да | да (этап 0) |
| Профиль настроен | `core.health.readiness.config` | Готовность | core.health | да | да (этап 0) |
| Сеанс подтверждён | `core.health.readiness.session` | Готовность | core.health | да | да (этап 0) |
| Демон отвечает IPC | `core.health.readiness.api` | Готовность | core.health | да | да (этап 0) |
| Чего не хватает | `core.health.config_missing` | Готовность | core.health | да | да (этап 0: mode, active_profile, catalog) |
| Путь исполнителя | `core.health.executor.path` | Готовность | core.health | да | да (этап 3) |
| Измерение пути устарело | `core.health.executor.path_stale` | Готовность | core.health | да | нет |
| Время измерения пути | `core.health.executor.path_measured_at` | Готовность | core.health | да | нет |
| Сетевое качество | `core.health.network` | Готовность | core.health | да | да (этап 0, doctor) |
| Состояние сеанса | `state.get.session.state` | Сеанс | state.get | да | да (этап 3) |
| Поколение сеанса | `state.get.session.generation` | Сеанс | state.get | да | да (этап 3) |
| Источник факта | `state.get.session.observation` | Сеанс | state.get | да | да (этап 3) |
| Аварийный режим | `state.get.panic_disabled` | Сеанс | state.get | да | да (этап 3, panic.disable_all/resume) |
| Режим захвата | `settings.get.capture_mode` | Сеанс | settings.get | да | да (этап 3) |
| Фактический режим | `reachability.status.effective_mode` | Сеанс | reachability.status | да | да (этап 4) |
| Активный профиль маршрутизации | `routing.state.routing_active` | Политика | routing.state | да | да (этап 4) |
| Профиль в ожидании | `routing.state.profile_pending` | Политика | routing.state | да | да (этап 4) |
| Фактическая политика | `routing.state.effective` | Политика | routing.state | да | да (этап 4) |
| Запрос подтверждения | `event.routing.action_required` | Политика | событие routing.action_required | да | нет (на реальном демоне не публиковалось) |
| Причина решения | `reachability.status.reason` | Достижимость | reachability.status | да | нет (цели не настроены) |
| Доказательство | `reachability.status.proof` | Достижимость | reachability.status | да | нет |
| Бюджет трафика | `reachability.status.budget_bytes` | Достижимость | reachability.status | да | нет |
| Резерв | `reachability.status.reserve` | Достижимость | reachability.status | да | нет |
| Модули | `modules.list.modules` | Модули | modules.list | да | да (этап 5: пустой список на свежем профиле) |
| Задания | `jobs.list.jobs` | Операции | jobs.list | да | да (этап 2, обёртка jobs) |
| Статус операции | `operations.get.status` | Операции | operations.get | да | да (этап 2, сверка при OUTCOME_UNKNOWN) |
| Узлы качества | `quality.nodes.nodes` | Качество | quality.nodes | да | да (этап 3) |

Неизвестные поля ответов регистрируются автоматически по имени и типу («неизвестное поле»,
группа IPC). Значения показываются после маскирования `SecretMasker`; вычисленные значения
(например, скорость из счётчиков) помечаются «вычислено». Различаются: `false` / `0` / `null` /
«поля нет» / «нет прав». Фильтр «изменилось после действия» — по отметке времени последней операции.

## Словарь кодов ошибок (registry.json error_codes — 17)

| Код | Значение | Русское пояснение | Обработчик | Наблюдалось |
|---|---|---|---|---|
| PARSE_ERROR | -32700 | Ошибка разбора кадра запроса. | да | нет |
| INVALID_REQUEST | -32600 | Запрос не соответствует схеме. | да | нет |
| METHOD_NOT_FOUND | -32601 | Метод отсутствует в контракте. | да | нет |
| INVALID_PARAMS | -32602 | Неверные параметры запроса. | да | да (этап 4: неизвестный ключ settings.patch) |
| INTERNAL_ERROR | -32603 | Внутренняя ошибка ядра. | да | нет |
| API_INCOMPATIBLE | -32001 | Несовместимая версия API. | да | нет (только фейковый сервер, этап 2) |
| BUSY | -32002 | Ядро занято (в т.ч. не хватает элементов профиля). | да | да (этап 3: connection.start с неполным профилем) |
| STALE_REVISION | -32003 | Ревизия настроек устарела. | да | да (этап 2: expected_config_rev=999999) |
| PERMISSION_DENIED | -32004 | Отказ прав. | да | нет |
| RESYNC_REQUIRED | -32005 | Требуется пересинхронизация. | да | нет (только фейковый сервер, этап 2) |
| OPERATION_CONFLICT | -32006 | Тот же operation_id с другими параметрами. | да | нет |
| OUTCOME_UNKNOWN | -32007 | Итог операции неизвестен; повтор с новым ID запрещён. | да | нет (только фейковый сервер, этап 2) |
| UPDATE_IN_PROGRESS | -32008 | Идёт транзакция обновления. | да | нет |
| DATA_INCOMPATIBLE | -32009 | Данные несовместимы с текущей версией. | да | нет |
| VERIFY_FAILED | -32010 | Проверка пакета/подписи не пройдена. | да | нет (только Unit, этап 4) |
| FEATURE_UNAVAILABLE | -32011 | Возможность недоступна в текущей сборке/режиме. | да | нет |
| RESPONSE_TOO_LARGE | -32012 | Ответ превышает лимит протокола. | да | нет |

## Состояния заданий (registry.json job_states — 8; job_terminal — 3)

| Состояние | Терминальное | Русское пояснение |
|---|---|---|
| queued | нет | В очереди. |
| running | нет | Выполняется. |
| waiting_user | нет | Ждёт пользователя. |
| committing | нет | Фиксирует результат. |
| succeeded | да | Успех. |
| failed | да | Отказ. |
| cancelled | да | Отменено. |
| reconciling | нет | Сверка после сбоя. |

Обработчик: обёртки jobs.list/jobs.get/jobs.cancel (этап 2), терминальные состояния — QualityTestController
(этап 3) и SessionController. Наблюдение на реальном демоне: пустые списки заданий (заданий не создавалось).