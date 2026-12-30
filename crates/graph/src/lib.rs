//! Граф как отдельный проверяемый модуль (P5): ответ ядра
//! (`connections.list`, нормализованные записи потоков) превращается в
//! единую модель для графа, таблицы и деталей.
//!
//! Чистая библиотека: без Slint, файлов, сети, IPC и таймеров;
//! `#![forbid(unsafe_code)]`. Поток данных: [`parse_snapshot_csv`] →
//! [`normalize`] → [`Ingest::apply`] → [`aggregate`] / [`build_graph`] →
//! [`hit_test`] / [`select`] / [`describe`].
//!
//! Единицы и соглашение: байты — накопленные счётчики, скорости — Мбит/с
//! (`Δбайт × 8 / Δсекунд / 1 000 000`); интервал снимков задаёт ядро;
//! ключ группировки — сервис, без сервиса — назначение. Формат
//! `connections.list` в контракте ядра не описан — нормализация принимает
//! соглашение UI (как R35 `apps/ui/src/traffic.rs`); см. `docs/core-gaps.md`.

#![forbid(unsafe_code)]

pub mod aggregate;
pub mod csv;
pub mod geometry;
pub mod ingest;
pub mod model;

pub use aggregate::{aggregate, sums_match};
pub use csv::{
    CsvError, ExpectedCsv, ExpectedRow, normalize, parse_expected_csv, parse_snapshot_csv,
};
pub use geometry::{Hit, HitKind, OTHERS_GROUP, build_graph, hit_test, select};
pub use ingest::{
    HISTORY_LIMIT, Ingest, IngestResult, IngestStatus, Removed, SpeedPoint, SubscriptionCounter,
    history_stats,
};
pub use model::{
    DesiredPolicy, Details, FlowRecord, FlowView, PathKind, SnapshotId, SourceState, Totals,
    describe, display_target, format_mbps, format_mbps_opt, totals,
};

/// Строка ответа ядра до нормализации (одна запись `connections.list`).
#[derive(Debug, Clone, PartialEq)]
pub struct RawRow {
    pub id: String,
    pub target: String,
    pub service: Option<String>,
    pub path: String,
    pub rx_bytes: u64,
    pub tx_bytes: u64,
    /// Готовая скорость из записи (Мбит/с): не дифференцируется повторно.
    pub rx_mbps_in: Option<f64>,
    pub tx_mbps_in: Option<f64>,
    /// Путь из правила профиля (желаемая политика); пусто — нет.
    pub desired_path: Option<String>,
}

/// Снимок ответа ядра: идентификатор и строки.
#[derive(Debug, Clone, PartialEq)]
pub struct RawSnapshot {
    pub generation: u64,
    pub seq: u64,
    pub ts_ms: i64,
    pub rows: Vec<RawRow>,
}

/// Группа потоков для таблицы и графа (ключ — сервис или назначение).
#[derive(Debug, Clone, PartialEq)]
pub struct GroupView {
    pub key: String,
    pub label: String,
    pub flows: Vec<FlowView>,
    pub rx_mbps: f64,
    pub tx_mbps: f64,
    pub count: usize,
}

/// Точка геометрии (DIP).
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct Anchor {
    pub x: f64,
    pub y: f64,
}

/// Семантика линии: активная — solid, плануемая (желаемая политика) —
/// dashed, резерв — резерв.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum LineKind {
    Active,
    Reserve,
    Planned,
}

/// Линия графа от источника к цели.
#[derive(Debug, Clone, PartialEq)]
pub struct GraphLine {
    pub id: String,
    pub from: Anchor,
    pub to: Anchor,
    pub kind: LineKind,
    pub rx_mbps: Option<f64>,
    pub tx_mbps: Option<f64>,
    pub selected: bool,
}

/// Модель графа: данные и свёртка «Других»; геометрия — в [`Anchor`].
#[derive(Debug, Clone, PartialEq)]
pub struct GraphModel {
    pub source: SourceState,
    pub lines: Vec<GraphLine>,
    pub hidden_count: usize,
    pub hidden_rx_mbps: f64,
    pub hidden_tx_mbps: f64,
    /// Скрытые потоки группы «Другие» (для [`geometry::GraphModel::expand_group`]).
    pub hidden_flows: Vec<FlowView>,
    pub totals: Totals,
}
