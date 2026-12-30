//! Группировка потоков для таблицы и графа.
//!
//! Ключ группировки: имя сервиса, а без сервиса — назначение потока.
//! Сумма измеренных скоростей по группам совпадает с суммой по исходным
//! потокам (G02, G09): `None` в сумму не входит.

use crate::GroupView;
use crate::model::{FlowView, display_target, totals};

/// Группировка потоков по сервису/назначению; группы отсортированы по
/// ключу (стабильный порядок).
pub fn aggregate(items: &[FlowView]) -> Vec<GroupView> {
    let mut groups: Vec<GroupView> = Vec::new();
    for item in items {
        let key = match &item.service {
            Some(service) => service.clone(),
            None => item.target.clone(),
        };
        let label = match &item.service {
            Some(service) => service.clone(),
            None => display_target(&item.target),
        };
        match groups.iter_mut().find(|group| group.key == key) {
            Some(group) => {
                group.flows.push(item.clone());
                group.rx_mbps += item.rx_mbps.unwrap_or(0.0);
                group.tx_mbps += item.tx_mbps.unwrap_or(0.0);
                group.count += 1;
            }
            None => groups.push(GroupView {
                key,
                label,
                rx_mbps: item.rx_mbps.unwrap_or(0.0),
                tx_mbps: item.tx_mbps.unwrap_or(0.0),
                count: 1,
                flows: vec![item.clone()],
            }),
        }
    }
    groups.sort_by(|a, b| a.key.cmp(&b.key));
    groups
}

/// Проверка инварианта G02/G09: суммы групп равны сумме потоков
/// (допуск 1e-6 — накопление f64 в разном порядке).
pub fn sums_match(groups: &[GroupView], items: &[FlowView]) -> bool {
    const SUM_TOL: f64 = 1e-6;
    let group_totals = totals(
        &groups
            .iter()
            .flat_map(|group| group.flows.clone())
            .collect::<Vec<_>>(),
    );
    let item_totals = totals(items);
    (group_totals.rx_mbps - item_totals.rx_mbps).abs() < SUM_TOL
        && (group_totals.tx_mbps - item_totals.tx_mbps).abs() < SUM_TOL
        && group_totals.count == item_totals.count
}
