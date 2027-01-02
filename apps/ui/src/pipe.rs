//! Клиент канала UI↔трей: `hello` → поток снимков, намерения кнопок,
//! реконнект с backoff 500 мс → 5 с. Общее состояние с потоком Slint —
//! [`Shared`] под мьютексом (Slint-поток опрашивает его таймером).

use std::collections::{HashMap, VecDeque};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use ipc_bridge::bridge::PipeClient;
use ipc_bridge::protocol::{Intent, Outcome, QueryOutcome, RespondAction, ServerMessage};
use ipc_bridge::session::current_session_id;
use serde_json::Value;
use tokio::time::Instant;

use crate::data::UiData;
use crate::fixtures;
use crate::log::UiLog;
use crate::model;
use crate::nav::{Nav, Settings};

/// Тайм-аут запроса чтения в полёте (ТЗ R7): нет ответа за 5 с — ошибка в [`UiData`].
pub const QUERY_TIMEOUT: Duration = Duration::from_secs(5);

/// Backoff реконнекта: 500, 1000, 2000, 4000, 5000 мс (далее — потолок 5 с).
pub fn backoff(attempt: u32) -> Duration {
    match attempt {
        0..=3 => Duration::from_millis(500u64 << attempt),
        _ => Duration::from_millis(5000),
    }
}

/// Id запроса чтения (ТЗ R7): счётчик процесса + время (мс от эпохи).
/// Счётчик различает запросы в пределах одной миллисекунды, время —
/// переподключения.
pub fn query_id(counter: &AtomicU64) -> String {
    let millis = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_millis();
    format!("q-{}-{millis}", counter.fetch_add(1, Ordering::SeqCst))
}

/// Сеанс из аргумента `--pipe`: хвостовые цифры имени канала; без аргумента —
/// текущая сессия.
pub fn session_id(pipe: Option<&str>) -> u32 {
    match pipe {
        None => current_session_id(),
        Some(name) => name
            .rsplit('-')
            .next()
            .and_then(|tail| tail.parse().ok())
            .unwrap_or(0),
    }
}

/// Намерение из очереди UI (id операции генерируется при отправке).
// Refresh — кнопка других экранов, следующий этап.
#[allow(dead_code)]
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum QueuedIntent {
    StartSession,
    StopSession,
    RestartSession,
    Refresh,
    /// `profiles.apply` диалога 30 (ТЗ R39): шаблон и ревизия снимка
    /// на момент клика.
    ApplyProfile {
        profile_id: String,
        expected_config_rev: u64,
    },
    /// `settings.patch` экрана 04 (ТЗ R12): тело — только изменённые ключи.
    SettingsPatch {
        patch: Value,
    },
    /// `settings.patch` экрана 15 (ТЗ R22): тело — только изменённые ключи.
    SettingsPatch15 {
        patch: Value,
    },
    /// `settings.patch` шторки 29 (ТЗ R38): правило сервиса в
    /// `routing_profiles`; ревизия снимка — для сверки шлюзом.
    WhyRule {
        patch: Value,
    },
    /// `settings.patch` диалога 47 (ТЗ R47): правило сайта в
    /// `routing_profiles`; operation_id и ревизия навешиваются шлюзом.
    AddSiteRule {
        patch: Value,
    },
    /// `profiles.apply` копии профиля диалога 43 (ТЗ R43): новая копия
    /// встроенного шаблона; operation_id и ревизия навешиваются шлюзом.
    ProfileCopy {
        copy_id: String,
        source_id: String,
        expected_config_rev: u64,
    },
    /// Перечитывание read-метода после сохранения (ТЗ R12/A6).
    Query(String),
    /// `updater.check` экрана 17 (ТЗ R24): ручная проверка обновлений.
    UpdaterCheck,
    /// `routing.respond` экрана 36 (ТЗ R32): действие, токен решения и
    /// ревизия на момент открытия окна.
    RespondAction {
        action: model::VpnAction,
        token: String,
        expected_config_rev: u64,
    },
    /// `routes.apply` экрана 41 (ТЗ R41): operation_id и ревизия навешиваются
    /// шлюзом; выбор отдельного пути в контракте не описан (docs/core-gaps).
    RoutesApply,
    /// `transfer.analyze` диалога 45 (ТЗ R45): чтение файла переноса;
    /// путь — соглашение UI (файлового диалога нет), ответ — в кэш чтений.
    TransferAnalyze {
        path: String,
    },
    /// `transfer.restore` диалога 45 (ТЗ R45): восстановление из копии;
    /// operation_id навешивается шлюзом, ревизия — на уровне намерения.
    TransferRestore {
        import_id: String,
        expected_config_rev: u64,
    },
    /// `connection.import.preview` импорта ссылок (ТЗ P0-g): чтение —
    /// приватный текст ссылок уходит в параметр `input`; предпросмотр
    /// ядро не меняет.
    ImportPreview {
        input: String,
    },
    /// `connection.import.commit` импорта ссылок (ТЗ P0-g): добавление
    /// новых ссылок; `digest` — sha256 текста предпросмотра; operation_id
    /// и ревизия навешиваются шлюзом.
    ImportCommit {
        input: String,
        digest: String,
    },
    /// `subscriptions.refresh` экрана 06 (ТЗ §3.3): ручное обновление
    /// подписки; `id` — запись подписки.
    SubscriptionRefresh {
        id: String,
    },
    /// `subscriptions.patch` (ТЗ §3.3): имя (цепочка после commit),
    /// интервал или включённость (экран 06) — в params только переданные
    /// поля; operation_id в контракте нет.
    SubscriptionPatch {
        id: String,
        name: Option<String>,
        interval_hours: Option<u32>,
        enabled: Option<bool>,
    },
    /// `subscriptions.remove` экрана 06 (ТЗ §3.3): удаление записи
    /// подписки (узлы ядро не удаляет).
    SubscriptionRemove {
        id: String,
    },
    /// `connection.select` экрана 06 (§3.4): выбор узла; `mode` —
    /// "manual" или "auto"; ревизии берутся из кэша connection.nodes.
    NodeSelect {
        node_id: String,
        mode: String,
    },
    /// `connection.node_test` экрана 06 (§3.4): старт проверки — одного
    /// узла (`node_id`) или всех каталога (`None`); operation_id новый.
    NodeTestStart {
        node_id: Option<String>,
    },
    /// `connection.node_test` (§3.4): статус той же операции.
    NodeTestStatus {
        operation_id: String,
    },
    /// `connection.node_test` (§3.4): отмена той же операции.
    NodeTestCancel {
        operation_id: String,
    },
    /// `connection.restart` экрана 06 (§3.4): применить ожидающий узел;
    /// ревизия — из кэша connection.nodes.
    NodeRestart,
}

/// Общее состояние потока pipe и потока Slint.
#[derive(Debug, Default)]
pub struct Shared {
    /// Последний снимок (или `None` до первого `welcome`).
    pub snapshot: Option<Value>,
    /// Канал открыт (иначе баннер «Нет связи с треем» и затенение).
    pub pipe_connected: bool,
    /// Связь с ядром жива в последнем снимке (переход к `connected` сбрасывает
    /// строку ошибки — P6-fix D9b).
    pub link_connected: bool,
    /// Текст тоста (итог последней команды).
    pub toast: String,
    /// id намерения → вид намерения (для текста тоста).
    pub pending: HashMap<String, String>,
    /// Очередь намерений от кнопок UI.
    pub queue: VecDeque<QueuedIntent>,
    /// Кэш данных чтений (ТЗ R7): последний ответ по методу.
    pub data: UiData,
    /// Навигация оболочки (ТЗ R8): разделы, вкладки, режим разработчика.
    pub nav: Nav,
    /// Локальные настройки экрана 14 в памяти процесса (ТЗ R8).
    pub settings: Settings,
    /// «Подключить» на экране 40: блокировка до изменения состояния сеанса.
    pub connect_pending: bool,
    /// Локальный выбор экрана 01: пилюля режима и чип профиля
    /// (None — значение из снимка).
    pub screen01_mode: Option<usize>,
    pub screen01_profile: Option<usize>,
    /// Экран 01 в ручном режиме (ТЗ R41): локальное состояние тумблеров
    /// путей (None — локальных изменений нет; сбрасывается на следующем
    /// снимке) и баннер после StaleRevision `routes.apply`.
    pub screen01_routes: Option<[bool; 3]>,
    pub routes_banner: String,
    /// Имена сервисов последнего снимка экрана 01/42 (ТЗ R42): «Почему?»
    /// берёт имя сервиса по индексу карточки из текущего порядка.
    pub screen01_service_names: Vec<String>,
    /// Время получения снимка (тик uptime экрана 02, ТЗ R10).
    pub snapshot_at: Option<SystemTime>,
    /// Экран 02: ожидающая операция («Остановка…»/«Перезапуск…») и состояние
    /// сеанса на момент клика — блокировка кнопок до изменения сеанса.
    pub screen02_pending: Option<String>,
    pub screen02_pending_session: Option<String>,
    /// Экран 02: кэш uptime секунд и время последнего тика (раз в 30 с).
    pub s02_uptime: Option<u64>,
    pub uptime_shown_at: Option<SystemTime>,
    /// Сеанс работает в последнем снимке и момент наблюдения перехода в
    /// running: uptime экрана 02 считается от него, а не от фикстуры
    /// (P6-fix: «01 ч 28 мин» при сессии ~30 мин).
    pub session_running: bool,
    pub session_running_since: Option<std::time::Instant>,
    /// Экран 03: индекс шаблона в модалке «Подробнее».
    pub screen03_modal: Option<usize>,
    /// Диалог 30 «Переход на игровой профиль» (ТЗ R39): подтверждение
    /// перехода на шаблон, отличный от активного.
    pub profile_switch: model::ProfileSwitchDialog,
    /// Диалог 31 «Профиль ожидает применения» (ТЗ R40): отложенное
    /// применение профиля; «Перезапустить сейчас» — `RestartSession`.
    pub pending_profile: model::PendingProfileDialog,
    /// Шторка 37 «Сравнение профилей» (ТЗ R33): открыта/закрыта и список
    /// из каталога; `compare_close_at` — момент закрытия для анимации
    /// исчезновения 170 мс (корень держится видимым это время).
    pub compare: model::CompareDrawer,
    pub compare_close_at: Option<std::time::Instant>,
    /// Шторка 29 «YouTube · почему через VPN?» (ТЗ R38): состояние и
    /// локальная форма; `why_close_at` — момент закрытия для анимации
    /// исчезновения 170 мс.
    pub why: model::WhyDrawer,
    pub why_close_at: Option<std::time::Instant>,
    /// Шторка 29: «Повторить» — ожидание ответа `reachability.status`
    /// (время «Последняя проверка» ставится по моменту ответа).
    pub why_retry_pending: bool,
    /// Диалог 43 «Новое правило · предпросмотр» (ТЗ R43): подтверждение
    /// правила перед созданием копии профиля.
    pub rule_preview: model::RulePreviewDialog,
    /// Экран 04 (ТЗ R12): локальная форма и последнее сохранённое состояние,
    /// признак изменений, ожидание ответа `settings.patch` (Busy) и баннер
    /// устаревшей ревизии (STALE_REVISION).
    pub screen04_form: model::Screen04Form,
    pub screen04_saved: model::Screen04Form,
    pub screen04_dirty: bool,
    pub screen04_save_pending: bool,
    pub screen04_stale: bool,
    /// Экран 15 (ТЗ R22): локальная форма и последнее сохранённое состояние,
    /// ожидание ответа `settings.patch` (Busy) и баннер устаревшей ревизии.
    pub screen15_form: model::Screen15Form,
    pub screen15_saved: model::Screen15Form,
    pub screen15_save_pending: bool,
    pub screen15_stale: bool,
    /// Экран 16 (ТЗ R23): локальная форма — переключатели разделов копии.
    pub screen16_form: model::Screen16Form,
    /// Экран 17 (ТЗ R24): локальный тумблер «Проверять автоматически» и
    /// кэш ответа `updater.check` (подписи строк 2–3; None — эталон).
    pub screen17_auto_check: bool,
    pub screen17_check: Option<Value>,
    /// Экран 05 (ТЗ R13): строки сервисов, фильтр поиска, выбранная строка,
    /// индекс строки в мини-меню действия (None — закрыто) и переключатель
    /// «Показывать на схеме».
    pub screen05_rows: Vec<model::ServiceRow>,
    pub screen05_filter: String,
    pub screen05_selected: usize,
    pub screen05_menu: Option<usize>,
    pub screen05_show_on_scheme: bool,
    /// Диалог 47 «Добавить сайт» (ТЗ R47): форма поверх экрана 05;
    /// «Применить» шлёт одну команду `AddSiteRule`; `as_path_menu` —
    /// открытое меню выбора пути.
    pub add_site: model::AddSiteDialog,
    pub as_path_menu: bool,
    /// Диалог 48 «Уведомления» (ТЗ R48): форма поверх экрана 14; хранение
    /// локальное (ui-settings.json); сетевых команд нет.
    pub notifications: model::NotificationsDialog,
    /// Экран 06 (ТЗ R14): локальный переключатель «Автоматически».
    pub screen06_auto: bool,
    /// Экран 06 (ТЗ §3.3): `subscriptions.refresh` в полёте — кнопки
    /// блока подписки заблокированы, подпись «Обновление…».
    pub screen06_sub_busy: bool,
    /// Экран 06 (§3.4): проверка узлов — operation_id в полёте, момент
    /// следующего опроса статуса (раз в секунду), признак занятости,
    /// прогресс «Проверка: N из M», заметка/ошибка и её характер.
    pub screen06_check_op: Option<String>,
    pub screen06_check_poll_at: Option<std::time::Instant>,
    pub screen06_check_busy: bool,
    pub screen06_check_progress: String,
    pub screen06_check_note: String,
    pub screen06_check_note_is_error: bool,
    /// Плашка перезапуска (§3.4): причина непуста — показать «Сейчас»/
    /// «Позже»; «Позже» ставит `screen06_restart_dismissed`.
    pub screen06_restart_reason: String,
    pub screen06_restart_dismissed: bool,
    /// Режим последнего `connection.select` (§3.4): ack ставит
    /// `screen06_auto` по нему.
    pub screen06_select_mode: String,
    /// Модалка 32 «Добавить сервер» (ТЗ R49): форма поверх экрана 06;
    /// метод добавления узла в контракте ядра отсутствует — «Проверить»
    /// закрывает модалку и показывает тост (FIXTURE).
    pub screen32: model::Screen32Data,
    /// Экран 07 (ТЗ R15): локально выбранный компонент (None — дефолт).
    pub screen07_selected: Option<usize>,
    /// Экран 08 (ТЗ R16): локальный выбор пакетов и ожидающий ответ
    /// «Обновить список» (тост — по QueryResult `modules.list`).
    pub screen08_selected: Vec<bool>,
    pub screen08_refresh_pending: bool,
    /// Экран 09 (ТЗ R17): строки со статусами проверок, раскрытие скрытых
    /// результатов, индекс проверяемой строки (None — нет) и «Проверить всё»
    /// в полёте.
    pub screen09_rows: Vec<model::CheckRow09>,
    pub screen09_show_hidden: bool,
    pub screen09_checking: Option<usize>,
    pub screen09_check_all: bool,
    /// Экран 10 (ТЗ R18): буфер событий (лимит 500), накопленные на паузе,
    /// заморозка, фильтры (источник/уровень/поиск) и момент следующего
    /// события потока.
    pub screen10_buffer: Vec<model::EventRow10>,
    pub screen10_pending: Vec<model::EventRow10>,
    pub screen10_paused: bool,
    pub screen10_source: usize,
    pub screen10_level: usize,
    pub screen10_query: String,
    pub screen10_stream: Vec<model::EventRow10>,
    pub screen10_stream_idx: usize,
    pub screen10_trickle_at: Option<std::time::Instant>,
    /// Экран 11 (ТЗ R19): раскрытые узлы дерева состояния и выбранный путь
    /// (None — ничего не выбрано).
    pub screen11_expanded: Vec<String>,
    pub screen11_selected: Option<String>,
    /// Экран 12 (ТЗ R20): строки испытаний T01–T19 и раскрытие списка
    /// «T05 – T19».
    pub screen12_rows: Vec<model::TestRow12>,
    pub screen12_expanded: bool,
    /// Мастер «Создать профиль» (ТЗ R25, экраны 19–22): флаг открытия,
    /// черновик (один на 4 шага) и индекс строки сервиса с открытым
    /// меню действия (None — меню закрыто).
    pub wizard_open: bool,
    pub wizard_draft: model::WizardDraft,
    pub wizard_menu: Option<usize>,
    /// Модалка 38 «Добавить исключение» (ТЗ R34): состояние диалога и индекс
    /// открытого меню выбора (0 — «Тип», 1 — «Способ подключения»).
    pub exc_dialog: model::ExceptionDialog,
    pub exc_menu: Option<usize>,
    /// Экран 23 «Расширенные правила» (ТЗ R26): флаг открытия, правила и
    /// выбранное (на том же черновике) и индекс строки с открытым меню
    /// действия (None — меню закрыто).
    pub adv_open: bool,
    pub adv_data: model::Screen23Data,
    pub adv_menu: Option<usize>,
    /// Экран 24 «Настроить главную» (ТЗ R27): локальная раскладка главной
    /// (пресет, плитки, библиотека, флаг изменений); сетевых команд нет.
    pub home24: model::Screen24Data,
    /// Экран 25 «Трафик» (ТЗ R35): локальный вид переключателя (0 — Схема,
    /// 1 — Трафик), история скорости, потоки последнего `connections.list`,
    /// флаг чтения в полёте, признаки «окно видно» и «экран активен»,
    /// накопленные байты и момент старта отсчёта.
    pub screen01_view: usize,
    pub traffic_history: crate::traffic::SpeedHistory,
    pub traffic_flows: Vec<crate::traffic::FlowSample>,
    pub traffic_inflight: bool,
    pub traffic_poll: bool,
    pub traffic_view_active: bool,
    pub traffic_rx_total: u64,
    pub traffic_tx_total: u64,
    pub traffic_started: Option<std::time::Instant>,
    pub traffic_last_at: Option<std::time::Instant>,
    pub traffic_path_selected: Option<usize>,
    /// Экран 26 «Активные потоки» (ТЗ R36): сортировка таблицы (колонка и
    /// направление) и ключ выбранной строки (домен+путь) — выбор сохраняется
    /// между обновлениями по таймеру.
    pub table_sort: crate::traffic::SortColumn,
    pub table_sort_desc: bool,
    pub table_selected: Option<String>,
    /// Экран 27 (ТЗ R37): выбранный шаг (None — выбор не задан), время
    /// проверки («Повторить») и флаг ожидания ответа (время ставится
    /// по моменту ответа `reachability.status`).
    pub screen27_selected: Option<usize>,
    pub screen27_checked_at: Option<String>,
    pub screen27_retry_pending: bool,
    /// Экран 28 «Сценарии» (ТЗ R28): локальный список сценариев (флаг
    /// изменений, баннер восстановления); сетевых команд нет.
    pub screen28: model::Screen28Data,
    /// Диалог 44 «Создать сценарий» (ТЗ R44): форма поверх экрана 28;
    /// хранение локальное (scenarios.json); сетевых команд нет.
    pub new_scenario: model::NewScenarioForm,
    /// Диалог 45 «Проверка резервной копии» (ТЗ R45): отчёт `transfer.analyze`,
    /// замена сервера, отправка `transfer.restore` и баннер итога.
    pub backup_check: model::BackupCheckDialog,
    /// Диалог 46 «Обновление ядра» (ТЗ R46): ход операции, `update_poll_at` —
    /// момент следующего опроса статуса (1 с), `update_lost` — сбой связи
    /// (заморозка полосы и подпись «Нет связи с ядром…»).
    pub update: model::UpdateDialog,
    pub update_poll_at: Option<std::time::Instant>,
    pub update_lost: bool,
    /// Экран 33 «Добро пожаловать» (ТЗ R29): состояние модалки первого
    /// запуска; видимость ставит проверка `first_run`, отметка пишется
    /// в `ui-first-run.json`; сетевых команд нет.
    pub welcome: model::WelcomeState,
    /// Диалог «Выйти из Bypass Tray?» (ТЗ R30): видимость, фаза запроса
    /// остановки и баннер; «Остановить и выйти» шлёт `StopSession`.
    pub exit: model::ExitDialog,
    /// Модалка «Связь с ядром потеряна» (ТЗ R31): состояние, момент попытки
    /// повтора (5 с) и признак «потеря была на предыдущем опросе» —
    /// открытие/закрытие по переходу; `reconnect_reset` — сброс backoff
    /// реконнекта с кнопки «Повторить».
    pub link_lost: model::LinkLostDialog,
    pub link_lost_was: bool,
    pub link_lost_retry_at: Option<std::time::Instant>,
    pub reconnect_reset: bool,
    /// Модалка «Разрешить VPN один раз?» (ТЗ R32): состояние решения
    /// `routing.action_required` и баннер после истечения/смены/пропуска
    /// (перекрывает баннер экрана на время опроса).
    pub vpn_prompt: model::VpnPrompt,
    pub vpn_banner: String,
    /// Запрос выхода приложения (ТЗ R30): «Выйти» либо Ack `Applied`
    /// остановки; поток Slint гасит цикл событий по этому флагу.
    pub quit_pending: bool,
}

/// Запрос чтения в полёте: метод и время отправки (тайм-аут — [`QUERY_TIMEOUT`]).
struct PendingQuery {
    method: String,
    sent_at: Instant,
}

impl Shared {
    pub fn new() -> Self {
        Self {
            screen05_rows: model::screen_05_rows(),
            screen05_selected: model::SCREEN05_DEFAULT_SELECTED,
            screen05_show_on_scheme: true,
            screen06_auto: true,
            screen08_selected: model::screen_08_selected_default(),
            screen09_rows: model::screen_09_rows(),
            screen10_buffer: model::screen_10_rows(),
            screen10_stream: model::screen_10_stream(),
            screen11_expanded: model::SCREEN11_DEFAULT_EXPANDED
                .iter()
                .map(|path| path.to_string())
                .collect(),
            screen11_selected: Some(model::SCREEN11_DEFAULT_SELECTED.to_string()),
            screen12_rows: model::screen_12_rows(),
            screen17_auto_check: true,
            home24: model::home24_init(&fixtures::screen_24()),
            screen28: model::screen_28_init(
                &fixtures::screen_28(),
                &crate::scenarios::default_path(),
            ),
            ..Default::default()
        }
    }

    /// Модель экрана для Slint-потока.
    pub fn ui_model(&self) -> model::UiModel {
        model::map_snapshot(self.snapshot.as_ref(), self.pipe_connected, &self.data)
    }
}

/// Цикл подключения: пока жив — `hello` → снимки/ack; обрыв → backoff и
/// новый `hello` при следующем подключении.
pub async fn run(shared: Arc<Mutex<Shared>>, session: u32, log: Arc<UiLog>) {
    let mut attempt = 0u32;
    loop {
        match PipeClient::connect(session, Duration::from_secs(5)).await {
            Ok(client) => {
                attempt = 0;
                shared.lock().unwrap().pipe_connected = true;
                log.info("канал трея открыт");
                if let Err(error) = client_peek(client, &shared, &log).await {
                    log.warn(&format!("канал закрыт: {error}"));
                }
            }
            Err(error) => {
                log.warn(&format!("подключение к трею: {error}"));
            }
        }
        shared.lock().unwrap().pipe_connected = false;
        attempt = wait_backoff(&shared, attempt).await;
    }
}

/// Ожидание backoff с ранним выходом: «Повторить» (ТЗ R31) ставит
/// `reconnect_reset` — таймер сбрасывается, следующий `hello` сразу,
/// счётчик попыток обнуляется. Возврат — новый счётчик попыток.
pub async fn wait_backoff(shared: &Arc<Mutex<Shared>>, attempt: u32) -> u32 {
    let delay = backoff(attempt);
    let step = Duration::from_millis(100);
    let mut slept = Duration::ZERO;
    let mut reset = false;
    while slept < delay {
        if shared.lock().unwrap().reconnect_reset {
            shared.lock().unwrap().reconnect_reset = false;
            reset = true;
            break;
        }
        let nap = step.min(delay - slept);
        tokio::time::sleep(nap).await;
        slept += nap;
    }
    if reset { 0 } else { attempt + 1 }
}

/// Сессия одного подключения: `hello`, затем чтение кадров, отправка намерений
/// и запросы данных (ТЗ R7): один refresh на изменение снимка.
async fn client_peek(
    mut client: PipeClient,
    shared: &Arc<Mutex<Shared>>,
    log: &Arc<UiLog>,
) -> Result<(), ipc_bridge::bridge::PipeError> {
    client
        .send_hello("BypassTrayUI", env!("CARGO_PKG_VERSION"))
        .await?;
    let mut tick = tokio::time::interval(Duration::from_millis(50));
    let mut traffic_tick = tokio::time::interval(Duration::from_secs(1));
    let mut last_seq: Option<u64> = None;
    let mut pending: HashMap<String, PendingQuery> = HashMap::new();
    let counter = AtomicU64::new(0);
    loop {
        tokio::select! {
            message = client.recv() => {
                match message? {
                    ServerMessage::Welcome { snapshot, .. } | ServerMessage::Snapshot { snapshot, .. } => {
                        {
                            let mut shared = shared.lock().unwrap();
                            shared.snapshot = Some(snapshot.clone());
                            shared.snapshot_at = Some(SystemTime::now());
                            // Экран 01 в ручном режиме (ТЗ R41): локальное
                            // состояние тумблеров и баннер устаревшей
                            // ревизии сбрасываются на следующем снимке.
                            shared.screen01_routes = None;
                            shared.routes_banner.clear();
                            // Новый успешный снимок закрывает модалку потери
                            // связи (ТЗ R31).
                            let connected = snapshot.get("link").and_then(Value::as_str)
                                == Some("connected");
                            let ok = connected
                                && !snapshot["stale"].as_bool().unwrap_or(false);
                            if ok {
                                model::link_lost_success(&mut shared.link_lost);
                            }
                            // P6-fix D9b: после восстановления связи строка
                            // ошибки («Ошибка: …») сбрасывается.
                            if model::reconnect_clears_toast(
                                &shared.toast,
                                shared.link_connected,
                                connected,
                            ) {
                                shared.toast.clear();
                            }
                            shared.link_connected = connected;
                            // Uptime экрана 02: момент перехода сеанса в
                            // running (фикстура больше не даёт базу).
                            let running = model::variant_key(
                                snapshot.get("session").unwrap_or(&Value::Null),
                            ) == "running";
                            if running && !shared.session_running {
                                shared.session_running_since = Some(std::time::Instant::now());
                            } else if !running {
                                shared.session_running_since = None;
                            }
                            shared.session_running = running;
                            // Экран 36 (ТЗ R32): событие routing.action_required
                            // приходит полем снимка (трей перенаправит события
                            // ядра); токен в журнал не попадает.
                            if let Some(event) = snapshot.get("action_required") {
                                model::vpn_prompt_event(&mut shared, event);
                            }
                        }
                        refresh_data(&mut client, &mut last_seq, &mut pending, &counter, &snapshot).await?;
                    }
                    ServerMessage::Ack { id, result } => {
                        let kind = shared.lock().unwrap().pending.remove(&id)
                            .unwrap_or_default();
                        // Ack StopSession при открытом диалоге выхода (ТЗ R30).
                        if kind == "StopSession" {
                            apply_stop_ack(&mut shared.lock().unwrap(), &result);
                        }
                        // Ack `updater.check` экрана 17 (ТЗ R24): кандидат
                        // сохраняется в кэш подписей; при ошибке кэш прежний.
                        if kind == "UpdaterCheck"
                            && let Outcome::Applied { value } = &result
                        {
                            shared.lock().unwrap().screen17_check = Some(value.clone());
                        }
                        // Ack settings.patch экранов 04 и 15 (ТЗ R12/A6, R22):
                        // Applied — форма становится сохранённой, StaleRevision
                        // — баннер; в обоих случаях перечитывание настроек и
                        // состояния.
                        if kind == "SettingsPatch" || kind == "SettingsPatch15" {
                            let mut shared = shared.lock().unwrap();
                            if kind == "SettingsPatch" {
                                shared.screen04_save_pending = false;
                                match &result {
                                    Outcome::Applied { .. } => {
                                        shared.screen04_saved = shared.screen04_form;
                                        shared.screen04_dirty = false;
                                        shared.screen04_stale = false;
                                    }
                                    Outcome::StaleRevision { .. } => {
                                        shared.screen04_stale = true;
                                    }
                                    _ => {}
                                }
                            } else {
                                shared.screen15_save_pending = false;
                                match &result {
                                    Outcome::Applied { .. } => {
                                        shared.screen15_saved = shared.screen15_form.clone();
                                        shared.screen15_stale = false;
                                    }
                                    Outcome::StaleRevision { .. } => {
                                        shared.screen15_stale = true;
                                    }
                                    _ => {}
                                }
                            }
                            if matches!(
                                result,
                                Outcome::Applied { .. } | Outcome::StaleRevision { .. }
                            ) {
                                shared.queue.push_back(QueuedIntent::Query(
                                    "settings.get".to_string(),
                                ));
                                shared.queue.push_back(QueuedIntent::Query(
                                    "state.get".to_string(),
                                ));
                            }
                        }
                        if kind == "RespondAction" {
                            // Экран 36 (ТЗ R32): тост/переход/баннер ставит
                            // vpn_prompt_ack по виду действия; общий тост не нужен.
                            model::vpn_prompt_ack(&mut shared.lock().unwrap(), &result);
                        } else if kind == "WhyRule" {
                            // Шторка 29 (ТЗ R38): закрытие/баннер/тост ставит
                            // why_ack; общий тост не нужен.
                            model::why_ack(&mut shared.lock().unwrap(), &result);
                        } else if kind == "AddSiteRule" {
                            // Диалог 47 (ТЗ R47): закрытие/баннер/тост ставит
                            // add_site_ack; общий тост не нужен.
                            model::add_site_ack(&mut shared.lock().unwrap(), &result);
                        } else if kind == "ProfileCopy" {
                            // Диалог 43 (ТЗ R43): закрытие/баннер/тост ставит
                            // rule_preview_ack; общий тост не нужен.
                            model::rule_preview_ack(&mut shared.lock().unwrap(), &result);
                        } else if kind == "ApplyProfile" {
                            // Диалог 30 (ТЗ R39): закрытие/баннер/тост ставит
                            // profile_switch_ack; общий тост не нужен.
                            model::profile_switch_ack(&mut shared.lock().unwrap(), &result);
                        } else if kind == "RestartSession" && shared.lock().unwrap().pending_profile.open
                        {
                            // Диалог 31 (ТЗ R40): закрытие/баннер/тост ставит
                            // pending_profile_ack; общий тост не нужен.
                            model::pending_profile_ack(&mut shared.lock().unwrap(), &result);
                        } else if kind == "RoutesApply" {
                            // Экран 41 (ТЗ R41): тост/баннер ставит routes_ack;
                            // общий тост не нужен.
                            model::routes_ack(&mut shared.lock().unwrap(), &result);
                        } else if kind == "TransferRestore" {
                            // Диалог 45 (ТЗ R45): закрытие/баннер/тост ставит
                            // backup_ack; общий тост не нужен.
                            model::backup_ack(&mut shared.lock().unwrap(), &result);
                        } else if kind == "ImportCommit" {
                            // Импорт ссылок (ТЗ P0-h): успех — модалка 32
                            // закрывается и каталог/состояние перечитываются;
                            // ошибка — диалог и предпросмотр остаются.
                            // Подписка (ТЗ §3.3): до закрытия — переименование
                            // (`subscriptions.list` → `subscriptions.patch`).
                            let mut shared = shared.lock().unwrap();
                            match &result {
                                Outcome::Applied { .. } => {
                                    shared.toast = "Сервер добавлен в каталог".to_string();
                                    if shared.screen32.rename.is_some() {
                                        shared.queue.push_back(QueuedIntent::Query(
                                            "subscriptions.list".to_string(),
                                        ));
                                    } else {
                                        shared.screen32 = model::screen32_after_commit_ok();
                                    }
                                    shared.queue.push_back(QueuedIntent::Query(
                                        "connection.nodes".to_string(),
                                    ));
                                    shared.queue.push_back(QueuedIntent::Query(
                                        "state.get".to_string(),
                                    ));
                                    shared.queue.push_back(QueuedIntent::Query(
                                        "routing.state".to_string(),
                                    ));
                                }
                                _ => {
                                    model::screen32_after_commit_err(&mut shared.screen32);
                                    shared.screen32.rename = None;
                                    shared.toast = model::ack_toast(&kind, &result);
                                }
                            }
                        } else if kind == "SubscriptionPatch" {
                            // Подписка (ТЗ §3.3): цепочка после commit —
                            // диалог закрывается при любом исходе (ошибка не
                            // блокирует закрытие); экран 06 — перечитать
                            // подписки и показать итог.
                            let mut shared = shared.lock().unwrap();
                            if shared.screen32.rename.is_some() {
                                shared.screen32 = model::screen32_after_commit_ok();
                                if !matches!(result, Outcome::Applied { .. }) {
                                    shared.toast = model::ack_toast(&kind, &result);
                                }
                            } else {
                                shared.queue.push_back(QueuedIntent::Query(
                                    "subscriptions.list".to_string(),
                                ));
                                shared.toast = model::ack_toast(&kind, &result);
                            }
                        } else if kind == "SubscriptionRefresh" {
                            // Экран 06 (ТЗ §3.3): обновление снято — кнопки
                            // разблокированы, подписки перечитаны.
                            let mut shared = shared.lock().unwrap();
                            shared.screen06_sub_busy = false;
                            shared.queue.push_back(QueuedIntent::Query(
                                "subscriptions.list".to_string(),
                            ));
                            shared.toast = model::ack_toast(&kind, &result);
                        } else if kind == "SubscriptionRemove" {
                            // Экран 06 (ТЗ §3.3): запись удалена — подписки
                            // перечитаны (блок скроется, если записей нет).
                            let mut shared = shared.lock().unwrap();
                            shared.queue.push_back(QueuedIntent::Query(
                                "subscriptions.list".to_string(),
                            ));
                            shared.toast = model::ack_toast(&kind, &result);
                        } else if kind == "NodeSelect" {
                            // Экран 06 (§3.4): выбор узла — узлы и состояние
                            // перечитаны; итог — в заметку/плашку перезапуска.
                            let mut shared = shared.lock().unwrap();
                            node_select_ack(&mut shared, &result);
                        } else if kind == "NodeTestStart"
                            || kind == "NodeTestStatus"
                            || kind == "NodeTestCancel"
                        {
                            // Экран 06 (§3.4): проверка узлов — ход/итог в
                            // заметку и прогресс; узлы перечитаны.
                            let mut shared = shared.lock().unwrap();
                            node_test_ack(&mut shared, &result);
                        } else if kind == "NodeRestart" {
                            // Экран 06 (§3.4): перезапуск — плашка снята,
                            // состояние и узлы перечитаны.
                            let mut shared = shared.lock().unwrap();
                            node_restart_ack(&mut shared, &result);
                        } else {
                            shared.lock().unwrap().toast = model::ack_toast(&kind, &result);
                        }
                    }
                    ServerMessage::QueryResult { id, result } => {
                        // Ответ на запрос чтения: метод из реестра полёта.
                        if let Some(query) = pending.remove(&id) {
                            let mut shared = shared.lock().unwrap();
                            // Экран 25 (ТЗ R35): чтение закрыто — флаг
                            // полёта снят; успешный ответ уходит в историю.
                            if query.method == "connections.list" {
                                shared.traffic_inflight = false;
                                if let QueryOutcome::Ok { value } = &result {
                                    traffic_ingest(&mut shared, value);
                                }
                            }
                            // Диалог 45 (ТЗ R45): ответ `transfer.analyze` —
                            // отчёт в диалог, чтение снято (ошибка — баннер).
                            if query.method == "transfer.analyze" {
                                model::backup_analyze_result(&mut shared, &result);
                            }
                            // Диалог 46 (ТЗ R46): ответ `updater.status` —
                            // ход/тост/ошибка; сбой запроса — заморозка.
                            if query.method == "updater.status" {
                                model::update_status_result(&mut shared, &result);
                            }
                            // Экран 27 (ТЗ R37): «Повторить» — время
                            // «Проверено» ставится по моменту ответа.
                            if query.method == "reachability.status"
                                && shared.screen27_retry_pending
                            {
                                shared.screen27_retry_pending = false;
                                let secs = std::time::SystemTime::now()
                                    .duration_since(std::time::UNIX_EPOCH)
                                    .unwrap_or_default()
                                    .as_secs();
                                shared.screen27_checked_at =
                                    Some(model::format_clock_secs_local(secs));
                                shared.toast = "Проверено".to_string();
                            }
                            // Шторка 29 (ТЗ R38): «Повторить» — время
                            // «Последняя проверка» ставится по моменту ответа.
                            if query.method == "reachability.status"
                                && shared.why_retry_pending
                            {
                                shared.why_retry_pending = false;
                                let secs = std::time::SystemTime::now()
                                    .duration_since(std::time::UNIX_EPOCH)
                                    .unwrap_or_default()
                                    .as_secs();
                                shared.why.last_check = model::format_clock_secs_local(secs);
                                shared.toast = model::WHY_CHECKED_TOAST.to_string();
                            }
                            // Подписка после commit (ТЗ §3.3): ответ
                            // subscriptions.list — запись по хосту; при
                            // непустом имени — patch имени (rename остаётся
                            // до ack), иначе диалог закрывается.
                            if query.method == "subscriptions.list"
                                && let Some(rename) = shared.screen32.rename.clone()
                            {
                                let picked = match &result {
                                    QueryOutcome::Ok { value } => {
                                        model::screen32_rename_step(Some(value), &rename)
                                    }
                                    _ => None,
                                };
                                match picked {
                                    Some(id) => shared.queue.push_back(
                                        QueuedIntent::SubscriptionPatch {
                                            id,
                                            name: Some(rename.name),
                                            interval_hours: None,
                                            enabled: None,
                                        },
                                    ),
                                    None => {
                                        shared.screen32 = model::screen32_after_commit_ok();
                                    }
                                }
                            }
                            // «Обновить список» экрана 08: тост по итогу
                            // запроса modules.list.
                            let refresh =
                                query.method == "modules.list" && shared.screen08_refresh_pending;
                            let toast = match result {
                                QueryOutcome::Ok { value } => {
                                    shared.data.set(&query.method, Ok(value));
                                    refresh.then(|| "Список обновлён".to_string())
                                }
                                QueryOutcome::Denied { reason } => {
                                    let toast = refresh.then(|| format!("Ошибка: {reason}"));
                                    shared.data.set(&query.method, Err(reason));
                                    toast
                                }
                                QueryOutcome::Failed { message, .. } => {
                                    let toast = refresh.then(|| format!("Ошибка: {message}"));
                                    shared.data.set(&query.method, Err(message));
                                    toast
                                }
                            };
                            if refresh {
                                shared.screen08_refresh_pending = false;
                            }
                            if let Some(toast) = toast {
                                shared.toast = toast;
                            }
                        }
                    }
                    ServerMessage::Error { code, message } => {
                        log.warn(&format!("ошибка сервера {code}: {message}"));
                    }
                }
            }
            _ = tick.tick() => {
                // Тайм-аут запросов в полёте: 5 с без ответа — ошибка в UiData.
                let expired: Vec<(String, String)> = pending
                    .iter()
                    .filter(|(_, query)| query.sent_at.elapsed() >= QUERY_TIMEOUT)
                    .map(|(id, query)| (id.clone(), query.method.clone()))
                    .collect();
                for (id, method) in expired {
                    pending.remove(&id);
                    let mut shared = shared.lock().unwrap();
                    shared.data.set(&method, Err("timeout".to_string()));
                    if method == "modules.list" && shared.screen08_refresh_pending {
                        shared.screen08_refresh_pending = false;
                        shared.toast = "Ошибка: timeout".to_string();
                    }
                    // Цепочка переименования (ТЗ §3.3): таймаут
                    // subscriptions.list — диалог закрывается.
                    if method == "subscriptions.list" && shared.screen32.rename.is_some() {
                        shared.screen32 = model::screen32_after_commit_ok();
                    }
                }
                drain_intents(&mut client, shared, &mut pending, &counter).await?;
            }
            _ = traffic_tick.tick() => {
                // Экран 25 (ТЗ R35): `connections.list` раз в секунду,
                // только пока экран видим, окно не свёрнуто и нет чтения
                // в полёте (флаг `traffic_inflight`).
                let send = {
                    let shared = shared.lock().unwrap();
                    shared.traffic_view_active && shared.traffic_poll && !shared.traffic_inflight
                };
                if send {
                    shared.lock().unwrap().traffic_inflight = true;
                    let id = query_id(&counter);
                    pending.insert(
                        id.clone(),
                        PendingQuery {
                            method: "connections.list".to_string(),
                            sent_at: Instant::now(),
                        },
                    );
                    client
                        .send_query(&id, "connections.list", &Value::Null)
                        .await?;
                }
            }
        }
    }
}

/// Экран 25 (ТЗ R35): приём `connections.list` в историю скорости. Формат
/// ядра описан не полностью: накопленные `rx_bytes`/`tx_bytes` — счётчики;
/// иначе скорости потоков копятся как байты в секунду.
pub fn traffic_ingest(shared: &mut Shared, value: &Value) {
    shared.traffic_flows = model::traffic_connections_flows(value);
    let now_at = std::time::Instant::now();
    let started = shared
        .traffic_started
        .get_or_insert(now_at)
        .elapsed()
        .as_secs_f64();
    let dt = shared
        .traffic_last_at
        .map(|at| now_at.duration_since(at).as_secs_f64())
        .unwrap_or(0.0);
    shared.traffic_last_at = Some(now_at);
    let (rx_rate, tx_rate) = crate::traffic::sums(&shared.traffic_flows);
    let (rx_total, tx_total) = match (value["rx_bytes"].as_u64(), value["tx_bytes"].as_u64()) {
        (Some(rx), Some(tx)) => (rx, tx),
        _ => (
            shared.traffic_rx_total + (rx_rate * dt) as u64,
            shared.traffic_tx_total + (tx_rate * dt) as u64,
        ),
    };
    shared.traffic_rx_total = rx_total;
    shared.traffic_tx_total = tx_total;
    shared
        .traffic_history
        .push_point(started, rx_total, tx_total);
}

/// Стартовый набор чтений (ТЗ R7, R-D5, R-D3, R-D3-fix2): при link
/// connected после каждого изменения снимка (в том числе после
/// восстановления связи — `seq` меняется на переходе link).
/// `profiles.list` — источник имён профилей (реальное ядро не отдаёт имя в
/// `state.get`); `connection.nodes` — список узлов экрана 06 и серверов-замен
/// экрана 45; `state.get` — активный узел и каталог экрана 01 (ТЗ R-D3-fix2:
/// без стартового чтения подпись VPN — «узел не выбран»);
/// `subscriptions.list` — блок подписки экрана 06 (ТЗ §3.3).
pub fn initial_queries() -> [&'static str; 7] {
    [
        "core.hello",
        "routing.state",
        "modules.list",
        "profiles.list",
        "connection.nodes",
        "state.get",
        "subscriptions.list",
    ]
}

/// Один refresh на изменение снимка (смысловой `seq` — config_rev/session/
/// link): при link connected запрашиваются [`initial_queries`].
/// Без таймера-опроса: следующий запрос — на следующем изменении снимка.
async fn refresh_data(
    client: &mut PipeClient,
    last_seq: &mut Option<u64>,
    pending: &mut HashMap<String, PendingQuery>,
    counter: &AtomicU64,
    snapshot: &Value,
) -> Result<(), ipc_bridge::bridge::PipeError> {
    let seq = snapshot.get("seq").and_then(Value::as_u64).unwrap_or(0);
    if *last_seq == Some(seq) {
        return Ok(()); // снимок не изменился — refresh не нужен.
    }
    *last_seq = Some(seq);
    if snapshot.get("link").and_then(Value::as_str) != Some("connected") {
        return Ok(()); // ядро не подключено — читать нечего.
    }
    for method in initial_queries() {
        let id = query_id(counter);
        pending.insert(
            id.clone(),
            PendingQuery {
                method: method.to_string(),
                sent_at: Instant::now(),
            },
        );
        client.send_query(&id, method, &Value::Null).await?;
    }
    Ok(())
}

/// Отправить накопленные намерения (id — счётчик процесса + вид);
/// `Query` уходит в канал чтения и в реестр полёта (ответ — в [`UiData`]).
async fn drain_intents(
    client: &mut PipeClient,
    shared: &Arc<Mutex<Shared>>,
    pending: &mut HashMap<String, PendingQuery>,
    counter: &AtomicU64,
) -> Result<(), ipc_bridge::bridge::PipeError> {
    loop {
        // Захват мьютекса не держим через await: сначала забираем намерение.
        let Some(intent) = shared.lock().unwrap().queue.pop_front() else {
            return Ok(());
        };
        if let QueuedIntent::Query(method) = intent {
            let id = query_id(counter);
            pending.insert(
                id.clone(),
                PendingQuery {
                    method: method.clone(),
                    sent_at: Instant::now(),
                },
            );
            client.send_query(&id, &method, &Value::Null).await?;
            continue;
        }
        // Диалог 45 (ТЗ R45): `transfer.analyze` — чтение с параметром
        // `path` (путь — соглашение UI); ответ уходит в кэш и в диалог.
        if let QueuedIntent::TransferAnalyze { path } = intent {
            let id = query_id(counter);
            pending.insert(
                id.clone(),
                PendingQuery {
                    method: "transfer.analyze".to_string(),
                    sent_at: Instant::now(),
                },
            );
            client
                .send_query(
                    &id,
                    "transfer.analyze",
                    &serde_json::json!({ "path": path }),
                )
                .await?;
            continue;
        }
        // Импорт ссылок (ТЗ P0-g): `connection.import.preview` — чтение
        // с параметром `input` (приватные ссылки в журнал не попадают);
        // ответ уходит в кэш чтений.
        if let QueuedIntent::ImportPreview { input } = intent {
            let id = state::new_operation_id();
            pending.insert(
                id.clone(),
                PendingQuery {
                    method: "connection.import.preview".to_string(),
                    sent_at: Instant::now(),
                },
            );
            client
                .send_query(
                    &id,
                    "connection.import.preview",
                    &import_preview_params(&input),
                )
                .await?;
            continue;
        }
        let id = state::new_operation_id();
        let kind = match &intent {
            QueuedIntent::StartSession => "StartSession",
            QueuedIntent::StopSession => "StopSession",
            QueuedIntent::RestartSession => "RestartSession",
            QueuedIntent::Refresh => "Refresh",
            QueuedIntent::ApplyProfile { .. } => "ApplyProfile",
            QueuedIntent::SettingsPatch { .. } => "SettingsPatch",
            QueuedIntent::SettingsPatch15 { .. } => "SettingsPatch15",
            QueuedIntent::WhyRule { .. } => "WhyRule",
            QueuedIntent::AddSiteRule { .. } => "AddSiteRule",
            QueuedIntent::ProfileCopy { .. } => "ProfileCopy",
            QueuedIntent::UpdaterCheck => "UpdaterCheck",
            QueuedIntent::RespondAction { .. } => "RespondAction",
            QueuedIntent::RoutesApply => "RoutesApply",
            QueuedIntent::TransferRestore { .. } => "TransferRestore",
            QueuedIntent::TransferAnalyze { .. } => "TransferAnalyze",
            QueuedIntent::ImportPreview { .. } => "ImportPreview",
            QueuedIntent::ImportCommit { .. } => "ImportCommit",
            QueuedIntent::SubscriptionRefresh { .. } => "SubscriptionRefresh",
            QueuedIntent::SubscriptionPatch { .. } => "SubscriptionPatch",
            QueuedIntent::SubscriptionRemove { .. } => "SubscriptionRemove",
            QueuedIntent::NodeSelect { .. } => "NodeSelect",
            QueuedIntent::NodeTestStart { .. } => "NodeTestStart",
            QueuedIntent::NodeTestStatus { .. } => "NodeTestStatus",
            QueuedIntent::NodeTestCancel { .. } => "NodeTestCancel",
            QueuedIntent::NodeRestart => "NodeRestart",
            QueuedIntent::Query(_) => "Query",
        };
        let expected_rev = shared
            .lock()
            .unwrap()
            .snapshot
            .as_ref()
            .and_then(|value| value["config_rev"].as_u64())
            .unwrap_or(0);
        let wire = match intent {
            QueuedIntent::StartSession => Intent::StartSession {
                operation_id: id.clone(),
            },
            QueuedIntent::StopSession => Intent::StopSession {
                operation_id: id.clone(),
            },
            QueuedIntent::RestartSession => Intent::RestartSession {
                operation_id: id.clone(),
            },
            QueuedIntent::Refresh => Intent::Refresh,
            QueuedIntent::ApplyProfile {
                profile_id,
                expected_config_rev,
            } => Intent::ApplyProfile {
                operation_id: id.clone(),
                profile_id,
                expected_config_rev,
            },
            // Контракт settings.patch: operation_id, patch и ревизия внутри
            // params; ревизия снимка — для сверки шлюзом до вызова ядра.
            QueuedIntent::SettingsPatch { patch }
            | QueuedIntent::SettingsPatch15 { patch }
            | QueuedIntent::WhyRule { patch }
            | QueuedIntent::AddSiteRule { patch } => {
                call_wire("settings.patch", patch, expected_rev, id.clone())
            }
            // Диалог 43 (ТЗ R43): копия профиля через allow-list; метод
            // profiles.apply (в белом списке), ревизия — на уровне намерения.
            QueuedIntent::ProfileCopy {
                copy_id,
                source_id,
                expected_config_rev,
            } => profile_copy_wire(&copy_id, &source_id, expected_config_rev, id.clone()),
            // Контракт `updater.check`: params пустые (operation_id необязателен),
            // operation_id и ревизия — на уровне намерения (ТЗ R24).
            QueuedIntent::UpdaterCheck => Intent::Call {
                operation_id: id.clone(),
                method: "updater.check".to_string(),
                params: serde_json::json!({}),
                expected_config_rev: Some(expected_rev),
            },
            // Контракт `routing.respond` (ТЗ R32): действие, токен решения
            // и ревизия на момент открытия окна.
            QueuedIntent::RespondAction {
                action,
                token,
                expected_config_rev,
            } => respond_wire(action, &token, expected_config_rev, id.clone()),
            QueuedIntent::RoutesApply => routes_wire(expected_rev, id.clone()),
            // Диалог 45 (ТЗ R45): восстановление из копии; `import_id` —
            // соглашение UI (ответ analyze), ревизия — на уровне намерения.
            QueuedIntent::TransferRestore {
                import_id,
                expected_config_rev,
            } => transfer_restore_wire(&import_id, expected_config_rev, id.clone()),
            // Импорт ссылок (ТЗ P0-g): commit — вызов с приватным `input`
            // и `digest` предпросмотра; ревизия — на уровне намерения.
            QueuedIntent::ImportCommit { input, digest } => {
                import_commit_wire(input, digest, expected_rev, id.clone())
            }
            // Подписка (ТЗ §3.3): контракт не объявляет operation_id и
            // ревизию — operation_id только в кадре (guard шлюза).
            QueuedIntent::SubscriptionRefresh { id: sub_id } => subscription_call_wire(
                "subscriptions.refresh",
                serde_json::json!({ "id": sub_id }),
                id.clone(),
            ),
            QueuedIntent::SubscriptionPatch {
                id: sub_id,
                name,
                interval_hours,
                enabled,
            } => subscription_call_wire(
                "subscriptions.patch",
                subscription_patch_params(&sub_id, name.as_deref(), interval_hours, enabled),
                id.clone(),
            ),
            QueuedIntent::SubscriptionRemove { id: sub_id } => subscription_call_wire(
                "subscriptions.remove",
                serde_json::json!({ "id": sub_id }),
                id.clone(),
            ),
            // Экран 06 (§3.4): выбор узла и перезапуск — ревизии из кэша
            // connection.nodes; проверка — operation_id в params.
            QueuedIntent::NodeSelect { node_id, mode } => {
                let nodes_reply = shared.lock().unwrap().data.get("connection.nodes");
                node_select_wire(&node_id, &mode, nodes_reply.as_ref(), id.clone())
            }
            QueuedIntent::NodeTestStart { node_id } => {
                // operation_id проверки сохраняется в Shared — по нему
                // идут опрос статуса и отмена.
                shared.lock().unwrap().screen06_check_op = Some(id.clone());
                node_test_start_wire(node_id.as_deref(), id.clone())
            }
            QueuedIntent::NodeTestStatus { operation_id } => {
                node_test_action_wire("status", operation_id.clone())
            }
            QueuedIntent::NodeTestCancel { operation_id } => {
                node_test_action_wire("cancel", operation_id.clone())
            }
            QueuedIntent::NodeRestart => {
                let nodes_reply = shared.lock().unwrap().data.get("connection.nodes");
                node_restart_wire(nodes_reply.as_ref(), id.clone())
            }
            QueuedIntent::TransferAnalyze { .. } => {
                unreachable!("TransferAnalyze обработан выше как чтение")
            }
            QueuedIntent::ImportPreview { .. } => {
                unreachable!("ImportPreview обработан выше как чтение")
            }
            QueuedIntent::Query(_) => unreachable!("Query обработан выше"),
        };
        shared
            .lock()
            .unwrap()
            .pending
            .insert(id.clone(), kind.to_string());
        client.send_intent(&id, &wire).await?;
    }
}

/// Wire-намерение `settings.patch` (ТЗ R12/R22/R38): operation_id, patch и
/// ревизия внутри params; ревизия — на уровне намерения для сверки шлюзом.
pub fn call_wire(method: &str, patch: Value, expected_rev: u64, operation_id: String) -> Intent {
    Intent::Call {
        operation_id: operation_id.clone(),
        method: method.to_string(),
        params: serde_json::json!({
            "operation_id": operation_id,
            "patch": patch,
            "expected_config_rev": expected_rev,
        }),
        expected_config_rev: Some(expected_rev),
    }
}

/// Wire-намерение `profiles.apply` копии профиля (ТЗ R43): метод из белого
/// списка шлюза; создание копии в контракте не описано — `profile_id` — новая
/// копия, `copy_of` — источник (соглашение UI, docs/core-gaps).
pub fn profile_copy_wire(
    copy_id: &str,
    source_id: &str,
    expected_rev: u64,
    operation_id: String,
) -> Intent {
    Intent::Call {
        operation_id: operation_id.clone(),
        method: "profiles.apply".to_string(),
        params: serde_json::json!({
            "operation_id": operation_id,
            "expected_config_rev": expected_rev,
            "profile_id": copy_id,
            "copy_of": source_id,
        }),
        expected_config_rev: Some(expected_rev),
    }
}

/// Wire-намерение `routes.apply` (ТЗ R41): контракт — operation_id и
/// expected_config_rev; ядро выполняет reconfigure по текущим слоям.
/// Выбор отдельного пути в контракте не описан (docs/core-gaps), поэтому
/// UI не шлёт никаких дополнительных полей.
pub fn routes_wire(expected_rev: u64, operation_id: String) -> Intent {
    Intent::Call {
        operation_id: operation_id.clone(),
        method: "routes.apply".to_string(),
        params: serde_json::json!({
            "operation_id": operation_id,
            "expected_config_rev": expected_rev,
        }),
        expected_config_rev: Some(expected_rev),
    }
}

/// Wire-намерение `transfer.restore` (ТЗ R45): `import_id` и ревизия
/// обязательны по контракту; `import_id` — ответ `transfer.analyze`
/// (соглашение UI, docs/core-gaps).
pub fn transfer_restore_wire(import_id: &str, expected_rev: u64, operation_id: String) -> Intent {
    Intent::Call {
        operation_id: operation_id.clone(),
        method: "transfer.restore".to_string(),
        params: serde_json::json!({
            "operation_id": operation_id,
            "expected_config_rev": expected_rev,
            "import_id": import_id,
        }),
        expected_config_rev: Some(expected_rev),
    }
}

/// Параметры чтения `connection.import.preview` (ТЗ P0-g): контракт
/// объявляет только `input` — приватный текст ссылок.
pub fn import_preview_params(input: &str) -> Value {
    serde_json::json!({ "input": input })
}

/// Wire-намерение `connection.import.commit` (ТЗ P0-g): контракт требует
/// operation_id, expected_config_rev, `input` и `digest`; `input` —
/// приватный текст ссылок (маскируется ядром, в журнал не попадает),
/// `digest` — sha256 текста предпросмотра.
pub fn import_commit_wire(
    input: String,
    digest: String,
    expected_rev: u64,
    operation_id: String,
) -> Intent {
    Intent::Call {
        operation_id: operation_id.clone(),
        method: "connection.import.commit".to_string(),
        params: serde_json::json!({
            "operation_id": operation_id,
            "expected_config_rev": expected_rev,
            "input": input,
            "digest": digest,
        }),
        expected_config_rev: Some(expected_rev),
    }
}

/// Wire-намерение `subscriptions.*` (ТЗ §3.3): контракт не объявляет
/// operation_id и expected_config_rev — operation_id только в кадре
/// (guard шлюза по паре метод+operation_id), ревизия не передаётся.
pub fn subscription_call_wire(method: &str, params: Value, operation_id: String) -> Intent {
    Intent::Call {
        operation_id,
        method: method.to_string(),
        params,
        expected_config_rev: None,
    }
}

/// Параметры `subscriptions.patch` (ТЗ §3.3): `id` обязателен, остальные
/// поля — только переданные (контракт: name ≤120, interval_hours 1..168,
/// enabled — булев; проверка значений на стороне ядра).
pub fn subscription_patch_params(
    id: &str,
    name: Option<&str>,
    interval_hours: Option<u32>,
    enabled: Option<bool>,
) -> Value {
    let mut params = serde_json::json!({ "id": id });
    if let Some(name) = name {
        params["name"] = serde_json::json!(name);
    }
    if let Some(hours) = interval_hours {
        params["interval_hours"] = serde_json::json!(hours);
    }
    if let Some(enabled) = enabled {
        params["enabled"] = serde_json::json!(enabled);
    }
    params
}

/// Wire-намерение `connection.select` (§3.4): контракт требует
/// operation_id, expected_config_rev, catalog_rev и node_id; mode —
/// необязательный ("manual"/"auto"). Ревизии — из последнего
/// connection.nodes.
pub fn node_select_wire(
    node_id: &str,
    mode: &str,
    nodes_reply: Option<&Value>,
    operation_id: String,
) -> Intent {
    let expected_rev = nodes_reply
        .and_then(|reply| reply["config_rev"].as_u64())
        .unwrap_or(0);
    let catalog_rev = nodes_reply
        .and_then(|reply| reply["catalog_rev"].as_u64())
        .unwrap_or(0);
    Intent::Call {
        operation_id: operation_id.clone(),
        method: "connection.select".to_string(),
        params: serde_json::json!({
            "operation_id": operation_id,
            "expected_config_rev": expected_rev,
            "catalog_rev": catalog_rev,
            "node_id": node_id,
            "mode": mode,
        }),
        expected_config_rev: Some(expected_rev),
    }
}

/// Wire-намерение `connection.node_test` start (§3.4): контракт требует
/// operation_id; action "start", kind "both"; `node_id` — только для
/// одного узла. expected_config_rev в params нет.
pub fn node_test_start_wire(node_id: Option<&str>, operation_id: String) -> Intent {
    let mut params = serde_json::json!({
        "operation_id": operation_id,
        "action": "start",
        "kind": "both",
    });
    if let Some(node_id) = node_id {
        params["node_id"] = serde_json::json!(node_id);
    }
    Intent::Call {
        operation_id,
        method: "connection.node_test".to_string(),
        params,
        expected_config_rev: None,
    }
}

/// Wire-намерение `connection.node_test` status/cancel (§3.4): тот же
/// operation_id и только action; node_id/kind не нужны.
pub fn node_test_action_wire(action: &str, operation_id: String) -> Intent {
    Intent::Call {
        operation_id: operation_id.clone(),
        method: "connection.node_test".to_string(),
        params: serde_json::json!({ "operation_id": operation_id, "action": action }),
        expected_config_rev: None,
    }
}

/// Wire-намерение `connection.restart` (§3.4): operation_id и
/// expected_config_rev — свежий config_rev из connection.nodes.
pub fn node_restart_wire(nodes_reply: Option<&Value>, operation_id: String) -> Intent {
    let expected_rev = nodes_reply
        .and_then(|reply| reply["config_rev"].as_u64())
        .unwrap_or(0);
    Intent::Call {
        operation_id: operation_id.clone(),
        method: "connection.restart".to_string(),
        params: serde_json::json!({
            "operation_id": operation_id,
            "expected_config_rev": expected_rev,
        }),
        expected_config_rev: Some(expected_rev),
    }
}

/// Текст ошибки для заметок экрана 06 (§3.4): Busy/OutcomeUnknown — свои
/// формулировки; Failed — текст ядра; Denied — причина шлюза.
pub fn outcome_error_text(outcome: &Outcome) -> String {
    match outcome {
        Outcome::Applied { .. } => String::new(),
        Outcome::Busy => "Ядро занято — повторите позже".to_string(),
        Outcome::StaleRevision { .. } => "Данные устарели — список обновлён".to_string(),
        Outcome::OutcomeUnknown { .. } => "Итог неизвестен — состояние сверяется".to_string(),
        Outcome::Failed { message, .. } => message.clone(),
        Outcome::Denied { reason } => format!("Отклонено: {reason}"),
    }
}

/// Экран 06 (§3.4): Ack `connection.select` — успех: тумблер по режиму,
/// узлы и состояние перечитаны; deferred — плашка перезапуска с именем
/// узла; ошибка — заметка и перечитывание узлов.
pub fn node_select_ack(shared: &mut Shared, outcome: &Outcome) {
    match outcome {
        Outcome::Applied { value } => {
            shared.screen06_auto = shared.screen06_select_mode == "auto";
            shared.screen06_check_note = String::new();
            shared.screen06_check_note_is_error = false;
            if value["deferred"].as_bool().unwrap_or(false) {
                let node_id = value["node_id"].as_str().unwrap_or_default();
                let name = model::screen06_node_name(
                    shared.data.get("connection.nodes").as_ref(),
                    node_id,
                );
                shared.screen06_restart_reason = format!(
                    "Выбран узел «{name}». Сеанс работает на прежнем узле; \
                     новый применится после перезапуска."
                );
                shared.screen06_restart_dismissed = false;
            } else {
                shared.screen06_restart_reason = String::new();
            }
            shared
                .queue
                .push_back(QueuedIntent::Query("connection.nodes".to_string()));
            shared
                .queue
                .push_back(QueuedIntent::Query("state.get".to_string()));
        }
        other => {
            shared.screen06_check_note = outcome_error_text(other);
            shared.screen06_check_note_is_error = true;
            shared
                .queue
                .push_back(QueuedIntent::Query("connection.nodes".to_string()));
        }
    }
}

/// Экран 06 (§3.4): Ack `connection.node_test` — running: busy и прогресс;
/// done/cancelled: операция закрыта, узлы и состояние перечитаны; ошибка —
/// заметка (FEATURE_UNAVAILABLE — «ядро не поддерживает»). После любого
/// ответа перечитываются узлы (checks обновляются).
pub fn node_test_ack(shared: &mut Shared, outcome: &Outcome) {
    match outcome {
        Outcome::Applied { value } => {
            let state = value["state"].as_str().unwrap_or_default();
            match state {
                "running" => {
                    shared.screen06_check_busy = true;
                    shared.screen06_check_progress = format!(
                        "Проверка: {} из {}",
                        value["done"].as_u64().unwrap_or(0),
                        value["total"].as_u64().unwrap_or(0)
                    );
                }
                "done" | "cancelled" => {
                    shared.screen06_check_busy = false;
                    shared.screen06_check_op = None;
                    shared.screen06_check_poll_at = None;
                    shared.screen06_check_progress = String::new();
                    shared.screen06_check_note = if state == "cancelled" {
                        "Проверка отменена".to_string()
                    } else {
                        String::new()
                    };
                    shared.screen06_check_note_is_error = false;
                    shared
                        .queue
                        .push_back(QueuedIntent::Query("state.get".to_string()));
                }
                _ => {}
            }
            shared
                .queue
                .push_back(QueuedIntent::Query("connection.nodes".to_string()));
        }
        other => {
            shared.screen06_check_busy = false;
            shared.screen06_check_op = None;
            shared.screen06_check_poll_at = None;
            shared.screen06_check_progress = String::new();
            shared.screen06_check_note = match other {
                Outcome::Failed { kind, .. } if kind == "FEATURE_UNAVAILABLE" => {
                    "Проверка узлов недоступна: ядро не поддерживает".to_string()
                }
                _ => outcome_error_text(other),
            };
            shared.screen06_check_note_is_error = true;
            shared
                .queue
                .push_back(QueuedIntent::Query("connection.nodes".to_string()));
        }
    }
}

/// Экран 06 (§3.4): Ack `connection.restart` — успех: плашка снята,
/// состояние и узлы перечитаны; ошибка — заметка.
pub fn node_restart_ack(shared: &mut Shared, outcome: &Outcome) {
    match outcome {
        Outcome::Applied { .. } => {
            shared.screen06_restart_reason = String::new();
            shared.screen06_restart_dismissed = false;
            shared
                .queue
                .push_back(QueuedIntent::Query("state.get".to_string()));
            shared
                .queue
                .push_back(QueuedIntent::Query("connection.nodes".to_string()));
        }
        other => {
            shared.screen06_check_note = outcome_error_text(other);
            shared.screen06_check_note_is_error = true;
        }
    }
}

/// Wire-намерение `routing.respond` (ТЗ R32): действие, токен решения и
/// ревизия на момент открытия окна.
pub fn respond_wire(
    action: model::VpnAction,
    token: &str,
    expected_config_rev: u64,
    operation_id: String,
) -> Intent {
    Intent::RespondAction {
        operation_id,
        action: match action {
            model::VpnAction::AllowOnce => RespondAction::AllowOnce,
            model::VpnAction::ChangeProfile => RespondAction::ChangeProfile,
            model::VpnAction::Ignore => RespondAction::Ignore,
        },
        token: Some(token.to_string()),
        patch: None,
        expected_config_rev: Some(expected_config_rev),
    }
}

/// Применить Ack `StopSession` к состоянию диалога выхода (ТЗ R30): только
/// когда диалог открыт и ждёт подтверждения (`Stopping`) — `Applied` закрывает
/// диалог и запрашивает выход приложения; иное — `StopFailed`, диалог
/// остаётся открытым.
pub fn apply_stop_ack(shared: &mut Shared, outcome: &Outcome) {
    if shared.exit.phase != model::ExitPhase::Stopping {
        return;
    }
    match outcome {
        Outcome::Applied { .. } => {
            model::exit_ack_applied(&mut shared.exit);
            shared.quit_pending = true;
        }
        _ => model::exit_ack_failed(&mut shared.exit),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn backoff_grows_and_caps_at_five_seconds() {
        assert_eq!(backoff(0), Duration::from_millis(500));
        assert_eq!(backoff(1), Duration::from_millis(1000));
        assert_eq!(backoff(2), Duration::from_millis(2000));
        assert_eq!(backoff(3), Duration::from_millis(4000));
        assert_eq!(backoff(4), Duration::from_millis(5000));
        assert_eq!(backoff(50), Duration::from_millis(5000));
    }

    #[test]
    fn session_id_from_pipe_name() {
        assert_eq!(
            session_id(Some(r"\\.\pipe\bypass-tray-ui-7")),
            7,
            "хвост имени канала — сеанс"
        );
        assert_eq!(session_id(None), current_session_id());
    }

    #[test]
    fn shared_model_without_snapshot_is_empty_state() {
        let shared = Shared::new();
        let ui_model = shared.ui_model();
        assert_eq!(ui_model.banner_text, "Нет связи с треем");
        assert_eq!(ui_model.session_chip, "Нет данных");
        assert!(ui_model.profiles.is_empty());
    }

    /// Id запроса: счётчик + время; уникальны даже в пределах одной миллисекунды.
    #[test]
    fn query_ids_unique_and_formatted() {
        let counter = AtomicU64::new(0);
        let mut ids: Vec<String> = Vec::new();
        for _ in 0..1000 {
            ids.push(query_id(&counter));
        }
        let unique: Vec<&String> = ids.iter().collect();
        let mut dedup = unique.clone();
        dedup.dedup();
        assert_eq!(dedup.len(), 1000, "id уникальны");
        for id in &ids {
            assert!(id.starts_with("q-"), "формат id: {id}");
            let parts: Vec<&str> = id.split('-').collect();
            assert_eq!(parts.len(), 3, "три части: {id}");
            assert!(parts[2].parse::<u128>().is_ok(), "время в мс: {id}");
        }
    }

    /// R-D5/R-D3/R-D3-fix2/§3.3: стартовый набор чтений содержит
    /// profiles.list (имена профилей приходят из ядра), connection.nodes
    /// (узлы экрана 06), state.get (активный узел экрана 01) и
    /// subscriptions.list (блок подписки экрана 06).
    #[test]
    fn initial_queries_include_profiles_list() {
        assert!(initial_queries().contains(&"profiles.list"));
        assert!(initial_queries().contains(&"core.hello"));
        assert!(initial_queries().contains(&"routing.state"));
        assert!(initial_queries().contains(&"modules.list"));
        assert!(initial_queries().contains(&"connection.nodes"));
        assert!(initial_queries().contains(&"state.get"));
        assert!(initial_queries().contains(&"subscriptions.list"));
    }

    /// Кэш данных в Shared: модель берёт core_version из core.hello.
    #[test]
    fn shared_data_flows_into_model() {
        let mut shared = Shared::new();
        shared.snapshot = Some(serde_json::json!({
            "seq": 1, "link": "connected", "session": "stopped", "stale": false,
            "config_rev": 3, "profile": {"id": null, "name": null, "active": false},
        }));
        shared.data.set(
            "core.hello",
            Ok(serde_json::json!({"core_version": "1.2.3"})),
        );
        let ui_model = shared.ui_model();
        assert_eq!(ui_model.core_version, "1.2.3");
        // Без данных — как раньше: версия пуста.
        let mut empty = Shared::new();
        empty.snapshot = shared.snapshot.clone();
        assert_eq!(empty.ui_model().core_version, "");
    }

    /// Диалог выхода (ТЗ R30): стоп + Ack Applied → диалог закрыт, выход
    /// запрошен; ошибка → StopFailed, диалог открыт, выхода нет.
    #[test]
    fn stop_ack_applied_closes_exit_dialog() {
        let mut shared = Shared::new();
        shared.exit = model::exit_open();
        assert!(model::exit_stop_and_exit(&mut shared.exit));
        apply_stop_ack(&mut shared, &Outcome::Applied { value: Value::Null });
        assert!(!shared.exit.open);
        assert!(shared.quit_pending);
    }

    #[test]
    fn stop_ack_failed_keeps_exit_dialog_open() {
        let mut shared = Shared::new();
        shared.exit = model::exit_open();
        model::exit_stop_and_exit(&mut shared.exit);
        apply_stop_ack(
            &mut shared,
            &Outcome::Failed {
                kind: "timeout".to_string(),
                message: "ядро не ответило".to_string(),
            },
        );
        assert!(shared.exit.open);
        assert_eq!(shared.exit.phase, model::ExitPhase::StopFailed);
        assert_eq!(shared.exit.message, model::EXIT_STOP_NOT_CONFIRMED);
        assert!(!shared.quit_pending);
    }

    /// «Повторить» (ТЗ R31) сбрасывает backoff: флаг `reconnect_reset`
    /// обрывает ожидание, счётчик попыток обнуляется; без флага — полный
    /// backoff и рост счётчика.
    #[test]
    fn reconnect_reset_shortens_backoff() {
        let runtime = tokio::runtime::Builder::new_current_thread()
            .enable_time()
            .build()
            .unwrap();
        let shared = Arc::new(Mutex::new(Shared::new()));
        shared.lock().unwrap().reconnect_reset = true;
        let attempt = runtime.block_on(wait_backoff(&shared, 3));
        assert_eq!(attempt, 0, "сброс обнуляет счётчик");
        assert!(!shared.lock().unwrap().reconnect_reset, "флаг снят");
        let shared = Arc::new(Mutex::new(Shared::new()));
        let attempt = runtime.block_on(wait_backoff(&shared, 0));
        assert_eq!(attempt, 1, "без сброса — рост счётчика");
    }

    /// Ack StopSession вне фазы Stopping (диалог закрыт или не ждёт) —
    /// без эффекта: выход не запрашивается.
    #[test]
    fn stop_ack_ignored_outside_stopping() {
        let mut shared = Shared::new();
        apply_stop_ack(&mut shared, &Outcome::Applied { value: Value::Null });
        assert!(!shared.quit_pending);
        shared.exit = model::exit_open();
        apply_stop_ack(&mut shared, &Outcome::Applied { value: Value::Null });
        assert!(
            !shared.quit_pending,
            "Ack без фазы Stopping не закрывает диалог"
        );
        assert!(shared.exit.open);
    }

    /// Wire-намерение `routes.apply` (ТЗ R41): метод, operation_id и
    /// ревизия в кадре и в params; ключей `path`/`on` в params нет —
    /// контракт объявляет только operation_id и expected_config_rev.
    #[test]
    fn routes_apply_wire_carries_operation_id_and_rev() {
        let intent = routes_wire(12, "op-9".to_string());
        let value = serde_json::to_value(&intent).unwrap();
        assert_eq!(value["type"], "Call");
        assert_eq!(value["method"], "routes.apply");
        assert_eq!(value["operation_id"], "op-9");
        assert_eq!(value["expected_config_rev"], 12);
        assert_eq!(value["params"]["operation_id"], "op-9");
        assert_eq!(value["params"]["expected_config_rev"], 12);
        assert!(value["params"].get("path").is_none());
        assert!(value["params"].get("on").is_none());
    }

    /// Wire-намерение `transfer.restore` (ТЗ R45): метод, `import_id`,
    /// operation_id и ревизия в кадре.
    #[test]
    fn transfer_restore_wire_carries_import_id_and_rev() {
        let intent = transfer_restore_wire("op-import", 12, "op-9".to_string());
        let value = serde_json::to_value(&intent).unwrap();
        assert_eq!(value["type"], "Call");
        assert_eq!(value["method"], "transfer.restore");
        assert_eq!(value["operation_id"], "op-9");
        assert_eq!(value["expected_config_rev"], 12);
        assert_eq!(value["params"]["operation_id"], "op-9");
        assert_eq!(value["params"]["expected_config_rev"], 12);
        assert_eq!(value["params"]["import_id"], "op-import");
    }

    /// Wire-намерение `connection.import.commit` (ТЗ P0-g): метод и ключи
    /// params — ровно operation_id, expected_config_rev, `input` и
    /// `digest`; ревизия в params и в кадре совпадает.
    #[test]
    fn import_commit_wire_carries_contract_params() {
        let intent = import_commit_wire(
            "vless://example".to_string(),
            "d34db".to_string(),
            12,
            "op-9".to_string(),
        );
        let value = serde_json::to_value(&intent).unwrap();
        assert_eq!(value["type"], "Call");
        assert_eq!(value["method"], "connection.import.commit");
        assert_eq!(value["operation_id"], "op-9");
        let mut keys: Vec<&str> = value["params"]
            .as_object()
            .unwrap()
            .keys()
            .map(String::as_str)
            .collect();
        keys.sort();
        assert_eq!(
            keys,
            ["digest", "expected_config_rev", "input", "operation_id"]
        );
        assert_eq!(value["params"]["operation_id"], "op-9");
        assert_eq!(value["params"]["input"], "vless://example");
        assert_eq!(value["params"]["digest"], "d34db");
        assert_eq!(
            value["params"]["expected_config_rev"], value["expected_config_rev"],
            "ревизия в params и в кадре совпадает"
        );
    }

    /// Чтение `connection.import.preview` (ТЗ P0-g): в `client.send_query`
    /// уходят ровно параметры `{"input": ...}` — других ключей нет
    /// (контракт объявляет только `input`).
    #[test]
    fn import_preview_query_carries_input_only() {
        let params = import_preview_params("vless://example");
        let keys: Vec<&str> = params
            .as_object()
            .unwrap()
            .keys()
            .map(String::as_str)
            .collect();
        assert_eq!(keys, ["input"]);
        assert_eq!(params["input"], "vless://example");
    }

    /// Wire `subscriptions.*` (ТЗ §3.3): метод и `id` в params,
    /// operation_id только в кадре, ревизии нет (контракт их не объявляет).
    #[test]
    fn subscription_wires_carry_id_without_revision() {
        let refresh = subscription_call_wire(
            "subscriptions.refresh",
            serde_json::json!({ "id": "sub-1" }),
            "op-9".to_string(),
        );
        let value = serde_json::to_value(&refresh).unwrap();
        assert_eq!(value["type"], "Call");
        assert_eq!(value["method"], "subscriptions.refresh");
        assert_eq!(value["operation_id"], "op-9");
        assert_eq!(value["params"]["id"], "sub-1");
        // Ревизия не передаётся (null в кадре — Option без значения).
        assert!(value["expected_config_rev"].is_null());
        let remove = subscription_call_wire(
            "subscriptions.remove",
            serde_json::json!({ "id": "sub-1" }),
            "op-9".to_string(),
        );
        let value = serde_json::to_value(&remove).unwrap();
        assert_eq!(value["method"], "subscriptions.remove");
        assert_eq!(value["params"]["id"], "sub-1");
    }

    /// Параметры `subscriptions.patch` (ТЗ §3.3): `id` обязателен; имя,
    /// интервал и включённость — только переданные поля.
    #[test]
    fn subscription_patch_params_only_given_fields() {
        let only_id = subscription_patch_params("sub-1", None, None, None);
        let mut keys: Vec<&str> = only_id
            .as_object()
            .unwrap()
            .keys()
            .map(String::as_str)
            .collect();
        keys.sort();
        assert_eq!(keys, ["id"]);
        let params = subscription_patch_params("sub-1", Some("Имя"), Some(24), None);
        let mut keys: Vec<&str> = params
            .as_object()
            .unwrap()
            .keys()
            .map(String::as_str)
            .collect();
        keys.sort();
        assert_eq!(keys, ["id", "interval_hours", "name"]);
        assert_eq!(params["name"], "Имя");
        assert_eq!(params["interval_hours"], 24);
        let params = subscription_patch_params("sub-1", None, None, Some(false));
        let mut keys: Vec<&str> = params
            .as_object()
            .unwrap()
            .keys()
            .map(String::as_str)
            .collect();
        keys.sort();
        assert_eq!(keys, ["enabled", "id"]);
        assert_eq!(params["enabled"], false);
    }

    /// Wire-намерение `routing.respond` (ТЗ R32): тип, действие, токен и
    /// ревизия в кадре.
    #[test]
    fn respond_action_wire_carries_token_and_rev() {
        let intent = respond_wire(
            model::VpnAction::AllowOnce,
            "fixture-token",
            12,
            "op-1".to_string(),
        );
        let value = serde_json::to_value(&intent).unwrap();
        assert_eq!(value["type"], "RespondAction");
        assert_eq!(value["action"], "allow_once");
        assert_eq!(value["token"], "fixture-token");
        assert_eq!(value["expected_config_rev"], 12);
        assert_eq!(value["operation_id"], "op-1");
    }

    /// Wire `connection.select` (§3.4): метод, operation_id, ревизии и
    /// node_id/mode в params; ревизия в кадре совпадает с params.
    #[test]
    fn node_select_wire_carries_contract_params() {
        let nodes = serde_json::json!({"catalog_rev": 4, "config_rev": 12});
        for mode in ["manual", "auto"] {
            let intent = node_select_wire("n1", mode, Some(&nodes), "op-9".to_string());
            let value = serde_json::to_value(&intent).unwrap();
            assert_eq!(value["type"], "Call");
            assert_eq!(value["method"], "connection.select");
            assert_eq!(value["operation_id"], "op-9");
            assert!(!value["operation_id"].as_str().unwrap().is_empty());
            assert_eq!(value["params"]["operation_id"], "op-9");
            assert_eq!(value["params"]["expected_config_rev"], 12);
            assert_eq!(value["params"]["catalog_rev"], 4);
            assert_eq!(value["params"]["node_id"], "n1");
            assert_eq!(value["params"]["mode"], mode);
            assert_eq!(value["expected_config_rev"], 12);
        }
    }

    /// Wire `connection.node_test` start (§3.4): один узел — kind "both"
    /// и node_id; все узлы — без node_id; ревизия не передаётся.
    #[test]
    fn node_test_start_wire_single_and_all() {
        let single = node_test_start_wire(Some("n1"), "op-1".to_string());
        let value = serde_json::to_value(&single).unwrap();
        assert_eq!(value["method"], "connection.node_test");
        assert_eq!(value["params"]["action"], "start");
        assert_eq!(value["params"]["kind"], "both");
        assert_eq!(value["params"]["node_id"], "n1");
        assert!(value["expected_config_rev"].is_null());
        let all = node_test_start_wire(None, "op-2".to_string());
        let value = serde_json::to_value(&all).unwrap();
        assert!(value["params"].get("node_id").is_none());
    }

    /// Wire `connection.node_test` status/cancel (§3.4): тот же
    /// operation_id и только action; node_id нет.
    #[test]
    fn node_test_action_wires_status_cancel() {
        let status = node_test_action_wire("status", "op-7".to_string());
        let value = serde_json::to_value(&status).unwrap();
        assert_eq!(value["method"], "connection.node_test");
        assert_eq!(value["operation_id"], "op-7");
        assert_eq!(value["params"]["operation_id"], "op-7");
        assert_eq!(value["params"]["action"], "status");
        assert!(value["params"].get("node_id").is_none());
        let cancel = node_test_action_wire("cancel", "op-7".to_string());
        let value = serde_json::to_value(&cancel).unwrap();
        assert_eq!(value["params"]["action"], "cancel");
    }

    /// Wire `connection.restart` (§3.4): operation_id и свежая ревизия из
    /// connection.nodes в params и в кадре.
    #[test]
    fn node_restart_wire_carries_fresh_revision() {
        let nodes = serde_json::json!({"config_rev": 13});
        let intent = node_restart_wire(Some(&nodes), "op-9".to_string());
        let value = serde_json::to_value(&intent).unwrap();
        assert_eq!(value["method"], "connection.restart");
        assert_eq!(value["params"]["operation_id"], "op-9");
        assert_eq!(value["params"]["expected_config_rev"], 13);
        assert_eq!(value["expected_config_rev"], 13);
    }

    /// §3.4: node_test running — busy и прогресс; done — busy снят,
    /// операция закрыта, в очереди connection.nodes и state.get.
    #[test]
    fn node_test_ack_running_then_done() {
        let mut shared = Shared::new();
        node_test_ack(
            &mut shared,
            &Outcome::Applied {
                value: serde_json::json!({"operation_id": "op-1", "state": "running",
                                          "total": 12, "done": 3, "results": []}),
            },
        );
        assert!(shared.screen06_check_busy);
        assert_eq!(shared.screen06_check_progress, "Проверка: 3 из 12");
        node_test_ack(
            &mut shared,
            &Outcome::Applied {
                value: serde_json::json!({"operation_id": "op-1", "state": "done",
                                          "total": 12, "done": 12, "results": []}),
            },
        );
        assert!(!shared.screen06_check_busy);
        assert!(shared.screen06_check_op.is_none());
        assert_eq!(shared.screen06_check_progress, "");
        let queries: Vec<String> = shared
            .queue
            .iter()
            .filter_map(|intent| {
                if let QueuedIntent::Query(method) = intent {
                    Some(method.clone())
                } else {
                    None
                }
            })
            .collect();
        assert!(queries.contains(&"connection.nodes".to_string()));
        assert!(queries.contains(&"state.get".to_string()));
    }

    /// §3.4: node_test cancelled — заметка «Проверка отменена», busy снят.
    #[test]
    fn node_test_ack_cancelled_note() {
        let mut shared = Shared::new();
        shared.screen06_check_busy = true;
        node_test_ack(
            &mut shared,
            &Outcome::Applied {
                value: serde_json::json!({"state": "cancelled", "total": 3, "done": 1, "results": []}),
            },
        );
        assert!(!shared.screen06_check_busy);
        assert_eq!(shared.screen06_check_note, "Проверка отменена");
    }

    /// §3.4: ошибка node_test — busy снят, операция закрыта;
    /// FEATURE_UNAVAILABLE — «ядро не поддерживает».
    #[test]
    fn node_test_ack_error_note() {
        let mut shared = Shared::new();
        shared.screen06_check_busy = true;
        node_test_ack(
            &mut shared,
            &Outcome::Failed {
                kind: "FEATURE_UNAVAILABLE".to_string(),
                message: "проба не подключена".to_string(),
            },
        );
        assert!(!shared.screen06_check_busy);
        assert!(shared.screen06_check_op.is_none());
        assert_eq!(
            shared.screen06_check_note,
            "Проверка узлов недоступна: ядро не поддерживает"
        );
        assert!(shared.screen06_check_note_is_error);
    }

    /// §3.4: select deferred — плашка перезапуска с именем узла из
    /// connection.nodes; режим auto ставит screen06_auto.
    #[test]
    fn node_select_ack_deferred_sets_restart_reason() {
        let mut shared = Shared::new();
        shared.screen06_select_mode = "auto".to_string();
        shared.data.set(
            "connection.nodes",
            Ok(serde_json::json!({"nodes": [{"id": "n2", "name": "Хельсинки"}]})),
        );
        node_select_ack(
            &mut shared,
            &Outcome::Applied {
                value: serde_json::json!({"operation_id": "op-1", "node_id": "n2",
                                          "config_rev": 12, "catalog_rev": 4,
                                          "deferred": true, "previous_node": "n1",
                                          "applied_node": "n1", "pending_node": "n2"}),
            },
        );
        assert!(shared.screen06_auto);
        assert_eq!(
            shared.screen06_restart_reason,
            "Выбран узел «Хельсинки». Сеанс работает на прежнем узле; \
             новый применится после перезапуска."
        );
        assert!(!shared.screen06_restart_dismissed);
    }

    /// §3.4: select без deferred — причина пуста; режим manual снимает
    /// screen06_auto.
    #[test]
    fn node_select_ack_applied_clears_reason() {
        let mut shared = Shared::new();
        shared.screen06_select_mode = "manual".to_string();
        shared.screen06_auto = true;
        node_select_ack(
            &mut shared,
            &Outcome::Applied {
                value: serde_json::json!({"node_id": "n1", "deferred": false,
                                          "applied_node": "n1"}),
            },
        );
        assert!(!shared.screen06_auto);
        assert_eq!(shared.screen06_restart_reason, "");
    }

    /// §3.4: select STALE_REVISION — заметка «Данные устарели — список
    /// обновлён» и connection.nodes в очереди.
    #[test]
    fn node_select_ack_stale_note() {
        let mut shared = Shared::new();
        node_select_ack(
            &mut shared,
            &Outcome::StaleRevision {
                config_rev: Some(12),
            },
        );
        assert_eq!(
            shared.screen06_check_note,
            "Данные устарели — список обновлён"
        );
        assert!(shared.screen06_check_note_is_error);
        assert!(shared.queue.iter().any(
            |intent| matches!(intent, QueuedIntent::Query(method) if method == "connection.nodes")
        ));
    }

    /// §3.4: restart ok — причина пуста, dismissed снят, в очереди
    /// state.get и connection.nodes.
    #[test]
    fn node_restart_ack_clears_reason() {
        let mut shared = Shared::new();
        shared.screen06_restart_reason = "причина".to_string();
        shared.screen06_restart_dismissed = true;
        node_restart_ack(
            &mut shared,
            &Outcome::Applied {
                value: serde_json::json!({}),
            },
        );
        assert_eq!(shared.screen06_restart_reason, "");
        assert!(!shared.screen06_restart_dismissed);
        let queries: Vec<String> = shared
            .queue
            .iter()
            .filter_map(|intent| {
                if let QueuedIntent::Query(method) = intent {
                    Some(method.clone())
                } else {
                    None
                }
            })
            .collect();
        assert!(queries.contains(&"state.get".to_string()));
        assert!(queries.contains(&"connection.nodes".to_string()));
    }

    /// §3.4: ошибка restart — заметка с текстом, плашка не снята.
    #[test]
    fn node_restart_ack_error_note() {
        let mut shared = Shared::new();
        shared.screen06_restart_reason = "причина".to_string();
        node_restart_ack(
            &mut shared,
            &Outcome::Failed {
                kind: "BUSY".to_string(),
                message: "ядро занято".to_string(),
            },
        );
        assert_eq!(shared.screen06_check_note, "ядро занято");
        assert!(shared.screen06_check_note_is_error);
        assert_eq!(shared.screen06_restart_reason, "причина");
    }

    /// Экран 36 (ТЗ R32): Ack `Applied` закрывает окно решения; окно
    /// закрыто — ack игнорируется (повторный ack не ставит тост/переход).
    #[test]
    fn respond_ack_applied_closes_prompt() {
        let mut shared = Shared::new();
        model::vpn_prompt_event(
            &mut shared,
            &serde_json::json!({"token": "fixture-token", "network": "n", "config_rev": 12,
                                "generation": "g", "deadline_secs": 102,
                                "allowed_actions": ["allow_once"]}),
        );
        assert!(model::vpn_prompt_respond(
            &mut shared.vpn_prompt,
            model::VpnAction::AllowOnce
        ));
        model::vpn_prompt_ack(&mut shared, &Outcome::Applied { value: Value::Null });
        assert!(!shared.vpn_prompt.open);
        assert_eq!(shared.toast, model::VPN_ALLOW_ONCE_TOAST);
        // Повторный ack при закрытом окне — без эффекта.
        shared.toast = "старый".to_string();
        model::vpn_prompt_ack(&mut shared, &Outcome::Applied { value: Value::Null });
        assert_eq!(shared.toast, "старый");
    }
}
