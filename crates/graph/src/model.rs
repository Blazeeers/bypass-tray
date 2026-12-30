//! Модель данных графа: нормализованные записи, единый [`FlowView`],
//! ключ группировки и показатели для отображения.
//!
//! Единицы: `rx_bytes`/`tx_bytes` — накопленные байты с начала потока;
//! скорости в [`FlowView`] — Мбит/с (фактические секунды, формула в
//! [`crate::ingest`]). Направление: rx — приём, tx — отправка.
//! Отсутствие данных — `None`/`measured = false`, никогда не ноль.

/// Фактический путь потока из ответа ядра. Неизвестный строковый путь
/// сохраняется как [`PathKind::Other`] и никогда не превращается в VPN
/// по догадке (без вывода по домену, подстроке или произвольному тегу).
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum PathKind {
    Direct,
    Dpi,
    Vpn,
    Tgws,
    Other(String),
}

impl PathKind {
    /// Разбор тега пути из строки ответа. Известные теги: `direct`, `dpi`,
    /// `vpn`, `tgws`/`telegram`; всё остальное — [`PathKind::Other`] с
    /// исходной строкой (включая пустую).
    pub fn parse(raw: &str) -> PathKind {
        match raw.trim().to_ascii_lowercase().as_str() {
            "direct" => PathKind::Direct,
            "dpi" => PathKind::Dpi,
            "vpn" => PathKind::Vpn,
            "tgws" | "telegram" => PathKind::Tgws,
            _ => PathKind::Other(raw.trim().to_string()),
        }
    }

    /// Читаемое имя пути для панели и деталей.
    pub fn label(&self) -> String {
        match self {
            PathKind::Direct => "Напрямую".to_string(),
            PathKind::Dpi => "Обход DPI".to_string(),
            PathKind::Vpn => "VPN".to_string(),
            PathKind::Tgws => "Мост Telegram".to_string(),
            PathKind::Other(tag) if tag.is_empty() => "Путь неизвестен".to_string(),
            PathKind::Other(tag) => format!("Другое: {tag}"),
        }
    }
}

/// Состояние источника графа. «Нет доступа к ядру» и «нет соединений» —
/// два разных состояния (G01); ни одно не рисует активных линий.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SourceState {
    NoCoreAccess,
    NoConnections,
    Ready,
}

/// Идентификатор снимка: поколение растёт при разрыве, `seq` — номер
/// ответа внутри поколения.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct SnapshotId {
    pub generation: u64,
    pub seq: u64,
    pub ts_ms: i64,
}

/// Одна строка ответа ядра `connections.list` после нормализации.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct FlowRecord {
    pub id: String,
    pub target: String,
    pub service: Option<String>,
    pub path: PathKind,
    pub rx_bytes: u64,
    pub tx_bytes: u64,
    pub ts_ms: i64,
    pub generation: u64,
    pub seq: u64,
}

/// Желаемая политика: путь из правила профиля. Хранится ОТДЕЛЬНО от
/// фактического пути потока и от измеренной скорости.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct DesiredPolicy {
    pub path: Option<PathKind>,
    pub rule: String,
}

/// Единая запись для графа, таблицы и деталей: желаемая политика,
/// фактический путь и измеренные скорости — раздельные поля.
#[derive(Debug, Clone, PartialEq)]
pub struct FlowView {
    pub id: String,
    pub target: String,
    pub service: Option<String>,
    pub desired: Option<DesiredPolicy>,
    pub actual: PathKind,
    pub rx_mbps: Option<f64>,
    pub tx_mbps: Option<f64>,
    pub measured: bool,
}

/// Итоги по набору потоков: сумма только измеренных скоростей.
#[derive(Debug, Clone, Copy, PartialEq, Default)]
pub struct Totals {
    pub rx_mbps: f64,
    pub tx_mbps: f64,
    pub count: usize,
}

/// Сумма измеренных скоростей набора потоков; `None` в сумму не входит.
pub fn totals(items: &[FlowView]) -> Totals {
    let mut acc = Totals::default();
    for item in items {
        acc.rx_mbps += item.rx_mbps.unwrap_or(0.0);
        acc.tx_mbps += item.tx_mbps.unwrap_or(0.0);
        acc.count += 1;
    }
    acc
}

/// Подпись назначения для списка: пустое имя — «Без имени», длинный адрес
/// сокращается (полный — в деталях [`describe`]); Unicode-границы символов
/// не режутся.
pub fn display_target(target: &str) -> String {
    const LIMIT: usize = 40;
    let trimmed = target.trim();
    if trimmed.is_empty() {
        return "Без имени".to_string();
    }
    if trimmed.chars().count() <= LIMIT {
        return trimmed.to_string();
    }
    let mut out: String = trimmed.chars().take(LIMIT - 1).collect();
    out.push('…');
    out
}

/// Округление Мбит/с — ТОЛЬКО здесь (один знак после запятой); в модели
/// скорости хранятся как f64.
pub fn format_mbps(value: f64) -> String {
    format!("{value:.1} Мбит/с")
}

/// [`format_mbps`] для [`Option`]: `None` — «—» (нет данных, не ноль).
pub fn format_mbps_opt(value: Option<f64>) -> String {
    match value {
        Some(value) => format_mbps(value),
        None => "—".to_string(),
    }
}

/// Читаемые детали потока: полный адрес, путь, желаемая политика,
/// скорость или «Нет данных».
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Details {
    pub target: String,
    pub service: String,
    pub path: String,
    pub desired: String,
    pub rx: String,
    pub tx: String,
}

/// Детали потока для панели: полный (несокращённый) адрес и все поля
/// раздельно.
pub fn describe(flow: &FlowView) -> Details {
    Details {
        target: flow.target.trim().to_string(),
        service: flow.service.clone().unwrap_or_else(|| "—".to_string()),
        path: flow.actual.label(),
        desired: match &flow.desired {
            Some(policy) => match &policy.path {
                Some(path) => format!("{} ({})", path.label(), policy.rule),
                None => format!("нет ({})", policy.rule),
            },
            None => "нет".to_string(),
        },
        rx: format_mbps_opt(flow.rx_mbps),
        tx: format_mbps_opt(flow.tx_mbps),
    }
}
