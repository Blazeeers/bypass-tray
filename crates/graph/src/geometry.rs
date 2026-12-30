//! Геометрия графа: раскладка линий, ограничение видимого числа линий,
//! группа «Другие» и hit-test. Геометрия отделена от данных; координаты —
//! в DIP (device-independent pixels).

use crate::model::{FlowView, SourceState, Totals, totals};
use crate::{Anchor, GraphLine, GraphModel, LineKind};

/// Вертикальный шаг между линиями, DIP.
pub const LINE_SPACING: f64 = 40.0;
/// Радиус узла (центр источника и целей), DIP.
pub const NODE_RADIUS: f64 = 12.0;
/// Допуск попадания по линии, DIP (делится на масштаб).
pub const HIT_TOLERANCE: f64 = 6.0;
/// Горизонтальное расстояние от источника до целей, DIP.
pub const TARGET_OFFSET: f64 = 200.0;
/// Ключ группы «Другие».
pub const OTHERS_GROUP: &str = "others";

/// Построить модель графа: видимых линий не больше `capacity`, остальное
/// сворачивается в группу «Другие» с сохранением суммы (G02, G09).
/// Порядок линий стабилен (сортировка по `id`).
pub fn build_graph(items: &[FlowView], capacity: usize, source: SourceState) -> GraphModel {
    let mut sorted: Vec<&FlowView> = items.iter().collect();
    sorted.sort_by(|a, b| a.id.cmp(&b.id));
    let all_totals = totals(items);
    let visible = sorted.len().min(capacity);
    let lines = layout(&sorted[..visible]);
    let hidden_flows: Vec<FlowView> = sorted[visible..]
        .iter()
        .map(|item| (*item).clone())
        .collect();
    let hidden = totals(&hidden_flows);
    GraphModel {
        source,
        lines,
        hidden_count: hidden.count,
        hidden_rx_mbps: hidden.rx_mbps,
        hidden_tx_mbps: hidden.tx_mbps,
        hidden_flows,
        totals: Totals {
            rx_mbps: all_totals.rx_mbps,
            tx_mbps: all_totals.tx_mbps,
            count: all_totals.count,
        },
    }
}

/// Раскладка: источник слева по центру, цели справа через [`LINE_SPACING`].
fn layout(items: &[&FlowView]) -> Vec<GraphLine> {
    let height = (items.len().max(1) as f64) * LINE_SPACING;
    let from = Anchor {
        x: 0.0,
        y: height / 2.0,
    };
    items
        .iter()
        .enumerate()
        .map(|(index, item)| GraphLine {
            id: item.id.clone(),
            from,
            to: Anchor {
                x: TARGET_OFFSET,
                y: index as f64 * LINE_SPACING + LINE_SPACING / 2.0,
            },
            kind: line_kind(item),
            rx_mbps: item.rx_mbps,
            tx_mbps: item.tx_mbps,
            selected: false,
        })
        .collect()
}

/// Желаемый путь отличается от фактического — линия «плануемая»
/// (dashed-семантика); иначе активная (solid). Резерв — по факту ядра.
fn line_kind(item: &FlowView) -> LineKind {
    match &item.desired {
        Some(policy) => match &policy.path {
            Some(path) if *path != item.actual => LineKind::Planned,
            _ => LineKind::Active,
        },
        None => LineKind::Active,
    }
}

impl GraphModel {
    /// Раскрыть группу «Другие»: скрытые потоки добавляются линиями ниже
    /// видимых (сумма сохраняется, G02/G09).
    pub fn expand_group(&mut self, group: &str) {
        if group != OTHERS_GROUP || self.hidden_flows.is_empty() {
            return;
        }
        let hidden: Vec<FlowView> = std::mem::take(&mut self.hidden_flows);
        let height = (self.lines.len().max(1) as f64) * LINE_SPACING;
        let from = Anchor {
            x: 0.0,
            y: height / 2.0,
        };
        let base = self.lines.len();
        for (index, item) in hidden.iter().enumerate() {
            self.lines.push(GraphLine {
                id: item.id.clone(),
                from,
                to: Anchor {
                    x: TARGET_OFFSET,
                    y: (base + index) as f64 * LINE_SPACING + LINE_SPACING / 2.0,
                },
                kind: line_kind(item),
                rx_mbps: item.rx_mbps,
                tx_mbps: item.tx_mbps,
                selected: false,
            });
        }
        self.hidden_count = 0;
        self.hidden_rx_mbps = 0.0;
        self.hidden_tx_mbps = 0.0;
    }
}

/// Точка попадания: одна сущность на клик (G10). Координаты — в DIP.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Hit {
    pub id: String,
    pub kind: HitKind,
}

/// Вид сущности под курсором.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum HitKind {
    Line,
    Node,
    Row,
}

/// Точка попадания: сначала узлы (по центру, в радиусе), затем линия —
/// ближайшая в пределах допуска; при перекрытии выбирается верхняя
/// (последняя нарисованная). Допуск делится на масштаб.
pub fn hit_test(model: &GraphModel, x: f64, y: f64, scale: f64) -> Option<Hit> {
    let tolerance = HIT_TOLERANCE / scale.max(0.01);
    let height = (model.lines.len().max(1) as f64) * LINE_SPACING;
    let source_center = Anchor {
        x: 0.0,
        y: height / 2.0,
    };
    if dist((x, y), (source_center.x, source_center.y)) <= NODE_RADIUS {
        return Some(Hit {
            id: "source".to_string(),
            kind: HitKind::Node,
        });
    }
    for line in &model.lines {
        if dist((x, y), (line.to.x, line.to.y)) <= NODE_RADIUS {
            return Some(Hit {
                id: line.id.clone(),
                kind: HitKind::Node,
            });
        }
    }
    let mut best: Option<(f64, usize)> = None;
    for (index, line) in model.lines.iter().enumerate() {
        let distance =
            point_segment_dist((x, y), (line.from.x, line.from.y), (line.to.x, line.to.y));
        if distance > tolerance {
            continue;
        }
        let better = match best {
            None => true,
            Some((best_distance, best_index)) => {
                if (distance - best_distance).abs() <= f64::EPSILON {
                    index > best_index
                } else {
                    distance < best_distance
                }
            }
        };
        if better {
            best = Some((distance, index));
        }
    }
    best.map(|(_, index)| Hit {
        id: model.lines[index].id.clone(),
        kind: HitKind::Line,
    })
}

/// Выбрать ровно один элемент: линия по `id`; узлы и строки линий не
/// выделяют (снимок выделения).
pub fn select(model: &mut GraphModel, hit: &Hit) {
    for line in &mut model.lines {
        line.selected = hit.kind == HitKind::Line && line.id == hit.id;
    }
}

fn dist(a: (f64, f64), b: (f64, f64)) -> f64 {
    ((a.0 - b.0).powi(2) + (a.1 - b.1).powi(2)).sqrt()
}

/// Расстояние от точки до отрезка.
fn point_segment_dist(p: (f64, f64), a: (f64, f64), b: (f64, f64)) -> f64 {
    let (px, py) = p;
    let (ax, ay) = a;
    let (bx, by) = b;
    let dx = bx - ax;
    let dy = by - ay;
    let length_sq = dx * dx + dy * dy;
    if length_sq == 0.0 {
        return dist(p, a);
    }
    let mut t = ((px - ax) * dx + (py - ay) * dy) / length_sq;
    t = t.clamp(0.0, 1.0);
    dist(p, (ax + t * dx, ay + t * dy))
}
