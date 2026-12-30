//! CSV-ввод для ручной проверки: исходные наборы и эталоны читаются
//! тестами и скриптом [`scripts/graph-check.ps1`], от приложения не
//! зависят. Формат колонок задокументирован в `tests/data/README.md`;
//! поля не содержат запятых и кавычек.

use std::fmt;

use crate::model::FlowRecord;
use crate::{PathKind, RawRow, RawSnapshot};

/// Ошибка разбора CSV-набора или эталона.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum CsvError {
    Empty,
    MissingHeader,
    FieldCount {
        line: usize,
        expected: usize,
        got: usize,
    },
    Parse {
        column: String,
        value: String,
    },
    InconsistentSnapshot {
        line: usize,
    },
}

impl fmt::Display for CsvError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            CsvError::Empty => write!(f, "пустой CSV"),
            CsvError::MissingHeader => write!(f, "нет строки заголовка"),
            CsvError::FieldCount {
                line,
                expected,
                got,
            } => {
                write!(f, "строка {line}: полей {got}, ожидалось {expected}")
            }
            CsvError::Parse { column, value } => {
                write!(f, "строка: колонка {column} — не число «{value}»")
            }
            CsvError::InconsistentSnapshot { line } => {
                write!(
                    f,
                    "строка {line}: generation/seq/ts_ms не совпадают с первым снимком"
                )
            }
        }
    }
}

impl std::error::Error for CsvError {}

const SNAPSHOT_HEADER: &str = "generation,seq,ts_ms,id,target,service,path,rx_bytes,tx_bytes,rx_mbps_in,tx_mbps_in,desired_path";
const EXPECTED_HEADER: &str = "id,group,path,rx_mbps,tx_mbps,state,note";

fn split_line(line: &str) -> Vec<&str> {
    line.split(',').map(str::trim).collect()
}

fn parse_u64(column: &str, value: &str) -> Result<u64, CsvError> {
    value.parse::<u64>().map_err(|_| CsvError::Parse {
        column: column.to_string(),
        value: value.to_string(),
    })
}

fn parse_i64(column: &str, value: &str) -> Result<i64, CsvError> {
    value.parse::<i64>().map_err(|_| CsvError::Parse {
        column: column.to_string(),
        value: value.to_string(),
    })
}

fn parse_f64(column: &str, value: &str) -> Result<Option<f64>, CsvError> {
    if value.is_empty() {
        return Ok(None);
    }
    let parsed: f64 = value.parse().map_err(|_| CsvError::Parse {
        column: column.to_string(),
        value: value.to_string(),
    })?;
    if !parsed.is_finite() {
        return Err(CsvError::Parse {
            column: column.to_string(),
            value: value.to_string(),
        });
    }
    Ok(Some(parsed))
}

/// Разбор одного снимка: все строки файла — один снимок (одинаковые
/// `generation`/`seq`/`ts_ms` в первой строке; расхождение — ошибка).
pub fn parse_snapshot_csv(text: &str) -> Result<RawSnapshot, CsvError> {
    let mut lines = text.lines().map(str::trim).filter(|line| !line.is_empty());
    let header = lines.next().ok_or(CsvError::Empty)?;
    if header != SNAPSHOT_HEADER {
        return Err(CsvError::MissingHeader);
    }
    let mut rows = Vec::new();
    let mut head: Option<(u64, u64, i64)> = None;
    for (index, line) in lines.enumerate() {
        let line_no = index + 2;
        let fields = split_line(line);
        if fields.len() != 12 {
            return Err(CsvError::FieldCount {
                line: line_no,
                expected: 12,
                got: fields.len(),
            });
        }
        let generation = parse_u64("generation", fields[0])?;
        let seq = parse_u64("seq", fields[1])?;
        let ts_ms = parse_i64("ts_ms", fields[2])?;
        match head {
            None => head = Some((generation, seq, ts_ms)),
            Some((prev_gen, prev_seq, prev_ts))
                if (prev_gen, prev_seq, prev_ts) == (generation, seq, ts_ms) => {}
            Some(_) => return Err(CsvError::InconsistentSnapshot { line: line_no }),
        }
        rows.push(RawRow {
            id: fields[3].to_string(),
            target: fields[4].to_string(),
            service: non_empty(fields[5]),
            path: fields[6].to_string(),
            rx_bytes: parse_u64("rx_bytes", fields[7])?,
            tx_bytes: parse_u64("tx_bytes", fields[8])?,
            rx_mbps_in: parse_f64("rx_mbps_in", fields[9])?,
            tx_mbps_in: parse_f64("tx_mbps_in", fields[10])?,
            desired_path: non_empty(fields[11]),
        });
    }
    // Пустой снимок (только заголовок) допустим: G01 «нет соединений».
    let (generation, seq, ts_ms) = head.unwrap_or((0, 0, 0));
    Ok(RawSnapshot {
        generation,
        seq,
        ts_ms,
        rows,
    })
}

fn non_empty(value: &str) -> Option<String> {
    if value.is_empty() {
        None
    } else {
        Some(value.to_string())
    }
}

/// Строка эталона: ожидаемые значения по потоку. `rx_mbps`/`tx_mbps` —
/// числа, посчитанные вручную (пусто — данных нет, состояние `base`).
#[derive(Debug, Clone, PartialEq)]
pub struct ExpectedRow {
    pub id: String,
    pub group: String,
    pub path: String,
    pub rx_mbps: Option<f64>,
    pub tx_mbps: Option<f64>,
    pub state: String,
    pub note: String,
}

/// Эталон ручной проверки: строки по потокам.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct ExpectedCsv {
    pub rows: Vec<ExpectedRow>,
}

/// Разбор эталона `gNN_expected.csv`.
pub fn parse_expected_csv(text: &str) -> Result<ExpectedCsv, CsvError> {
    let mut lines = text.lines().map(str::trim).filter(|line| !line.is_empty());
    let header = lines.next().ok_or(CsvError::Empty)?;
    if header != EXPECTED_HEADER {
        return Err(CsvError::MissingHeader);
    }
    let mut rows = Vec::new();
    for (index, line) in lines.enumerate() {
        let line_no = index + 2;
        let fields = split_line(line);
        if fields.len() != 7 {
            return Err(CsvError::FieldCount {
                line: line_no,
                expected: 7,
                got: fields.len(),
            });
        }
        rows.push(ExpectedRow {
            id: fields[0].to_string(),
            group: fields[1].to_string(),
            path: fields[2].to_string(),
            rx_mbps: parse_f64("rx_mbps", fields[3])?,
            tx_mbps: parse_f64("tx_mbps", fields[4])?,
            state: fields[5].to_string(),
            note: fields[6].to_string(),
        });
    }
    Ok(ExpectedCsv { rows })
}

/// Нормализация снимка: стабильный порядок (сортировка по `id`, без
/// скачков при перестановке массива), уникальные ID — дубль ID в том же
/// снимке отбрасывается (G04: нет двойного счёта).
pub fn normalize(snapshot: &RawSnapshot) -> Vec<FlowRecord> {
    let mut records: Vec<FlowRecord> = snapshot
        .rows
        .iter()
        .map(|row| FlowRecord {
            id: row.id.clone(),
            target: row.target.clone(),
            service: row.service.clone(),
            path: PathKind::parse(&row.path),
            rx_bytes: row.rx_bytes,
            tx_bytes: row.tx_bytes,
            ts_ms: snapshot.ts_ms,
            generation: snapshot.generation,
            seq: snapshot.seq,
        })
        .collect();
    records.sort_by(|a, b| a.id.cmp(&b.id));
    records.dedup_by(|a, b| a.id == b.id);
    records
}
