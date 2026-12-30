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

/// Колонка таблицы «Активные потоки» (экран 26): сортировка по клику
/// на заголовок; повторный клик — обратный порядок.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum SortColumn {
    #[default]
    Rx,
    Tx,
    Target,
    Path,
}

/// Строка таблицы «Активные потоки» (экран 26): маскированное назначение,
/// путь и скорости Мбит/с. `key` — домен и путь: выбор строки сохраняется
/// по этому ключу между обновлениями.
#[derive(Debug, Clone, PartialEq)]
pub struct FlowRow {
    pub key: String,
    pub target: String,
    pub path: &'static str,
    pub rx_bps: f64,
    pub tx_bps: f64,
    pub rx: String,
    pub tx: String,
}

/// Данные таблицы экрана 26: строки, суммы «Итого», число потоков, время
/// снимка, заметка и индекс выбранной строки (None — выбор не задан).
#[derive(Debug, Clone, PartialEq)]
pub struct TableData {
    pub rows: Vec<FlowRow>,
    pub total_rx: f64,
    pub total_tx: f64,
    pub count: usize,
    pub snapshot_time: String,
    pub note: String,
    pub selected: Option<usize>,
}

/// Маскирование назначения (экран 26): IP — «…два последних октета»; домен
/// длиннее 20 символов — «…две последние метки»; пустое — «Неизвестно».
pub fn mask_target(target: &str) -> String {
    let target = target.trim();
    if target.is_empty() {
        return "Неизвестно".to_string();
    }
    let parts: Vec<&str> = target.split('.').collect();
    let is_ip = parts.len() == 4
        && parts
            .iter()
            .all(|part| !part.is_empty() && part.chars().all(|c| c.is_ascii_digit()));
    if is_ip {
        return format!("…{}.{}", parts[2], parts[3]);
    }
    if target.chars().count() > 20 {
        let last = parts.len() - 1;
        if last >= 1 {
            return format!("…{}.{}", parts[last - 1], parts[last]);
        }
        return format!("…{}", parts[last]);
    }
    target.to_string()
}

/// Строка таблицы из потока: назначение маскируется, скорости форматируются.
pub fn flow_row(flow: &FlowSample) -> FlowRow {
    FlowRow {
        key: format!("{}|{}", flow.domain, flow.path.label()),
        target: mask_target(&flow.domain),
        path: flow.path.label(),
        rx_bps: flow.rx_bps,
        tx_bps: flow.tx_bps,
        rx: format_mbps(flow.rx_bps),
        tx: format_mbps(flow.tx_bps),
    }
}

/// Сортировка строк по значению колонки; `descending` — по убыванию.
pub fn sort_rows(rows: &mut [FlowRow], column: SortColumn, descending: bool) {
    rows.sort_by(|a, b| {
        let order = match column {
            SortColumn::Target => a.target.cmp(&b.target),
            SortColumn::Path => a.path.cmp(b.path),
            SortColumn::Rx => a
                .rx_bps
                .partial_cmp(&b.rx_bps)
                .unwrap_or(std::cmp::Ordering::Equal),
            SortColumn::Tx => a
                .tx_bps
                .partial_cmp(&b.tx_bps)
                .unwrap_or(std::cmp::Ordering::Equal),
        };
        if descending { order.reverse() } else { order }
    });
}

/// Суммы строки «Итого»: суммы скоростей строк (Мбит/с).
pub fn table_sums(rows: &[FlowRow]) -> (f64, f64) {
    rows.iter().fold((0.0, 0.0), |(rx, tx), row| {
        (rx + row.rx_bps, tx + row.tx_bps)
    })
}

/// Данные таблицы экрана 26: строки из потоков (маскированные, отсортированные),
/// суммы, число потоков и индекс выбранной строки по ключу (None — ключа нет).
pub fn table_data(
    flows: &[FlowSample],
    note: &str,
    snapshot_time: &str,
    column: SortColumn,
    descending: bool,
    selected_key: Option<&str>,
) -> TableData {
    let mut rows: Vec<FlowRow> = flows.iter().map(flow_row).collect();
    sort_rows(&mut rows, column, descending);
    let selected = selected_key.and_then(|key| rows.iter().position(|row| row.key == key));
    let (total_rx, total_tx) = table_sums(&rows);
    let count = rows.len();
    TableData {
        rows,
        total_rx,
        total_tx,
        count,
        snapshot_time: snapshot_time.to_string(),
        note: note.to_string(),
        selected,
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

    /// Экран 26: домен короче 20 символов остаётся как есть.
    #[test]
    fn mask_keeps_short_domain() {
        assert_eq!(mask_target("video.example"), "video.example");
        assert_eq!(mask_target("cdn.example"), "cdn.example");
    }

    /// Экран 26: домен длиннее 20 символов — «…» и две последние метки.
    #[test]
    fn mask_shortens_long_domain() {
        assert_eq!(mask_target("streaming.video.example"), "…video.example");
        assert_eq!(mask_target("multiplayer.game.example"), "…game.example");
    }

    /// Экран 26: IP — «…» и два последних октета.
    #[test]
    fn mask_shortens_ip() {
        assert_eq!(mask_target("203.0.113.55"), "…113.55");
        assert_eq!(mask_target("198.51.100.7"), "…100.7");
    }

    /// Экран 26: пустое назначение — «Неизвестно».
    #[test]
    fn mask_empty_is_unknown() {
        assert_eq!(mask_target(""), "Неизвестно");
        assert_eq!(mask_target("   "), "Неизвестно");
    }

    /// Экран 26: сортировка по ↓ по убыванию и по возрастанию (равные —
    /// сохранают порядок строки).
    #[test]
    fn sort_rows_rx() {
        // Домены фикстуры короче 20 символов: маскировка их не сокращает.
        let mut rows: Vec<FlowRow> = fixture_flows().iter().map(flow_row).collect();
        sort_rows(&mut rows, SortColumn::Rx, true);
        assert_eq!(rows[0].target, "video.example");
        assert_eq!(rows[1].target, "cdn.example");
        assert_eq!(rows[2].target, "game.example");
        sort_rows(&mut rows, SortColumn::Rx, false);
        assert_eq!(rows[0].target, "cdn.example");
        assert_eq!(rows[1].target, "game.example");
        assert_eq!(rows[2].target, "video.example");
    }

    /// Экран 26: сортировка по назначению и пути.
    #[test]
    fn sort_rows_target_and_path() {
        let mut rows: Vec<FlowRow> = fixture_flows().iter().map(flow_row).collect();
        sort_rows(&mut rows, SortColumn::Target, false);
        assert_eq!(rows[0].target, "cdn.example");
        assert_eq!(rows[1].target, "game.example");
        assert_eq!(rows[2].target, "video.example");
        sort_rows(&mut rows, SortColumn::Path, false);
        // Латиница раньше кириллицы: две группы VPN, затем «Напрямую».
        assert_eq!(rows[0].path, "VPN");
        assert_eq!(rows[1].path, "VPN");
        assert_eq!(rows[2].path, "Напрямую");
    }

    /// Экран 26: суммы «Итого» фикстуры — 16,0 и 2,0.
    #[test]
    fn table_sums_match_fixture() {
        let table = table_data(&fixture_flows(), "", "14:32:18", SortColumn::Rx, true, None);
        let (rx, tx) = table_sums(&table.rows);
        assert_eq!(rx, 16.0);
        assert_eq!(tx, 2.0);
        assert_eq!(table.total_rx, 16.0);
        assert_eq!(table.total_tx, 2.0);
        assert_eq!(table.count, 3);
    }

    /// Экран 26: выбор по ключу сохраняется при смене сортировки.
    #[test]
    fn table_selected_by_key_survives_sort() {
        let key = "video.example|VPN";
        let table = table_data(&fixture_flows(), "", "", SortColumn::Rx, true, Some(key));
        assert_eq!(table.selected, Some(0));
        let table = table_data(&fixture_flows(), "", "", SortColumn::Rx, false, Some(key));
        assert_eq!(table.selected, Some(2));
        let table = table_data(
            &fixture_flows(),
            "",
            "",
            SortColumn::Rx,
            true,
            Some("нет|такого"),
        );
        assert_eq!(table.selected, None);
    }

    /// Экран 26: строка таблицы — маскированное назначение и формат скоростей.
    #[test]
    fn flow_row_masks_and_formats() {
        let row = flow_row(&fixture_flows()[0]);
        assert_eq!(row.key, "video.example|VPN");
        assert_eq!(row.target, "video.example");
        assert_eq!(row.path, "VPN");
        assert_eq!(row.rx, "8,0");
        assert_eq!(row.tx, "1,0");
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
