"""Экран VPN: импорт подписки и ссылок, список серверов, очистка."""

from __future__ import annotations

import re
import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import web_window  # noqa: E402

WEB = web_window.web_root()
INDEX = (WEB / "index.html").read_text(encoding="utf-8")
APP = (WEB / "js" / "app.js").read_text(encoding="utf-8")
VPN = (WEB / "js" / "views" / "vpn.js").read_text(encoding="utf-8")
CSS = (WEB / "css" / "app.css").read_text(encoding="utf-8")


def block(start: str, end: str) -> str:
    """Тело функции от ``start`` до следующего ``end``."""
    begin = VPN.index(start)
    return VPN[begin:VPN.index(end, begin)]


class NavigationTests(unittest.TestCase):
    def test_route_registered(self) -> None:
        self.assertIn('import { mount as vpnView } from "./views/vpn.js";', APP)
        self.assertIn('{ id: "vpn", title: "VPN", view: vpnView }', APP)

    def test_nav_link_opens_vpn(self) -> None:
        self.assertIn('href="#/vpn" data-view="vpn"', INDEX)


class BackendCallsTests(unittest.TestCase):
    def test_all_actions_wired(self) -> None:
        for action in ("vpn_import", "vpn_save", "vpn_servers", "vpn_clear",
                       "vpn_subscription_refresh", "select_server",
                       "connect_best", "proxy_connect", "proxy_disconnect"):
            with self.subTest(action=action):
                self.assertIn(f'"{action}"', VPN)

    def test_check_sends_text(self) -> None:
        body = block("async function check()", "async function save()")
        self.assertIn('api.action("vpn_import", { text: textarea.value })', body)

    def test_save_payload_follows_kind(self) -> None:
        body = block("async function save()", "async function connect(")
        self.assertIn('parsed.kind === "subscription"', body)
        self.assertIn("{ subscription: text }", body)
        self.assertIn(".map((server) => server.link)", body)
        self.assertIn('api.action("vpn_save", payload)', body)

    def test_save_toasts_and_reloads(self) -> None:
        body = block("async function save()", "async function connect(")
        self.assertIn('notify("Серверы сохранены", "ok")', body)
        self.assertIn("await loadServers();", body)

    def test_row_connect_selects_then_starts(self) -> None:
        body = block("async function connect(", "async function toggleProxy(")
        self.assertIn('api.action("select_server", { name })', body)
        self.assertIn('api.action("proxy_connect")', body)
        self.assertIn("snap.proxy && snap.proxy.running", body)


class StatusTests(unittest.TestCase):
    def test_status_texts(self) -> None:
        self.assertIn('"Подключено"', VPN)
        self.assertIn('"Отключено"', VPN)
        self.assertIn("latencyText(proxy.latency)", VPN)

    def test_hero_and_best_buttons(self) -> None:
        self.assertIn("button--hero", VPN)
        self.assertIn('running ? "Отключить" : "Подключить"', VPN)
        self.assertIn("Выбрать лучший", VPN)
        self.assertIn("Повторить", VPN)
        self.assertIn('api.action(running ? "proxy_disconnect" : "proxy_connect")',
                      VPN)

    def test_connecting_text_until_real_result(self) -> None:
        body = block("function renderStatus()", "function rowKey(")
        self.assertIn('"Подключаю…"', body)
        self.assertIn("не удалось подключиться", body)
        self.assertIn("connecting", body)

    def test_connect_best_used_on_screen(self) -> None:
        body = block("async function connectBest()", "async function waitSubscription(")
        self.assertIn('api.action("connect_best")', body)
        self.assertIn('notify(`Подключено · ${result.server || "сервер"}`, "ok")', body)
        self.assertIn("connectError", body)


class RowDiffTests(unittest.TestCase):
    """Список обновляется по ключам, а не пересозданием innerHTML."""

    def test_keyed_map_kept(self) -> None:
        self.assertIn("const rowCache = new Map();", VPN)
        self.assertIn("rowCache.set(key, entry)", VPN)
        self.assertIn("rowCache.get(key)", VPN)
        self.assertIn("rowCache.delete(key)", VPN)

    def test_unchanged_rows_are_skipped(self) -> None:
        body = block("function renderServers()", "function render() {")
        self.assertIn("if (signature === rowsSignature && rowCache.size === servers.length) return;",
                      body)
        self.assertIn("entry.signature !== itemSignature", body)
        self.assertNotIn("list.innerHTML = servers.map", VPN)

    def test_focus_and_caret_saved(self) -> None:
        body = block("function renderServers()", "function render() {")
        self.assertIn("document.activeElement", body)
        self.assertIn("active.selectionStart", body)
        self.assertIn("active.setSelectionRange", body)
        self.assertIn("active.focus(", body)


class ImportUiTests(unittest.TestCase):
    def test_summary_and_kind_labels(self) -> None:
        self.assertIn("распознано ${total}", VPN)
        self.assertIn("тип: ${esc(kind)}", VPN)
        self.assertIn('subscription: "подписка"', VPN)
        self.assertIn('links: "ссылки"', VPN)
        self.assertIn('json: "JSON"', VPN)

    def test_warnings_yellow_error_red(self) -> None:
        self.assertIn('class="inline-warn"', VPN)
        self.assertIn('icon("warn"', VPN)
        self.assertIn('class="vpn-msg--error"', VPN)

    def test_textarea_survives_render(self) -> None:
        body = block("function render() {", "function renderMessage(")
        self.assertNotIn("vpn-text", body)
        self.assertNotIn("textarea", body)
        self.assertEqual(VPN.count('id="vpn-text"'), 1)
        self.assertIn('<textarea class="vpn-text" id="vpn-text"', VPN)

    def test_save_enabled_after_check(self) -> None:
        body = block("function render() {", "function renderMessage(")
        self.assertIn("saveButton.disabled = acting || !(parsed && parsed.accepted);",
                      body)

    def test_editing_text_resets_check(self) -> None:
        body = block('textarea.addEventListener("input"', "loadServers();")
        self.assertIn("parsed = null;", body)
        self.assertIn("saveButton.disabled = true;", body)


class ImportRefusalTests(unittest.TestCase):
    """Пустой разбор не доходит до vpn_save и не трогает текущий список."""

    def test_save_guard_rejects_empty_links(self) -> None:
        body = block("async function save()", "async function connect(")
        self.assertIn('parsed.kind !== "subscription" && !links.length', body)
        self.assertIn("ни одного сервера не распознано", body)
        self.assertIn('api.action("vpn_save", payload)', body)

    def test_failed_check_keeps_existing_list(self) -> None:
        check = block("async function check()", "async function save()")
        self.assertIn("parsed = result", check)
        self.assertIn("renderMessage();", check)
        # Список перечитывается только из сохранённого конфига: разбор
        # вставки не подменяет `servers` и не вызывает vpn_save.
        self.assertNotIn("vpn_save", check)
        self.assertNotIn("servers =", check)


class SubscriptionUiTests(unittest.TestCase):
    def test_rows_have_subscription_badge(self) -> None:
        self.assertIn('class="vpn-row__sub"', VPN)
        self.assertIn("подписка", VPN)
        self.assertIn("badge.hidden = !server.subscription", VPN)

    def test_four_states_rendered(self) -> None:
        body = block("function renderSubState()", "function setListMode(")
        self.assertIn('subscriptionState.state === "loading"', body)
        self.assertIn('subscriptionState.state === "failed"', body)
        self.assertIn('subscriptionState.state === "empty"', body)
        self.assertIn("загружаю узлы подписки…", body)
        self.assertIn("не удалось загрузить:", body)
        self.assertIn("Повторить", body)
        self.assertIn("в подписке пока нет узлов", body)
        self.assertIn('data-vpn="sub-retry"', body)

    def test_retry_calls_backend_and_waits(self) -> None:
        body = block("async function retrySubscription()", "async function clearList(")
        self.assertIn('api.action("vpn_subscription_refresh")', body)
        self.assertIn("await waitSubscription();", body)
        self.assertIn('state: "loading"', body)

    def test_state_fields_come_from_vpn_servers(self) -> None:
        body = block("async function loadServers()", "async function check()")
        self.assertIn("data.subscription_state", body)
        self.assertIn("data.subscription_at", body)
        self.assertIn("data.subscription_error", body)


class ServersListTests(unittest.TestCase):
    def test_empty_state_text(self) -> None:
        self.assertIn("Пока нет серверов — вставьте ссылку выше", VPN)

    def test_row_shows_name_protocol_host_port(self) -> None:
        body = block("function serverRow(", "function render() {")
        self.assertIn("server.name", body)
        self.assertIn("server.protocol", body)
        self.assertIn("hostPort(server)", body)
        self.assertIn('"dot dot--on"', body)
        self.assertIn("Подключён", body)

    def test_clear_after_confirm(self) -> None:
        body = block("async function clearList()", "root.addEventListener")
        self.assertIn("await confirmAction({", body)
        self.assertIn("if (!confirmed) return;", body)
        self.assertIn('api.action("vpn_clear")', body)
        self.assertLess(body.index("await confirmAction("),
                        body.index('api.action("vpn_clear")'))


class TelegramCardTests(unittest.TestCase):
    """Карточка «Telegram»: режим, значения для клиента, секрет и ссылка."""

    def test_card_present_under_servers(self) -> None:
        self.assertIn('id="tg-card"', VPN)
        self.assertIn('<h3 class="card__title">Telegram</h3>', VPN)
        self.assertLess(VPN.index('id="vpn-list"'), VPN.index('id="tg-card"'))

    def test_mode_switch_calls_backend_and_reloads(self) -> None:
        body = block("async function setTelegramMode(", "function render() {")
        self.assertIn('api.action("telegram_mode", { mode })', body)
        self.assertIn("await loadTelegram();", body)

    def test_card_reads_telegram_config(self) -> None:
        body = block("async function loadTelegram()", "async function setTelegramMode(")
        self.assertIn('api.action("telegram_config")', body)

    def test_xray_values_and_warning(self) -> None:
        self.assertIn('row("Сервер", xray.host, "xray-host")', VPN)
        self.assertIn('row("Порт", String(xray.port), "xray-port")', VPN)
        self.assertIn('row("Тип", "SOCKS5", "xray-type")', VPN)
        self.assertIn("Логин и пароль не нужны", VPN)
        self.assertIn("сначала подключите VPN", VPN)
        self.assertIn("!xray.running", VPN)

    def test_tgws_link_secret_and_status(self) -> None:
        self.assertIn('href="${esc(tgws.link || "")}"', VPN)
        self.assertIn('type="password"', VPN)
        self.assertIn("Показать", VPN)
        self.assertIn("Скрыть", VPN)
        self.assertIn("мост запущен, порт", VPN)
        self.assertIn("мост не запущен", VPN)
        self.assertIn('<ol class="tg-steps">', VPN)

    def test_copy_buttons_and_fallback(self) -> None:
        self.assertIn('data-tg="copy"', VPN)
        self.assertGreaterEqual(VPN.count("Скопировать"), 2)
        self.assertIn("navigator.clipboard.writeText", VPN)
        self.assertIn("нажмите Ctrl+C", VPN)
        self.assertIn("selectField(", VPN)


class LifecycleTests(unittest.TestCase):
    def test_destroy_aborts(self) -> None:
        self.assertIn("const controller = new AbortController();", VPN)
        self.assertRegex(VPN, r"destroy\(\)\s*\{\s*controller\.abort\(\);")

    def test_every_listener_has_signal(self) -> None:
        added = VPN.count(".addEventListener(")
        signed = len(re.findall(r"signal:\s*controller\.signal", VPN))
        self.assertGreater(added, 0)
        self.assertEqual(added, signed)

    def test_forbidden_apis_absent(self) -> None:
        for forbidden in ("pywebview.api.", "cfg[", "localStorage",
                          "http://", "https://"):
            with self.subTest(forbidden=forbidden):
                self.assertNotIn(forbidden, VPN)


class StyleTests(unittest.TestCase):
    def test_vpn_rules_present(self) -> None:
        for rule in (".vpn-text", ".vpn-row", ".vpn-row__meta",
                     ".vpn-row__sub", ".vpn-row--skeleton", ".vpn-note",
                     ".vpn-msg--error", ".inline-warn", ".vpn-actions",
                     ".tg-row", ".tg-row__value", ".tg-steps", ".tg-status"):
            with self.subTest(rule=rule):
                self.assertIn(rule, CSS)

    def test_textarea_is_mono_and_tall(self) -> None:
        start = CSS.index(".vpn-text {")
        rule = CSS[start:CSS.index("}", start)]
        self.assertIn("min-height: 96px", rule)
        self.assertIn("monospace", rule)


if __name__ == "__main__":
    unittest.main()
