# UI-переработка | Журнал прогресса

Исходный SHA: `35d3abc` (ветка `go-migration`). План: `docs\ui-plan.md`. Задание этапа 0: `logs\ui-00-prompt.md`.

Рабочая копия на момент этапа 0: ветка `go-migration`, HEAD `35d3abc`; незакоммиченные изменения — `docs\report-sample\report.{json,md}` (чужие, не тронуты), новые `docs\ui-plan.md`, `docs\ui-baseline\`.

## Этапы

| Этап | Статус |
|---|---|
| 0. Фиксация исходной сборки | выполнено (этот файл) |
| 1. Управление сеансом | выполнено |
| 2. Перестройка оболочки | выполнено (2а, 2б) |
| 3. Главная, граф, первый запуск | выполнено |
| 3А. Конструктор главной | выполнено |
| 4. Маршруты и профили | не начат |
| 4А. Простые/расширенные правила | не начат |
| 5. Серверы, модули, диагностика | не начат |
| 6. Финальная проверка Windows | не начат |

## Этап 0

### Команды и коды выхода

```pwsh
dotnet build BypassTray.slnx -c Release   # код 0; 0 ошибок, 0 предупреждений
pwsh -NoProfile -File scripts\test.ps1 -Configuration Release   # код 0; 477 тестов: Contract 2 + Integration 10 + Unit 465, 0 проваленных
```

### Снимки (`docs\ui-baseline\`, 25.12 23:27)

Окно ≈1240×944 px (PNG целиком, с рамкой); DPI 100% (LogPixels=96); тема тёмная. Источник данных: «стенд» — демон на `…\AppData\Local\BypassTrayLab\test01`.

| Файл | Экран | Источник данных |
|---|---|---|
| 01-main-no-core.png | Главная (Dashboard), ядро не подключено | без ядра |
| 02-session-lab.png | Сеанс; ядро подключено, сеанс остановлен | стенд |
| 03-profiles.png | Профили; список пуст, «Ошибок валидации нет» | стенд |
| 04-modules.png | Модули; «модули не установлены» (modules.list пуст) | стенд |
| 05-error-state.png | Главная с предупреждениями: «Конфигурация: ! не настроена», красный ⚠ в строке ошибок, переходное состояние «Запуск…» | стенд |

Меню трея не снималось (область уведомлений недоступна из служебной оболочки). Состав по коду `src\App\TrayIcon.cs:18-27`: «Открыть», «Подключиться», «Остановить», разделитель, «Выйти»; двойной клик = открыть; подсказка = состояние (≤63 симв.). Подключение в `src\App\App.xaml.cs:128-131`: connect → `ToggleConnectCommand`, stop → `StopCommand`.

### Таблица экранов (18)

Горячие клавиши — глобальные, `MainWindow.xaml.cs:154-207`: Alt/Ctrl+1..9,0,-,= → экраны 1..12 порядка рейла; Alt/Ctrl+←/→ — переключение по кругу; Esc — снять выбор; F2 — подключение/сеанс. «Новый адрес» — из целевого интерфейса плана (`docs\ui-plan.md`, «Целевой интерфейс»).

| ScreenId | Название | Основные команды/кнопки (MainWindow.xaml) | Клавиши | Новый адрес |
|---|---|---|---|---|
| Dashboard | Главная | ToggleConnect (263), Navigate→Settings/Session (234,327), PanicDisable/Resume (428,430) | Alt/Ctrl+1 | Рейл «Главная», основной вид |
| Session | Сеанс | Start/Stop/RestartSession (623-627), RefreshData (629), PauseView (481), SetGraphViewMode (486,500), OnExportSnapshotClick (475), ExplainGraphVertex (578), RetryStale (634) | Alt/Ctrl+2, F2 | Рейл «Главная», вкладка «Сеанс» («Подробнее о сеансе») |
| VpnNodes | Узлы VPN | SelectNode (683), Run/CancelQualityTest (723,725), ShowQualityHistory (727), PanicDisable/Resume (741,743) | Alt/Ctrl+3 | Рейл «Подключения», «Серверы VPN» |
| Profiles | Профили | Create/Rename/Duplicate/Delete/ActivateProfile (798-813), Edit/RemoveRuleAt (866,870), Add/Update/RemoveRule (910-913), WriteProfiles (929), ReapplyProfiles (930), RestartPending (942), RefreshProfiles (954) | Alt/Ctrl+4 | Рейл «Маршруты», вкладка «Профили» |
| Automation | Автоматика | SaveAutomation (1015), RespondAllowOnce/ChangeProfile/Ignore (1036-1039), ExplainDecision (1055) | Alt/Ctrl+5 | Рейл «Маршруты», вкладка «Автоматика» |
| Catalog | Каталог | OnImportCatalogClick (1080), RollbackCatalog (1082) | Alt/Ctrl+6 | Рейл «Маршруты», вкладка «Сервисы» |
| Modules | Модули | RefreshModules (1509,1537), Run/CancelModuleCheck (1539,1576,1579), Enable/Disable (1581,1583), Start/Stop/Restart (1585-1589), UpdateModuleSettings (1655), SelectModuleProfile (1661), ShowTgwsLink (1690), ZapretCompare (1718) | Alt/Ctrl+7 | Рейл «Подключения», вкладка «Модули» |
| Checks | Проверки | RunChecksNow (1752), CancelChecksJob (1754), Refresh/RunHealth (1765,1768), Refresh/Reset/ExplainReachability (1787,1790,1817), Matrix/GameProbe (1843,1846), NetworkDiffBefore/After (1856,1858) | Alt/Ctrl+8 | Рейл «Диагностика», «Проверки» |
| Tests | Испытания | список TestScenarioRows T01..T19 (1107), команд нет | Alt/Ctrl+9 | Рейл «Диагностика», «Для разработчика» |
| Events | События | список RecentEventsText (1140), команд нет | Alt/Ctrl+0 | Рейл «Диагностика», «События» |
| Markers | Маркеры | RefreshMarkers (1160), PinMarker (1162), MarkersChangedSinceAction (1169) | Alt/Ctrl+- | Рейл «Диагностика», «Для разработчика» |
| Contract | Контракт | RefreshContract (2150), OpenContractFile (2198) | Alt/Ctrl+= | Рейл «Диагностика», «Для разработчика» |
| Network | Сеть | RefreshNetwork (1888), AuditRoutes(Full) (1903,1905), Apply/RollbackRoutes (1921,1924), Elevated (1945), DrouteInstall/Uninstall (1954,1956), GuardArm (1968) | нет цифры | Рейл «Настройки», подраздел «Сеть» |
| Transfer | Перенос | PlanMigration (1987), ApplyMigration (1998), RestoreTransfer (2013), OnExportBackup/Analyze/Import (1995,2008,2010), MigrationWithSecrets (2002) | нет цифры | Рейл «Настройки», «Перенос» |
| Updates | Обновления | Connect/LaunchUpdater (2037,2040), SavePolicy (2067), Check/Install/RollbackUpdate (2073,2099,2102), Prepare/Commit/AbortUpdate (2126-2130), ModulesApply/Rollback (2113,2115), OnSelectKitDirsClick (2091) | нет цифры | Рейл «Настройки», «Обновления» |
| Components | Компоненты | ComponentsSearch (1336), Adopt/Download/Remove/PickFile (1397-1442), OpenModules (1462) | нет цифры | Рейл «Подключения», «Установка» |
| Settings | Настройки | OnBrowse*Click (1227-1242), MinimizeToTrayOnClose/StartMinimized (1272,1274), MoveWidgetUp/Down (1287,1290), LaunchWizard (1311), Save/ResetSettings (1315,1317) | нет цифры | Рейл «Настройки» |
| About | О программе | текст AboutText/SystemInfoText (1485,1489), команд нет | нет цифры | Рейл «Настройки», «О программе» |

### Хрупкие места перестройки оболочки (файл:строка)

- `x:Name` + code-behind: `MainWindow.xaml:203` (ScreenHost) читается в `MainWindow.xaml.cs:71`; `MainWindow.xaml:543` (GraphViewCanvas), `:556` (TrafficChartView) — переключение видимости DataTrigger'ами `:548,562`.
- Привязки через `AncestorType=Window`: `MainWindow.xaml` — 311 мест (строки 173–2198); `WizardWindow.xaml:42,57,165,181,197`.
- `TemplatedParent` и части шаблонов: `Theme\Controls.xaml:219,258`; `x:Name` шаблонов `bd/PART_ContentHost/Toggle/bar/box/check/PART_Track/thumb` — `Controls.xaml:24,59,95,129,186,190,218,222,283,324,383,414,418,453,458,529`.
- Обработчики в XAML: `MainWindow.xaml:14` (PreviewKeyDown), `:475,1080,1227,1232,1237,1242,1995,2008,2010,2091`; `x:Class`: `MainWindow.xaml:1`, `WizardWindow.xaml:1`, `App.xaml:1`.
- Клавиатура в code-behind: `MainWindow.xaml.cs:154-207` (ParseScreenNumber, OnPreviewKeyDown, F2).
- Навигационные свойства: `NavigateCommand` + `SettingsScreen/ProfilesScreen/ModulesScreen` — `MainWindow.xaml:234-235,658-662`.
- Трей: `App.xaml.cs:128-131`, `TrayIcon.cs:18-27`.
- Тест, читающий исходник как текст: `tests\Unit\Stage15eTests.cs:19` (`src\App\GraphView\GraphCanvas.cs`). Других тестов, читающих XAML/CS как текст, не найдено (поиск `MainWindow.xaml|MainViewModel.cs|ScreenCatalog.cs` и `ReadAllText` в `tests\`).

### Исходные ошибки привязок WPF

Не воспроизведены. Как проверял: запуск Release-сборки своим экземпляром (PID 26116, остановлен по PID), снимки пяти экранов, журнал Application без событий по BypassTray/WPF за 60 с. В `src` нет `PresentationTraceSources`/`TraceListener` — включение трассировки привязок было бы правкой кода, на этапе 0 недопустимо.

### Остаток этапа 0

Нет. Этапы 1–6 не начаты.

## Этап 1

Git на момент этапа 1: ветка `go-migration`, HEAD `35d3abc`; незакоммиченные — правки кода/тестов этапа 1, новые файлы этапа 1, чужие `docs\report-sample\*` (откачены после тестов), `docs\ui-*`.

### Сделано

- Чистая функция представления состояния сеанса: `src\Application\State\SessionStatusPresentation.cs` — `SessionStatusInput` → `SessionStatusPresentation` (текст, причина, основное действие, доступность, блокировка повтора, время последних данных). Все строки таблицы плана, включая неизвестное значение состояния и `panic_disabled`. Доступность запуска/остановки — из `SessionStateMachine` (логика маршрутизации не дублируется).
- Окно, F2 и трей — одна модель: `ToggleConnectAsync`/`ConnectButtonLabel` заменены представлением (`BuildSessionPresentation`, `MainViewModel.cs:1634`); устаревшее нажатие (действие != отрисованного) отменяется, вид обновляется; противоположное действие не выполняется.
- Трей: явные команды «Подключиться к ядру» / «Запустить сеанс» / «Остановить сеанс» / «Выйти» (`TrayIcon.cs`, `App.xaml.cs:128-136`), активность пунктов — чистая `TrayMenuModel.cs`; повторная проверка состояния в момент выполнения команды (`ConnectCoreAsync`: уже подключено → no-op). `StopCommand`/`StopAsync` VM удалены; намерения разведены (комментарий `MainViewModel.cs:1286-1290`): остановка сеанса — SessionController, отключение клиента — DisconnectAsync (в UI не нужно), выход — App.RequestExit, аварийное — PanicDisableCommand. Подтверждения и resume сохранены; автозапуск после подключения не добавлен.
- Тип операции отделён от подписи: `SessionOperationKind` (Idle/Starting/Stopping/Other), подпись кнопки — текст действия представления; «Останавливаем…» не появляется при другой задаче.

### Команды и коды выхода

```pwsh
dotnet build BypassTray.slnx -c Release   # код 0; 0 ошибок, 0 предупреждений
pwsh -NoProfile -File scripts\test.ps1 -Configuration Release   # код 0; 504 теста: Contract 2 + Integration 10 + Unit 492, 0 проваленных
git restore -- docs/report-sample   # метки времени после прогона откачены
```

Живая проверка: свой экземпляр `BypassTray.exe` (PID 10776, затем 30624 для скриншота) — окно поднимается («Подключиться к ядру» — новая подпись при отсутствии IPC), остановлен по PID; чужой PID 37716 не трогал.

### Тесты

- `tests\Unit\SessionStatusPresentationTests.cs` — таблица всех строк (включая неизвестное значение, starting/stopping, другую задачу, потерю связи, panic) + модель меню трея.
- `tests\Unit\SessionControlTests.cs` — running + устаревшее «Подключиться» → 0 остановок; двойное нажатие; гонка со снимком при идущей операции; «Остановить» при stopped не запускает.
- `tests\Unit\Stage15aTests.cs` — осознанно обновлён: подпись кнопки теперь из представления («Уточняем состояние»/«Запросить состояние без запуска» вместо «Запустить сеанс» при отсутствии снимка; «Запускаем…» для переходного).
- `tests\Unit\FakeGateway.cs` — счётчик `StopAsyncCalls`.

### Остаток этапа 1

Нет. Этапы 2–6 не начаты.

## Этап 2

### 2а: оболочка, навигация из 5 разделов, адаптивность, первые View

Сделано:

- Модель навигации отдельно от ID: `src\Application\Navigation\ScreenSections.cs` — 5 разделов (Главная, Маршруты, Подключения, Диагностика, Настройки) поверх тех же 18 ScreenId; покрытие «каждый ID ровно один раз» — чистая проверка `CoversAllScreens` + тесты. `ScreenCatalog` (ID, заголовки, горячие клавиши) не тронут.
- Рейл перестроен на разделы: `MainViewModel.BuildNavGroups` строит группы из `ScreenSections`; заголовок раздела — кнопка `NavigateSectionCommand` (возврат к последнему выбранному экрану раздела, память `_lastInSection`); выбор вложенного экрана раскрывает свёрнутую навигацию.
- Адаптивность: `ShellLayout.ModeForWidth` (≥1150 Full, 900–1149 Overlay, <900 Collapsed), `ClampToWorkArea`, `ResolveEsc` — чистые функции с тестами. MinWidth 760/MinHeight 480; стартовый размер ограничивается WorkArea (`OnWindowLoaded`). В Overlay/Collapsed карточка деталей — оверлей (column width 0, `CardColumnWidth`); в Collapsed рейл сворачивается в кнопку «Разделы» (состояние `NavCollapsed` в VM). `ScreenHost`: `HorizontalScrollBarVisibility=Disabled`.
- Общие стили: `src\App\Theme\Widgets.xaml` (InputField, TabButton, ErrorBanner, EmptyStateText, NavSectionHeaderButton), подключён в App.xaml; конвертеры `DashboardColumnsConverter`/`GraphScroll` перенесены в App.xaml (StaticResource в UserControl не видит Window.Resources).
- Esc и фокус: единый порядок `ResolveEsc` (навигация → карточка → выбор) в `OnPreviewKeyDown`; `IsTextInput` (TextBox/PasswordBox/редактируемый ComboBox) — горячие клавиши не срабатывают при вводе; Esc работает всегда. Анимации (fade+slide, GraphCanvas appearances) гейтятся `SystemParameters.ClientAreaAnimation`.
- Вынос экранов: `src\App\Views\DashboardView.xaml(+cs)`, `SessionView.xaml(+cs)`; `ScreenTemplateSelector` (Dashboard/Session → Views, остальные 16 → инлайн-шаблон `LegacyScreenTemplate`). DataContext View — Screen из ContentControl (привязки перенесены без изменений); `OnExportSnapshotClick` переехал в SessionView.

Команды и коды выхода:

```pwsh
dotnet build BypassTray.slnx -c Release   # код 0; 0 ошибок, 0 предупреждений
pwsh -NoProfile -File scripts\test.ps1 -Configuration Release   # код 0; 542 теста: Contract 2 + Integration 10 + Unit 530, 0 проваленных
git restore -- docs/report-sample   # метки времени после прогона откачены
```

Живая проверка (свой экземпляр, остановлен по PID): `docs\ui-baseline\07-stage2-nav.png` (1000×680, рейл из 5 разделов; правая часть перекрывается IDE-панелями среды), `07b-stage2-session.png` (Сеанс: граф, вкладки «Схема путей/График трафика», фильтры — привязки работают), `08-stage2-narrow.png` (800×600: кнопка «Разделы», одна колонка виджетов, без горизонтальной прокрутки).

Остаток этапа 2а: нет. На 2б: вынос остальных 16 экранов из `LegacyScreenTemplate` в Views; перестроение фиксированных боковых колонки внутри экранов в одну колонку при <900 (сейчас перестраиваются только виджеты главной через `DashboardColumnsConverter`).

### 2б: вынос остальных 16 экранов в Views, узкие формы, возврат фокуса

Сделано:

- 16 UserControls в `src\App\Views\` (VpnNodes, Profiles, Automation, Catalog, Tests, Events, Markers, Settings, Components, Modules, Checks, Network, Transfer, Updates, Contract; .xaml + .xaml.cs), XAML перенесён из `LegacyScreenTemplate` без изменения привязок (`DataContext` — Screen; `AncestorType=Window` работает). Обработчики диалогов переехали в code-behind своих View (`SettingsView`, `TransferView`, `UpdatesView`, `CatalogView`); `LegacyScreenTemplate` удалён из `MainWindow.xaml` — в окне только оболочка.
- `ScreenTemplateSelector`: 18 ScreenId → типы Views; `DataTemplate` строятся лениво в UI-потоке (`TemplateCache`), потому что `FrameworkTemplate.VisualTree` привязан к потоку-создателю — статические шаблоны ломали тесты вне STA. `ViewTypeFor` — чистое отображение ScreenId → Type для тестов.
- Узкое содержимое: `ShellLayout.IsNarrowForWidth` (гистерезис: узко <900, обратно >920) + `MainViewModel.IsNarrowContent`/`SetContentWidth` (по `ActualWidth` `ScreenHost`, `SizeChanged`). Применено там, где фиксированные сетки ломают вид: `ProfilesView` (колонка 290 → боковой список под контентом), `SettingsView` (колонка меток 150 → Auto, метки переносятся), `ContractView` (таблица ~700 DIP: внутренняя горизонтальная прокрутка таблицы, страница не скроллится). Модули/Сеть/Перенос/Обновления/Проверки — одноколоночные StackPanel без фиксированных сеток, не требовали перестроения.
- Возврат фокуса: Esc при закрытии карточки деталей фокус возвращается кнопке «Развернуть» (`CardExpandButton`, отложено через `Dispatcher` — свёрнутый вид становится видимым на следующем layout-проходе); для оверлея навигации фокус на «Разделы» (с 2а).
- Исправлено по живой проверке: `SpinnerSpin` перенесён из `Window.Resources` в `App.xaml` — `StaticResource` в UserControl не видит Window.Resources, и первый переход на «Установка» ронял построение `ComponentsView` (XamlParseException → тост «Exception has been thrown by the target of an invocation»). После переноса обход всех 18 экранов чист.
- Тесты: `tests\Unit\Stage2bTests.cs` (25 кейсов): каждый ScreenId → UserControl с именем `ScreenId + "View"` в `BypassTray.App.Views`; legacy-шаблон отсутствует (тип в сборке App + текст `MainWindow.xaml`); гистерезис `IsNarrowForWidth`. `Stage2aTests`: ViewMap обновлён (16 экранов — Views), тест legacy-шаблона удалён.

Команды и коды выхода:

```pwsh
dotnet build BypassTray.slnx -c Release   # код 0; 0 ошибок, 0 предупреждений
pwsh -NoProfile -File scripts\test.ps1 -Configuration Release   # код 0; 566 тестов: Contract 2 + Integration 10 + Unit 554, 0 проваленных
git restore -- docs/report-sample   # метки времени после прогона откачены
```

Живая проверка (свой экземпляр, остановлен по PID; скрипт `logs\shot-02b.ps1`): обход всех 18 экранов рейлом (фокус на RadioButton + Space, подтверждение — `IsSelected` из VM), горячие клавиши Ctrl+3/Ctrl+4 (смена экрана подтверждена), раздел «Настройки» (Invoke кнопки-заголовка), окно 800×600: Профили/Настройки/Сеть/Модули/Проверки — без падений и тостов. Снимки: `09-stage2b-profiles.png` (1240×944), `10-stage2b-settings.png` (1240×944), `11-stage2b-narrow-settings.png` (800×600), `12-stage2b-narrow-profiles.png` (800×600).

Остаток этапа 2б: Alt-сочетания через SendKeys в служебной оболочки не доходят (WM_SYSKEYDOWN) — проверены Ctrl-сочетания; возврат фокуса после Esc-закрытия карточки проверен только кодом (живьём не воспроизводился). Этапы 3–6 не начаты.

## Этап 3

Продолжение прерванного запуска: частичный результат (новые `GraphDisplayState.cs`, `WizardHelp.cs`, `Stage3Tests.cs`, правки 12 файлов, снимки 13/14) проверен и доведён до конца; ниже — что сделано поверх и что исправлено по живой проверке.

### Сделано

- Главная (`Views\DashboardView.xaml`): одна рабочая область — крупная строка состояния (`DashboardHeadlineText` из `SessionStatusPresentation`, логика не дублируется), «Профиль · …»/«Режим · …», единственная основная кнопка (`ConnectButtonText`); при проблеме — один баннер «одна причина + одно действие» (`ProblemBannerModel`: ConnectCore/RefreshConnection), остальные ошибки в журнале. Граф на всю ширину: заголовок «Активные соединения», переключатели «Маршруты / Трафик» и «Граф / Таблица», время последнего ответа; фильтры/пауза/экспорт в ⋮-меню. Переиспользованы `GraphCanvas`/`TrafficChart`, второго опроса нет. Высота графа по остатку окна (`DashboardGraphHeightConverter`, минимум 240).
- Подробности линии: выбор вершины графа или строки таблицы → панель 300 DIP при `NavMode Full` (`GraphDetailsColumnConverter`), иначе оверлей поверх; Esc — `ShellLayout.ResolveEsc` с приоритетом `CloseGraphDetails`, фокус возвращается корню главной (`GraphDetailsClosed`). Неизвестный путь — «Путь неизвестен», исходный тег relay в подробностях (`BuildFlowDetails`). Подпись «Показаны только соединения, которые передаёт ядро».
- Состояния графа (`Graph\GraphDisplayState.cs`): Live/Paused/Unavailable/StartSessionFirst/NoConnections и различимые тексты пустого состояния; последний успешный снимок при ошибке помечается устаревшим (`GraphModel.IsStale`, `GraphProvider.MarkStale`), метка «устарел» — только если снимок действительно был. Табличная альтернатива с тем же выбором строки (`DashboardDisplayMode`, `SelectedFlowRow`).
- Опрос (`Graph\GraphProvider.cs`): один запрос в полёте (Interlocked), интервал не короче 2 с (кламп в конструкторе), без опроса скрытого графа (`SetVisible`/`StopLoop`), при восстановлении видимости устаревшие данные обновляются сразу; `IsVisible`/`Interval`/`IsStale`/`LastSuccessAt` — тестируемые. Условие VM (`UpdateGraphVisibility`): окно видно && (экран «Сеанс» || виджет графа включён); новая установка (пустой `Enabled`) — граф включён, существующие настройки не тронуты.
- Визард: обнаруженная установка (`ScanCoreAsync` «Ядро найдено») или путь вручную; проверка доступности каталога данных (`DataDirProbe`: существует/создан/права + `Describe`; `WizardViewModel.DataDirCheckText`, показ в `WizardWindow.xaml`); отказ UAC — `UacNotice.TunUnavailable` (какая функция недоступна и что работает без неё); отмена (закрытие визарда) — приложение живо, настройки открываются (живьём WM_CLOSE + тест `Onboarding_Cancel_KeepsSettingsAccessible`); поля секрета в визарде нет, токен endpoint в логах/снимках не фигурирует.
- Исправлено по живой проверке: начальные значения «Профиль/Режим» без префикса (стало «Профиль · нет данных»); пустое состояние графа не показывалось без ядра (`RefreshDashboardGraphState` вызывается из `UpdateConnectButtonText`, ApplySnapshot без соединения не запускается); высота графа 330→380 (подпись под графом уходила под статус-строку при баннере); метка «устарел» снималась при отсутствии успешных опросов.

### Команды и коды выхода

```pwsh
dotnet build BypassTray.slnx -c Release   # код 0; 0 ошибок, 0 предупреждений
pwsh -NoProfile -File scripts\test.ps1 -Configuration Release   # код 0; 603 теста: Contract 2 + Integration 10 + Unit 591, 0 проваленных
git restore -- docs/report-sample   # метки времени после прогона откачены
pwsh -NoProfile -File logs\shot-stage3.ps1   # код 0; живая проверка и снимки
```

### Живая проверка (свой экземпляр, остановлен по PID; скрипт `logs\shot-stage3.ps1`)

Визард, шаг 2 «Ядро»: ядро найдено, «ядро уже работает (endpoint отвечает)», «Каталог данных доступен для записи» → `14-stage3-wizard.png` (660×600). Отмена (WM_CLOSE): приложение живо, «Настройки» открываются. Главная без ядра: баннер «Нет связи с ядром. Состояние сеанса неизвестно.» + «Повторить подключение», граф «Данные недоступны: нет связи с ядром.» → `13-stage3-dashboard.png` (1240×944). Подключение основной кнопкой: заголовок «Требуется настройка» (свежая лаборатория без профиля), граф «Сначала запустите сеанс» → `13b-stage3-dashboard-core.png`. DPI 100%, тема тёмная; источник данных: демон лаборатории (`%TEMP%\bypasstray-stage3-lab`), настройки бэкапились и восстанавливались.

Ловушки скрипта (исправлены в `logs\shot-stage3.ps1`): UIA Name этого провайдера не поддерживает шаблоны (только точное имя); SendKeys зависит от foreground — при сбое `SetForegroundWindow` Alt+F4/F2 уходили в окно консоли демона (демон погибал, визард оставался открыт): консоль демона скрыта (`-WindowStyle Hidden`), визард закрывается WM_CLOSE, навигация и подключение — через UIA Invoke (рейл-RadioButton `IsChecked=OneWay`: `SelectionItemPattern.Select` команду не запускает); «Далее» в визарде ждёт включения (стартовый `ScanCoreAsync` ставит `IsBusy`).

### Тесты

`tests\Unit\Stage3Tests.cs` — 37 кейсов: заголовок и баннер (включая переходную операцию), формат профиль/режим, состояния графа (таблица `Resolve`, тексты, устаревание), условия опроса (интервал, скрытость, восстановление, устаревание при потере связи), видимость VM (флаги окна, настройка виджета, новая установка), приоритет Esc, открытие/закрытие подробностей и событие фокуса, `DataDirProbe`, `UacNotice`, отмена визарда.

### Остаток этапа 3

- Запуск сеанса с главной живьём не проверен: у свежей лаборатории нет профиля — главная показывает «Настроить» (представление состояния); путь `ToggleConnectAsync` → `StartSession` без перехода в диагностику проверен кодом.
- `%APPDATA%\BypassTray\client-settings.json` перезаписан временными настройками прерванного прогона этапа 3 (26.12 17:59, `CoreDir=…bypasstray-dbg-lab`); резервной копии тот прогон не оставил — прежние настройки пользователя не восстановлены; скрипты живых проверок текущий файл бэкапят и восстанавливают.

## Этап 3А

### Сделано

- Два независимых выбора: «Вид главной» (локальный UI: пресеты + пользовательские раскладки) и «Профиль маршрутизации» (правила ядра). Смена вида не запускает сеанс и не применяет профиль; применение профиля — только клик по плитке/кнопка экрана «Профили».
- Каталог из 13 типов плиток (`src\Application\Settings\DashboardBuilder.cs`, `DashboardKindCatalog`): 8 прежних (status/graph/readiness/capture/nodes/events/panic/automation) + 5 новых (profile/profiles/action/actions/modules); у каждого — допустимые размеры (compact/half/full) и правило повторов; недопустимый размер — ошибка аргумента.
- Хранилище (`ClientSettings.cs`): `DashboardSection.SchemaVersion=2`, `ActiveLayoutId`, `Layouts[{id,name,items}]`; `items` — `InstanceId/Kind/Span/Visible` + `JsonObject Options` (profileId/label/icon/hideTitle/actionId/actionIds/profileIds). Миграция `Enabled/Order` → «Моя главная» один раз (`DashboardMigrator`, пустой `Enabled` — все 8); новая установка без секции Dashboard — виртуальный «Простой»; бэкап файла перед миграцией; повреждённый файл не перезаписывается (`LastLoadCorrupted`, `.corrupt`).
- 4 пресета (Минимум/Простой/Мои профили/Диагностика) — виртуальные шаблоны; предпросмотр состава до замены; пользовательские виды: сохранить под своим именем/копия/переименование/удаление (последнее удаление → «Простой»); «Сброс» затрагивает только выбранную раскладку.
- Редактор «Настроить главную» (`DashboardBuilderWindow.xaml`, `DashboardBuilderViewModel`): галерея с поиском и примерами, добавление «+», перенос стрелками, размеры compact/half/full, своя подпись/значок/скрытие заголовка, удаление, отмена последнего изменения, «Готово» — атомарная запись, «Отмена» — откат черновика, закрытие с несохранёнными правками — запрос. Черновик — копия раскладки; настройки не меняются до «Готово».
- Плитки-строки: `DashboardRowGrouping` (сетка 4 колонок, ColumnStart/ColumnSpan выставляет VM); узкое окно — одна колонка, сохранённые размеры не перезаписываются; общие источники данных VM (граф/сводки), таймеров на кнопки нет; скрытый граф не опрашивается (`ActiveLayoutHasVisibleGraph`).
- Плитка профиля (`DashboardProfiles.cs`): состояние Loading (список не загружен) / Ok / Active («Активен») / Unavailable («Профиль недоступен»); клик — `SwitchActivePatch` с проверкой доступности и подтверждением повторным чтением; двойная запись исключена (`Interlocked`); контекстное меню — редактировать/открепить; переименование обновляет подпись; удалённый профиль — «Профиль недоступен» (список загружен и профиля нет ≠ список не загружен).
- Плитка действия: каталог из существующих команд (`DashboardActions.cs`) с `CanExecute`; опасные — подтверждение и красная подпись; панель действий — список кнопок.
- Закрепление: экран «Профили» — «Закрепить на главной» с выбором вида; удаление профиля показывает виды, ссылающиеся на него (`FindLayoutsReferencing`).
- Исправлено по живой проверке: (1) двухколоночная сетка главной с MultiBinding-шириной колонки подробностей не применялась — колонки делили ширину пополам (граф «на всю строку» рисовался на половину): сетка сведена к одной колонке, панель подробностей — оверлей справа 300 DIP (`DashboardView.xaml`); (2) `ComboBox` видов показывал сырой record — `ToString` у `LayoutOption`/`DashboardPreset` → имя вида.

### Команды и коды выхода

```pwsh
dotnet build BypassTray.slnx -c Release   # код 0; 0 ошибок, 0 предупреждений
pwsh -NoProfile -File scripts\test.ps1   # код 0; 635 тестов: Contract 2 + Integration 10 + Unit 623, 0 проваленных
pwsh -NoProfile -File logs\shot-stage3a.ps1   # код 0; живая проверка и снимки
git restore -- docs/report-sample   # метки времени после прогона откачены
```

### Живая проверка (свой экземпляр, остановлен по PID; скрипт `logs\shot-stage3a.ps1`)

Временные настройки (новая установка без секции Dashboard): первый запуск — вид «Простой» (шапка, граф на всю строку, ссылка «Настроить главную») → `15-stage3a-dashboard-simple.png` (1240×944). Редактор: галерея + элементы черновика → `16-stage3a-editor.png` (880×640). Пресеты с предпросмотром; «Отмена» — файл настроек не изменился, прежний вид на месте → `17-stage3a-presets.png`. Закрепление профиля «Игры» (демон лаборатории): тост «Профиль «Игры» закреплён в виде «Простой».», плитка подтверждена UIA точным именем «Игры» → `18-stage3a-pin-profile.png`. Настройки бэкапились и восстанавливались.

### Тесты

`tests\Unit\Stage3aTests.cs` — 32 кейса: миграция (включая идемпотентность и пустой Enabled), пресеты и их состав, операции над раскладками (добавление/перенос/размер/копия/переименование/удаление/сброс, ссылки на профиль), размеры и группировка строк, каталог действий (CanExecute, опасные), состояние плитки профиля (загрузка/доступность/активность/применение с двойной записью), VM-интеграция (первый запуск, закрепление, отмена редактора не меняет настройки).

### Остаток этапа 3А

- Снимок 18: закреплённая плитка под фолдом — высота плитки графа привязана к высоте окна (`DashboardGraphHeightConverter`), при 944 px вторая строка почти не видна; скролл колесом из скрипта до ScrollViewer не доходит (WPF хит-тестит колесо по позиции курсора, диапазон прокрутки ~70 px). Плитка подтверждена UIA (точное имя «Игры» в дереве Text) и юнит-тестами; визуально — в свёрнутом/узком режиме или на высоком окне.
- Этапы 4–6 не начаты.