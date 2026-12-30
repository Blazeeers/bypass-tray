//! Экран 25 «Трафик» (ТЗ R35): граф потоков — виды маршрута, история
//! скорости и сводки. Модуль без Slint-зависимостей: структуры, расчёты и
//! форматирование; тесты — с вручную посчитанными числами.
//!
//! Единицы: `FlowSample.rx_bps`/`tx_bps` — Мбит/с (формат ядра
//! `connections.list` описан не полностью; значения фикстуры совпадают с
//! эталоном 25.png). `push_point` принимает накопленные байты и считает
//! Мбит/с как Δбайт × 8 / Δt / 1 000 000.

use std::fmt::Write as _;

/// Путь маршрута потока (экран 01: «Напрямую», «Обход DPI», «VPN»,
/// «Мост Telegram»).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum PathKind {
    Direct,
    Vpn,
    Dpi,
    Telegram,
}

impl PathKind {
    /// Вид из строки ответа (`connections.list`); неизвестный — прямой.
    pub fn parse(text: &str) -> PathKind {
        match text {
            "vpn" => PathKind::Vpn,
            "dpi" => PathKind::Dpi,
            "telegram" => PathKind::Telegram,
            _ => PathKind::Direct,
        }
    }

    /// Имя пути для панели «По маршрутам».
    pub fn label(self) -> &'static str {
        match self {
            PathKind::Direct => "Напрямую",
            PathKind::Vpn => "VPN",
            PathKind::Dpi => "Обход DPI",
            PathKind::Telegram => "Мост Telegram",
        }
    }
}

/// Поток из `connections.list`: домен, путь и скорости Мбит/с.
#[derive(Debug, Clone, PartialEq)]
pub struct FlowSample {
    pub domain: String,
    pub path: PathKind,
    pub rx_bps: f64,
    pub tx_bps: f64,
}

/// Точка истории: секунда от начала и Мбит/с.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct SpeedPoint {
    pub t_secs: f64,
    pub rx_mbps: f64,
    pub tx_mbps: f64,
}

/// История скорости: не более `capacity` точек (старая вытесняется) и база
/// счётчиков для [`SpeedHistory::push_point`]. Первая точка, сброс счётчика
/// и Δt ≤ 0 — новая база без выброса.
#[derive(Debug, Clone)]
pub struct SpeedHistory {
    pub capacity: usize,
    pub points: Vec<SpeedPoint>,
    prev_rx: u64,
    prev_tx: u64,
    prev_t: Option<f64>,
}

impl Default for SpeedHistory {
    fn default() -> Self {
        Self::new()
    }
}

impl SpeedHistory {
    /// Пустая история ёмкостью 60 точек.
    pub fn new() -> Self {
        Self {
            capacity: 60,
            points: Vec::new(),
            prev_rx: 0,
            prev_tx: 0,
            prev_t: None,
        }
    }

    /// История из готовых точек (фикстура экрана 25): база счётчиков пуста,
    /// `push_point` после такой истории не вызывается.
    pub fn from_points(points: Vec<SpeedPoint>) -> Self {
        let mut history = Self::new();
        history.points = points;
        history
    }

    /// Точка истории по накопленным байтам: `now` — секунды монотонного
    /// отсчёта. Возвращает точку либо `None` (база/сброс/Δt ≤ 0).
    pub fn push_point(&mut self, now: f64, rx_bytes: u64, tx_bytes: u64) -> Option<SpeedPoint> {
        let Some(prev_t) = self.prev_t else {
            self.prev_t = Some(now);
            self.prev_rx = rx_bytes;
            self.prev_tx = tx_bytes;
            return None;
        };
        let dt = now - prev_t;
        if dt <= 0.0 || rx_bytes < self.prev_rx || tx_bytes < self.prev_tx {
            // Сброс счётчика или неотрицательный интервал: новая база.
            self.prev_t = Some(now);
            self.prev_rx = rx_bytes;
            self.prev_tx = tx_bytes;
            return None;
        }
        let rx_mbps = (rx_bytes - self.prev_rx) as f64 * 8.0 / dt / 1_000_000.0;
        let tx_mbps = (tx_bytes - self.prev_tx) as f64 * 8.0 / dt / 1_000_000.0;
        self.prev_t = Some(now);
        self.prev_rx = rx_bytes;
        self.prev_tx = tx_bytes;
        let point = SpeedPoint {
            t_secs: now,
            rx_mbps,
            tx_mbps,
        };
        self.points.push(point);
        if self.points.len() > self.capacity {
            self.points.remove(0);
        }
        Some(point)
    }
}

/// Суммы по потокам (Мбит/с): итог карточек «Получение»/«Отправка» (G09).
pub fn sums(flows: &[FlowSample]) -> (f64, f64) {
    flows.iter().fold((0.0, 0.0), |(rx, tx), flow| {
        (rx + flow.rx_bps, tx + flow.tx_bps)
    })
}

/// Строка панели «По маршрутам»: путь, число потоков и суммы Мбит/с.
#[derive(Debug, Clone, PartialEq)]
pub struct PathRow {
    pub kind: PathKind,
    pub count: usize,
    pub rx_mbps: f64,
    pub tx_mbps: f64,
}

/// Сводка по маршрутам: порядок VPN → Напрямую → Обход DPI → Мост Telegram,
/// только непустые группы.
pub fn by_path(flows: &[FlowSample]) -> Vec<PathRow> {
    let order = [
        PathKind::Vpn,
        PathKind::Direct,
        PathKind::Dpi,
        PathKind::Telegram,
    ];
    order
        .into_iter()
        .filter_map(|kind| {
            let group: Vec<&FlowSample> = flows.iter().filter(|flow| flow.path == kind).collect();
            if group.is_empty() {
                return None;
            }
            let (rx, tx) = group.iter().fold((0.0, 0.0), |(rx, tx), flow| {
                (rx + flow.rx_bps, tx + flow.tx_bps)
            });
            Some(PathRow {
                kind,
                count: group.len(),
                rx_mbps: rx,
                tx_mbps: tx,
            })
        })
        .collect()
}

/// Формат Мбит/с для отображения: один знак после запятой, запятая
/// (округление только здесь).
pub fn format_mbps(value: f64) -> String {
    format!("{:.1}", value.max(0.0)).replace('.', ",")
}

/// Число потоков с правильным склонением: «1 поток», «2 потока», «5 потоков».
pub fn flows_count(count: usize) -> String {
    let mod100 = count % 100;
    let mod10 = count % 10;
    let form = if (11..=14).contains(&mod100) {
        3
    } else {
        match mod10 {
            1 => 0,
            2..=4 => 1,
            _ => 3,
        }
    };
    match form {
        0 => format!("{count} поток"),
        1 => format!("{count} потока"),
        _ => format!("{count} потоков"),
    }
}

/// SVG-команды ломаной для элемента `Path` в системе координат
/// `viewbox_width × viewbox_height`: `t ∈ [0, span]` → x, Мбит/с из
/// `[0, max_mbps]` → y (сверху вниз). Пустая история — пустая строка.
pub fn path_commands(
    points: &[SpeedPoint],
    viewbox_width: f64,
    viewbox_height: f64,
    max_mbps: f64,
    span: f64,
) -> String {
    let mut out = String::new();
    for (index, point) in points.iter().enumerate() {
        let x = point.t_secs / span * viewbox_width;
        let y = viewbox_height - point.rx_mbps.max(0.0) / max_mbps * viewbox_height;
        let command = if index == 0 { "M" } else { "L" };
        let _ = write!(out, "{command} {:.1} {:.1} ", x, y);
    }
    out.trim_end().to_string()
}

/// Команды линии «Отправка» по тем же осям.
pub fn path_commands_tx(
    points: &[SpeedPoint],
    viewbox_width: f64,
    viewbox_height: f64,
    max_mbps: f64,
    span: f64,
) -> String {
    let mut out = String::new();
    for (index, point) in points.iter().enumerate() {
        let x = point.t_secs / span * viewbox_width;
        let y = viewbox_height - point.tx_mbps.max(0.0) / max_mbps * viewbox_height;
        let command = if index == 0 { "M" } else { "L" };
        let _ = write!(out, "{command} {:.1} {:.1} ", x, y);
    }
    out.trim_end().to_string()
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Первая точка — база без выброса.
    #[test]
    fn first_push_is_baseline() {
        let mut history = SpeedHistory::new();
        assert!(history.push_point(0.0, 0, 0).is_none());
        assert!(history.points.is_empty());
    }

    /// 4 000 000 байт Rx и 500 000 Tx за 2 с → 16,0 и 2,0 Мбит/с.
    #[test]
    fn push_computes_mbps() {
        let mut history = SpeedHistory::new();
        history.push_point(0.0, 0, 0);
        let point = history.push_point(2.0, 4_000_000, 500_000).unwrap();
        assert_eq!(point.rx_mbps, 16.0);
        assert_eq!(point.tx_mbps, 2.0);
        assert_eq!(point.t_secs, 2.0);
    }

    /// Сброс счётчика (меньше прежнего) — новая база без выброса.
    #[test]
    fn counter_reset_rebases() {
        let mut history = SpeedHistory::new();
        history.push_point(0.0, 1_000_000, 0);
        assert!(history.push_point(2.0, 500_000, 0).is_none());
        let point = history.push_point(4.0, 1_500_000, 0).unwrap();
        // (1 500 000 − 500 000) × 8 / 2 / 1e6 = 4,0.
        assert_eq!(point.rx_mbps, 4.0);
    }

    /// Δt ≤ 0 — новая база без выброса.
    #[test]
    fn nonpositive_dt_rebases() {
        let mut history = SpeedHistory::new();
        history.push_point(5.0, 0, 0);
        assert!(history.push_point(5.0, 1_000_000, 0).is_none());
        assert!(history.push_point(4.0, 2_000_000, 0).is_none());
        let point = history.push_point(6.0, 3_000_000, 0).unwrap();
        assert_eq!(point.rx_mbps, 4.0);
    }

    /// История ограничена 60 точками: старая вытесняется.
    #[test]
    fn history_is_capped() {
        let mut history = SpeedHistory::new();
        history.push_point(0.0, 0, 0);
        for index in 1..=65 {
            history.push_point(index as f64, index as u64 * 1_000_000, 0);
        }
        assert_eq!(history.points.len(), 60);
        assert_eq!(history.points.first().unwrap().t_secs, 6.0);
        assert_eq!(history.points.last().unwrap().t_secs, 65.0);
    }

    /// Суммы трёх потоков: 16 / 2 Мбит/с (G09).
    #[test]
    fn sums_match_fixture() {
        let flows = fixture_flows();
        let (rx, tx) = sums(&flows);
        assert_eq!(rx, 16.0);
        assert_eq!(tx, 2.0);
    }

    /// По маршрутам: VPN 2 потока 12 Мбит/с; Напрямую 1 поток 4 Мбит/с.
    #[test]
    fn by_path_groups() {
        let rows = by_path(&fixture_flows());
        assert_eq!(rows.len(), 2);
        assert_eq!(rows[0].kind, PathKind::Vpn);
        assert_eq!(rows[0].count, 2);
        assert_eq!(rows[0].rx_mbps, 12.0);
        assert_eq!(rows[1].kind, PathKind::Direct);
        assert_eq!(rows[1].count, 1);
        assert_eq!(rows[1].rx_mbps, 4.0);
    }

    /// Формат: один знак, запятая.
    #[test]
    fn format_uses_comma() {
        assert_eq!(format_mbps(16.0), "16,0");
        assert_eq!(format_mbps(2.0), "2,0");
        assert_eq!(format_mbps(12.0), "12,0");
        assert_eq!(format_mbps(4.0), "4,0");
        assert_eq!(format_mbps(0.5), "0,5");
    }

    /// Склонение числа потоков.
    #[test]
    fn flows_count_plural() {
        assert_eq!(flows_count(1), "1 поток");
        assert_eq!(flows_count(2), "2 потока");
        assert_eq!(flows_count(3), "3 потока");
        assert_eq!(flows_count(5), "5 потоков");
        assert_eq!(flows_count(11), "11 потоков");
        assert_eq!(flows_count(21), "21 поток");
    }

    /// Команды ломаной: две точки в системе 1000×300, max 20, span 60.
    #[test]
    fn path_commands_shape() {
        let points = vec![
            SpeedPoint {
                t_secs: 0.0,
                rx_mbps: 20.0,
                tx_mbps: 0.0,
            },
            SpeedPoint {
                t_secs: 30.0,
                rx_mbps: 10.0,
                tx_mbps: 0.0,
            },
        ];
        assert_eq!(
            path_commands(&points, 1000.0, 300.0, 20.0, 60.0),
            "M 0.0 0.0 L 500.0 150.0"
        );
        assert_eq!(path_commands(&[], 1000.0, 300.0, 20.0, 60.0), "");
    }

    /// Вид пути из строки и имя для панели.
    #[test]
    fn path_kind_parse_and_label() {
        assert_eq!(PathKind::parse("vpn"), PathKind::Vpn);
        assert_eq!(PathKind::parse("direct"), PathKind::Direct);
        assert_eq!(PathKind::parse("dpi"), PathKind::Dpi);
        assert_eq!(PathKind::parse("telegram"), PathKind::Telegram);
        assert_eq!(PathKind::parse("blocked"), PathKind::Direct);
        assert_eq!(PathKind::Vpn.label(), "VPN");
        assert_eq!(PathKind::Direct.label(), "Напрямую");
    }

    fn fixture_flows() -> Vec<FlowSample> {
        vec![
            FlowSample {
                domain: "video.example".into(),
                path: PathKind::Vpn,
                rx_bps: 8.0,
                tx_bps: 1.0,
            },
            FlowSample {
                domain: "cdn.example".into(),
                path: PathKind::Vpn,
                rx_bps: 4.0,
                tx_bps: 0.5,
            },
            FlowSample {
                domain: "game.example".into(),
                path: PathKind::Direct,
                rx_bps: 4.0,
                tx_bps: 0.5,
            },
        ]
    }
}
