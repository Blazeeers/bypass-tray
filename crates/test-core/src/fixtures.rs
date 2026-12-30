//! Обезличенные данные фикстур (формы скопированы из `apps/ui/src/fixtures.rs`,
//! `data()`): домены example.com, адреса TEST-NET, имена «Узел N».
//! Реальных хостов, токенов и путей нет.

use serde_json::{Value, json};

/// Профили фикстуры «ui» (id и имя — как в `profiles.list` экрана 03).
pub const UI_PROFILES: [(&str, &str); 6] = [
    ("povsednevny", "Повседневный"),
    ("igrovoy", "Игровой"),
    ("streaming", "Стриминг"),
    ("rabochiy", "Рабочий"),
    ("tolko-vpn", "Только VPN"),
    ("bez-vpn", "Без VPN"),
];

pub fn profiles_list(active: &str) -> Value {
    let profiles: Vec<Value> = UI_PROFILES
        .iter()
        .map(|(id, name)| {
            json!({
                "id": id,
                "name": name,
                "active": *id == active,
            })
        })
        .collect();
    json!({"profiles": profiles})
}

pub fn modules() -> Value {
    json!({"modules": [
        {"id": "zapret", "name": "Zapret", "enabled": true},
        {"id": "tun", "name": "TUN", "enabled": true},
        {"id": "dns", "name": "DNS", "enabled": true}
    ]})
}

pub fn health() -> Value {
    json!({
        "status": "ok",
        "checked_at": 1767139200,
        "checks": [
            {"name": "связь", "status": "ok"},
            {"name": "dns", "status": "ok"}
        ],
    })
}

pub fn connections() -> Value {
    json!({"connections": [
        {"id": "conn-1", "process": "Браузер", "domain": "example.com", "address": "203.0.113.10", "mode": "vpn"},
        {"id": "conn-2", "process": "Мессенджер", "domain": "chat.example.com", "address": "203.0.113.11", "mode": "vpn"},
        {"id": "conn-3", "process": "Игра", "domain": "game.example.com", "address": "203.0.113.12", "mode": "direct"},
        {"id": "conn-4", "process": "Обновления", "domain": "update.example.com", "address": "203.0.113.13", "mode": "blocked"}
    ]})
}

pub fn routes() -> Value {
    json!({"routes": [
        {"id": "route-1", "name": "Маршрут 1", "nodes": ["Узел 1", "Узел 2"], "domain": "example.com"},
        {"id": "route-2", "name": "Маршрут 2", "nodes": ["Узел 1", "Узел 3"], "domain": "chat.example.com"}
    ]})
}

pub fn networks() -> Value {
    json!({"networks": [
        {"id": "net-1", "name": "Локальная сеть", "cidr": "192.0.2.0/24"},
        {"id": "net-2", "name": "Тестовая сеть", "cidr": "198.51.100.0/24"}
    ]})
}

pub fn quality_nodes() -> Value {
    json!({"nodes": [
        {"id": "node-1", "name": "Узел 1", "latency_ms": 12, "loss_pct": 0},
        {"id": "node-2", "name": "Узел 2", "latency_ms": 18, "loss_pct": 0},
        {"id": "node-3", "name": "Узел 3", "latency_ms": 25, "loss_pct": 1}
    ]})
}

pub fn quality_history() -> Value {
    json!({"metric": "latency_ms", "points": [
        {"t": 1767139140, "value": 12},
        {"t": 1767139200, "value": 14}
    ]})
}

pub fn jobs() -> Value {
    json!({"jobs": [
        {"id": "job-1", "kind": "update", "status": "idle"},
        {"id": "job-2", "kind": "check", "status": "idle"}
    ]})
}

pub fn updater_status() -> Value {
    json!({
        "state": "idle",
        "current_version": "test-core 0.1",
        "latest_version": "test-core 0.1",
    })
}

pub fn reachability() -> Value {
    json!({"reachable": true, "latency_ms": 12, "checked_at": 1767139200})
}
