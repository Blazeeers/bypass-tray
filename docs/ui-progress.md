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
| 4. Маршруты и профили | выполнено |
| 4А. Простые/расширенные правила | выполнено |
| 5. Серверы, модули, диагностика | выполнено |
| 6. Финальная проверка Windows | выполнено |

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

## Этап 4

### Сделано

- **Список профилей.** Метка «Активен» берётся из ответа ядра (`routing_active` в `settings.get`), локального «желания» нет: после ошибки применения метка не появляется, список перечитывается. Копирование, удаление и переименование переехали в контекстное меню строки (дублирующие поля — в экспандере «Действия с выбранным профилем»), у основной кнопки их нет.
- **Создание из названия.** `RoutingProfileIds.Generate` (транслит + суффикс уникальности) составляет идентификатор, проверка — `RoutingRuleValidator.IsValidProfileId`; поле показывает предпросмотр идентификатора. Отдельного поля «id» в форме создания нет.
- **«Сохранить» и «Применить» разделены.** `WriteProfilesCommand` — запись профиля/правил; новый `ApplyProfileCommand` — патч только `routing_active`, и только для сохранённого профиля без несохранённых изменений (`HasUnsavedChanges`). Ошибка любого из двух действий не стирает черновик и показывается отдельной строкой `ActionErrorText` рядом с кнопками.
- **Уход с формы.** `Navigate` с экрана «Профили» при несохранённых изменениях спрашивает сохранить / отбросить / остаться (`ConfirmLeaveProfileDraft`, в тестах подменяется через `ConfirmDraftLeaveOverride`); есть кнопка «Отбросить изменения».
- **Пошаговая форма правила** (`RoutingRuleFormModel`, `RoutingPathChoices`): 1. Для чего? (сервис из каталога ядра + встроенные группы, домены) → 2. Как подключаться? (пути из `RoutingRuleValidator.Paths` с коротким объяснением) → 3. Параметры, применимые к пути (процесс/порт скрыты для tgws, узел — только для vpn). Подписи над полями, пример ввода, ошибка под полем. Валидация — только `RoutingRuleValidator.ValidateRule`; форма добавляет привязку ошибки к полю (`FieldErrors`), второй логики проверки нет.
- **Неизвестные поля JSON.** `RoutingRule.Raw`/`RoutingProfileEntry.Raw` + `Lossless`: `ToJson` и патч начинают с исходного объекта и перезаписывают только ключи схемы, поэтому `note`/`extra` переживают правку и копирование. Если ключ схемы имеет неожиданный тип (например `path` числом), профиль помечается `Lossless=false`: форма открывается только на чтение с объяснением, `ProfilesPatch` блокирует запись с той же причиной.
- **Резюме перед сохранением** (`RoutingRuleSummary`): «Для домены game.example использовать VPN.» — только из выбранных полей, без приоритетов и без своего списка имён сервисов; неизвестный сервис помечается «(нет в каталоге сервисов)». Отдельно: подпись «Изменение действует на новые подключения…» (переключение открытых потоков не обещается), отдельная строка автоматики профиля и экспандер с разницей «Автоматически» в правиле и автоматического выбора профиля.
- **Исправлено по ходу:** (1) `RefreshProfilesAsync` после записи не выполнялась — гейт `IsBusy` снимался только в `finally`, перечитывание перенесено после него (сохранение, повтор, применение); (2) подпись списка не зависела от имени и числа правил — переименование не обновляло строку; (3) повторный выбор того же профиля при перечитывании стирал черновик (`SelectedProfile` перезагружает черновик только при смене id); (4) ComboBox пути показывал сырой record — `RoutingPathChoice.ToString()` возвращает подпись; (5) удалён `src\App\RoutingPathOption.cs` (дубль подписей путей).

### Команды и коды выхода

```pwsh
dotnet build BypassTray.slnx -c Release            # код 0; 0 ошибок, 0 предупреждений
pwsh -NoProfile -File scripts\test.ps1 -Configuration Release   # код 0; 655 тестов: Contract 2 + Integration 10 + Unit 643, 0 проваленных
pwsh -NoProfile -File scripts\publish.ps1          # код 0; artifacts\win-x64\BypassTray.exe
pwsh -NoProfile -File logs\shot-stage4.ps1         # код 0; живая проверка и снимки 19/20/21
git restore -- docs/report-sample                  # метки времени после прогона откачены
```

### Живая проверка (свой экземпляр, остановлен по PID; скрипт `logs\shot-stage4.ps1`)

Демон лаборатории (`bypass-manager.exe serve -data-dir %TEMP%\bypasstray-stage4-lab`), подключение основной кнопкой, экран «Маршруты» → «Профили». Создание «Игры» из названия → «Сохранить» → профиль в списке; выбор → «Применить» → ядро отвечает `routing_active: igry`, `config_rev: 2`, в строке зелёная метка «Активен» → `19-stage4-profiles.png` (1240×1400; экран длиннее 944 px, окно увеличено для снимка). Форма правила: домены `game.example`, путь «Через VPN», параметры → `20-stage4-rule-form.png`. «Добавить правило» → резюме «Для домены game.example использовать VPN.», подпись про новые подключения, отдельная строка автоматики, предпросмотр «Профиль igry: правило добавлено: domains=[game.example] path=vpn.» → `21-stage4-summary.png`. Настройки бэкапились и восстанавливались, демон и приложение остановлены по PID.

Ловушки скрипта: кнопка «Маршруты» и действия профиля недоступны, пока `IsBusy` (повтор UIA до включения); список профилей ищется по всем `List` (на экране несколько); `ScrollPattern.SetScrollPercent` до ScrollViewer не доходит — вместо прокрутки окно увеличивается.

### Тесты

`tests\Unit\Stage4Tests.cs` — 20 кейсов: генерация идентификатора и его валидность, состав путей из валидатора, «Активен» из ответа ядра, создание из названия, копирование с сохранением правил и неизвестных полей, удаление активного с заменой, переименование без смены id, блокировка применения до сохранения и патч только `routing_active`, ошибка записи/применения (черновик цел, ложной метки нет), валидация пустого правила и диапазона порта через `RoutingRuleValidator`, применимость полей к пути, сохранение неизвестных полей при правке, режим «только чтение» (модель и VM), резюме без выдуманных данных, автоматика отдельно, перечитывание не стирает черновик, запрос ухода с экрана.

### Остаток этапа 4

- Команды контекстного меню гейтятся `SelectedProfile`: правый клик по невыбранной строке профиля не срабатывает (нужно сначала выбрать строку).
- Число правил в строке списка — из данных ядра: правило, добавленное в черновик, появляется там после «Сохранить» (список показывает сохранённое).
- Этап 4А (быстрый путь «Для чего? / Как подключаться?», блок «Дополнительно», каталог сервисов с поиском, фильтр и дублирование правил) не начат; форма правила и `RoutingRuleFormModel` рассчитаны на добавление его поверх.
- Флакается `Stage15cTests.GraphCanvas_RenderLoop_StopsAfterAnimationsComplete` (STA, тайминг анимаций): в одном из двух прогонов набора упал, повтор и отдельный прогон — зелёные. К этапу 4 отношения не имеет, не чинился.

## Этап 4А

### Сделано

- **Быстрый путь.** Создание из названия (идентификатор — `RoutingProfileIds.Generate`, проверка `IsValidProfileId`); чекбокс «Копировать правила из выбранного профиля» (`CreateProfileAsCopy`) — копия через `DuplicateProfilePatch` с тем же сгенерированным id, иначе пустой профиль. Флаг копии сбрасывается после создания.
- **Простой вид и «Дополнительно» — один черновик.** «1. Для чего?» — поиск по каталогу сервисов (`ServiceSearchText`/`FilteredTargetOptions`, `RoutingServiceSearch`) + «2. Как подключаться?» (`RoutingPathChoices`: auto/direct/vpn/zapret/tgws/block с объяснением). Блок «Дополнительно» (`AdvancedExpanded`) раскрывает домены, процесс, игровой порт и узел по правилам совместимости (`RoutingRuleFormModel.ApplicableFieldsFor` — общая статика, расхождение с формой невозможно); заголовок свёрнутого блока — количество и краткое резюме (`RoutingAdvancedSummary`), обновляется при вводе (поля редактора стали notify-свойствами). Переключение вида правило не меняет (тест).
- **Каталог сервисов.** Цели — из `data.Catalog` + встроенные группы; `BuiltinServices` в `RoutingRuleValidator` — резервный список, не ограничение (тест: сервис каталога `arena` проходит валидатор без правки кода). При отсутствии каталога правило сохраняется как есть, не заменяется известным значением (тест `ToJson`).
- **Длинные списки.** Поиск по правилам (`RuleSearchText`), фильтр по пути (`RulePathFilter`/`RulePathFilterOptions`), дублирование правила (`DuplicateRuleCommand`, копия за выбранной строкой; конфликт дубликата показывает валидатор). Конфликты возле обеих строк группы (`RoutingRuleConflicts.ForRules`): ⛔ — запрет, ⚠ — предупреждение, цвет по `RoutingIssueSeverity`.
- **Перед записью.** Diff «было → станет» (`PreviewText`); отдельное предупреждение о влиянии сохранения активного профиля (`RoutingSaveImpact.ActiveProfileWarning`, `ActiveProfileImpactText`); параллельное изменение ядра при черновике — предложение перечитать и сравнить, черновик не стирается (`RoutingParallelChange.Notice`, `ParallelChangeText`); после успешной записи — подсказка о независимых «Применить»/«Закрепить на главной» (`PostSaveHintText`, гаснет при новой правке).
- **ProfilesPatch и lossless.** Блокировка записи без потерь с объяснением (`ActionErrorText` «Запись заблокирована…») выполнена до проверки ошибок правил и до патча; соседние профили в патче целы (тест: имя, правила и неизвестные поля). `RebuildPreview` при блокировке показывает причину, а не падает.
- **Исправлено по ходу:** заголовок «Дополнительно» не реагировал на ввод в поля (поля были auto-свойствами без уведомления) — добавлены notify-свойства с пересчётом заголовка.

### Команды и коды выхода

```pwsh
dotnet build BypassTray.slnx -c Release            # код 0; 0 ошибок, 0 предупреждений
pwsh -NoProfile -File scripts\test.ps1 -Configuration Release   # код 0; 671 тестов: Contract 2 + Integration 10 + Unit 659, 0 проваленных
git restore -- docs/report-sample                  # метки времени после прогона откачены
pwsh -NoProfile -File scripts\publish.ps1          # код 0; artifacts\win-x64\BypassTray.exe
pwsh -NoProfile -File logs\shot-stage4a.ps1        # код 0; живая проверка и снимки 22/23/24
```

### Живая проверка (свой экземпляр, остановлен по PID; скрипт `logs\shot-stage4a.ps1`)

Демон лаборатории (`bypass-manager.exe serve -data-dir %TEMP%\bypasstray-stage4a-lab`), подключение основной кнопкой, «Маршруты» → «Профили». Создание «Игры» из названия → «Сохранить». Простой вид: «1. Для чего?» (поиск по каталогу) + «2. Как подключаться?» («Через VPN» + объяснение) → `22-stage4a-simple-rule.png` (1240×1400). «Дополнительно» раскрыто, домены `game.example`, заголовок «Дополнительно (1: домены: game.example)» → `23-stage4a-advanced.png`. «Добавить правило» → diff «Профиль igry: правило добавлено: domains=[game.example] path=vpn.» и резюме «Для домены game.example использовать VPN.» → `24-stage4a-summary.png`; после «Сохранить» — подсказка «Сохранено. Независимые действия: «Применить»…». Настройки бэкапились и восстанавливались, демон и приложение остановлены по PID. Сценарии приёмки 1–4 (конструктор главной) — вне объёма 4А; сценарий 5 проверен юнит-тестами (сравнение нормализованных данных, конфликт, переименование — `Stage4Tests.Vm_RenameProfile_KeepsId`).

### Тесты

`tests\Unit\Stage4aTests.cs` — 16 кейсов: быстрый путь (валидный уникальный ID кириллица/латиница; пустой профиль vs копия), простой вид и «Дополнительно» — один черновик без потери полей, совместимость полей с путём, сервис каталога без правки клиента, отсутствие каталога сохраняет правило, конфликты возле обеих строк (error/дубликат/warning), поиск/фильтр/дублирование, diff перед записью (ноль патчей до «Сохранить»), предупреждение активного профиля, параллельное изменение (перечитать/сравнить, черновик цел), ProfilesPatch без потери соседних профилей, lossless-блокировка с объяснением (ноль патчей).

### Остаток этапа 4А

- Сценарии приёмки 2–4 (закрепление двух профилей, редактор главной, переключение видов) относятся к этапу 3А и в этом прогоне не повторялись.
- `Stage15cTests` в полном прогоне этапа 4А не упал (флакаемость этапа 4 сохранена как известная).

## Этап 5

### Сделано

- **Узлы VPN.** Публичный контракт не даёт метода записи узла (`connection.nodes` — только чтение; каталог готовится локальным файлом `nodes.json` в data-dir и обновляется `catalog.update`). Вместо неработающей кнопки «Добавить» — инструкция (`VpnNodesGuide`): какой файл/каталог, формат, `catalog.update`, «Перечитать». Пустой каталог — «Серверов нет» + инструкция, не «ошибка». Добавлена кнопка «Перечитать» (`RefreshNodesCommand` → монитор `connection.nodes`). Сводка теста скорости получила время результата (`finished_at_ms` ядра).
- **Компоненты — три раздельных факта.** `ComponentFacts` (файлы / процесс / доступность), каждый — да/нет/нет данных; отсутствие данных ≠ «нет». Файлы — из поиска (`_componentsSearchPerformed`); процесс — только у сервисных модулей из `modules.runtime.status` (observed), файловым компонентам контракт не даёт → «нет данных»; доступность — проверка не выполнялась → «нет данных» с пояснением. Карточки строятся сразу (перестроение в конструкторе VM), одно основное действие по возможностям ядра/загрузки (`ComponentPrimaryAction`: Использовать/Загрузить/Указать файл), остальные действия — в контекстном меню карточки.
- **Проверки.** Главный план — `CheckResultRows` (цель · время · результат · причина · доступное действие); четыре состояния (`CheckState`: Не проверено/Не поддерживается/Ошибка/Успешно) различаются текстом и цветом (высокий контраст). Технические поля, RPC, матрица, правила — в раскрываемом экспандере «Подробности», не на первом плане.
- **События.** Журнал с меткой времени получения (`_eventJournal` — кортежи) + фильтр по времени (5 мин/15 мин/час/все) и важности (все/ошибки/важные/информационные); важность — из темы (`EventSeverityClassifier`). Счётчик «Показано N из M».
- **Настройки — опасные операции отдельно.** Сеть (Применить/Откатить маршрутов), Перенос (Применить перенос/Откатить импорт), Обновления (Установка/Откат комплекта) вынесены из обычной последовательности в отдельный блок с предупреждением. Подтверждения отката (Перенос, Обновления) названы объект и последствия.
- **Маскирование.** Буфер обмена (`CopyError` → `ErrorMasker`) и отчётные файлы (`RunReportWriter`/`SnapshotExporter` → `SecretMasker.Document`) — проверено тестами: токены/пути/домены/IP не попадают в экспорт.

### Команды и коды выхода

```pwsh
dotnet build BypassTray.slnx -c Release            # код 0; 0 ошибок, 0 предупреждений
pwsh -NoProfile -File scripts\test.ps1 -Configuration Release   # код 0; 691 тест: Contract 2 + Integration 10 + Unit 679, 0 проваленных
pwsh -NoProfile -File scripts\publish.ps1          # код 0; artifacts\win-x64\BypassTray.exe
pwsh -NoProfile -File logs\shot-stage5.ps1         # код 0; живая проверка и снимки 25/26/27/28
git restore -- docs/report-sample                  # метки времени после прогона откачены
```

### Живая проверка (свой экземпляр, остановлен по PID; скрипт `logs\shot-stage5.ps1`)

Демон лаборатории (`bypass-manager.exe serve -data-dir %TEMP%\bypasstray-stage5-lab`), подключение основной кнопкой. «Серверы VPN»: пустой каталог → «Серверов нет» + инструкция (nodes.json/data-dir/catalog.update/«Перечитать») → `25-stage5-vpn-nodes.png` (1240×1000). «Установка»: три факта (файлы/процесс/доступность — «нет данных» до поиска) + одно основное действие → `26-stage5-components.png`. «Проверки»: «Результаты проверок» (цель/время/результат/причина/действие), состояния «Не проверено»/«Не поддерживается», технические подробности в экспандере → `27-stage5-checks.png`. «События»: фильтр времени/важности, «Показано 3 из 3», важность из темы → `28-stage5-events.png`. Настройки бэкапились и восстанавливались, демон и приложение остановлены по PID. Навигация по рейлу — кликом по радио-кнопке (SelectionItemPattern.Select() не запускает Command; клавиши Alt+цифра через SendKeys до окна не доходили).

### Тесты

`tests\Unit\Stage5Tests.cs` — 20 кейсов: три факта компонента (файлы да/нет/нет данных; процесс сервисного модуля из runtime, файлового — нет данных; доступность не выполнялась — нет данных), VM-карточки (zapret2 running + доступность нет данных), четыре состояния проверок (разные тексты; классификаторы health/матрицы), фильтр событий (важность из темы; время/важность), инструкция узлов (нет метода записи; nodes.json/data-dir/catalog.update/«Перечитать»; «Серверов нет»), маскирование (ErrorMasker в буфер; SecretMasker.Document — стабильные псевдонимы; RunReport без сырых секретов).

### Сценарии приёмки (этап 5, строка 142 ТЗ)

- «Нет серверов» — воспроизведён живьём (`25`): пустой каталог → объяснение + инструкция.
- «Метод недоступен» — воспроизведён живьём (`25`: нет метода записи узла → инструкция; `27`: «Не поддерживается» в проверках).
- «Модуль запущен, проверка не проводилась» — живьём не воспроизведён (свежая лаборатория: модулей нет); покрыт юнит-тестом `Vm_ComponentCards_ThreeFacts_ServiceModuleProcessFromRuntime` (zapret2 observed=running + доступность «нет данных»).
- «Проверка завершилась ошибкой» — живьём не воспроизведён (в лаборатории нет провалившихся проверок); покрыт юнит-тестами (`CheckState.Error`, классификаторы).

### Остаток этапа 5

- Сводка статуса компонента (`StateText` «не найден») расходится с фактом «файлы: нет данных» до поиска — факт корректен, статус-подпись легаси; не выравнивалась (минимальный диф).
- Скриншоты «Ошибка» проверки и «модуль запущен» живьём не сняты (см. выше); покрыты тестами.
- Этап 6 (финальная проверка Windows) не начат.

## Этап 6

### Сделано

- **Флакакий `Stage15cTests` починен.** `GraphCanvas` получил internal-конструктор с инжектируемыми часами (`Func<DateTime>?`); тест `GraphCanvas_RenderLoop_StopsAfterAnimationsComplete` двигает время на `AppearMs+50` вместо `Thread.Sleep(400)` — гонка «sleep против анимации» устранена, 5/5 прогонов зелёные.
- **StateText согласован с фактом.** `ComponentCardView.FromRow` выводит статус-подпись и kind из `facts.Files.State`: «нет данных»/Info до поиска (+ пояснение в DetailText), «найден»/Warn или «установлен»/Ok, «не найден»/Error — подпись и факт больше не расходятся (остаток этапа 5 закрыт).
- **Имя профиля — байты, не символы.** Валидация создания и переименования: `Encoding.UTF8.GetByteCount(name) > 128` — как ядро (Go `len()` по UTF-8); кириллица больше не проходит «по символам» и не падает на ядре.
- **AutomationProperties на рейле.** `RadioButton` шаблона навигации получил `AutomationProperties.Name="{Binding Title}"` — 18/18 кнопок рейла имеют UIA-имя (было 0); проверено UIA-деревом.
- **Снимок 17 переснят** (был копией 16): в конструкторе главной выбран пресет «Диагностика» до захвата — предпросмотр реальный.
- **Визуальная матрица.** 1366×768 @100%/125%, 1920×1080 @150%/200%, узкое 800×600: раскладка без горизонтальной прокрутки, кнопки в границах (проверка по UIA-границам); светлая тема — снимок. Снимки матрицы: `docs\ui-baseline\60…62`.
- **Документация.** README: раздел «Интерфейс» (5 разделов, 18 экранов, конструктор, адаптивность, трей), клавиатура, таблица снимков; `docs\screenshots` — новый набор 01–09, 11; `docs\ui-progress.md` — этот раздел и итоговая приёмка.

### Команды и коды выхода

```pwsh
dotnet build BypassTray.slnx -c Release            # код 0; 0 ошибок, 0 предупреждений
pwsh -NoProfile -File scripts\test.ps1 -Configuration Release   # код 0; 698 тестов: Contract 2 + Integration 10 + Unit 686, 0 проваленных
pwsh -NoProfile -File scripts\smoke.ps1            # код 0; свой процесс жив, окно создано, чужой data-dir и настройки без изменений
git diff --check                                    # код 0
pwsh -NoProfile -File logs\shot-stage6.ps1          # код 0; живая проверка и снимки
pwsh -NoProfile -File logs\ui-06-resources.ps1      # код 0; замеры ресурсов и циклы
git restore -- docs/report-sample                    # побочный продукт прогонов откачен (метки времени; T16 polls — тайминг-зависим)
```

### Живая проверка (свой экземпляр, остановлен по PID; скрипт `logs\shot-stage6.ps1`)

Визуальная матрица (5 размеров + узкие формы), длинное имя профиля (тост и перенос строк в списке), ошибка на несколько строк, клавиатура, перенос окна на второй монитор, потеря связи с ядром, светлая тема. Снимки: `docs\screenshots\01…09, 11`; матрица: `docs\ui-baseline\60…62`. Настройки бэкапились и восстанавливались; демон и приложение остановлены по PID.

### Ресурсы и циклы (`logs\ui-06-resources.ps1`)

- Текущая сборка: покой — cpu=0,0117 (доля ядра), ws=146,1 MiB; подключено — cpu=0,0031, ws=144,8 MiB; 10 циклов «скрыть в трей» — скрыто 10/10; cpu в скрытом окне (5 с) = 0,0031; ws после циклов = 109 MiB; журнал Application за прогон — событий по BypassTray/.NET Runtime нет.
- Исходная сборка (`35d3abc`, worktree `bt-orig-35d3abc`): покой — cpu≈0,008, ws≈151 MiB; подключено — cpu≈0, ws≈149 MiB.
- Вывод: текущая сборка ≈ на 5 MiB легче; cpu в скрытом окне ≈0 (опроса и анимации нет); подписки GraphProvider стабильны за 10 циклов (юнит-тесты: один запрос в полёте, интервал ≥2 с, скрытый граф не опрашивается).

### Тесты

`tests\Unit\Stage6Tests.cs` — 7 кейсов: карточка компонента до/после поиска (StateText и факт согласованы); подписки GraphProvider стабильны за 10 циклов «граф → настройки → трей»; VM-видимость за 10 циклов (нет параллельного опроса); имя профиля в UTF-8 байтах (создание и переименование); имена радио-кнопок рейла (AutomationProperties).

### Остаток этапа 6

- Показ после сворачивания в трей: скрытие подтверждено (10/10, WM_CLOSE → Hide); показ скриптом на машине пользователя не подтверждён — три механизма (событие активации, второй экземпляр, двойной клик по значку трея) окно не показали (foreground-замок/переполнение области уведомлений). Путь в коде стандартный (`App.xaml.cs` `ShowWindow` → `_window.Show()`), дефекта не найдено; требуется ручная проверка живым кликом.
- Меню трея в снимках нет: область уведомлений недоступна из служебной оболочки (состав — код `TrayIcon.cs`, модель — юнит-тесты).
- T16 `polls` в `docs\report-sample` тайминг-зависим (1 или 2: интервал опроса ≥2 с при сценарии 4,6 с) — откачен вместе с метками времени.

## Итоговая приёмка

- Цепочка этапа 6: build → test (698) → smoke → `git diff --check` — все коды 0.
- Этапы 0–6 выполнены: 18 экранов, 5 разделов рейла, конструктор главной, адаптивность (Full/Overlay/Collapsed, узкие формы), трей с явными намерениями, маскирование секретов.
- Визуальная матрица: 5 размеров + 2 темы; раскладка без горизонтальной прокрутки, UIA-имена рейла 18/18.
- Ресурсы не хуже исходной сборки: ≈−5 MiB ws, cpu в скрытом окне ≈0, событий в журнале Application нет.
- Открытые пункты: показ после сворачивания в трей (ручная проверка живым кликом), снимок меню трея (недоступен из оболочки), TUN без прав и неустановленные модули на машине разработчика (PROGRESS.md, «Сомнения»).
- Commit и push не выполнялись (по заданию); ветка `go-migration`, HEAD `3104cb5` + рабочий диф этапа 6.