//! Накопитель между снимками: скорости по накопленным байтам, история,
//! удаление пропавших потоков и подписки плиток.
//!
//! Формула: `Мбит/с = Δбайт × 8 / Δсекунд / 1 000 000`, где
//! `Δсекунд = (ts_ms - prev_ts_ms) / 1000`. Направление: rx — приём,
//! tx — отправка. Готовые скорости из записи не дифференцируются
//! повторно. Первый отсчёт, смена поколения, уменьшение счётчика и
//! неположительный интервал — новая база без всплеска (G08). Округление
//! — только в [`crate::model::format_mbps`].

use std::collections::{BTreeMap, BTreeSet};

use crate::csv::normalize;
use crate::model::{DesiredPolicy, FlowRecord, FlowView, PathKind, SnapshotId};
use crate::{RawRow, RawSnapshot};

/// История ограничена: не более [`HISTORY_LIMIT`] точек на поток
/// (старые точки вытесняются); при 1000 потоках память ограничена (G09, G12).
pub const HISTORY_LIMIT: usize = 60;

/// Точка истории: момент снимка и измеренные скорости. Пропуск данных —
/// `None` в поле точки, а не ноль (G12).
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct SpeedPoint {
    pub ts_ms: i64,
    pub rx_mbps: Option<f64>,
    pub tx_mbps: Option<f64>,
}

/// Причина удаления потока из накопителя.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Removed {
    /// Поток пропал из последнего снимка; история не возвращается.
    Gone,
}

/// Результат применения снимка.
#[derive(Debug, Clone, PartialEq)]
pub enum IngestStatus {
    Accepted,
    /// Поздний/дублирующий/старый ответ: проигнорирован полностью (G04).
    Ignored,
}

#[derive(Debug, Clone, PartialEq)]
pub struct IngestResult {
    pub status: IngestStatus,
    pub views: Vec<FlowView>,
    pub removed: Vec<(String, Removed)>,
}

impl IngestResult {
    /// ID удалённых потоков (выделение снимается, в историю не
    /// возвращаются).
    pub fn removed_ids(&self) -> Vec<String> {
        self.removed.iter().map(|(id, _)| id.clone()).collect()
    }
}

#[derive(Debug)]
struct FlowState {
    generation: u64,
    prev_rx: u64,
    prev_tx: u64,
    prev_ts: i64,
    history: Vec<SpeedPoint>,
}

/// Накопитель между снимками: единая функция без глобального состояния.
#[derive(Debug, Default)]
pub struct Ingest {
    flows: BTreeMap<String, FlowState>,
    last: Option<SnapshotId>,
    visible: bool,
    poll_pending: bool,
}

impl Ingest {
    pub fn new() -> Self {
        Self {
            visible: true,
            poll_pending: true,
            ..Self::default()
        }
    }

    /// Видимость источника: при скрытии опрос останавливается, после
    /// возврата — один свежий снимок ([`Ingest::needs_poll`], G10).
    pub fn set_visible(&mut self, visible: bool) {
        if visible && !self.visible {
            self.poll_pending = true;
        }
        self.visible = visible;
    }

    /// Нужен ли опрос: источник виден и снимок с момента возврата ещё не
    /// получен (один незавершённый запрос максимум).
    pub fn needs_poll(&self) -> bool {
        self.visible && self.poll_pending
    }

    /// Последний принятый снимок.
    pub fn last_snapshot(&self) -> Option<SnapshotId> {
        self.last
    }

    /// История потока (не более [`HISTORY_LIMIT`] точек).
    pub fn history(&self, flow_id: &str) -> Option<&[SpeedPoint]> {
        self.flows
            .get(flow_id)
            .map(|state| state.history.as_slice())
    }

    /// Применить снимок: игнорировать поздний/дублирующий (G04), иначе
    /// посчитать скорости, обновить историю и удалить пропавшие потоки.
    pub fn apply(&mut self, snapshot: &RawSnapshot) -> IngestResult {
        let stale = match self.last {
            Some(last) => {
                snapshot.generation < last.generation
                    || (snapshot.generation == last.generation && snapshot.seq <= last.seq)
            }
            None => false,
        };
        if stale {
            return IngestResult {
                status: IngestStatus::Ignored,
                views: Vec::new(),
                removed: Vec::new(),
            };
        }

        let records = normalize(snapshot);
        let mut raw_by_id: BTreeMap<&str, &RawRow> = BTreeMap::new();
        for row in &snapshot.rows {
            raw_by_id.entry(row.id.as_str()).or_insert(row);
        }

        let mut views = Vec::with_capacity(records.len());
        let mut removed = Vec::new();
        for record in &records {
            let raw = raw_by_id.get(record.id.as_str()).copied();
            let state = self
                .flows
                .entry(record.id.clone())
                .or_insert_with(|| FlowState {
                    generation: record.generation,
                    prev_rx: record.rx_bytes,
                    prev_tx: record.tx_bytes,
                    prev_ts: record.ts_ms,
                    history: Vec::new(),
                });
            let (rx_mbps, tx_mbps) = step(state, record, raw);
            if state.history.len() > HISTORY_LIMIT {
                state.history.drain(..state.history.len() - HISTORY_LIMIT);
            }
            views.push(FlowView {
                id: record.id.clone(),
                target: record.target.clone(),
                service: record.service.clone(),
                desired: raw.and_then(|row| {
                    row.desired_path.as_ref().map(|rule| DesiredPolicy {
                        path: Some(PathKind::parse(rule)),
                        rule: rule.clone(),
                    })
                }),
                actual: record.path.clone(),
                rx_mbps,
                tx_mbps,
                measured: rx_mbps.is_some() || tx_mbps.is_some(),
            });
        }

        self.flows.retain(|id, _| {
            let present = records.iter().any(|record| &record.id == id);
            if !present {
                removed.push((id.clone(), Removed::Gone));
            }
            present
        });
        removed.sort_by(|a, b| a.0.cmp(&b.0));

        self.last = Some(SnapshotId {
            generation: snapshot.generation,
            seq: snapshot.seq,
            ts_ms: snapshot.ts_ms,
        });
        if self.visible {
            self.poll_pending = false;
        }
        IngestResult {
            status: IngestStatus::Accepted,
            views,
            removed,
        }
    }
}

/// Точка скорости для записи: готовая скорость из записи либо дельта
/// байт; новая база (первый отсчёт/смена поколения/сброс/Δt ≤ 0) — без
/// значения и без всплеска.
fn step(
    state: &mut FlowState,
    record: &FlowRecord,
    raw: Option<&RawRow>,
) -> (Option<f64>, Option<f64>) {
    let fresh_base = state.generation != record.generation
        || record.rx_bytes < state.prev_rx
        || record.tx_bytes < state.prev_tx
        || record.ts_ms <= state.prev_ts;
    let dt_secs = if fresh_base {
        0.0
    } else {
        (record.ts_ms - state.prev_ts) as f64 / 1000.0
    };
    let rx_mbps = if fresh_base {
        None
    } else {
        raw.and_then(|row| row.rx_mbps_in).or_else(|| {
            Some((record.rx_bytes - state.prev_rx) as f64 * 8.0 / dt_secs / 1_000_000.0)
        })
    };
    let tx_mbps = if fresh_base {
        None
    } else {
        raw.and_then(|row| row.tx_mbps_in).or_else(|| {
            Some((record.tx_bytes - state.prev_tx) as f64 * 8.0 / dt_secs / 1_000_000.0)
        })
    };
    if fresh_base && state.generation != record.generation {
        // Повторный ID в новой генерации — новый поток без старой истории (G08).
        state.history.clear();
    }
    state.history.push(SpeedPoint {
        ts_ms: record.ts_ms,
        rx_mbps,
        tx_mbps,
    });
    state.generation = record.generation;
    state.prev_rx = record.rx_bytes;
    state.prev_tx = record.tx_bytes;
    state.prev_ts = record.ts_ms;
    (rx_mbps, tx_mbps)
}

/// Минимум/максимум истории для всплывающей подсказки и мини-графика
/// (G12): только измеренные значения; пропуски (`None`) в статистику не
/// входят. None — история пуста.
pub fn history_stats(history: &[SpeedPoint]) -> Option<(f64, f64, f64, f64)> {
    let mut stats: Option<(f64, f64, f64, f64)> = None;
    for point in history {
        if let Some(rx) = point.rx_mbps {
            let current = stats.unwrap_or((rx, rx, f64::MAX, f64::MIN));
            stats = Some((current.0.min(rx), current.1.max(rx), current.2, current.3));
        }
        if let Some(tx) = point.tx_mbps {
            let current = stats.unwrap_or((f64::MAX, f64::MIN, tx, tx));
            stats = Some((current.0, current.1, current.2.min(tx), current.3.max(tx)));
        }
    }
    stats
}

/// Счётчик подписок на источник: плитки с одним источником дедуплицируются
/// по ключу, повторное открытие не даёт дублей (G11).
#[derive(Debug, Default)]
pub struct SubscriptionCounter {
    keys: BTreeSet<String>,
}

impl SubscriptionCounter {
    pub fn new() -> Self {
        Self::default()
    }

    /// Плитка открыта: подписка по ключу источника; возвращает число
    /// уникальных подписок.
    pub fn subscribe(&mut self, key: &str) -> usize {
        self.keys.insert(key.to_string());
        self.keys.len()
    }

    /// Плитка закрыта: подписка снята; возвращает число оставшихся.
    pub fn unsubscribe(&mut self, key: &str) -> usize {
        self.keys.remove(key);
        self.keys.len()
    }

    pub fn count(&self) -> usize {
        self.keys.len()
    }
}
