# PROGRESS — Bypass Tray (прототип для Windows x64)

Клиент: C:\Users\Egor Egorov\BypassTray
Ядро (для чтения): C:\Users\Egor Egorov\bypass-manager-deepseek (Main, 466daef, 79 методов)
Комплект компонентов: C:\Users\Egor Egorov\bypass-manager\bin (sing-box, xray, wintun, geoip, geosite)

## Этап 0 — подготовка

### Фиксация окружения

- Ядро: `C:\Users\Egor Egorov\bypass-manager-deepseek`, ветка Main, рабочее дерево чистое.
  - `git rev-parse HEAD` → `466daefac130ab894c46b5b76b9005a8f30dfb9e`
- `dotnet --info` → SDK 10.0.405, host 10.0.16, Windows 10.0.26300, win-x64; рантаймы Microsoft.WindowsDesktop.App 10.0.16 и 6.0.11.
- Реестр `contracts/ipc/v1/registry.json`: пересчитано — 79 методов (объект, ключ — имя метода), api_version=1, лимиты: 1 МиБ / глубина 32 / 16 ожидающих / 8 соединений. Список совпадает с Приложением А ТЗ.
- Схемы IPC v1: request, response, error, event, snapshot (обязательные поля верхнего уровня зафиксированы в docs/contract-report.json → schemas).
- Комплект компонентов `C:\Users\Egor Egorov\bypass-manager\bin`: bypass-manager.exe, bypass-ctl.exe, bypass-updater.exe, devcheck.exe, pack.exe, sing-box.exe, xray.exe, wintun.dll, geoip.dat, geosite.dat — на месте.
- Старый трей `F:\Plugins\bypass-tray` существует; не запускался.

### Решение BypassTray.slnx

- [x] Создано: src/App (WPF, net10.0-windows, UseWPF, AssemblyName=BypassTray), src/Ipc (кадры JsonRpcFrame/FrameDecoder, DTO, диспетчер-заглушка), src/Application (ContractCatalog — 79 методов намерения), src/Diagnostics (заглушка SecretMasker), tests/Unit, tests/Contract, tests/Integration (xunit 2.9.2, runner 2.8.2, Test.Sdk 17.12.0 — из кэша NuGet).
- Зависимости: App → Application/Ipc/Diagnostics; Application → Ipc; тесты → свои проекты.
- Исправлено при сборке: конфликт `App : Application` с namespace BypassTray.Application (полное имя System.Windows.Application); collection expression без типа в тесте.

### tools/SyncContract.ps1

- [x] Читает registry.json и *.schema.json; отчёт: SHA, api_version, методы (сервис, каналы, параметры, маскирование, ошибки, capability), схемы; сверка с ContractCatalog.cs.
- Запуск: `pwsh -NoProfile -File tools\SyncContract.ps1` → «Методов: 79; расхождений: 0», код возврата 0.
- Отчёты: docs/contract-report.json, docs/contract-report.md.

### Проверка ядра на этой машине

- [x] Демон запущен: `bypass-manager.exe serve -data-dir "$env:LOCALAPPDATA\BypassTrayLab\test01"` (путь с пробелом — аргумент в кавычках), ожидание 5 с.
- `bypass-ctl.exe status -data-dir <lab> -timeout 5s` → health.status=ok, version=dev, instance_id 10fe589a0bab5c47, сессия stopped, readiness: storage/worker/api=true, config/executor/session=false, config_missing: mode, active_profile, catalog; tun: «operation not permitted» (нет прав), system_proxy: foreign. Вывод: docs/lab-status.txt.
- `bypass-ctl.exe doctor -data-dir <lab>` → status=degraded, next_action «настройте профиль (settings/profiles) и повторите doctor»; bad: config (нет mode/active_profile/catalog), executor (не готов). Вывод: docs/lab-doctor.txt.
- Демон остановлен Stop-Process по PID, подтверждено: «daemon exited: True». Секреты не печатались и не сохранялись.

### Сборка и тесты

- [x] `dotnet restore BypassTray.slnx` — успех.
- [x] `dotnet build BypassTray.slnx -c Release` — 0 ошибок, 0 предупреждений; артефакт src/App/bin/Release/net10.0-windows/BypassTray.dll.
- [x] `dotnet test BypassTray.slnx -c Release --no-build` — пройдено 6/6 (Unit 3: дробление/склейка кадров, отказ без LF; Contract 2: 79 уникальных методов, обязательные поля core.hello; Integration 1: каталог покрывает реестр на этой машине).

### Препятствия

- Нет. TUN-ресурс недоступен без прав («operation not permitted») — это ограничение машины, зафиксировано в lab-status.txt; для этапа 0 не блокирует.

## Этап 1 — каркас и интерфейс

### Слои по назначению

- [x] App: окна (MainWindow), трей (TrayIcon через System.Windows.Forms NotifyIcon, UseWindowsForms=true), ViewModel (MainViewModel, RelayCommand). app.manifest: PerMonitorV2, окно 1000×680 (MinWidth/MinHeight 1000/680).
- [x] Ipc: без изменений на этом этапе (кадры/DTO/диспетчер — этап 2).
- [x] Application: интерфейсы сценариев ICoreGateway, IStateStore, ISettingsStore, IClock; состояние AppSnapshot/StatusView; ScreenCatalog (7 экранов + клавиши 1..7); InstanceKey (Mutex/событие по SHA256 нормализованного пути); ClientSettings/JsonClientSettingsStore (%APPDATA%\BypassTray\client-settings.json); Graph/IGraphProvider (заглушка этапа 5). Заглушка SimulatedGateway явно помечена «Симуляция», сокета/файлов не касается. UI зависит только от интерфейсов; обращений к сокету/endpoint из обработчиков кнопок нет.
- [x] Diagnostics: ErrorMasker — маскирование путей (диск/UNC), доменов, пар token=/key=/… и длинных строк; SecretMasker оставлен как есть (этап 8).

### Окно и экраны

- [x] Верхняя панель: индикаторы «Ядро», «Сеанс», «Захват», «Профиль», «Режим» (StatusView: символ ✓/!/✕/?/— дублирует цвет, подпись + значение) и кнопка Подключить/Отключить/Отключение…
- [x] Слева навигация (ListBox, 7 экранов), в центре экран с подсказкой «следующее действие» (на Обзоре — каталоги и кнопки «К профилям»/«К модулям»), справа сворачиваемая карточка (Border, кнопка Свернуть/Развернуть), внизу последняя ошибка + «Копировать» (обезличенная через ErrorMasker) + «Открыть объект» (переход на экран ошибки) + время обновления.
- [x] Клавиатура: Alt+1..7 и Ctrl+1..7 — экраны, Esc — снять выбор, F2 — кнопка подключения (подсказка в шапке).

### Один экземпляр и трей

- [x] Именованный Mutex `BypassTray.<sha256(нормализованный путь)>`; второй экземпляр на тот же каталог: событие активации первого окна + сообщение + выход; другой каталог — можно.
- [x] Трей: иконка + подсказка состояния, меню «Открыть», «Подключиться», «Остановить», «Выйти»; крестик сворачивает в трей (Closing → Cancel + Hide).
- [x] «Выйти»: «Да» — оставить соединение, «Нет» — сначала stop ядру, затем выход, «Отмена». Чужие процессы демона не затрагиваются.
- [x] Настройки окна и путей — %APPDATA%\BypassTray\client-settings.json, вне data-dir ядра; второй экземпляр настройки не перезаписывает.
- [x] Флаг IsWindowVisible/IsGraphVisible: при скрытии в трей опрос графа останавливается (задел этапа 5).

### Тесты и сборка

- [x] Unit-тесты: StatusViewTests (символ+цвет+подпись), ScreenCatalogTests (7 экранов, клавиши 1..7, подсказки), InstanceKeyTests (нормализация пути, регистр, хвостовые разделители, разные каталоги), ErrorMaskerTests (пути/домены/токены/безопасный текст), ClientSettingsTests (файл отдельно от каталога ядра, round-trip, повреждённый файл).
- [x] `dotnet build BypassTray.slnx -c Release` → 0 ошибок, 0 предупреждений.
- [x] `dotnet test BypassTray.slnx -c Release --no-build` → пройдено 40/40 (Unit 37, Contract 2, Integration 1).
- [x] Запуск EXE: `src\App\bin\Release\net10.0-windows\BypassTray.exe`, 5 секунд → alive=True, window=Bypass Tray, handle≠0; Stop-Process по своему PID → stopped=True.

### Препятствия

- Конфликт имён WPF/WinForms (Screen, KeyEventArgs, MessageBox) при UseWindowsForms=true — решён алиасами.
- Проверка двух экземпляров интерактивно не выполнялась (второй показывает модальное сообщение и ждёт); логика ключа покрыта Unit-тестами.

## Этап 2 — надёжная связь с ядром

### A. Транспорт и клиент (src/Ipc, без WPF-зависимостей)

- [x] `Endpoint/EndpointInfo.cs`: endpoint.json (host, port, token, transport); принимаются только 127.0.0.1/::1/localhost (регистронезависимо), иначе отказ; токен не участвует в ToString и не попадает в сообщения об ошибках (в т.ч. при битом JSON).
- [x] Кадры: FrameDecoder/JsonRpcFrame доработаны — глубина > 32 даёт FormatException (ошибка протокола, разрыв); лимит 1 МиБ сохранён; `Transport/RpcConnection.cs`: TCP-соединение, сопоставление ответов по id (чужой id отбрасывается), лимит 16 ожидающих на соединение (17-й — ProtocolException), таймаут запроса параметром (по умолчанию 10 с в шлюзе), уведомления (события) отдельным потоком; дробление/склейка — существующие Unit-тесты.
- [x] `Transport/HelloClient.cs`: core.hello {client:"BypassTray", client_version, api_versions:[1], required:[], channel, token}; разбор результата (api_version, core_version, capabilities, instance_id, mode); handshake и токен не логируются.
- [x] Два TCP-соединения на процесс демона: канал commands (запрос/ответ) и канал events (только приём + events.subscribe). Ошибка API_INCOMPATIBLE разбирается (error.data.detail.supported_versions/missing) и показывается в сообщении; FEATURE_UNAVAILABLE классифицируется как ограничение конкретного действия.
- [x] Снимок state.get → {revision, data, instance_id, event_seq}; курсоры event_seq/instance_id из снимка; подписка events.subscribe {instance_id, after_seq, stats:false} на канале events; `Transport/EventStore.cs`: последовательное хранилище (Accepted/Duplicate/GapDetected/InstanceChanged), дубль не повторяет эффект, пропуск → resync; RESYNC_REQUIRED и смена instance_id → сброс курсоров, новый снимок и новая подписка.
- [x] Поколение подключения: после обрыва/смены endpoint.json ответы и события предыдущего поколения отбрасываются (сверка generation в колбэках).
- [x] Обрыв: снимок помечается IsStale, изменяющие действия запрещены (CoreNotConnectedException); `Core/ReconnectPolicy.cs`: задержка 0,5–15 с, экспоненциальная с разбросом ±50% и жёсткой границей.
- [x] `Core/DaemonLauncher.cs`: endpoint есть и отвечает → подключиться; иначе предложение запуска EXE (serve -data-dir "<каталог>") через ProcessStartInfo.ArgumentList (путь с пробелом не склеивается), ожидание нового endpoint.json с таймаутом 15 с; блокировку профиля (daemon.lock) не удаляем.
- [x] UI получает только неизменяемые снимки (record AppSnapshot, дополнен InstanceId/EventSeq/Revision/Capabilities).

### B. Слой сценариев (src/Application)

- [x] ICoreGateway расширен: State (Disconnected/Connecting/Connected/Stale/Error), CurrentSnapshot, CoreEventReceived, InvokeAsync, CanCall, jobs.list/get/cancel, Draft/ReapplyDraftAsync, LaunchProposal, RelaunchDaemonAsync. Реализация `Scenarios/CoreGateway.cs` (SimulatedGateway удалён — в App подключён реальный шлюз).
- [x] operation_id генерируется ДО отправки (OperationIds.New, GUID) для методов с operation_id из ContractCatalog; RPC id, operation_id и job_id — разные сущности. При таймауте изменяющего вызова: сверка operations.get(operation_id); pending/unknown → «результат неизвестен», повтор с новым ID запрещён (OUTCOME_UNKNOWN); failed → reason_code/reason в сообщении.
- [x] `Core/CoreError.cs`: error_codes реестра (-32700…-32012) → русские сообщения и тип (Busy, StaleRevision, ApiIncompatible, FeatureUnavailable, PermissionDenied, OutcomeUnknown, …); вложенные error.data (kind, detail.reason_code/reason/detail, supported_versions, missing) извлекаются.
- [x] CanCall(method): capabilities из core.hello; для заблокированного действия отдаётся причина (нет capability); отсутствие обновлятора не мешает подключению (hello не зависит от updater).
- [x] Jobs: обёртки ListJobsAsync/GetJobAsync/CancelJobAsync (job_id, operation_id).
- [x] STALE_REVISION: черновик (метод+параметры+ревизия) сохраняется в слое Application (не UI); ReapplyDraftAsync применяет его с актуальной ревизией из снимка. Проверено интеграционным тестом на настоящем демоне (expected_config_rev=999999 → STALE_REVISION → повтор с текущей ревизией).
- [x] Прямых обращений к сокету из ViewModel нет: MainViewModel работает только через ICoreGateway.

### UI (минимально)

- [x] Индикатор «Ядро» привязан к реальному состоянию шлюза (подключено/подключение…/устарело (обрыв)/ошибка/отключено, символ+цвет+подпись).
- [x] Кнопка подключения запускает Connect; при отсутствии демона — предложение запустить EXE (путь + аргументы, Yes/No), запуск через RelaunchDaemonAsync; путь к EXE — ClientSettings.CoreExePath.
- [x] Строка ошибок показывает классифицированную ошибку (LastError из снимка).
- [x] Экран «Система»: instance_id, event_seq, revision, capabilities (кратко) — блок с DataTrigger по Id=System.
- [x] Smoke: `src\App\bin\Release\net10.0-windows\BypassTray.exe` 5 с → alive=True, window=Bypass Tray; Stop-Process по своему PID → stopped=True.

### C. Тесты

- [x] Unit (tests/Unit): EndpointTests (локальные адреса/отказ/без утечки токена), FrameLimitTests (1 МиБ/глубина 32/34), RpcConnectionTests (эхо, таймаут, чужой id, лимит 16, ошибка BUSY), CoreErrorTests (коды → русские причины, вложенные данные, supported_versions), OperationIdTests (1000 уникальных GUID), ReconnectPolicyTests (границы 0,5–15, экспонента, джиттер), EventStoreTests (дубль/пропуск/смена instance/resync), FakeCoreGatewayTests + FakeCoreServer (неверный токен, API_INCOMPATIBLE, разрыв в момент start без повтора connection.start, RESYNC_REQUIRED → переснимок+переподписка, смена instance_id → resync, блокировка изменений при устаревшем снимке).
- [x] Integration (tests/Integration/RealDaemonTests.cs): настоящий демон `bypass-manager-deepseek\bin\bypass-manager.exe serve -data-dir <temp>` (ArgumentList; temp-путь содержит пробел — проверено, что ArgumentList справляется), ожидание endpoint.json ≤ 10 с, hello на commands+events, core.health → status, state.get → instance_id/event_seq/revision, events.subscribe (в рамках Connect), DisconnectAsync, остановка своего процесса (Kill+WaitForExit в finally); при отсутствии бинаря — Skip (Xunit.Sdk.SkipException через Activator, т.к. в xunit 2.9.2 нет публичного Assert.Skip).

### D. Проверка

- [x] `dotnet build BypassTray.slnx -c Release` → 0 ошибок, 0 предупреждений.
- [x] `dotnet test BypassTray.slnx -c Release --no-build` → пройдено 93/93 (Unit 88, Integration 3, Contract 2), пропущено 0; интеграционные прошли на этой машине с настоящим демоном.
- [x] После тестов: tasklist → своих bypass-manager.exe (serve из bypass-manager-deepseek\bin) нет; PID 37716 (engine -listen, создан 21.12 до сессии) — чужой, не тронут.

### Препятствия и решения

- xunit 2.9.2: публичного Assert.Skip нет (SkipException(string) — non-public) → аналог через Activator.CreateInstance; тест при отсутствии бинаря помечается Skip, а не «зеленеет молча».
- JsonObject не допускает общего родителя узла: повторное использование params-объекта в CallAsync → клонирование при наличии Parent.
- Фейковый сервер в тестах: ответ с id из разобранного кадра требовал DeepClone (иначе «node already has a parent»).

## Этап 3 — управление соединением и узлами VPN

### A. Таблица переходов и SessionController (src/Application/Scenarios)

- [x] `SessionStateMachine.cs`: таблица 24 пар state×action как данные (contracts/behavior/session.json, ядро 466daef). stopped/running/degraded/recovery: start→running|degraded (running: +already), stop→stopped|degraded (stopped: +already), restart→running|degraded; starting/stopping: start/restart→BUSY («запуск/остановка уже идёт»), stop при starting→stopped|degraded (возможен OUTCOME_UNKNOWN), при stopping→OUTCOME_UNKNOWN; panic.disable_all — Available во всех состояниях (completed); без operation_id ядро отвечает INVALID_PARAMS (SessionController всегда шлёт GUID).
- [x] `SessionController.cs`: Start/Stop/Restart/DisableAll/Resume + RetryStale. Сериализация: `Interlocked` — одновременно не более одной мутации; повторный вызов → «Операция уже выполняется»; operation_id (GUID) создаётся до отправки, двойной клик не порождает второй запрос (Unit-тест). expected_config_rev из последнего снимка. STALE_REVISION → черновик в шлюзе, результат «Ревизия устарела» + кнопка «Повторить» (ReapplyDraftAsync), автоматически с новым ID не отправляется. После start/stop/restart — ожидание конечного состояния опросом state.get (15 с, раз в 300 мс; running/stopped/degraded): не достигнуто → «команда принята, конечное состояние не подтверждено»; принятие команды ≠ running. OUTCOME_UNKNOWN → сверка operations.get + state.get, «результат неизвестен», повтор с новым ID запрещён. BUSY → разбор error.data: detail.missing → «Для запуска не хватает: режим (mode), активный профиль (active_profile), каталог узлов (catalog), выбранный узел (active_node)» + экран «Профили»; reason_code=PANIC_DISABLED → экран «Узлы VPN».
- [x] CoreErrorClassifier: BUSY с detail.missing → сообщение «Для запуска не хватает: …»; CoreErrorInfo.MissingItems.
- [x] AppSnapshot: SessionState (сырое состояние), PanicDisabled. CoreGateway.BuildSnapshot: состояние сеанса из `data.connection.status` (проверено на реальном демоне; data.session.state — запасной вариант), panic_disabled из data верхнего уровня.

### B. Диагностика готовности и захват (ReadinessModel.cs)

- [x] Раздельные StatusView из core.health: Демон (status/version/instance_id), Хранилище, Worker, Конфигурация (+config_missing), Исполнитель (executor.path known/unknown/verified/suspect/unavailable, readiness.http_path, path_stale/срок 15 с, path_measured_at), Сеанс (readiness.session + state/generation/observation/reason).
- [x] Сравнение capture_mode (settings.get) с platform.resources (system_proxy, tun: enabled/owner/error): tun_split/tun_full при недоступном TUN → «Выбран capture_mode=…, фактически: TUN недоступен (…)»; owner=foreign → «системный прокси занят другим владельцем» (ограничение, не ошибка). Формулировки режимов и трафика — из docs/DEVELOPERS.md («Захват трафика»): supported — existing_proxy/tun_split/tun_full, остальные — «не поддерживается».

### C. Экран «Узлы VPN» (VpnNodesModel.cs, CoreMonitor.cs)

- [x] Список из connection.nodes (catalog_rev/config_rev) + quality.nodes (rx_bps/tx_bps/coverage/last_seen_ms/source) + active/applied/pending_node из state.get + pool из routing.state. Отсутствующие показатели — «Нет данных» (не 0, не пусто); quality.nodes пуст → причина. Pending-выбор → «Применится после перезапуска сеанса», не утверждается, что применён.
- [x] connection.select {operation_id, node_id, expected_config_rev, catalog_rev}; при активном сеансе сверка deferred/pending_node/applied_node.
- [x] QualityTestController: оценка расхода до запуска (small ≈64 КиБ/предел 256 КиБ, extended ≤2 МиБ, full вручную ≤20 МиБ; резерв 2×лимит) + подтверждение; quality.test start → опрос status до терминального (idle|running|done|failed|cancelled); cancel; quality.history (newest first). quality_test_targets пуст → «Цель не настроена…», тест не запускается.
- [x] Запись узла: в registry.json нет метода записи узла (только connection.nodes/connection.select; transfer.analyze — не парсер VPN-ссылок) → экран не добавляет узлы: описание подготовки (nodes.json/data-dir ядра, catalog.update) + ссылка на docs/api.md, docs/DEVELOPERS.md.
- [x] panic.disable_all — секция с описанием области воздействия (сеанс, надзор worker без автоперезапуска, активные задания, TUN/системный прокси; только собственные объекты ядра) + подтверждение; после вызова проверка panic_disabled (state.get) и routing.state. panic.resume — только с подтверждением; проверено на реальном демоне: после resume сеанс stopped, panic_disabled=false → нужен отдельный connection.start (UI сразу подсказывает «Подключить»). panic_disabled переживает перезапуск демона.
- [x] Подсказка при зависшем IPC: bypass-ctl status/doctor с путём `C:\Users\Egor Egorov\bypass-manager-deepseek\bin\bypass-ctl.exe`; клиент bypass-ctl не вызывает.

### D. UI «Обзор» и «Система» (App)

- [x] Обзор: раздельная готовность (StatusView), детали исполнителя/сеанса, захват (режим + трафик + предупреждение + owner-заметка), состояние сеанса (state/generation/observation), кнопки Запустить/Остановить/Перезапустить/Обновить, «Повторить» при устаревшей ревизии, подсказка bypass-ctl.
- [x] Верхняя панель: индикаторы от реального потока; «ядро не подключено»/«устарело (обрыв)»/«ошибка» — разные подписи и символы; Source в подсказке трея («Реальное ядро»; симуляция этапа 2 удалена).
- [x] F2 — контекстное действие: не подключены → подключение (с предложением запуска EXE); подключены → запуск/остановка сеанса по состоянию (подтверждение, если профиль не готов или состояние деградировано); текст кнопки меняется (Подключить/Запустить сеанс/Остановить сеанс/Занят…).
- [x] Система: instance_id, event_seq, revision, capabilities, endpoint (без токена — EndpointInfo.ToString), версия ядра (core.health/core.hello), источник.
- [x] ViewModel работает только через ICoreGateway/CoreMonitor/SessionController/QualityTestController; обращений к сокету из ViewModel нет.

### E. Тесты

- [x] Unit (tests/Unit): SessionStateMachineTests (24 пары, BUSY/OUTCOME_UNKNOWN, panic везде), SessionControllerTests (двойной клик — один operation_id; ожидание конечного состояния; NotConfirmed; BUSY missing → русский текст + экран; PANIC_DISABLED; STALE → черновик + явный повтор; OUTCOME_UNKNOWN → сверка; pre-check по таблице), ReadinessModelTests (структура lab-status.txt, сравнение захвата, tun недоступен, foreign owner), VpnNodesModelTests («Нет данных», pending, скорость), QualityTestControllerTests (цели пустые → не запускать; start→poll→done; cancel; сериализация; оценка режимов). FakeGateway — фейковый ICoreGateway.
- [x] Integration (RealDaemonSessionTests, Skip без бинаря): настоящий демон на temp data-dir — core.health/settings.get/routing.state/connection.nodes; connection.start на неполном профиле → BUSY с missing; panic.disable_all → completed → panic_disabled=true в state.get → panic.resume → сеанс stopped, panic_disabled=false (нужен connection.start). Демон остановлен в finally (Kill+WaitForExit), чужой PID 37716 не тронут.

### F. Проверки

- [x] `dotnet build BypassTray.slnx -c Release` → 0 ошибок, 0 предупреждений.
- [x] `dotnet test BypassTray.slnx -c Release --no-build` → пройдено 149/149 (Unit 143, Integration 4, Contract 2), пропущено 0.
- [x] Смоук EXE: `src\App\bin\Release\net10.0-windows\BypassTray.exe`, 6 с → alive=True, window=Bypass Tray, handle≠0; Stop-Process по своему PID → stopped=True.
- [x] После тестов: tasklist → своих bypass-manager.exe нет; PID 37716 — чужой (этап 2), не тронут.

### Сомнения / не проверено на реальном ядре

- connection.start с полным профилем на реальном демоне не выполнялся (в лабораторном каталоге профиль пуст; проверен отказ BUSY+missing).
- quality.test на реальном демоне не запускался (quality_test_targets не настроены; сценарий покрыт Unit с фейковым шлюзом).
- connection.nodes на реальном демоне возвращает пустой каталог (nodes.json не подготовлен): список узлов проверен структурно (Unit), реальные узлы не показывались.
- UI-экраны не проверялись интерактивно: EXE запущен на 6 с (окно создано), readiness-данные проверены интеграционным тестом на реальном демоне.
- Структура state.get проверена пробой на реальном демоне: `data.connection.status` + `panic_disabled` верхним уровнем (data.session.state на свежем профиле отсутствует — data={}).

## Этап 4 — профили маршрутизации и автоматика

### A. Три понятия профилей (не смешаны)

- [x] Профили ядра (profiles.list/profiles.apply: mode, active_profile, catalog, active_node) — не редактируются; в интеграционном тесте проверено, что profiles.list не сломан после правок routing-ключей.
- [x] Пользовательские правила маршрутизации — settings.get/patch: routing_profiles (id → {name, rules[]}), routing_catalog (id сервиса → адреса), routing_active (id или "" — стандартная политика).
- [x] modules.profiles.* — этап 6; на экране «Профили» только текстовая подсказка о различии.

### B. Экран «Профили» (src/Application/Scenarios/RoutingProfiles.cs, App)

- [x] Модель: RoutingRule (service, domains, path, process, game_port, server — схема ядра internal/domain/routing/profiles.go, полей сверх схемы нет), RoutingProfileEntry (стабильный id латиницей/цифрами + отображаемое name; id не меняется при переименовании), RoutingProfilesData (профили, каталог, активный, config_rev).
- [x] CRUD: создать/переименовать/дублировать/удалить/переключить активный. Удаление активного — поле замены (id из списка) или "" (стандартная политика); routing_active не остаётся с ссылкой на несуществующий профиль. Переключение шлёт в patch ТОЛЬКО routing_active (Unit-тест).
- [x] Предпросмотр «было → станет» (RoutingProfilesEditor.BuildPreview): ключи settings, добавленные/удалённые профили, переименования, добавленные/удалённые правила; чистая функция — не пишет (Unit-тест).
- [x] Запись: settings.get перечитывается НЕПОСРЕДСТВЕННО перед patch (свежая копия); изменение накладывается на свежую копию; передаются полный routing_profiles (чужие профили сохраняются) и/или routing_active; неизвестные ключи settings не трогаются (Unit: фикстура с чужим профилем и чужим ключом xray_routes — на месте после создания профиля A). expected_config_rev — из свежего config_rev.
- [x] STALE_REVISION: сообщение «настройки изменены извне», черновик (функция изменения) сохраняется, «Повторить» применяет поверх свежих данных с новым operation_id (Unit-тест; чужие изменения не перетираются — патч пересобирается на свежей копии).
- [x] После записи: settings.get (проверка сохранения) + routing.state (routing_active, profile_pending, profile_routes, game_routes, effective). profile_pending → «применится после перезапуска сеанса/нового подключения; активные соединения не прерываются»; кнопка «Перезапустить» только по явному нажатию (с подтверждением).
- [x] Восстановление после перезапуска клиента: всё состояние читается из ядра (settings.get/routing.state), своих копий профилей клиент не хранит.
- [x] Валидация (RoutingRuleValidator): пустое правило; неизвестный service (routing_catalog + встроенные youtube/discord/telegram/proxy/audit/demo_media); домены — без схемы/пути, формат имени/IP/CIDR; game_port 1..65535 + ядро принимает только 1024..65535 (сообщение объясняет); path вне списка; server только для path=vpn и только существующий узел (connection.nodes по name/id; исчезнувший → ошибка с подсказкой про nodes.json); auto/zapret без цели; tgws без сервиса/с процессом; конфликт одинакового матчера с разным path и дубликат цели (ядро отклоняет). Приоритет не выдумывается: текст-ссылка на docs/routing-profiles.md («Приоритеты решения») + «Проверить решение» (reachability.explain; если unknown — честно routing.state.effective + profile_routes).
- [x] Поля каталога сервисов (ips/cidrs/protocols/ports/port_ranges/processes/game_ports) в правило профиля НЕ добавлены — их нет в схеме ProfileRule; в UI только service/domains/process/game_port/server.

### C. Панель «Режим» (RoutingAutomation.cs)

- [x] Источники: settings.get (settings.automation + верхнеуровневый automation {preset, custom, switches, budget_bytes}), routing.state.automation, reachability.status (automation, budget_bytes, effective_mode). Показываются: пресет, default_path, политика неизвестных назначений (unknown_destinations), активные проверки, лимиты пула (allow, max_ready), бюджет (budget_bytes → КиБ/МиБ), самовосстановление (fallback + last_action/last_reason), switches desired/effective/source/reason.
- [x] Редактирование: settings.patch {patch:{automation:{version:1, preset?, default_path?, budget?, pool?, capture?}}}; reset_overrides не сочетается с overrides в одном патче (отсев на клиенте); legacy reachability.mode/xray_stream_fallback не пишутся (Unit-тест: в патче их нет); конфликт overrides с preset и legacy-противоречие — текст ошибки ядра показывается как есть (Unit-тесты).
- [x] Пресет automatic («Режим автоматики: автоматический») и правило path=auto («Правило: авто по проверкам») — разные подписи, не связаны (Unit-тест).

### D. Подтверждение routing.action_required (RoutingActionRequired.cs)

- [x] Подписка на событие topic routing.action_required (через ICoreGateway.CoreEventReceived, без сокетов из ViewModel): scope, reason (русский текст), allowed_actions, ttl_ms/expires_at_ms, token, policy_revision, generation, blocked_by (русский текст), rank_scope/old/new/rank_reason, назначение (host:port/protocol — ядро отдаёт host маскированным).
- [x] Токен хранится только в памяти: не входит в Display/ToJsonObject/ToString (Unit-тест: подстрока токена отсутствует в сериализованном виде).
- [x] Таймер до expires_at_ms (или received+ttl_ms); истечение → карточка убирается, routing.state перечитывается, сообщение «запрос устарел, состояние обновлено» (Unit-тест с управляемыми часами).
- [x] routing.respond {operation_id, token?, action, patch?, expected_config_rev?}: allow_once/ignore/change_profile (Unit с фейковым шлюзом; change_profile требует patch — только routing/settings-поля; modules.* не вызываются — проверка в Unit-тесте).
- [x] Автоматика не разрешает установку/запуск модулей: ни одного modules.* вызова в сценарии.

### E. Каталог сервисов и доверенный импорт (ServiceCatalogModel.cs)

- [x] Показ routing_catalog (сервис → адреса) и service_catalog_meta (publisher, key_id, revision, catalog_version, source) + нормализованный service_catalog (version/revision/source/группы).
- [x] Импорт: диалог выбора файла (MainWindow.xaml.cs OpenFileDialog) → чтение JSON → размер ≤ 256 КиБ (до отправки) → service_catalog.import {operation_id, action:"import", package, expected_config_rev?}; после — перечитывание settings/routing.state. Откат — action:"rollback".
- [x] VERIFY_FAILED reason_code → русский текст: too_large, bad_format, version_conflict, digest_mismatch, no_trusted_key/unknown_key («ключ подписи не доверен — файл <data-dir>/service_catalog_keys.json»), bad_signature, invalid_catalog, compile_failed (Unit-теория по всем девяти кодам).
- [x] Сценарии-таблица (справочный текст в UI): видео/Discord — zapret + резерв VPN; Telegram — tgws + локальный прокси; строгий VPN — vpn без прямого резерва; игра — auto с процессом/портом; запрет — block; личный профиль — видео→vpn; tun_full — ограничение прямого выхода и «только новые соединения».

### F. Тесты

- [x] Unit (+57 к этапу 3, всего 200): RoutingProfilesTests (валидация: пустое правило, диапазоны портов, неизвестный сервис, исчезнувший узел server, конфликты, формат доменов; CRUD с сохранением чужих полей; удаление активного → замена; переключение только routing_active; предпросмотр без записи; STALE → черновик → повтор поверх свежих; profile_pending → предупреждение), RoutingAutomationTests (сборка панели, tun_full, различие пресет/правило, конфликт/legacy INVALID_PARAMS, reset_overrides), RoutingActionRequiredTests (токен не сериализуется, TTL, allow_once/ignore/change_profile, недопустимое действие), ServiceCatalogTests (отображение, все reason_code, лимит 256 КиБ, импорт/откат).
- [x] Integration RealDaemonRoutingTests (Skip без бинаря): настоящий демон на temp data-dir — settings.get → патч с неизвестным ключом → INVALID_PARAMS (факт: ядро отвергает неизвестный ключ патча, поле не сохраняется) → создание профиля → settings.get подтверждает → переключение только routing_active → routing.state (routing_active/profile_pending/profile_routes/game_routes/effective) → profiles.list не сломан.
- [x] Найден и исправлен баг этапа: settings.patch требует вложенное поле patch ({operation_id, expected_config_rev, patch:{...}}) — первоначальная отправка ключей на верхнем уровне params давала «не хватает обязательного поля: patch» (сырой текст снят прямым вызовом RpcConnection, временный отладочный тест удалён).

### G. Проверка

- [x] `dotnet build BypassTray.slnx -c Release` → 0 ошибок, 0 предупреждений.
- [x] `dotnet test BypassTray.slnx -c Release --no-build` → пройдено 207/207 (Unit 200, Integration 5, Contract 2), пропущено 0; интеграционные на настоящем демоне.
- [x] Смоук EXE: 6 с → alive=True, window=Bypass Tray, handle≠0; Stop-Process по своему PID → stopped=True.
- [x] После тестов: tasklist → только чужой bypass-manager.exe PID 37716 (этап 2), не тронут; своих демонов нет.

### Сомнения / не проверено

- game_port: ТЗ говорит 1..65535, ядро (profiles.go ResolveProfiles) отклоняет <1024 и занятые служебные порты — клиент проверяет оба диапазона с объяснением; расхождение зафиксировано здесь.
- server «того же движка»: ядро на стадии патча сверяет только формат (path=vpn); существование узла клиент проверяет по connection.nodes, движок показывается в подсказке, но строгого сравнения движка правила с движком узла в ядре на этом шаге нет — клиент не выдумывает additional-проверку.
- Вкладка «Профили» интерактивно не кликалась (неинтерактивный режим): XAML секции instantiate при создании окна (окно открылось без исключений), данные экрана проверены Unit/Integration.
- reachability.explain на реальном демоне с настроенными целями не проверялся (цели не настроены); сценарий «explain unknown → effective/profile_routes» покрыт Unit-логикой форматирования.
- Импорт подписанного пакета на реальном демоне не выполнялся (нет издателя/ключей); проверка размера/разбора/VERIFY_FAILED-текстов — Unit.

## Этап 5 — живой граф и инспектор маркеров

### A. Контрактозависимые места (зафиксированы в комментариях GraphBuilder/GraphProvider/FlowInfo)

- [x] `connections.list` {cursor?, limit?} → {connections:[{flow_id, target, port, protocol, upstream, rx_bytes, tx_bytes, rx_rate, tx_rate, pinned, age_ms, udp_rx, udp_tx, first_reply}], next_cursor}. Семантика курсора уточнена по коду ядра (internal/daemon/quality_rpc.go): курсор — кодированная позиция flow_id, сортировка по flow_id, next_cursor пуст на последней странице; limit 1..500 (по умолчанию 100). Пагинация: не более 5 страниц по 500.
- [x] `upstream` — свободный тег relay (в api.md перечень не зафиксирован; в коде ядра — строка: "direct", "proxy", теги узлов). Клиент: известные теги → колонки графа, неизвестный → «путь неизвестен» с показом тега; вымышленные узлы не приписываются.
- [x] Список — только активные потоки relay, НЕ все сокеты процесса (подписи UI и графа это отражают); target маскируется ядром, имя процесса недоступно → фильтр «приложение» не показан как рабочий.
- [x] Источники вершин: «правило» — routing.state (routing_active, profile_routes, game_routes, effective); «решение» — reachability.status (effective_mode, reason, proof, budget_bytes, reserve) + routing.state.effective; «наблюдение» — connections.list; quality.nodes — наблюдение. modules.list/connection.nodes — источники для маркеров.
- [x] События: задокументированы только stats.updated, node.changed, routing.action_required, update.committed/aborted/resume_failed (docs/api.md) — событий потоков в контракте нет, имена не выдуманы. Подписка уже идёт через EventStore (этап 2); граф использует журнал событий для ErrorCode (routing.action_required.blocked_by) и связанных карточек; обновление графа — опросом (событий потоков нет).

### B. Модель графа (src/Application/Graph)

- [x] GraphModel: GraphVertex {Id, Kind (Программа/цель, Захват, Решение ядра, Прямой путь, VPN+узел, Локальный прокси, Блокировка, zapret, Неизвестно), Title, Subtitle, Source, Observed, ErrorCode, Level, Protocol/Path/AgeMs/Service для фильтров}, GraphEdge {From, To, Style (RuleDashed/DecisionThin/FlowSolid), Observed}, GraphObservation {Name, Value, Source, Age}, GraphModel {Vertices, Edges, Observations, Sources, InstanceId, BuiltAt}.
- [x] Ключ потока — flow_id в пределах instance_id (FlowInfo.Key); смена instance_id — новый ряд/модель (TrafficSeries + GraphProvider), старые наблюдения не смешиваются.
- [x] Похожие потоки без общего ID не объединяются; группировка «Сводка» — только через GroupConfirmation (подтверждение от ядра); ядро подтверждения не даёт → вершины отдельные (Unit-тесты обеих ветвей).
- [x] Рисуются только подтверждаемые участки: zapret2 — пунктир от прямого пути только при подтверждении (наблюдаемый тег zapret или упоминание zapret в routing-данных); TGWS — без вымышленных узлов; путь не наблюдаем → «неизвестно».
- [x] Стили: пунктир — правило, тонкая — решение ядра, сплошная выделенная — наблюдаемый поток; галочка — наблюдаемо; ошибка — место отказа + ErrorCode (из blocked_by события).
- [x] Нет данных → вершина «неизвестно» с подписью «нет данных» (не «ошибок нет»).

### C. Экран «Обзор» → граф и график (src/App)

- [x] Обзор дополнен графическим видом: переключатель «Схема путей» / «График трафика»; рисование — DrawingVisual (GraphCanvas, TrafficChart); окно 1000×680 и масштаб сохранены, подписи вершин не обрезаются (перенос + ellipsis, ширина ≥10px при первом layout — иначе FormattedText падал; исправлено и проверено смоуком).
- [x] Схема путей: колонки-уровни «Программа/цель → Захват → Решение ядра → Прямой путь / VPN+узел / Локальный прокси / Блокировка», zapret2 пунктиром ниже прямого пути (при подтверждении).
- [x] График: скорость = разность rx_bytes/tx_bytes за монотонный интервал (Stopwatch); сброс счётчика → новый ряд; смена instance_id → новый ряд; нет счётчиков → история числа потоков; нет данных → «нет данных» с подсказкой (демо-данные не рисуются).
- [x] Фильтры применяются к модели (GraphFilterApply): TCP/UDP, путь (direct/vpn/proxy/block), время (age_ms, последние N минут), ошибки; сервис и «приложение» не показаны как рабочие (ядро не даёт привязку потоков к сервисам и имена процессов).
- [x] Клик по вершине/связи (маршрутные события GraphCanvas → окно → ViewModel): карточка — правило, причина/резерв (источники), давность (age_ms), источник, кнопка «Объяснить» (reachability.explain для цели потока; reachability.status для решения; маскированный target — честный отказ ядра показывается), связанные события из журнала.
- [x] Позиции вершин сохраняются (словарь id→позиция), новые добавляются без перескока старых. Группировка больших списков — только «Сводка» при подтверждении ядра (ядро не подтверждает → вершины отдельные; см. B).
- [x] Обновление: опрос только когда граф открыт и окно не свёрнуто (IsGraphVisible/IsWindowVisible), период 2 с, один запрос в полёте; события потока не документированы — событий для точечного обновления нет.
- [x] Трей: при скрытии окна опрос и отрисовка графа останавливаются (SetVisible(false)), подписка на события продолжается (EventStore).
- [x] «Пауза вида» (останавливает визуализацию/опрос; при возврате — свежий снимок, ряд не смешивается), «Сравнить до/после» (снимок до/после, diff по вершинам/вязям/наблюдениям), «Экспорт снимка…» (SaveFileDialog, JSON/MD; обезличивание через SecretMasker.Document: токены, пути с именем пользователя, домены/URL, IP → стабильные псевдонимы в пределах файла).
- [x] 5b вёрстка Обзора при 1000×680: строка фильтров в WrapPanel (чекбокс «только ошибки» не срезан); холст графа 400 px и пустое состояние «Нет активных потоков… / Данные появятся после подключения…» с переносом по словам и уменьшением шрифта (GraphView/EmptyStateText.cs) плюс перерисовка по SizeChanged (ранее при первом layout ActualWidth=NaN давало «Н…»); «Готовность/Захват/Сеанс» — сетка в 3 колонки, кнопки сеанса строкой ниже, каталоги и ссылки не вытолкнуты; починены мёртвые кнопки переключения вида (CommandParameter-строка при команде enum → {x:Static vm:GraphViewMode.*}).

### D. Инспектор маркеров (src/Application/Scenarios/MarkerInspector.cs)

- [x] Экран: «Система» → вкладка «Маркеры» (выбор сделан в пользу «Система»: маркеры — диагностика состояния, а не журнал событий; «События» остаётся журналом). Группы: IPC, Готовность, Сеанс, Политика, Достижимость, Модули, Операции, Качество.
- [x] Для каждого поля: путь JSON (например core.health.readiness.storage), тип, русское пояснение, текущее и предыдущее значение, время изменения, источник (метод/событие), устаревание (IsStale от состояния связи).
- [x] Различаются false / 0 / null / «поля нет» / «нет прав» (JSON null отличается от отсутствия ключа через TryGetPropertyValue).
- [x] Неизвестные поля регистрируются автоматически по имени и типу («неизвестное поле»), включая вложенные; значения заполняются и обновляются.
- [x] Фильтр «Изменилось после действия» (отметка времени последней операции), поиск по имени поля/коду ошибки/событию, закрепление маркера на Обзоре (булавка → PinnedMarkerText в правой карточке).
- [x] Значения показываются только после SecretMasker; синтетические выводы (вычисленная скорость) помечаются «вычислено» (AddComputedMarker).
- [x] Словарь кодов из registry.json: error_codes — 17 (все с русскими пояснениями и обработчиком в CoreErrorClassifier), job_states — 8, job_terminal — 3 (succeeded/failed/cancelled — проверено в контракте). Покрытие в docs/markers.md: «есть обработчик» и «наблюдалось на этой машине» (реальные прогоны этапов 2–4: BUSY, STALE_REVISION, INVALID_PARAMS; остальные коды — только фейковый сервер/Unit).
- [x] Таблица docs/markers.md: поле → путь JSON → группа → источник → обработчик/наблюдалось.

### E. Тесты

- [x] Unit (+40 к этапу 4, всего 240): GraphTests (потоки без общего ID не объединяются; «Сводка» только с подтверждением; ошибка → место и код; нет данных → «неизвестно»; zapret2 только при подтверждении; неизвестный тег; TGWS без вымышленных узлов; скорость по счётчикам, сброс → новый ряд, нет счётчиков → число потоков, смена instance_id; фильтры TCP/UDP, путь, время, ошибки), GraphProviderTests (сборка из реальных форм ответов, один запрос в полёте, пауза со свежим снимком, instance_id, фильтр к модели, diff до/после), MarkerInspectorTests (false/0/null/отсутствие, неизвестные поля, маскирование секрета, словарь кодов, «изменилось после действия», поиск, разрыв seq, action_required, «вычислено», журнал кодов, предыдущее значение), SnapshotExportTests (контрольные секреты не утекают в JSON/MD, стабильные псевдонимы, независимость документов, «вычислено»).
- [x] Integration RealDaemonGraphTests (Skip без бинаря): настоящий демон — GraphProvider.RefreshAsync из реальных state.get/routing.state/reachability.status/connections.list/quality.nodes без исключений; инспектор заполняется из реальных ответов; неизвестные поля не ломают разбор; свой демон остановлен в finally.
- [x] docs/coverage.md (сводка этапа 5: connections.list, modules.list — новые; reachability.status/quality.nodes — раньше), docs/core-gaps.md (6 пробелов этапа 5).

### F. Проверка

- [x] `dotnet build BypassTray.slnx -c Release` → 0 ошибок, 0 предупреждений.
- [x] `dotnet test BypassTray.slnx -c Release` → пройдено 248/248 (Unit 240, Integration 6, Contract 2), пропущено 0; интеграционные на настоящем демоне.
- [x] Смоук EXE: 6 с → alive=True, title=Bypass Tray, handle≠0; Stop-Process по своему PID → stopped=True. Первый прогон упал (FormattedText: неопределённая ширина при первом layout) — исправлено клипом ширины, повторный прогон зелёный.
- [x] После тестов: tasklist → только чужой bypass-manager.exe PID 37716 (этап 2), не тронут; своих демонов нет.

### Сомнения / не проверено

- UI-экраны интерактивно не кликались (неинтерактивный режим): XAML секции instantiate при создании окна (окно открылось без исключений), данные экрана проверены Unit/Integration.
- reachability.explain на реальном демоне с настроенными целями не проверялся (цели не настроены); «Объяснить» по маскированному target может получить отказ ядра — он показывается честно.
- stats.updated (подписка events.subscribe stats=true) не используется: граф опрашивает connections.list напрямую; отдельный канал статистики не оформлен.
- Экспорт снимка проверялся Unit-тестом с контрольными секретами; интерактивный SaveFileDialog не выполнялся.
- «Сравнить до/после» ждёт один цикл опроса (3 с) — на реальном демоне с активным сеансом не проверялся (сеанс не запускался: профиль пуст).

## Этап 6 — лаборатория компонентов: модули, tg-ws-proxy, zapret2, VPN/захват/игры

### A. Экран «Модули» — карточки компонентов (src/Application/Scenarios/ModuleCards.cs, App)

- [x] Карточка на модуль из `modules.list`: версия, kind, статус (ready/disabled/incompatible), `modules.get`-поля; раздельно показаны: разрешение (enabled), политика запуска (launch_policy из `modules.settings.get`, запасной источник — autostart из `modules.runtime.status`), фактическое состояние (observed/process_status), готовность адаптера (наличие рантайм-состояния), причина, last_transition/last_error, ревизия. «Проверено» — время последнего успешного чтения карточки клиентом (LastCheckedAt; поля «последняя успешная проба» в контракте нет — см. docs/core-gaps.md).
- [x] Кнопка «Проверить» — цикл с шагами и CancellationToken (`ModuleCheckRunner`): `modules.list` → `modules.get` → `modules.plan` (зависимости) → `updater.modules.apply` (пропуск с явной причиной: нужен kit_dir — действие пользователя; метод требует kit_dir, метода поиска комплектов нет) → `modules.get` (перечитать) → `modules.enable` (только с подтверждением пользователя; уже разрешён → skipped) → `modules.profiles.list` → `modules.profiles.validate` → `modules.profiles.select` → `modules.runtime.start` → `modules.runtime.status` → прикладная проба (tg-ws-proxy — локальный слушатель; иначе «наблюдение»). Отменённые/проваленные шаги показаны явно; ошибка шага останавливает цикл (остальные — skipped с причиной). Настройки без действия пользователя не меняются.
- [x] Настройки: `modules.settings.get` → форма (host/port/launch_policy) → `modules.settings.update` (метод есть в контракте); после обновления — перечитывание `modules.get` и capabilities из снимка.
- [x] Управление: `modules.runtime.start/stop/restart`; после restart — проверка состояния (`modules.runtime.status`), после stop — отметка об освобождении ресурса (lease освобождается после Wait — семантика ядра module_runtime.go). `modules.disable` — предупреждение об активном сеансе (ядро ответит BUSY); `updater.modules.rollback` на экран не вынесен (требует transaction_id/kit_dir — явного действия пользователя; в цикле «Проверить» не вызывается).
- [x] Ошибки модулей → русские сообщения с кодом (`ModuleErrorFormatter`): конфликт владения (ownership), устаревшее поколение (generation), занятый порт, недостающий файл (VERIFY_FAILED), отказ прав (PERMISSION_DENIED), FEATURE_UNAVAILABLE, OPERATION_CONFLICT, OUTCOME_UNKNOWN. Чужой процесс не завершается — только сообщение.
- [x] Пустое состояние: «Модули не установлены» + подсказка (проверить комплект/модули) + кнопка «Обновить».

### B. tg-ws-proxy (src/Application/Scenarios/TgwsModel.cs)

- [x] Поиск по фактическому id из `modules.list` (id содержит tg-ws/tgws; канонический id ядра — tg-ws-proxy, alias — tgwsproxy); несколько кандидатов показаны (список TgwsCandidates).
- [x] Карточка: настройки из `modules.settings.get` с описанием полей (host — только loopback, port 1..65535, launch_policy off/on — схема ValidateSettings ядра), адаптер, локальный порт. Открытый порт показан отдельно: «слушатель запущен — НЕ доказательство работы Telegram».
- [x] `modules.credentials.get` — только по явному действию («Показать ссылку», с предупреждением «ссылка доверенному клиенту Telegram»); ссылка показывается один раз (`TgwsLinkGuard.RevealOnce`), ToString ссылку не содержит; в журнал/настройки/ошибки не попадает. Токен сеанса подставляется шлюзом из endpoint.json (CoreGateway.InvokeCoreAsync) — секрет не покидает Ipc-слой.
- [x] Статус по API = только наблюдение модуля; запрошено контрольное действие (обновить «Избранное» в Telegram); галочка «Telegram ответил» → UserConfirmed; без подтверждения — «Telegram не проверен».
- [x] Подсказка: HTTP через MTProto не подходит (MTProto по локальному WebSocket-прокси, не HTTP CONNECT).
- [x] Остановка по команде (`modules.runtime.stop`); `tgws.restart` есть в контракте, но в UI не вызывается подряд с `modules.runtime.restart` (один механизм за раз). При остановке Telegram остался на локальном порту — подсказка про системный прокси/резервный VPN в Notes карточки.

### C. zapret2 (src/Application/Scenarios/ZapretModel.cs, ModuleProbes.cs)

- [x] Сверка установки/профиля/стратегии/прав из `modules.get`/`modules.profiles.list`/`modules.settings.get`/`modules.runtime.status`; путь zapret vs пакет zapret2 — по фактическим данным (id/source); отдельного пути «zapret» в контракте нет — не выдумывается.
- [x] Применимость `zapret.sweep`/`zapret.set_strategy`/`zapret.restart`: методы есть в контракте (capability zapret); UI вызывает их только через подтверждение; ошибка метода показывается как есть. Два механизма перезапуска подряд не вызываются (LastRestartMechanism в контроллере).
- [x] Сравнение стратегий (`ZapretCompareController`): только с согласия и когда есть цели (quality_test_targets или введённые); одинаковый HTTPS-запрос с выключенной и включённой обработкой (stop/start модуля); замер DNS/TCP/TLS/HTTP/всего (`ZapretHttpProbe`); VPN активен → «сравнение неоднозначно»; обе успешны и разница < 500 мс → «Сайт доступен, эффект стратегии не установлен»; есть разница → повтор пары и оба замера; стратегия возвращается после пробы (`modules.profiles.select` с прежней). Голос/Discord и видео — отдельной подсказкой (страница — не голосовой канал).
- [x] Модуль не установлен / демона нет — секция неактивна с причиной (InactiveReason).

### D. Матрица VPN-движков (src/Application/Scenarios/VpnMatrix.cs) — вкладка «Матрица» на экране «Проверки»

- [x] Выбор экрана: «Проверки» (матрица — результаты проб; «Узлы VPN» — каталог узлов и тест скорости). Матрица TCP/UDP × IPv4/IPv6 × движки (sing-box/xray) × режимы (SOCKS/local proxy, TUN split, TUN full): 24 строки × 6 колонок (конфигурация/запуск/узел/локальный вход/контрольный сервер/доказательство маршрута).
- [x] Состояния ячеек: без условий — «Не проверено»; отказ доступной функции — «Ошибка» (ClassifyAfterProbe); неприменимость — «Не поддерживается» (TUN без прав — routing.state.tun.observed; IPv6 на узле — каталог узлов пуст на этой машине).
- [x] Проба по процессу: отдельный тестовый EXE с предсказуемым именем — `tools/probe/` (bypass-probe.exe: http/tcp/udp-echo/echo-server); выбран собственный EXE (правило «по процессу» проверяемо на любом exe, имя предсказуемо).
- [x] Игра: UDP-эхо с одноразовой меткой — свой мини-эхо-сервер в tools/probe (echo-server); контрольная прямая цель — поле цели матрицы; реальная игра — ручной шаг (клиент игру не запускает) — в отчёте.
- [x] До/после TUN (`NetworkSnapshotReader`): только чтение — Get-NetAdapter, Get-DnsClientServerAddress, Get-NetRoute (по умолчанию + временные), Get-NetTCPConnection; при несоответствии — разница и штатное восстановление (остановить сеанс); стек Windows не сбрасывается.
- [x] UDP через TUN / IPv6 отдельно: успех HTTPS на UDP не переносится (правило в «Правилах» вкладки); реальный ответ удалённого узла требует настроенной цели — на этой машине «Не проверено» (цели не настроены).
- [x] Проба не требует прав/UAC: все пробы — без elevation; причина отказа показывается.

### E. Тесты и проверка

- [x] Unit (+42 к этапу 5, всего 282): ModuleCardsTests (раздельные enabled/launch_policy/запущен; пустое состояние; ошибки → русские сообщения с кодом; чужой процесс не завершается), ModuleCheckRunnerTests (порядок шагов, отмена CancellationToken, ошибка шага останавливает цикл, enable без подтверждения не вызывается), TgwsTests (кандидаты по фактическому id, «Telegram не проверен» без подтверждения, ссылка один раз и не в ToString), ZapretCompareTests (NoTargets/Ambiguous/BothOkNoEffect/Difference/Failed; возврат стратегии; повтор пары), VpnMatrixTests (24 строки, Не проверено/Ошибка/Не поддерживается, правила классов, снимок до/после только чтение).
- [x] Integration RealDaemonModuleTests (Skip без бинаря): настоящий демон — modules.list, modules.plan (пустой набор → plan null — честное состояние), modules.get по первому модулю (если есть), modules.profiles.list (FEATURE_UNAVAILABLE допустим), состояние экрана (карточки/кандидаты/zapret-секция) строится без исключений; свой демон остановлен в finally.
- [x] `dotnet build BypassTray.slnx -c Release` → 0 ошибок, 0 предупреждений.
- [x] `dotnet test BypassTray.slnx -c Release --no-build` → пройдено 291/291 (Unit 282, Integration 7, Contract 2), пропущено 0; интеграционные на настоящем демоне.
- [x] Смоук EXE: 6 с → alive=True, window=Bypass Tray, handle≠0; Stop-Process по своему PID → stopped=True.
- [x] После тестов: tasklist → только чужой bypass-manager.exe PID 37716, не тронут; своих демонов нет.

### Сомнения / не проверено

- UI-экраны интерактивно не кликались (неинтерактивный режим): XAML секции instantiate при создании окна (окно открылось без исключений), данные экрана проверены Unit/Integration.
- На реальном демоне modules.list пуст (модули не установлены): карточки/цикл «Проверить»/tg-ws/zapret-секция проверены структурно (Unit) и на пустом наборе (Integration); реальные модули на машине отсутствуют.
- zapret-сравнение на реальном демоне не выполнялось (модуль не установлен; цели quality_test_targets не настроены); логика решения и возврат стратегии покрыты Unit с фейковым шлюзом.
- Матрица: TUN-строки «Не поддерживается» (TUN недоступен без прав — ограничение машины, lab-status.txt); IPv6 — «Не поддерживается» (каталог узлов пуст); реальные пробы движков не выполнялись (нет узлов/движков в лабораторном каталоге).
- Игровая проба: локальная проверка UDP-эха (свой echo-server) не выполнялась на реальном прогоне (требует запуска EXE); реальная игра — ручной шаг.
- `updater.modules.apply` в цикле «Проверить» пропускается с причиной (нужен явный kit_dir; метода поиска комплектов в контракте нет).

## Этап 7 — экраны «Проверки», «Сеть», «Перенос», «Обновления», «Контракт»

### A. Слой сценариев (src/Application/Scenarios) — новые классы, UI только через ICoreGateway

- [x] `CallJournal.cs`: лёгкий журнал вызовов (метод, время, ok/код ошибки; без параметров) для экрана «Контракт»; потолок 200 записей.
- [x] `ChecksModel.cs` (экран «Проверки»): `checks.run(targets)` — targets обязательны (ядро отвергает пустой список; «проверок по умолчанию» в docs нет — не выдуманы); валидация http/https на клиенте; задание — очередь jobs (jobs.get до терминального состояния, jobs.cancel); `health.get` (отчёт без мутаций), `health.run(items?)` (активный прогон — только по кнопке, не в цикле); `reachability.status` (mode, effective_mode, generation, cache_size, active_tcp/udp, queue_depth, dropped, probe_counts.run, last_flush, degraded_reasons, capabilities, automation, budget_bytes); `reachability.explain(host, port, transport, process?, game_port?)` — host домен/IP, порт 1..65535, транспорт tcp|udp; показ полей ответа, отсутствующие — «Нет данных»; `reachability.reset(scope?, expected_config_rev)` — диалог подтверждения (состав теряемых данных ядро не описывает), после — повторный status. BUSY/OPERATION_CONFLICT/FEATURE_UNAVAILABLE разбираются классификацией. Просмотр экрана не запускает health.run и не пишет в data-dir.
- [x] `NetworkModel.cs` (экран «Сеть»): `networks.list`/`routes.list` — показываются фактические ответы ядра (networks.list — запомненные решения о сетях {networks:{key:Remembered}, current}; routes.list — слои маршрутизации домен→путь {overrides, effective, last_audit_ms, snapshots}), а не таблица адаптеров/маршрутов ОС (см. docs/core-gaps.md); опрос только по кнопке/открытию. `routes.audit(dry_run?, full?)` — diff-список вердиктов (direct_ok/detail, proxy_ok/checked, changed, applied). `routes.apply(expected_config_rev)` и `routes.rollback()` — отдельные подтверждения в VM; после apply — повтор routes.list + audit(dry_run). `system.elevated(operation, name)` — enum tun_create/tun_remove/service_start/service_stop; PERMISSION_DENIED → «нужны права администратора» (права GUI не повышаются); FEATURE_UNAVAILABLE → «не поддерживается этой сборкой». `droute.install/uninstall` — FEATURE_UNAVAILABLE → «не поддерживается этой сборкой». `guard.arm(instance_id, scope?)` — FEATURE_UNAVAILABLE → «только Linux».
- [x] `MigrationModel.cs` (экран «Перенос»): `migration.tray.plan` (patch/notes/conflicts; FEATURE_UNAVAILABLE → «перенос недоступен на этой ОС»); `transfer.export(path, include_secrets=false)` — резерв перед apply, по умолчанию без секретов, при true — предупреждение «конфиденциальный файл»; `migration.tray.apply(expected_config_rev)` — только после плана/подтверждения, после — повторный plan; `transfer.analyze(path)` — формат версии 1, ключи, sha256, unknown_keys, secrets_present, warnings; неизвестный формат — понятная ошибка; `transfer.import(operation_id, expected_config_rev, path, sha256?)` — import_id = operation_id импорта; `transfer.restore(import_id, expected_config_rev)`; VERIFY_FAILED — reason_code и объяснение. Секреты и пути не логируются. Рекомендация «тестировать на копии каталога данных» — в UI.
- [x] `UpdaterClient.cs`: чтение `updater/endpoint.json` (host/port/token, только локальный адрес — EndpointFile), одно TCP-соединение (commands), `updater.hello {client:"BypassTray", client_version, api_versions:[1], required:[], channel:"commands", token}`; не отвечает — «Апдейтер не запущен» + предложение запуска (`bypass-updater serve -data-dir <coreDir>/updater`, ArgumentList; бинарь из ClientSettings.UpdaterExePath или рядом с CoreExePath); токен не логируется; отсутствие апдейтера не мешает работе с ядром.
- [x] `UpdateModel.cs`: `updater.policy.get/set` (manual|auto, interval_hours ≥ 1, active_session_only; set — с подтверждением в VM), `updater.status`, `updater.check` (release_id — кандидат), `updater.install(release_id, expected_active_version, kit_dir, candidate_dir, allow_interrupt?)` — демон должен быть остановлен (блокировка профиля); VERIFY_FAILED → reason_code; без release_id — «Обновление пропущено: нет подписанного кандидата»; `updater.rollback(kit_dir, transaction_id?)`; `updater.modules.apply/rollback`. Ручная транзакция ядра `core.prepare_update/commit_update/abort_update` — через ICoreGateway; updater.install сам выполняет смену комплекта (prepare/commit не дублируются — проверено по коду ядра internal/daemon/updater_kit.go). После установки — перечитывание статуса/политики.
- [x] `ContractTable.cs` (экран «Контракт»): таблица всех 79 методов ContractCatalog — метод, сторона (ядро/апдейтер по префиксу updater.), экран (переход по кнопке), доступность (доступен / нет capability / не поддерживается ОС / нет обработчика / служебный), причина блокировки, последний результат из CallJournal, связанный тест. Служебные (core.hello, events.subscribe, operations.get, jobs.*, state.get) — «служебный — внутри сценария». Кнопки «Запустить все RPC» и запуска методов из таблицы нет.

### B. Навигация и UI (src/App)

- [x] ScreenCatalog расширен до 11 экранов: Сеть (8), Перенос (9), Обновления (0/10), Контракт (-/11); клавиши Alt/Ctrl+1..9, 0 и - (подсказка в шапке обновлена); существующие клавиши 1..7 сохранены.
- [x] Экран «Проверки» дополнен вкладками «Задания» (checks.run + отмена), «Готовность» (health.get/run), «Достижимость» (status/explain/reset с подтверждением); «Матрица»/«Правила» сохранены; quality.* не дублируется (остались на «Узлах VPN»).
- [x] Экран «Сеть»: таблицы сетей/маршрутов (текст фактического ответа), audit-предпросмотр (dry_run, dry_run+full), «Применить изменения маршрутов»/«Откатить» с отдельными подтверждениями и показом последнего audit, elevated-форма, droute, guard.arm.
- [x] Экран «Перенос»: план, резервная копия (SaveFileDialog; чекбокс секретов по умолчанию выключен), «Применить перенос» с подтверждением и рекомендацией копии каталога, анализ/импорт (OpenFileDialog; sha256 из анализа привязывается к импорту), откат импорта.
- [x] Экран «Обновления»: статус подключения, «Запустить апдейтер», политика (редактирование с подтверждением), проверка, установка комплекта (release_id/expected_active_version/kit_dir/candidate_dir — OpenFolderDialog; подтверждение с состоянием сеанса и блокировкой профиля), откат, модули, ручная транзакция core.prepare/commit/abort.
- [x] Экран «Контракт»: таблица 79 строк + «Открыть экран метода»; журнал вызовов обновляется при пересборке.
- [x] Все экраны: пустое состояние с подсказкой следующего действия (Screen.NextAction + тексты «Нет данных»); FEATURE_UNAVAILABLE показывается как ограничение с причиной, без падения.

### C. Исправленные дефекты смежного кода (блокировали этап)

- [x] `Ipc/Transport/RpcConnection.cs`: завершённые запросы не удалялись из очереди ожидания — 17-й последовательный вызов на соединении падал ProtocolException («превышен лимит 16»); исправлено (удаление при получении ответа), регресс-тест `SequentialCalls_AbovePendingLimit_Succeed`.
- [x] `Ipc/Transport/JsonNodeHelpers.cs`: TryGetInt64 не пробовал int (JsonValue<int> не конвертируется в long) — расширен по образцу TryGetInt32.

### D. Тесты

- [x] Unit (+46 к этапу 6, всего 337): ChecksModelTests (пустые/неверные targets, queued→succeeded, BUSY, отмена jobs.cancel, разбор health/reachability, валидация explain, reset+перечитывание, журнал), NetworkModelTests (разбор networks/routes, audit dry_run без применения, apply с expected_config_rev и повторным чтением, rollback, guard.arm → «только Linux», elevated → права, droute → «не поддерживается», невалидный operation), MigrationModelTests (analyze, неизвестный формат, import→import_id, restore, экспорт без секретов по умолчанию и с предупреждением, tray plan FEATURE_UNAVAILABLE, apply+перечитывание плана, VERIFY_FAILED reason_code), UpdateModelTests (апдейтер недоступен без endpoint.json, policy.set с объектом и без невалидного режима, check→release_id, install без кандидата не отправляется, install VERIFY_FAILED→reason_code, rollback с kit_dir/transaction_id, порядок prepare→commit, abort без prepare, modules.apply), ContractTableTests (ровно 79 строк, служебные помечены, guard.arm платформенное ограничение, методы без обработчика, экраны/тесты этапа 7, сторона апдейтера, журнал), RpcConnectionTests (+1 регресс), ScreenCatalogTests (11 экранов, клавиши 1..11).
- [x] Integration RealDaemonStage7Tests (Skip без бинаря): настоящий демон — health.get, reachability.status, networks.list, routes.list, routes.audit(dry_run=true) (задание принято, применение не проверяется до проб: 18 доменов × бюджет ядра; полный поток audit покрыт Unit); routes.apply/install на машине разработчика не вызывались; свой демон остановлен в finally.
- [x] `dotnet build BypassTray.slnx -c Release` → 0 ошибок, 0 предупреждений.
- [x] `dotnet test BypassTray.slnx -c Release --no-build` → пройдено 347/347 (Unit 337, Integration 8, Contract 2), пропущено 0; интеграционные на настоящем демоне.
- [x] Смоук EXE: 6 с → alive=True, window=Bypass Tray, handle≠0; остановлен по своему PID → stopped=True.
- [x] docs/coverage.md и docs/core-gaps.md обновлены (обработчики этапа 7, пробелы контракта).

### Сомнения / не проверено на реальном ядре

- UI-экраны интерактивно не кликались (неинтерактивный режим): XAML-секции instantiate при создании окна (окно открылось без исключений), данные экранов проверены Unit/Integration.
- checks.run/health.run на реальном демоне не запускались (пробы требуют настроенных целей/сети); сценарии покрыты Unit с фейковым шлюзом. На реальном демоне проверены только чтение-методы (health.get, reachability.status, networks.list, routes.list) и приём routes.audit(dry_run).
- migration.tray.plan на реальном Windows-демоне: FEATURE_UNAVAILABLE ожидается (каталог трея ядром не задан) — проверено только Unit-логикой разбора отказа.
- updater.install/rollback/modules.* на реальном апдейтере не выполнялись: bypass-updater.exe отсутствует в bin ядра на этой машине (есть в комплекте C:\Users\Egor Egorov\bypass-manager\bin); сценарии покрыты Unit с loopback-сервером. Порядок prepare/commit/abort и отсутствие дублирования в updater.install установлены чтением кода ядра (internal/daemon/updater.go, updater_kit.go).
- droute.install/uninstall на реальном демоне не вызывались (адаптер DRoute не подключён в лабораторной сборке → ожидается FEATURE_UNAVAILABLE).
- system.elevated с реальным UAC-помощником не вызывался (права GUI не повышались по условию).

## Этап 8 — воспроизводимые испытания T01..T19, отчёт прогона, очистка

### A. Runner испытаний (src/Application/Testing)

- [x] `TestRunner.cs`: движок сценария «испытание» — предусловия → исходный снимок → действие → ожидание с таймаутом → проба → сравнение → восстановление → проверка очистки. Каждый шаг — запись журнала (имя, время, статус ok/fail/skip, безопасная деталь через SecretMasker.Mask). Восстановление выполняется ВСЕГДА (finally) с отдельным не отменяемым таймаутом (по умолчанию 5 с, CancellationToken.None), даже если шаг действия упал или сценарий отменён; результат восстановления — отдельное поле `RestoreOutcome` (NotRequired/Ok/Failed/TimedOut) и `RestoreDetail`. Отмена — внешний CancellationToken (шаг помечается «отменено», восстановление всё равно выполняется). Ошибка сравнения — этап Compare; таймаут ожидания отличается от отмены (TimeoutException против OperationCanceledException).
- [x] `TestJournal.cs`: `OperationRingBuffer` — кольцевой буфер журнала выполняемых операций (потолок 500 записей, старые вытесняются) для отчёта.
- [x] `RunJournalStore.cs`: журнал незавершённой проверки — файл `%LOCALAPPDATA%\BypassTray\test-runs\<run-id>.json` (каталог внедряется для тестов) пишется перед изменениями (после исходного снимка); после успешного восстановления помечается `completed`; при сбое остаётся `incomplete`. `FindIncomplete()` + `Propose(record, current)` — предложение сверки при следующем старте: различия исходного снимка с текущим состоянием (изменилось/появилось/пропало), текст «свежие изменения не перезаписываются». Журнал никогда не перезаписывает изменения пользователя.
- [x] `ScenarioSpec.cs` + `ScenarioCatalog.cs`: 19 описаний T01..T19 (id, название, предусловия, действие, ожидание, проба, сравнение, восстановление, очистка, режим: авто без сети / интеграционный с демоном / контролируемый стенд / ручной, связанные тесты, причина «Не проверено»).

### B. Отчёт прогона

- [x] `RunReport.cs`: `RunReportModel`/`ScenarioReportEntry` + `RunReportWriter.ToMarkdown/ToJson` — поля: ID, время, длительность, версии (клиент, ядро, ОС), режим, ожидаемое/фактическое, этап сбоя, маркеры «до/после», источник доказательства (unit-тест / integration-тест / ручной шаг), результат очистки, причина «Не проверено». Один `SecretMasker.Document` на md и json — псевдонимы согласованы.
- [x] `SafeMarkers` — разрешённый список полей «до/после»: состояние сеанса, revision, event_seq, instance_id, число узлов/правил/модулей, статусы, коды ошибок, счётчики, времена. Всё остальное в отчёт не попадает.
- [x] Маскирование: токены/пары «секрет=…», длинные строки, пути с именем пользователя (включая пробелы — шаблон WindowsPathPattern расширен), tg:// и https-ссылки, домены/IP → стабильные псевдонимы ([путь-N], [домен-N], [ip-N], [секрет-N], [url-N]). `RunReportWriter.Sanitize` — рекурсивное маскирование вложенных ошибок (error.data.detail.reason, cause): все строковые значения узла проходят через маски.
- [x] `SecretMasker.Document` расширен паттерном tg:// (ссылки Telegram-приглашений).

### C. Сценарии T01..T19 (tests/Unit/AutoScenarios.cs, tests/Integration/RealDaemonScenarioTests.cs)

- [x] Авто без сети (фейковый сервер FakeCoreServer / FakeGateway): T02 (дроблёный кадр через сырой TCP + неверный токен + несовместимая версия), T03 (пропуск seq → resync; смена instance_id), T04 (двойной start — одна операция; потеря ответа → сверка operations.get), T05 (A+B+изменение A+перезапуск: B и неизвестный ключ сохранены), T06 (конкурентная правка: STALE → черновик → повтор, чужая правка сохранена), T07 (Manual→Profile→Automatic: запрошенное == применённое), T15 (analyze/import/service_catalog.import с неверной подписью → VERIFY_FAILED, рабочие данные не изменены), T16 (jobs.cancel + опрос графа останавливается при SetVisible(false)), T19 (200 последовательных вызовов: лимит 16 не превышен, число вызовов серверу совпадает).
- [x] Интеграционные с настоящим демоном (Skip без бинаря): T01 (пустой комплект: диагностика доступна, config_missing/модули видны), T14 (panic.disable_all → panic_disabled=true; panic.resume → false, сеанс stopped; connection.start не вызывался). Свой демон останавливается в finally; чужой PID 37716 не тронут.
- [x] T17 — проверка утечек: `RunReportTests` (токен 32 символа, пароль, tg-ссылка, путь с именем пользователя, домен, IP — ни одной подстроки в md/json; псевдонимы и маркеры есть; вложенная ошибка маскирована) + T17Entry в `ScenarioReportTests`.
- [x] T08..T13, T18 — «Не проверено» с причинами (стенд/ручной): таблица в docs/coverage.md.

### D. Отчёт-пример и скрипт

- [x] `ScenarioReportTests.BuildReport_AllScenarios_NoSecrets`: исполняет авто-сценарии, T01/T14 на реальном демоне (если бинарь есть), T17; пишет `docs/report-sample/report.md` и `report.json`; проверяет отсутствие имени пользователя и путей.
- [x] `tools/run-tests.ps1`: сборка → полный прогон тестов → проверка отчёта-примера (нет имени пользователя, все 19 ID). Прогон: «Отчёт-пример: docs\report-sample\report.md, report.json — OK».
- [x] Раздел «Испытания» в UI не добавлялся (по условию не обязательна; существующие экраны не тронуты).

### E. Тесты и проверка

- [x] Unit (+24 к этапу 7, всего 361): TestRunnerTests (восстановление в finally при исключении и отмене; таймаут восстановления; таймаут ожидания ≠ отмена; журнал незавершённой проверки + предложение сверки; кольцевой буфер 500; маскирование детали шага), RunReportTests (утечки T17, вложенные ошибки, разрешённые маркеры), AutoScenarioTests (9 авто-сценариев — Passed), ScenarioReportTests (отчёт-пример без утечек).
- [x] Integration (+2, всего 10): RealDaemonScenarioTests T01/T14 на настоящем демоне (Skip без бинаря).
- [x] `dotnet build BypassTray.slnx -c Release` → 0 ошибок, 0 предупреждений.
- [x] `dotnet test BypassTray.slnx -c Release --no-build` → пройдено 373/373 (Unit 361, Integration 10, Contract 2), пропущено 0.
- [x] Смоук EXE: 6 с → alive=True, window=Bypass Tray, handle≠0; Stop-Process по своему PID → stopped=True.
- [x] После прогонов: tasklist → только чужой bypass-manager.exe PID 37716, не тронут; своих демонов нет.
- [x] Отчёт-пример проверен: нет подстрок «Egor», «bypass-manager», «token», «tg://»; версии/псевдонимы корректны.

### Сомнения / не проверено

- T08..T13, T18 — «Не проверено» (контролируемый стенд/ручной шаг недоступны на машине разработчика); причины в docs/coverage.md и ScenarioCatalog.
- T19 — выполнен короткий авто-прогон (200 вызовов); длительная нагрузка (CPU, память, часы работы, подписки в окне и трее) — ручной шаг.
- Предложение сверки при старте приложения не подключено к UI: `RunJournalStore`/`Propose` — API слоя Application (покрыто Unit); в App-поток не включалось, чтобы не ломать существующий старт.
- Токен в endpoint.json не участвует в отчёте (маркеры — только разрешённый список); instance_id показывается как есть (не токен; маскируется, если совпадёт с шаблоном секрета).

## Этап 9 — сборка, публикация, README, сдача

### A. Скрипты (scripts/)

- [x] `build.ps1` — restore + build Release (`--no-restore` для build), параметр -Configuration, остановка на ненулевом коде. Прогон → 0 ошибок, 0 предупреждений, код 0.
- [x] `test.ps1` — сборка при отсутствии маркера, `dotnet test --no-build`, сводка по каждому проекту, -SkipIntegration (фильтр `FullyQualifiedName!~Integration`). Прогон → пройдено 373/373 (Unit 361, Integration 10, Contract 2), пропущено 0, код 0.
- [x] `publish.ps1` — `dotnet publish src\App\App.csproj -c Release -r win-x64 --self-contained true -o artifacts\win-x64`; контроль AssemblyName (BypassTray.exe на месте); контроль содержимого: endpoint.json/client-settings.json/логи/имя пользователя/bypass-probe отсутствуют (pdb допустимы), текстовые файлы на подстроки имени/токена; ZIP `artifacts\BypassTray-win-x64.zip` (Compress-Archive, содержимое папки). Прогон → 172,3 МиБ / 479 файлов, ZIP 73,0 МиБ, код 0.
- [x] `smoke.ps1` — по умолчанию только чтение: свой temp-каталог (не каталог пользователя, не чужой лаб), запуск своего EXE на 6 с, alive + окно, снимок чужого data-dir (лаб этапа 0 + client-settings.json) до/после, остановка по своему PID; -Full — запуск демона на тестовом каталоге с предупреждением (клиент каталог из аргумента не принимает — это зафиксировано в скрипте). Прогоны: обычный → OK; -Full → OK (демон: endpoint.json=True, остановлен по PID).

### B. Тест публикации (запуск EXE)

- [x] Путь с пробелами и кириллицей: копия `artifacts\win-x64` в `%TEMP%\BypassTray Проверка Кириллица\` → alive=True, window=True, title='Bypass Tray'; русские строки подтверждены через UI Automation (дерево окна содержит «Обзор»). Остановлен по своему PID (exited=True).
- [x] Распакованный ZIP в чистый каталог вне репо, PATH только System32 (без SDK): alive=True, window=True, русские строки на месте. Остановлен по PID. Вывод: self-contained EXE не требует SDK.
- [x] Смоук (см. A): оба прогона OK; своих процессов не осталось (tasklist: BypassTray.exe нет, bypass-probe.exe нет; чужой bypass-manager.exe PID 37716 не тронут).

### C. README и документация

- [x] `README.md` (корень, на русском): что это (честно: прототип, UI-часть, реальные пробы только на стенде), требования, структура репозитория, первый запуск (настройки `%APPDATA%\BypassTray\client-settings.json`, подключение/F2, предложение запуска EXE), внешние компоненты и комплект ядра (пути на этой машине, TUN/UAC, симуляция запрещена), тестовый узел (nodes.json по docs ядра, без секретов), восстановление сети (connection.stop / routes.rollback / panic.resume; ручная подсказка; стек Windows не сбрасывать), команды запуска и артефакты, клавиатура, ограничения (ссылки на docs/coverage.md, docs/core-gaps.md), безопасность.
- [x] `docs/coverage.md` — сводка сдачи: 79 методов = 72 с обработчиком (в т.ч. 7 служебных) + 7 без обработчика (причины по каждому) + 12 недоступных на Windows/этой сборке (guard.arm; droute.*; updater.* без бинаря) + 38 обработанных, не вызванных на реальном ядре (условия среды); вызвано на реальном ядре — 22 (список). Маркеры: 34 описателя (27 наблюдались), коды 17 (наблюдались 3), job_states 8/3. T01..T19: 12 пройдено, 7 «Не проверено» с причинами. Исправлена неточная формулировка этапа 7 про zapret.* (сценарий сравнения использует modules.runtime.*, не zapret.*).
- [x] `docs/core-gaps.md` — новых пробелов этапа 9 не выяснялось; разделы этапов 5–7 оставлены как есть (методы без записи узла, события потоков, формы ответов).
- [x] `docs/test-results.txt` — вывод `scripts\test.ps1` (dotnet test) и `tools\run-tests.ps1` с маскированием путей с именем пользователя; контроль: подстроки «Egor» в файле нет.
- [x] `docs/report-sample/` — перегенерирован `tools\run-tests.ps1` (ScenarioReportTests): report.md/report.json обновлены, проверка «нет имени пользователя, все 19 ID» — OK.

### D. Снимки (docs/screenshots/)

- [x] `01-overview.png` — Обзор: граф соединений, пустое состояние «Нет активных потоков…», индикаторы «Ядро/Сеанс/Захват/Профиль/Режим» без ядра.
- [x] `02-profiles.png` — «Профили»: редактор пользовательских профилей (пустое состояние «Нет данных», кнопки Создать/Переименовать/Дублировать, поля правила).
- [x] `03-modules.png` — «Модули»: пустой список («Нет данных»), кнопки Проверить/Отмена/Включить/Отключить/Запустить/Остановить/Перезапустить.
- [x] `04-failure.png` — «Контракт» до подключения: таблица 79 методов, причина недоступности «нет capability» (состояние без ядра), служебные помечены «Service».
- Метод: свой EXE (`artifacts\win-x64\BypassTray.exe`), захват окна PrintWindow (PW_RENDERFULLCONTENT), навигация через UI Automation (SelectionItemPattern на элементах ListBox), остановка по своему PID. Первый вариант (CopyFromScreen, как в logs\shot.ps1) снял перекрытое игровое окно — способ заменён; чужие процессы/окна не тронуты.

### E. Проверка

- [x] `pwsh -NoProfile -File scripts\build.ps1` → 0 (0 ошибок, 0 предупреждений).
- [x] `scripts\test.ps1` → 373/373 зелёные; повтор через `tools\run-tests.ps1` → зелёные, отчёт-пример OK (два прогона без поломок).
- [x] `scripts\publish.ps1` → артефакт + ZIP; запуск из кириллического пути и из ZIP без SDK → ok.
- [x] `scripts\smoke.ps1` (и -Full) → ok; tasklist: своих BypassTray.exe/bypass-probe.exe нет; чужой PID 37716 не тронут.

### Сомнения / не проверено

- Снимки 02–04 сделаны без подключения к ядру (состояние «до подключения»): экраны отображают пустые состояния и причины недоступности; интерактивные сценарии с ядром на снимки не выводились.
- PrintWindow передаёт содержимое окна WPF без учёта DWM-масштаба мультимонитора: снимки сняты при текущем масштабе экрана (1000×680 физических пикселей).
- -Full проверяет только запуск демона на тестовом каталоге: клиент берёт каталог ядра из клиентских настроек, а не из аргумента (ограничение приложения зафиксировано в скрипте и здесь).

## Этап 10 — исправление падения «Подключить»

Реальный отчёт Windows Application: `BypassTray.exe` упал при F2 («Подключить») с
`CoreCallException: TRANSPORT: не удалось соединиться с tcp://127.0.0.1:40112` — в
`BypassTrayLab\test01\endpoint.json` остался endpoint остановленного демона, исключение
вышло из `async void ToggleConnectAsync` наружу.

### A. Причина, а не только верхний catch

- [x] `CoreGateway.ConnectCoreAsync` ловит ошибки соединения первого шага (SocketException/
  IOException/ObjectDisposedException/TRANSPORT-кадры `OpenChannelAsync`) и переводит в штатный
  `CoreDaemonNotRunningException` «Демон ядра не отвечает: <причина>» с предложением запуска —
  без стека, токен не попадает в текст. Соединение установлено, но hello/протокол повреждён —
  остаётся `CoreCallException` со статусом (API_INCOMPATIBLE и т.п.).
- [x] `ConnectAsync`/`RelaunchDaemonAsync` при отказе соединения выставляют состояние
  `Disconnected` (индикатор «Ядро: отключено»); цикл переподключения исключение не роняет.
- [x] `UpdaterClient.EnsureConnectedAsync` уже возвращал `Unavailable` при отказе соединения;
  в фильтр добавлен `ProtocolException` (соединение умерло на записи hello).
- [x] `MainViewModel.ConnectWithLaunchProposalAsync`: добавлен catch `CoreCallException` →
  «Подключение не удалось: …» в «Последняя ошибка» (раньше только `CoreDaemonNotRunningException`).

### B. Мёртвый endpoint.json и daemon.lock (по коду ядра)

- [x] Поведение: перечитать endpoint.json → соединение отвергнуто → «Ядро: ○ не подключено —
  демон не отвечает» → предложение запуска `bypass-manager.exe serve -data-dir …` (ArgumentList).
- [x] Ядро (`internal/transport/lock_windows.go`): daemon.lock — блокировка `LockFileEx`
  (LOCKFILE_EXCLUSIVE_LOCK | FAIL_IMMEDIATELY); после смерти процесса ОС освобождает её сама,
  файл с PID умершего демона запуск не блокирует. `ErrProfileBusy` («другой экземпляр демона
  уже работает с этим профилем») возможен только при живом экземпляре; serve печатает это в
  stderr и выходит с кодом 1 (`cmd/bypass-manager/main.go`). Вывод для лаунчера: daemon.lock
  не удалять и не трогать — он самоснимающийся; отказ «занято» показывать как есть.
- [x] `DaemonLauncher.Launch` читает stderr демона в фон (запас 4 КиБ) и возвращает
  `DaemonLaunch(Process, StdErr)`; `WaitForEndpointAsync(…, watch)` выходит сразу при ранней
  смерти процесса. `RelaunchDaemonAsync`: процесс завершился с «другой экземпляр демона…» →
  «профиль занят другим экземпляром демона: <текст демона>»; иначе «демон завершился при
  запуске: <текст>». Блокировку профиля лаунчер не удаляет (правило ТЗ).

### C. Глобальная защита UI

- [x] `App.OnStartup`: `DispatcherUnhandledException` (Handled=true — приложение продолжает),
  `AppDomain.CurrentDomain.UnhandledException`, `TaskScheduler.UnobservedTaskException`
  (SetObserved) — все три через `UnhandledErrorGuard` → `ErrorMasker` → «Последняя ошибка»
  (`MainViewModel.ReportUnhandledError`, экран «Система»), без стека и токенов.
- [x] `RelayCommand`/`RelayCommandParam.Execute`: синхронное исключение команды ловится и
  уходит в тот же guard; async-часть (после первого await) прикрывает Dispatcher-обработчик.

### D. Тесты (tests/Unit/DeadEndpointTests.cs, 6)

- [x] ConnectAsync на мёртвом порту (листенер открыт/закрыт) → `CoreDaemonNotRunningException`
  «не отвечает», без стека и токена, состояние Disconnected; без endpoint.json → «не запущен».
- [x] Отклонённое соединение → `Proposal` с `serve -data-dir` (переход к предложению запуска).
- [x] UpdaterClient на мёртвом порту → `Unavailable`, без исключения.
- [x] `UnhandledErrorGuard.Report` не бросает (в т.ч. при падении получателя), маскирует токен.
- [x] RelayCommand/RelayCommandParam с падающей командой не бросают из Execute.
- [x] tests/Unit переведён на net10.0-windows + UseWPF (ссылка на src/App для RelayCommand/
  UnhandledErrorGuard); implicit usings net10.0-windows не содержат System.IO — добавлен
  `<Using Include="System.IO" />`.

### E. Проверка

- [x] `dotnet build BypassTray.slnx -c Release` → 0 ошибок, 0 предупреждений.
- [x] `dotnet test BypassTray.slnx -c Release --no-build` → 379/379 (Unit 367, Integration 10,
  Contract 2), пропущено 0.
- [x] `pwsh -NoProfile -File scripts\publish.ps1` → artifacts\win-x64\BypassTray.exe пересобран
  (0,2 МиБ; ZIP 73,0 МиБ; контроль содержимого пройден).
- [x] `pwsh -NoProfile -File scripts\smoke.ps1` → alive=True, window=True, чужой data-dir без
  изменений, свой процесс остановлен; чужой PID 37716 не тронут.
- Ручной шаг пользователю: запустить `artifacts\win-x64\BypassTray.exe`, нажать «Подключить»
  (F2) при мёртвом endpoint в test01 — ожидается «Ядро: отключено» + предложение запустить
  демон, без падения приложения.

## Этап 11 — редизайн UI, часть 1: дизайн-система, оболочка, анимации

### A. Дизайн-система (src/App/Theme)

- [x] `Theme.Dark.xaml` / `Theme.Light.xaml`: палитра ключами под DynamicResource — фон окна, поверхности 1/2/3, обводки, текст primary/secondary/tertiary, акцент (~#4F8CFF dark / #3B76E8 light) + hover/pressed/subtle, success/warning/error, «симуляция/неизвестно», статусные цвета с рамками, nav hover/selected, скроллбар, граф, тени; типографика Segoe UI Variable/Segoe UI, шкала 22/16/13/12.
- [x] Переключение темы: `App.ApplyTheme` заменяет словарь палитры; `ClientSettings.Theme` (dark|light) в `%APPDATA%\BypassTray\client-settings.json`; кнопка темы в шапке (`MainViewModel.Theme`, событие `ThemeChanged`).
- [x] `Controls.xaml`: Button Primary/Secondary/Ghost/Danger, Card, Divider, TextBox, ComboBox, ListBox, TabControl (акцент-бар у выбранного), CheckBox, тонкий ScrollBar, ToolTip, NavGroupHeader/NavItem, SpinnerRing; иконки Segoe Fluent Icons, покрытие глифов проверено (парсинг cmap + `logs\glyph-sheet.png`); новых NuGet нет.
- [x] Граф тем-зависим: `GraphTheme.Color` читает ключи из ресурсов Application (GraphCanvas, TrafficChart, EmptyStateText).

### B. Оболочка окна

- [x] Шапка: логотип + «Bypass Tray» + подпись; статусные пилюли «Ядро/Сеанс/Захват/Профиль/Режим» (цвет + символ + подпись, пульс в промежуточном состоянии); кнопка темы; PrimaryButton подключения со спиннером загрузки.
- [x] Рейл навигации: группы Главная/Соединение/Маршруты/Модули/Диагностика/Система, иконка + подпись; выбранный пункт — акцентная подложка + полоса; выбор через обёртку `NavEntry` (INotifyPropertyChanged) с простыми OneWay-биндингами (MultiBinding/ConverterParameter в этом контексте ненадёжны — не используются).
- [x] Анимации: смена экрана fade+slide 180 мс (Storyboard по CurrentScreen в MainWindow.xaml.cs), enter-анимация тостов; тосты справа внизу (успех/ошибка/инфо, автоскрытие 4 с, у ошибки кнопки «Копировать»/«Открыть объект»); показ тостов из MainViewModel.ShowToast (результат подключения, ошибки, смена темы).
- [x] Сохранены: карточка объекта справа, футер (последняя ошибка + «Копировать»/«Открыть объект» + время обновления), окно ≥1000×680.

### C. Стилизация экранов

- [x] Все 11 экранов обёрнуты в Card, единые отступы/заголовки/стили кнопок; логика и биндинги не переписывались; клавиши (Alt/Ctrl+1..9,0,-, F2, Esc), трей, один экземпляр, маскирование ошибок не тронуты.

### D. Проверка

- [x] `dotnet build BypassTray.slnx -c Release` → 0 ошибок, 0 предупреждений.
- [x] `dotnet test BypassTray.slnx -c Release --no-build` → пройдено 379/379 (Unit 367, Integration 10, Contract 2), пропущено 0.
- [x] Скриншоты: `logs\stage11\01-overview.png`, `02-profiles.png`, `03-modules.png`, `04-system.png` (dark), `05-light.png` (light, настройки временно переписаны и восстановлены). Способ: `logs\shot-stage11.ps1` — PrintWindow (PW_RENDERFULLCONTENT), клики по рейлу после AppActivate/SetForegroundWindow, остановка своего процесса по PID.
- [x] Смоук EXE: 6 с → alive=True, title=Bypass Tray, handle≠0; Stop-Process по своему PID → stopped=True.

### Сомнения / не проверено

- Пульс пилюли в промежуточном состоянии и enter-анимация тостов на скриншотах не подтверждены: промежуточные состояния и тосты без ядра не воспроизводились.
- Светлая тема проверена одним скриншотом (Обзор); остальные экраны в light не снимались.
- Пустые списки (Профили/Модули) оставляют крупные пустые области — accept-состояние без ядра, не брак стилей.

## Этап 12 — логичная структура разделов, модульная главная, экран «Настройки»

### A. Карта разделов (src/Application/Navigation/ScreenCatalog.cs)

- [x] Плоские 11 экранов заменены на 17 в шести группах рейла: Главная (Главная); Соединение
  (Сеанс, Узлы VPN); Маршруты (Профили, Автоматика, Каталог); Модули (Модули); Диагностика
  (Проверки, Испытания, События, Маркеры, Контракт); Система (Сеть, Перенос, Обновления,
  Настройки, О программе). `Screen.Group`, `ScreenCatalog.Groups`, `Grouped`, `AlwaysVisible`
  (Главная и Настройки), `Cycle` (переключение по порядку).
- [x] «Сеанс» — бывший «Обзор» (граф, готовность, захват, сеанс, кнопки); «Профили» оставлены
  пользовательские правила; «Автоматика» — режим automation + карточка routing.action_required +
  reachability.explain; «Каталог» — каталог сервисов и импорт; «Маркеры» — вынесены из вкладки
  «Система» в самостоятельный экран; «Испытания» — каталог T01..T19 (Application.Testing);
  «События» — журнал событий (seq/тема); «О программе» — instance_id/revision/версия/каталоги.
- [x] Клавиши: Alt/Ctrl+1..9,0,-,= — экраны 1..12 по порядку рейла; Alt/Ctrl+←/→ — переключение
  по кругу (скрытые разделы пропускаются); Esc — снять выбор; подсказки в шапке обновлены.
  ContractTable: core.health/connection.*/panic.* → «Сеанс», service_catalog.import → «Каталог».

### B. Модульная главная (Dashboard)

- [x] Виджеты (карточки 240 px в WrapPanel, перестраиваются под ширину): статус и подключение
  (крупная кнопка), граф сети (компактный GraphCanvas + «Открыть полностью» → «Сеанс»),
  готовность (раздельно + next_action из core.health), что идёт через ядро (режим захвата +
  сравнение выбранного/фактического), узлы и качество (активный узел/задержка/доступность,
  иначе «Нет данных»), последние события (журнал EventStore), паника («Стоп всего»/«Возобновить»
  с подтверждением), автоматика сейчас. Данные — те же модели/шлюзы, новых сокетов нет.
- [x] Состав и порядок: `ClientSettings.Dashboard { enabled, order }`; `DashboardLayout.Resolve`
  (неизвестные id игнорируются; пусто — все видны; новые виджеты по умолчанию включены);
  чекбоксы + ↑↓ — экран «Настройки» («Что показывать»); «Настроить главную» на главной ведёт туда.
- [x] Скрытие разделов рейла: `ClientSettings.Navigation { hidden }`; `NavigationVisibility`;
  чекбоксы «Показывать разделы» (Главная/Настройки всегда видны). Настройка переживает
  перезапуск (файл client-settings.json; скриншот 01-dashboard.png — часть виджетов выключена,
  порядок из настроек).

### C. Экран «Настройки»

- [x] Каталог ядра и тестовый каталог — поля + «Обзор…» (OpenFolderDialog); bypass-manager.exe /
  bypass-updater.exe — поля + «Обзор…» (OpenFileDialog *.exe) с подсказкой; пустое значение
  допустимо. Валидация: каталоги непустые, текст ошибки у поля, сохранение блокируется.
- [x] Тема «Тёмная/Светлая» — применяется сразу и сохраняется; поведение: «Закрыть окно → свернуть
  в трей» (выключено — закрытие окна завершает приложение, соединение остаётся), «Запускать
  свёрнутым в трей»; «Один экземпляр» — инфо-строка.
- [x] «Что показывать»: виджеты главной (чекбоксы + ↑↓) и разделы рейла; кнопки «Сохранить»
  (тост «Настройки сохранены») и «Сбросить к стандартным» (тема/виджеты/разделы/поведение;
  пути не сбрасываются). Клиентские настройки и data-dir ядра остаются раздельно.

### D. Тесты и проверка

- [x] Unit: ScreenCatalogTests (17 экранов, группы, клавиши 1..12, Cycle, AlwaysVisible);
  DashboardLayoutTests (дефолты, enabled/order, неизвестные id, IsWidgetEnabled);
  NavigationVisibilityTests (скрытые/всегда видимые, порядок); ClientSettingsTests
  (Dashboard/Navigation round-trip, дефолты, секции в JSON).
- [x] `dotnet build BypassTray.slnx -c Release` → 0 ошибок, 0 предупреждений.
- [x] `dotnet test BypassTray.slnx -c Release --no-build` → пройдено 395/395 (Unit 383,
  Integration 10, Contract 2), пропущено 0.
- [x] Смоук EXE: 6 с → alive=True, title=Bypass Tray, handle≠0; остановлен по своему PID.
- [x] Скриншоты `logs\stage12\`: 01-dashboard.png (виджеты из настроек: panic/status/readiness),
  02-settings.png (тема «Тёмная», каталоги, пути, поведение), 03-vpn-nodes.png, 04-profiles.png.
  Способ: `logs\shot-stage12.ps1` — PrintWindow + UIA (DoDefaultAction/InvokePattern), настройки
  временно переписаны (виджеты) и восстановлены в finally; осиротевшие свои процессы остановлены.

### Сомнения / не проверено

- «Запускать свёрнутым в трей» и «Закрыть окно → выйти» интерактивно не проверялись (логика —
  App.xaml.cs: Hide после Show / Shutdown без остановки ядра).
- Виджеты «Граф сети», «Узлы и качество», «Последние события», «Автоматика сейчас» на скриншоте
  01 выключены настройкой; их bodies не снимались (код тот же, что у экранов, биндинги проверены).
- Переключение темы на лету через комбо «Настройки» не снималось (кнопка темы в шапке работала
  на этапе 11; тот же путь SetTheme/ThemeChanged).
- Скриншоты сняты без ядра (пустые состояния); интерактивные сценарии с ядром не выводились.

## Этап 13 — мастер первого запуска, менеджер компонентов, живой граф на главной

### A. Обнаружение компонентов (src/Application/Components/)

- [x] `ComponentCatalog`: xray, sing-box, zapret2, tg-ws-proxy, wintun.dll, geoip.dat,
  geosite.dat, bypass-updater.exe, bypass-manager.exe — идентификаторы, имена файлов (glob),
  признаки «сервисный модуль»/«сопутствующий»; без путей машины.
- [x] `ComponentLocator`: источники по приоритету — ручной выбор, каталог приложения и
  `components\`, `%LOCALAPPDATA%\BypassTray\components`, соседние папки комплекта ядра и `bin`
  рядом с `bypass-manager.exe`, PATH, типовые каталоги (глубина ≤ 3, пропуск скрытых/системных
  каталогов), реестр Uninstall (HKLM/HKCU), каталоги ручного выбора; каждый источник в таймаут,
  поиск в фоне (`Task.Run` из UI) с прогрессом и отменой; результат: найдено/нет, путь, источник,
  версия, размер, дата.
- [x] Проба версии БЕЗ запуска процессов: `FileVersionVersionProber` — `FileVersionInfo.GetVersionInfo`,
  пусто → разбор имени файла (`xray-25.1.2` → 25.1.2); битый/пустой/отсутствующий файл → «неизвестна»,
  без исключений. `Process.Start` для версий удалён (инцидент прошлого прогона: `TgWsProxy_windows.exe`
  открывал окно «Приложение уже запущено» на каждый `--version`). Проба включена только для движков
  (`ComponentSpec.ProbeVersion`): zapret2/tg-ws-proxy/wintun/geo не пробуемы вовсе.
- [x] Регресс поиска: обход типовых каталогов больше не пропускает каталог «bin»
  (`SkipDirectories` без «bin») — типовой комплект `<каталог>\bin` находится (Unit-тест).

### B. Установка компонентов (ComponentInstaller)

- [x] «Взять найденный» (adopt): копирование в `%LOCALAPPDATA%\BypassTray\components\<id>\`
  с проверкой размера и ожидаемого sha256; запись в `ClientSettings.Components.Installed`.
- [x] «Загрузить» (download): источники — настройки пользователя, затем публичные релизы
  (GitHub API latest: XTLS/Xray-core, SagerNet/sing-box, bol-van/zapret; tg-ws-proxy — проект не
  определён, источника нет → «Автозагрузка недоступна: укажите файл вручную»); HttpClient с
  прогрессом и отменой, распаковка zip, проверка размера/хеша, ошибки сети по-русски.
- [x] «Убрать» — только из каталога компонентов приложения (чужие установки не затрагиваются);
  zapret2/tg-ws-proxy — подсказка «после установки включается на экране «Модули»».

### C. Мастер первого запуска (OnboardingModel + WizardWindow/WizardViewModel)

- [x] 5 шагов с индикатором и кнопками Назад/Далее/Пропустить: Добро пожаловать/тема → Ядро
  (поиск bypass-manager.exe, версия, «Найти снова», «Указать вручную…», data-dir по умолчанию
  `%LOCALAPPDATA%\BypassTray\data` + «Изменить…», «ядро уже работает» при ответе endpoint) →
  Компоненты (таблица: использовать/загрузить/указать файл; «Пропустить») → Проверка
  (подключение, core.health readiness/executor, TUN «нужны права администратора», модули;
  ошибка не блокирует «Далее») → Готово (итог + подсказка про профиль/узлы).
- [x] Показ: `OnboardingRules.ShouldShow` (новая установка; существующая с незаполненным ядром —
  один раз; пройденный — никогда); `ClientSettings.OnboardingCompleted`; повторный запуск —
  «Настройки» → «Запустить мастер настройки».

### D. Экран «Компоненты» (группа «Система»)

- [x] Карточки: состояние (найден/установлен/не найден), путь, источник, версия; кнопки «Найти»,
  «Использовать», «Загрузить» (если есть источник), «Указать файл…», «Убрать»; сводка
  «Комплект готов / Не хватает: …»; поиск при открытии в фоне с анимацией; связь zapret2/tg-ws-proxy
  с экраном «Модули». Пункт в `ScreenCatalog` (18 экранов) + тесты клавиш/групп.

### E. Живой граф на «Главной» и вёрстка

- [x] Виджет «Граф сети»: текущие потоки из connections.list через GraphProvider (опрос ≥ 2 с,
  только когда окно/виджет видимы и ядро подключено); подписи «куда идёт трафик» (target:port)
  и «через что» (только подтверждаемые теги relay: direct/vpn/proxy/block/tgws/zapret; неизвестный
  тег — «неизвестно»); скорость/объём/давность потока; время обновления; анимации GraphCanvas
  (появление/исчезновение вершин, пульс активного потока); пустое состояние с действием
  («Подключитесь, чтобы видеть трафик») и честная подпись, что прямой трафик вне ядра не виден.
- [x] Вёрстка: виджеты в 2 колонки на широком окне (DashboardColumnsConverter ≥ 1150 px),
  «Карточка объекта» на Главной свёрнута по умолчанию, рейл компактный со ScrollViewer,
  крупная кнопка подключения в виджете «Статус и подключение».

### Тесты и проверка (этап 13b — продолжение после обрыва)

- [x] Unit: ComponentLocatorTests (источники, глубина, реестр, проба у движков, 0 вызовов пробера
  для tg-ws-proxy/zapret2/wintun/geo, FileVersionInfo на пустом/битом/отсутствующем файле,
  версия из имени, обход «bin» в типовых каталогах), ComponentInstallerTests (adopt/хеш/download
  с фейковым HttpClient/сеть/источник/подсказка «Модули»/убрать), OnboardingTests (правила показа,
  шаги/пропуск/завершение, строки/сводка), ScreenCatalogTests (18 экранов, «Компоненты» в «Система»).
  Тесты — только temp-каталоги с явными корнями; без сканирования каталогов пользователя.
- [x] `dotnet build BypassTray.slnx -c Release` → 0 ошибок, 0 предупреждений.
- [x] `dotnet test BypassTray.slnx -c Release --no-build` → 432/432 (Unit 420, Integration 10,
  Contract 2), пропущено 0.
- [x] `scripts\publish.ps1` → artifacts\win-x64\BypassTray.exe (172,6 МиБ, 479 файлов), ZIP 73,1 МиБ,
  контроль содержимого пройден. Смоук EXE 6 с → alive=True, title=Bypass Tray, остановлен по PID.
- [x] Скриншоты `logs\stage-13\`: 01-wizard-step1, 02-wizard-step2-core, 03-wizard-step3-components,
  04-components (xray/sing-box найдены в типовых каталогах), 05-dashboard-wide (2 колонки).
  Способ: `logs\shot-stage13.ps1` (PrintWindow + UIA; client-settings.json переписан и восстановлен
  в finally). `Get-Process | Where-Object ProcessName -match 'TgWs|winws'` → пусто; чужие процессы
  (bypass-manager 30664/35676/37716, xray 9972) не тронуты.

### Сомнения / не проверено

- Интерактивные сценарии мастера/экрана с реальным ядром не выводились на снимки (состояние без
  подключения: пустые состояния и причины недоступности); логика шагов — Unit, окно — снимки.
- Реальная загрузка xray/sing-box/zapret2 из GitHub-релизов не выполнялась (сеть/релизы вне прогона;
  сценарий download — Unit с фейковым HttpClient).
- Версии xray/sing-box на этой машине «нет данных»: FileVersionInfo у бинарников пуст, имя файла
  без версии — честно «неизвестна» (проба «--version» не возвращается никогда).

## Этап 14 — установщик EXE, деинсталлятор, сборка установщика

### A. Скрипт установщика (installer\BypassTray.iss)

- [x] AppId — стабильный GUID `{38D1BF96-2F85-457C-95DD-90748CAADC3A}`; AppName «Bypass Tray»,
  Publisher «Bypass Tray», AppPublisherURL не задан (нет подтверждённого адреса); AppVersion из
  `/DAppVersion=` (скрипт сборки), при отсутствии — «0.1.0».
- [x] `PrivilegesRequired=lowest` (пользовательский профиль, без UAC; TUN-права — задача ядра при
  работе), `DefaultDirName={autopf}\BypassTray` (при lowest — `%LOCALAPPDATA%\Programs\BypassTray`),
  `ArchitecturesAllowed`/`ArchitecturesInstallIn64BitMode=x64compatible`, lzma2/max,
  SolidCompression, WizardStyle=modern, `DisableProgramGroupPage=yes`, `CloseApplications=yes`,
  `RestartApplications=no`, `OutputDir=..\artifacts`, `OutputBaseFilename=BypassTray-Setup-<версия>`.
- [x] Язык: `[Languages]` — Russian.isl (единственный; английского English.isl в Languages у
  установки нет, английский — встроенный язык компилятора). Первый прогон выявил: директива
  `Languages\Russian.isl` вне секции не принимается ISCC — исправлено на секцию `[Languages]`.
- [x] Файлы: `..\artifacts\win-x64\*` (весь self-contained-комплект), `Excludes: *.pdb` —
  в песочнице подтверждено: pdb в установке 0.
- [x] `SetupIconFile=app.ico` — иконки приложения в репозитории нет, сгенерирован простой значок
  `installer\app.ico` (32×32, тёмный скруглённый квадрат + голубая стрелка; `logs\make-icon.ps1`,
  без скачиваний). Это значок установщика, не иконка приложения.
- [x] `[Icons]`: «Bypass Tray» (Пуск) + «Удалить Bypass Tray» (Пуск) + ярлык на рабочем столе
  (задача `desktopicon`, по умолчанию включена), `WorkingDir={app}`.
- [x] `[Run]`: «Запустить Bypass Tray» — `nowait postinstall skipifsilent`.
- [x] `[UninstallDelete]`: `dirifempty {app}`; файлы удаляет сам Inno. Пользовательские данные не
  удаляются (раздела [Registry] с очисткой нет, объяснение в .iss и README): `%APPDATA%\BypassTray`
  (настройки клиента), `%LOCALAPPDATA%\BypassTray\components`, data-dir ядра.
- [x] Деинсталлятор: стандартный `unins000.exe` + запись «Установка и удаление программ» (HKCU).

### B. Скрипт сборки (scripts\installer.ps1)

- [x] Параметры `-Configuration Release`, `-SkipPublish` (иначе вызывает `scripts\publish.ps1`),
  `-Version` (иначе читает `<Version>` из `src\App\App.csproj`; элемента нет — «0.1.0»).
- [x] Поиск ISCC.exe: Get-Command + `%LOCALAPPDATA%\Programs\Inno Setup 6` + Program Files
  (x86/x64); путь не хардкодится. Вызов `ISCC /Qp /DAppVersion=<версия> installer\BypassTray.iss`,
  проверка exit code и existence `artifacts\BypassTray-Setup-<версия>.exe`, печать размера и SHA256.
- [x] `#Requires -Version 7`, `$ErrorActionPreference='Stop'`, комментарии по-русски.
- [x] Сборка: `pwsh -NoProfile -File scripts\installer.ps1 -SkipPublish` → exit 0,
  `artifacts\BypassTray-Setup-0.1.0.exe`, 51,2 МиБ,
  SHA256 `73597E001BA71BD1474D6EE14C9B242D126A31823EB73C932357879F25969E86`.

### C. Песочная проверка установки/удаления (logs\stage14-sandbox-test.ps1)

- [x] До проверки: процесс BypassTray не запущен (tasklist по имени — пусто).
- [x] Тихая установка в `%TEMP%\BypassTray install\Проверка Кириллица` (пробелы + кириллица):
  exit 0; `BypassTray.exe` и `unins000.exe` на месте; pdb — 0; ярлыки Пуск («Bypass Tray»,
  «Удалить Bypass Tray») и рабочий стол созданы (задачи по умолчанию отработали); запись
  `HKCU\...\Uninstall\{38D1BF96-...}_is1` создана.
- [x] Первый прогон выявил дефект ПРОВЕРКИ (не установщика): `Start-Process -ArgumentList`
  не экранирует аргумент `/DIR=` с пробелами — Inno обрезал путь по пробелу и встал в
  `%TEMP%\BypassTray`. Посторонняя установка удалена своим `unins000.exe /VERYSILENT`
  (exit 0, папка убрана); проверка переведена на `ProcessStartInfo.ArgumentList`.
- [x] Запуск установленного EXE из пути с пробелами и кириллицей, 6 с: alive=True,
  окно «Bypass Tray», handle≠0; остановлен по своему PID.
- [x] Деинсталляция `unins000.exe /VERYSILENT /NORESTART /SUPPRESSMSGBOXES`: exit 0;
  `BypassTray.exe` и `unins000.exe` удалены (unins000.exe — с задержкой после выхода процесса,
  Inno не может удалить себя из работающего процесса; в проверке добавлено ожидание до 10 с);
  папка установки удалена (Inno убирает опустевший каталог и пустого родителя); ярлыки убраны;
  запись Uninstall убрана.
- [x] Пользовательские данные не тронуты: `%APPDATA%\BypassTray` и
  `%LOCALAPPDATA%\BypassTray\components` — снимки до/после идентичны (запуск EXE тоже ничего
  не записал). Temp-папка проверки пуста (Inno удалил её сам; очистка скрипта — только своя).
- [x] Рабочая установка не затрагивалась: `%LOCALAPPDATA%\Programs\BypassTray` не существует
  (проверено), чужие процессы не останавливались.

### Сомнения / не проверено

- Интерактивный мастер (не тихая установка) с выбором языка/страниц не запускался — тихий режим
  отрабатывает те же задачи и файлы; страницы — стандартный мастер Inno.
- Обновление поверх установки (переустановка с другим AppVersion) не проверялось — AppId стабилен,
  но сценарий «старая версия → новая» не выводился.
- `unins000.exe` удаляется с задержкой после выхода процесса (стандартное поведение Inno);
  если пользователь сразу откроет папку — файл может быть виден мгновение.
- Код приложения и тесты на этапе не менялись — `dotnet test` не запускался (проверялись
  артефакты установщика; результат этапа 13 — 432/432 — в силе).

## Этап 15a — исправления по клик-прогону оркестратора (UI, 10 дефектов)

Клик-прогон оркестратора (свежий `artifacts\win-x64\BypassTray.exe`, подключение к демону test01,
экраны Ctrl+2..0) дал 10 дефектов; все исправлены, ядро не менялось, чужие exe не запускались.

### A. Кнопка подключения и IsBusy (дефект 1)

- [x] `MainViewModel.ConnectButtonLabel` — чистая функция текста кнопки: «Отключение…»/«Подключить»
  без ядра; «Выполняется…» при занятости; далее действие по состоянию сеанса
  («Остановить сеанс»/«Запустить сеанс»). Ветка «Занят…» удалена: состояние «нет данных»/
  переходное тоже даёт «Запустить сеанс» (переходное обработает `ToggleConnectAsync`).
- [x] Аудит сброса IsBusy: все 59 мест `IsBusy = true` парны `finally { IsBusy = false; }`
  (ToggleConnectAsync/ConnectWithLaunchProposalAsync/SessionController/качество/модули/обновления);
  Unit-тест `ToggleConnect_WhenCoreAbsent_ResetsIsBusy` + theory по всем ветвям подписи.

### B. Карточка объекта и обрезка контента (дефекты 2, 3)

- [x] Правая колонка: ширина привязана к `IsCardExpanded` (конвертер `BoolToCardWidthConverter`:
  264 px / 40 px). Свёрнутая карточка — узкая полоса: кнопка «Развернуть» и вертикальная подпись;
  развёрнутая — прежняя карточка. По умолчанию свёрнута (в т.ч. на «Главной»).
- [x] Ряды кнопок с риском переполнения переведены в WrapPanel: «Узлы VPN» (тест скорости, panic),
  «Профили» (создание/действия/правила/запись), «Автоматика» (пресеты/подтверждение/проверка).
  Фильтры «Сеанса»: ComboBox 60→80 и 70→95 px (текст целиком), ряд в WrapPanel.

### C. Графы (дефект 4)

- [x] `GraphCanvas`: авто-масштаб «вписать» — раскладка в естественных координатах, затем единый
  `ScaleTransform` по ширине и высоте канваса (вершины/подписи не обрезаются, «Прямой путь» цел);
  координаты клика переводятся обратно масштаб. Виджет «Граф сети» на главной: высота 170→300 px.
  `TrafficChart` уже растягивался по факту размеров — не менялся.

### D. Состояние из реальных данных ядра (дефекты 5, 8)

- [x] `CoreMonitor`: состояние сеанса — `state.get`, при пустом ответе fallback на `core.health
  session.state`; пресет автоматики — из `settings.get` (те же источники, что `AutomationModel`).
  Поле `CoreStatusView.AutomationPreset`.
- [x] `StatusBadges` (Application/State): чистые построение пилюль «Сеанс»/«Захват»/«Режим»;
  `CoreGateway` использует их; `MainViewModel.BuildBadges` дополняет пилюли снимка данными monitor,
  когда state.get не дал значения («нет данных» остаётся только при полном молчании ядра).
- [x] «Узлы VPN»: сводка качества больше не залипает на «Ядро не подключено.» — ошибка опроса
  снимается при восстановлении связи (своя сводка действий теста скорости не перетирается).

### E. Тексты и подзаголовки (дефекты 6, 7)

- [x] Все «(No data.)» и «(No changes: …)» заменены на русские формулировки («Нет данных.» и т.п.);
  английских остатков в UI-строках не осталось (проверено поиском; латиница — только техзначения
  tcp/direct/manual и имена методов).
- [x] Подзаголовок экрана динамический: `MainViewModel.ScreenSubtitle` (события/проверки/модули/
  сеанс/главная — по состоянию подключения и данным журнала), привязка в XAML вместо статичного
  `Screen.NextAction`; справочник `ScreenCatalog` не менялся (тест подсказок цел).

### F. Мастер первого запуска (дефект 9)

- [x] `OnboardingRules.ShouldShow` — только `!OnboardingCompleted`: старые настройки с путями
  больше не скрывают мастер; показ один раз до завершения/пропуска.
- [x] «Пропустить» помечает `OnboardingCompleted=true` и сохраняет (как «Открыть Bypass Tray»);
  мастер — отдельное окно поверх главного (Owner), кнопка повторного запуска в «Настройки» есть.
- [x] Проверено прогоном: при `OnboardingCompleted=false` и заполненных путях окно создаётся и
  мастер показывается (`logs\stage-15a\wizard.png`); настройки возвращены в исходное состояние.

### G. Экран «Модули» и главная (дефект 10)

- [x] Пустое состояние: текст по центру + кнопка «Обновить»; списки модулей и шагов проверки
  сворачиваются при пустоте; статус-баннер сверху; ряды действий — WrapPanel (были и ранее).
- [x] Главная: убраны служебные пояснения «Состав виджетов и порядок сохраняются…» и длинный
  подзаголовок «Смотрите виджеты главной…» — короткая динамическая подпись.

### Проверка этапа 15a

- `dotnet build BypassTray.slnx -c Release` — 0 ошибок, 0 предупреждений.
- `dotnet test BypassTray.slnx -c Release --no-build` — 453/453 (Unit 441, Integration 10, Contract 2):
  новые `Stage15aTests` (подпись кнопки и сброс IsBusy, пилюли, fallback monitor), обновлённые
  `OnboardingTests` (условие показа мастера).
- `scripts\publish.ps1` — публикация win-x64 (172,6 МиБ, ZIP 73,1 МиБ), контроль содержимого пройден.
- Прогон `artifacts\win-x64\BypassTray.exe` (7–8 с, остановка по PID): окно создаётся, мастер
  показывается (`logs\stage-15a\wizard.png`), главная со свёрнутой карточкой и графом 300 px
  (`logs\stage-15a\ui-01-dashboard.png`); `client-settings.json` возвращён в исходное состояние.
- Ограничение прогона: синтетический ввод (клики/клавиши) из служебной оболочки не достигает окна —
  foreground-окно принадлежит стороннему приложению (foreground lock), поэтому переключение экранов
  для скриншотов «Сеанс/Узлы VPN/Модули» не выполнялось; раскладка проверена на «Главной» и по XAML.

## Этап 15b — дефолты виджетов, мастер, обратная связь сеанса

После 15a: пустые `Dashboard.Enabled/Order` дают все виджеты по умолчанию (раньше главная была
пустой); все опции видны в «Настроить главную»; мастер завершается флагом + колбэком; «Запустить
сеанс» при `IsBusy` даёт обратную связь (тост/ошибка), а не молчит; разбор горячих клавиш окна.
Тесты: `Stage15bTests`.

## Этап 15c — busy-loop анимаций графа (часть 1, прервана по таймауту)

После подключения граф грузил UI-поток: рендер-цикл `CompositionTarget.Rendering` перезапускался
на каждом кадре. Исправлено в `GraphAnimationState`/`GraphCanvas`: завершившиеся анимации
снимаются по времени (`CleanCompleted`), в покое цикл выключается (`StopRenderLoop`), повторный
`OnRender` не перерегистрирует известную вершину (`MarkAppeared` — no-op). Тесты: `Stage15cTests`.
Вторая часть busy-loop (раскладка) закрыта этапом 15d.

## Этап 15d — busy-loop раскладки графа (часть 2) + скроллбар дашборда

Факт (замер, не гипотеза): после «Подключить» CPU UI-потока ~1.5 ядра, в покое 0. Причина —
`DesiredSize.Width` канваса графа (естественная ширина × clamp 0.85 ≈ 700 px) превышала ширину
viewport дашборда (≈289 px); ScrollViewer без прокрутки зацикливал measure/arrange/render
(~100 кадров/с). Исправлено: `MeasureOverride` ограничивает `DesiredSize.Width` доступной шириной
(`Math.Min`) — переполнения нет, цикл не запускается, вершины читаемы (clamp 0.85 сохранён).
Экранному ScrollViewer задан `VerticalScrollBarVisibility="Visible"` — резервация полосы убирает
осцилляцию «появление скроллбара ↔ перенос текста ↔ высота» на дашборде. Замер (temp-профиль,
свой демон): покой 0 CPU-с/3 с; после подключения установившиеся ~0.13 ядра (периодический опрос
графа 2 с + дашборда 3 с) вместо ~1.5 ядра. Регресс:
`Stage15dTests.MeasureOverride_DesiredWidth_NotWiderThanViewport`.

## Этап 15e — ошибка «только чтение» после подключения к ядру

Факт (стек, снятый временной диагностикой в `UnhandledErrorGuard.Report`, удалённой после починки):
после подключения на каждом кадре отрисовки графа `InvalidOperationException` («не удалось задать
свойство объекта ... только чтение»); маскированное «[домен]» в тосте — имя типа
`System.Windows.Media.Pen` (ErrorMasker), а не путь привязки. Две причины, два тоста.
Причина 1: `GraphCanvas.DrawEdge` задавал `DashStyle` **после** `pen.Freeze()` — замороженный Pen
только чтение; связи появляются только при подключении, поэтому ошибка шла после «Подключить».
Правка: `DashStyle` до `Freeze`. Причина 2: пустой `<StopStoryboard/>` в `ExitActions` спиннеров
бросал «требуется BeginStoryboardName» на каждом выходе триггера; у `StopStoryboard` нет
XAML-атрибута `Storyboard` (MC3072). Правка: `ExitActions`/`StopStoryboard` убраны из обоих
спиннеров (по этой ветке анимация и не останавливалась), общий сторибoard `SpinnerSpin` остался
в ресурсах. Экран «Главная» и поведение виджетов не менялись.
Регресс: `Stage15eTests.DrawEdge_Source_PenWritesBeforeFreeze` — инвариант исходника: записи в Pen
до `Freeze`, после — нет. Предложенный в ТЗ скан TwoWay-привязок эту ошибку не поймал бы (баг не
привязочный; все 31 TwoWay-привязка ведёт в свойства с сеттером — сверено), поведенческий тест
отрисовки невозможен без окна (DrawingContext вне рендер-поверхности не создаётся) — честно
зафиксировано в тесте.
Воспроизводимая живая проверка: демон test01 + F2 на свежем `artifacts\win-x64\BypassTray.exe`:
тостов и красной строки нет (снимок `logs\stage-15e\ui-after-connect.png`), необработанных ошибок
нет, CPU после подключения ~0.1 ядра/с, 4×ESTABLISHED на 127.0.0.1:28097. Оговорка: в текущем
состоянии демона потоков нет → рёбер в графе нет, путь DrawEdge живым прогоном не исполнялся;
баг ранее снят стеком на старом бинарнике при наличии рёбер.

## Этап 16 — кнопки замерзают после подключения: полный репейзер CanExecute

Факт: после «Подключить» к ядру часть кнопок на экранах оставалась неактивной навсегда —
команды с гейтами IsConnected/IsBusy не переоценивали CanExecute после смены гейта. Две причины:
(1) `RelayCommand`/`RelayCommandParam<T>` не были подписаны на `CommandManager.RequerySuggested` —
WPF переопрашивает CanExecute только при смене фокуса/ввода, а без явного `CanExecuteChanged`
команда оставалась замороженной в состоянии, вычисленном при загрузке; (2) `RaiseSessionCanExecute()`
репейзил только девять команд сеанса, остальные ~50+ команд с гейтами IsConnected/IsBusy не охватывались.

Правка (без изменений логики и XAML):

- [x] `src/App/ViewModels/RelayCommand.cs`: оба типа команд подписываются на
  `CommandManager.RequerySuggested` через аксессоры add/remove у `CanExecuteChanged`
  (локальное поле `_canExecuteChanged` + подписка на RequerySuggested);
  `RaiseCanExecuteChanged()` будит только локальное событие (синхронно, по команде).
- [x] `MainViewModel`: поле `_lastObservedConnected` (инициализируется из `gateway.IsConnected`
  после подписки на снимки); в `ApplySnapshot` — детекция перехода IsConnected (подключение/обрыв
  → `RaiseSessionCanExecute()`); в конце `RaiseSessionCanExecute()` —
  `CommandManager.InvalidateRequerySuggested()` (перезапрашивает все команды с гейтами).

Регресс: `tests/Unit/RelayCommandCanExecuteTests.cs` (4 теста): локальное уведомление подписчика;
гейт вычисляется в момент вызова `CanExecute` (RelayCommand и RelayCommandParam<T>); переход VM —
FakeGateway IsConnected=false → гейт-команды выключены → переключение в true → ApplySnapshot →
все гейт-команды включены → обратное переключение → выключены.

Живая проверка (демон test01, UIA-скрипт): после подключения все целевые кнопки стали активны
(CreateProfile, RefreshProfiles, SaveAutomation, ExplainDecision, RefreshModules, RefreshMarkers,
RunQualityTest); создание профиля работает (черновик), обновление маркеров — 6 строк.
Замечание: «Создать» добавляет черновик в список; запись в конфиг ядра — отдельная кнопка
«Записать изменения» — состояние test01 не замусорено (черновик не записан).

### Проверка этапа 16

- `dotnet build BypassTray.slnx -c Release` — 0 ошибок, 0 предупреждений.
- `dotnet test BypassTray.slnx -c Release --no-build` — 477/477 (Unit 465, Integration 10, Contract 2).
- `scripts\publish.ps1` — публикация win-x64 (172,6 МиБ, ZIP 73,1 МиБ), контроль содержимого пройден.
- `scripts\installer.ps1 -SkipPublish` — `artifacts\BypassTray-Setup-0.1.0.exe` (51,3 МиБ),
  SHA256 2DB6E9790CE9A9D037ED46EA8CFB79EE6546F208CAB297BADBA8E8EFAEDE60D5.

## Итог по этапам (0–14)

| Этап | Что сдано | Тесты после этапа |
|---|---|---|
| 0 | Контракт сверен (79 методов, 0 расхождений), окружение зафиксировано, решения slnx | 6/6 |
| 1 | Каркас: окно 1000×680, 7 экранов, трей, один экземпляр, маскирование | 40/40 |
| 2 | Транспорт IPC: кадры, endpoint, hello, события, reconnect, operation_id | 93/93 |
| 3 | Сеанс (таблица переходов), готовность, узлы VPN, panic | 149/149 |
| 4 | Профили маршрутизации, автоматика, routing.action_required, каталог сервисов | 207/207 |
| 5 | Граф потоков/трафик, инспектор маркеров, экспорт снимка | 248/248 |
| 6 | Модули, tg-ws-proxy, zapret2, VPN-матрица | 291/291 |
| 7 | Экраны Проверки/Сеть/Перенос/Обновления/Контракт | 347/347 |
| 8 | Испытания T01..T19, отчёт прогона (обезличенный), очистка | 373/373 |
| 9 | Скрипты сборки/тестов/публикации/смоука, публикация + ZIP, README, снимки, сводка сдачи | 373/373 |
| 10 | Падение «Подключить» исправлено: штатный «демон не отвечает» + предложение запуска, stderr демона при отказе, глобальная защита UI, 6 тестов | 379/379 |
| 11 | Дизайн-система dark/light, оболочка (шапка с пилюлями, рейл с группами, тосты, анимации), стилизация 11 экранов | 379/379 |
| 12 | 17 экранов в 6 группах, модульная главная (виджеты + настройки состава), экран «Настройки», скрытие разделов рейла | 395/395 |
| 13 | Мастер первого запуска (5 шагов), обнаружение и установка компонентов (экран «Компоненты»), живой граф на главной, 2 колонки; проба версии без запуска процессов | 432/432 |
| 14 | Установщик Inno Setup (lowest, x64compatible, без *.pdb), деинсталлятор, scripts\installer.ps1, песочная проверка установки/запуска/удаления | не запускались (код не менялся) |
| 15a | Исправления 10 UI-дефектов клик-прогона: кнопка/IsBusy, сворачиваемая карточка, WrapPanel-ряды, графы «вписать», пилюли из core.health/settings, динамические подзаголовки, русские тексты, мастер при OnboardingCompleted != true, экран «Модули» | 453/453 |
| 15b | Пустые Enabled/Order → все виджеты по умолчанию; опции в «Настроить главную»; завершение мастера; обратная связь «Запустить сеанс» при BUSY; горячие клавиши | — |
| 15c | Busy-loop анимаций графа (часть 1): `GraphAnimationState`/`StopRenderLoop`, повторный OnRender не перезапускает анимацию (этап прерван по таймауту) | — |
| 15d | Busy-loop раскладки графа (часть 2): cap `DesiredSize.Width` по viewport + `VerticalScrollBarVisibility="Visible"` дашборда; регресс `Stage15dTests` | 472/472 |
| 15e | Ошибка «только чтение» после подключения: `DashStyle` до `Freeze` в `DrawEdge`; `StopStoryboard` из `ExitActions` спиннеров убран; регресс `Stage15eTests` | 473/473 |
| 16 | Кнопки замерзают после подключения: `RelayCommand`/`RelayCommandParam<T>` подписаны на `RequerySuggested`, полный репейзер при переходе IsConnected + `InvalidateRequerySuggested()`; регресс `RelayCommandCanExecuteTests` | 477/477 |

Готовность по критерию ТЗ (полный цикл «подключить ядро → создать профиль → выбрать узел →
подключиться → увидеть решение и поток → выполнить пробу → отключиться → проверить очистку →
открыть отчёт») на машине разработчика не выполнена: первый блокирующий шаг — подготовка
тестового узла (nodes.json/каталог узлов пуст, TUN без прав); цикл проверен по частям:
подключение к реальному демону и снимок состояния — да (интеграционные тесты), профиль
маршрутизации создан и переключён на реальном демоне (этап 4), очистка после panic/остановки —
да (T14), отчёт — да (docs/report-sample). Выбор узла и пробы — «Не проверено» (docs/coverage.md).

