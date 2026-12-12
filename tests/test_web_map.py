"""Схема подключения на Главной: активность ветвей, чипы, читаемость узлов."""

from __future__ import annotations

import re
import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import presets, web_window  # noqa: E402

WEB = web_window.web_root()

DASH = (WEB / "js" / "views" / "dashboard.js").read_text(encoding="utf-8")
MAP_CSS = (WEB / "css" / "map.css").read_text(encoding="utf-8")
INDEX = (WEB / "index.html").read_text(encoding="utf-8")

#: Активность считают ровно два места: схема (renderMap) и чипы (syncChips).
DIRECT_RULE = "const directActive = !vpnRunning && !zapretRunning;"
ZAPRET_RULE = "const zapretRunning = Boolean(zapret.running);"
VPN_RULE = "const vpnRunning = Boolean(proxy.running);"


class MapAssetTests(unittest.TestCase):
    def test_map_css_linked(self) -> None:
        self.assertIn('<link rel="stylesheet" href="css/map.css">', INDEX)

    def test_map_css_exists(self) -> None:
        self.assertTrue((WEB / "css" / "map.css").is_file())

    def test_dashboard_has_chip_markup(self) -> None:
        self.assertIn(".map-chip", DASH)
        self.assertIn('class="map-chip map-chip--tun', DASH)
        self.assertIn('class="map-chip map-chip--direct', DASH)
        self.assertIn('class="map-chip map-chip--zapret', DASH)
        self.assertIn('class="map-chip map-chip--vpn', DASH)

    def test_profile_owners_include_vpn_path(self) -> None:
        # Профили с path="vpn" (YouTube, Lost Ark, New World) должны попадать
        # на схему в ветку VPN.
        self.assertIn('const PROFILE_OWNERS = { direct: "direct", '
                      'zapret: "zapret", proxy: "vpn", vpn: "vpn", '
                      'tun: "tun" };', DASH)

    def test_lines_use_viewbox(self) -> None:
        self.assertIn('setAttribute("viewBox"', DASH)

    def test_reduced_motion_in_js_and_css(self) -> None:
        self.assertIn("prefers-reduced-motion: reduce", DASH)
        self.assertIn("prefers-reduced-motion: no-preference", MAP_CSS)
        # Класс потока ставится только при разрешённом движении; цвет ветки
        # от него не зависит — он берётся из is-active/is-muted.
        self.assertIn('flow && !reduceMotion.matches ? " map-line--flow" : ""',
                      DASH)
        # В CSS поток висит на самом классе: прямая линия в покое (is-muted)
        # тоже течёт. Прежний селектор с is-active оставлял её мёртвой.
        self.assertIn(".map-line.map-line--flow {", MAP_CSS)
        self.assertNotIn(".map-line.is-active.map-line--flow", MAP_CSS)

    def test_direct_line_tokens_and_classes(self) -> None:
        # Прямой путь — синий (--accent), активный — оранжевый (--warn).
        tokens = (WEB / "css" / "tokens.css").read_text(encoding="utf-8")
        self.assertRegex(tokens, r"--map-direct:\s*var\(--accent\)")
        self.assertRegex(tokens, r"--map-direct-active:\s*var\(--warn\)")
        for rule in (".map-line--direct {", ".map-line--direct.is-active {",
                     '.map-line--dest[data-owner="direct"] {'):
            with self.subTest(rule=rule):
                self.assertIn(rule, MAP_CSS)
        # Класс ставится линии ветки и уходит в data-owner линии адресата.
        self.assertIn('map-line--direct${active ? " is-active" : ""}', DASH)
        self.assertIn('data-owner="${esc(owner)}"', DASH)

    def test_destroy_unsubscribes(self) -> None:
        self.assertIn("destroy() {", DASH)
        self.assertIn("controller.abort();", DASH)
        self.assertIn("resizeObserver.disconnect();", DASH)


class BranchActivityTests(unittest.TestCase):
    def test_vpn_from_proxy_running(self) -> None:
        self.assertIn(VPN_RULE, DASH)
        self.assertIn("const vpnActive = vpnRunning;", DASH)
        # traffic.vpn.available не участвует в активности — только в теле узла.
        self.assertNotIn("vpnActive = Boolean(vpn.", DASH)

    def test_zapret_from_running(self) -> None:
        self.assertEqual(DASH.count(ZAPRET_RULE), 2)
        self.assertIn("lineState.zapret = zapretRunning;", DASH)

    def test_direct_requires_both_off(self) -> None:
        self.assertEqual(DASH.count(DIRECT_RULE), 2)
        self.assertIn("lineState.direct = directActive;", DASH)

    def test_active_direct_line_flows(self) -> None:
        # Прямая линия течёт всегда: она есть в любом состоянии, поэтому класс
        # потока не зависит от lineState.direct. Остальные — только активные.
        start = DASH.index("const branches = [")
        branches = DASH[start:DASH.index("];", start)]
        self.assertIn('["direct", direct, lineState.direct],', branches)
        loop = DASH.index("for (const [owner, box, active] of branches)")
        body = DASH[loop:DASH.index("tunTone", loop)]
        self.assertIn('const flow = owner === "direct" || active;', body)
        self.assertIn('map-line--flow', body)

    def test_no_system_proxy_in_activity(self) -> None:
        self.assertNotIn("status.system_proxy", DASH)
        self.assertNotIn("sysProxy", DASH)
        for line in DASH.splitlines():
            if "directActive =" in line or "vpnActive =" in line:
                with self.subTest(line=line.strip()):
                    self.assertNotIn("system_proxy", line)

    def test_direct_muted_when_other_branch_runs(self) -> None:
        # Ветка и точка DIRECT приглушаются, как только работает VPN или zapret.
        self.assertIn('setNode("direct", directActive ? "ok" : "off", directActive, !directActive,',
                      DASH)
        self.assertIn('"is-muted"', DASH)

    def test_both_branches_active_is_not_error(self) -> None:
        # Запрета на одновременную работу VPN и zapret в коде нет.
        for word in ("xor", "only one", "взаимоисключ"):
            with self.subTest(word=word):
                self.assertNotIn(word, DASH)


class ChipLabelTests(unittest.TestCase):
    #: Подпись чипа — глагол действия, не длиннее 22 символов.
    LABELS = (
        "Прямой путь", "Включить обход", "Выключить обход",
        "Подключить VPN", "Отключить VPN", "Включить TUN", "Выключить TUN",
    )

    def test_labels_present(self) -> None:
        for label in self.LABELS:
            with self.subTest(label=label):
                self.assertIn(f'"{label}"', DASH)

    def test_labels_fit_chip(self) -> None:
        for label in self.LABELS:
            with self.subTest(label=label):
                self.assertLessEqual(len(label), 22)
                self.assertNotIn("…", label)
                self.assertNotIn("...", label)

    def test_direct_chip_active_but_not_disabled(self) -> None:
        # Активный прямой путь — рабочее состояние: чип горит, но остаётся
        # нажимаемым. Выключается он только пока идёт действие (busy).
        self.assertIn('setChip("#dash-chip-direct", "Прямой путь",\n'
                      '            directActive, busy,', DASH)
        self.assertIn('directActive ? "Прямой путь сейчас работает"', DASH)
        self.assertNotIn("Прямой путь уже используется", DASH)
        self.assertIn("chip.disabled = Boolean(disabled);", DASH)

    def test_tun_hint_constant(self) -> None:
        self.assertIn("TUN выключает zapret", DASH)

    def test_zapret_and_vpn_titles_are_verbs(self) -> None:
        self.assertIn('zapretRunning ? "Выключить обход DPI" : "Включить обход DPI"', DASH)
        self.assertIn('vpnRunning ? "Отключить VPN" : "Подключить VPN"', DASH)


class NodeBodyTests(unittest.TestCase):
    def test_vpn_unavailable_text_and_reason(self) -> None:
        self.assertIn("статистика недоступна", DASH)
        self.assertIn("if (vpn.reason)", DASH)

    def test_vpn_ping_only_with_stats(self) -> None:
        start = DASH.index("if (vpn.available === false)")
        else_at = DASH.index("} else {", start)
        self.assertNotIn("latencyText", DASH[start:else_at])
        self.assertIn("latencyText(proxy.latency)", DASH[else_at:])

    def test_direct_keeps_estimate(self) -> None:
        self.assertIn('<div class="map-node__meta">оценка</div>', DASH)

    def test_zapret_domains_and_strategy_no_speed(self) -> None:
        start = DASH.index("// ZAPRET: домены и стратегия")
        end = DASH.index("// VPN: скорости", start)
        block = DASH[start:end]
        self.assertIn("доменов:", block)
        self.assertIn("стратегия:", block)
        self.assertNotIn("rates(", block)
        self.assertNotIn("rate(", block)

    def test_direct_click_stops_vpn_and_zapret(self) -> None:
        start = DASH.index('if (kind === "direct")')
        end = DASH.index('} else if (kind === "zapret")', start)
        block = DASH[start:end]
        self.assertIn('api.action("proxy_disconnect")', block)
        self.assertIn('api.action("zapret_stop")', block)

    def test_rates_format_down_up(self) -> None:
        # Скорости — двумя строками: «↓ …» и «↑ …», внутри строки переносов нет.
        self.assertIn("return [`↓ ${rate(data.in)}`, `↑ ${rate(data.out)}`];",
                      DASH)


class DestinationsTests(unittest.TestCase):
    """Третий столбец схемы: «Куда идёт трафик» по факту ``path``."""

    def test_column_markup_present(self) -> None:
        self.assertIn("Куда идёт трафик", DASH)
        for owner in ("direct", "zapret", "vpn"):
            with self.subTest(owner=owner):
                self.assertIn(f'id="dash-dests-{owner}"', DASH)
                self.assertIn(f'data-owner="{owner}"', DASH)
        # Рендер находит колонку по шаблонному селектору, а не по литералу.
        self.assertIn('id="dash-dests-direct"', DASH)
        self.assertIn("#dash-dests-${owner}", DASH)

    def test_path_comes_from_snapshot(self) -> None:
        # Ни одного зашитого маршрута по имени адресата: источник — снимок.
        self.assertRegex(DASH, r"Array\.isArray\(snap && snap\.destinations\)")
        self.assertIn("DEST_OWNERS[raw] || \"direct\"", DASH)
        # Таблица путей знает только ветки схемы, не сервисы.
        self.assertIn('const DEST_OWNERS = { direct: "direct", zapret: "zapret", '
                      'vpn: "vpn", tgws: "tgws" };', DASH)
        for ident in ("youtube", "discord"):
            with self.subTest(ident=ident):
                self.assertNotIn(f'"{ident}"', DASH)
        # Telegram упомянут только ради подписи приглушённой ветки, не для маршрута.
        self.assertIn('.find((item) => item && item.id === "telegram")', DASH)
        self.assertNotIn("DEST_OWNERS.telegram", DASH)

    def test_status_words_and_classes(self) -> None:
        self.assertIn("DEST_STATES", DASH)
        for tone, dot, word in (
                ("ok", "dot dot--on", "работает"),
                ("fail", "dot dot--bad", "не отвечает"),
                ("unknown", "dot dot--off", "не проверено")):
            with self.subTest(tone=tone):
                self.assertIn(f"{tone}: {{ tone: \"{tone}\", dot: \"{dot}\", "
                              f"word: \"{word}\" }}", DASH)
                self.assertIn(f"map-dest__state--${{state.tone}}", DASH)

    def test_unknown_path_hangs_on_direct(self) -> None:
        # Незнакомый путь падает в direct и карточка пишет «путь неизвестен».
        self.assertIn("|| \"direct\"", DASH)
        self.assertIn('"путь неизвестен"', DASH)
        self.assertIn("DEST_STATES.unknown", DASH)

    def test_tgws_branch_markup(self) -> None:
        # Четвёртая ветка схемы: свой чип, узел и столбец адресатов.
        self.assertIn('id="dash-node-tgws"', DASH)
        self.assertIn('class="map-chip map-chip--tgws is-muted" id="dash-chip-tgws"',
                      DASH)
        self.assertIn('id="dash-dests-tgws" data-owner="tgws"', DASH)
        for rule in (".map-chip--tgws", ".map-node--tgws",
                     '.map-dests[data-owner="tgws"]'):
            with self.subTest(rule=rule):
                self.assertIn(rule, MAP_CSS)

    def test_tgws_chip_labels(self) -> None:
        # Подпись — глагол режима: включить мост или вернуть Telegram на Xray.
        self.assertIn('tgwsEnabled ? "Выключить" : "Включить tg-ws-proxy"', DASH)
        self.assertIn('"Включить tg-ws-proxy"', DASH)
        self.assertIn('"Выключить"', DASH)
        self.assertIn('api.action("telegram_mode", { mode })', DASH)

    def test_tgws_line_follows_path(self) -> None:
        # path "tgws" → карточка Telegram в группе tgws, линия от узла tgws.
        self.assertIn('tgws: "tgws"', DASH)
        self.assertIn("lineState.tgws = tgwsActive;", DASH)
        self.assertIn("const tgwsActive = tgwsEnabled && tgwsRunning;", DASH)
        self.assertIn("tgws: tgwsNode", DASH)
        self.assertIn("tgws: lineState.tgws", DASH)
        self.assertIn('ownerActive[owner] ? " is-active" : " is-muted"', DASH)

    def test_tgws_muted_when_telegram_via_vpn(self) -> None:
        # В режиме xray ветка приглушена и объясняет, почему не нужна.
        self.assertIn('telegramPath === "vpn"', DASH)
        self.assertIn('"не используется (Telegram через VPN)"', DASH)
        self.assertIn('setNode("tgws", tgwsActive ? "ok" : tgwsEnabled ? "warn" : "off",',
                      DASH)

    def test_links_redrawn_by_geometry(self) -> None:
        self.assertIn("getBoundingClientRect", DASH)
        self.assertIn("data-link=", DASH)
        # Карточка — не кнопка: клика по ней в обработчиках нет.
        self.assertNotIn("closest(\".map-dest", DASH)
        self.assertIn("cursor: default", MAP_CSS)

    def test_dest_css_sizes(self) -> None:
        for rule in (".map-dest__title", ".map-dest__detail", ".map-dest__state",
                     ".map-dests-title", ".map-line--dest"):
            with self.subTest(rule=rule):
                self.assertIn(rule, MAP_CSS)
        self.assertIn("stroke-width: 1", MAP_CSS)
        # На узком экране SVG скрыт, адресаты идут под узлом.
        self.assertIn(".map-dests {\n    margin: 0 0 var(--space-3) var(--space-4);",
                      MAP_CSS)


class ProfileDestCardTests(unittest.TestCase):
    """Включённые профили — отдельные блоки в колонке адресатов."""

    def test_title_clamp_on_narrow_screen(self) -> None:
        # На 1200px карточка ужимается: обычное имя адресата — две строки,
        # имя профиля делит строку с бейджем — одна, с многоточием.
        start = MAP_CSS.index("@media (max-width: 1200px) {")
        block = MAP_CSS[start:MAP_CSS.index("\n}\n", start)]
        regular = block[block.index(
            ".map-dest:not(.map-dest--profile):not(.map-dest--note) "
            ".map-dest__title"):block.index(".map-dest--profile .map-dest__title")]
        self.assertIn("-webkit-line-clamp: 2;", regular)
        profile = block[block.index(".map-dest--profile .map-dest__title"):]
        self.assertIn("white-space: nowrap;", profile)
        self.assertIn("text-overflow: ellipsis;", profile)

    def test_profile_card_markup(self) -> None:
        self.assertIn('<article class="map-dest map-dest--profile"', DASH)
        self.assertIn('data-owner="${owner}"', DASH)
        # Бейдж — короткая подпись ветки, по которой ходит профиль. У прямого
        # пути бейджа нет: он и так виден по синей линии.
        self.assertIn("PROFILE_PATH_BADGES[owner]", DASH)
        self.assertIn('<span class="map-dest__badge">', DASH)
        for label in ("Обход DPI", "VPN", "мост"):
            with self.subTest(label=label):
                self.assertIn(f'"{label}"', DASH)
        self.assertNotIn('"Прямо"', DASH)

    def test_more_note_has_no_owner(self) -> None:
        # «и ещё N» — пометка без линии: draw() пропускает карточки без data-owner.
        start = DASH.index('if (String(item.id) === "profile:more")')
        block = DASH[start:DASH.index("if (item.profile)", start)]
        self.assertIn("map-dest--note", block)
        self.assertNotIn('data-owner="${owner}"', block)

    def test_profile_count_in_signature(self) -> None:
        start = DASH.index("function renderDestinations(")
        block = DASH[start:DASH.index("function renderMap(", start)]
        self.assertIn("const profileCount = dests.filter((item) => item && item.profile)"
                      ".length;", block)
        self.assertIn("JSON.stringify([profileCount, dests.map((item) => [", block)

    def test_profiles_come_after_regular_cards(self) -> None:
        # Обычные адресаты, под ними профили, «и ещё N» — последним.
        self.assertIn("function destRank(item) {", DASH)
        self.assertIn("if (item.profile) return 1;", DASH)
        self.assertIn('return String(item.id) === "profile:more" ? 2 : 0;', DASH)


class ChipShiftTests(unittest.TestCase):
    """Чип сажается центром на свою линию сдвигом translateY."""

    def test_chip_shift_uses_translate_y(self) -> None:
        self.assertIn('el.style.transform = value ? `translateY(${value}px)` : "";',
                      DASH)
        self.assertIn("if (chipBox) shiftY(chipEl, box.cy - chipBox.cy);", DASH)
        self.assertIn("if (tunPanel && tunChip) shiftY(tunPanel, tun.cy - tunChip.cy);",
                      DASH)

    def test_shifts_cleared_before_mobile_return(self) -> None:
        start = DASH.index("function draw() {")
        block = DASH[start:DASH.index("const width = mapEl.clientWidth", start)]
        # Сначала снимаем прошлый сдвиг — иначе transform копится от кадра к кадру.
        self.assertLess(block.index("clearShifts();"),
                        block.index("if (!svg.getClientRects().length) return;"))

    def test_shifts_reset_when_svg_hidden(self) -> None:
        # Прошлый сдвиг снимается до проверки видимости SVG: на узком экране
        # (<900px) SVG скрыт, и чипы остаются в обычном потоке. offsetParent у
        # SVGElement не работает, поэтому видимость — по getClientRects().
        start = DASH.index("function clearShifts() {")
        block = DASH[start:DASH.index("function shiftY(", start)]
        for selector in ("#dash-chip-direct", "#dash-chip-zapret",
                         "#dash-chip-vpn", "#dash-chip-tgws", ".map-tun-panel"):
            with self.subTest(selector=selector):
                self.assertIn(f'"{selector}"', DASH)
        self.assertIn('el.style.transform = "";', block)

    def test_shift_value_is_zero_on_align(self) -> None:
        # Совпало — transform пустой, а не translateY(0px): чистый DOM.
        self.assertIn('const value = Math.round(dy * 10) / 10;', DASH)


class ScenarioCompareTests(unittest.TestCase):
    """Подпись под чипами и таблица «Чем отличаются?» на Главной."""

    def test_hint_row_markup(self) -> None:
        self.assertIn('class="scenario-hint-row"', DASH)
        self.assertIn('id="dash-scenario-hint"', DASH)
        self.assertIn('id="dash-scenario-compare"', DASH)
        self.assertIn('aria-controls="dash-scenario-compare-panel"', DASH)
        self.assertIn("Чем отличаются?", DASH)
        self.assertIn('id="dash-scenario-compare-panel" hidden', DASH)
        # Подпись — summary активного сценария, а не весь hint.
        self.assertIn("current && current.summary", DASH)

    def test_table_renders_details_columns(self) -> None:
        self.assertIn('<table class="scenario-table">', DASH)
        self.assertIn('id="dash-scenario-table"', DASH)
        self.assertIn('<th scope="row">${esc(item.title || item.id)}</th>', DASH)
        for key in ("details.includes", "details.needs", "details.who"):
            with self.subTest(key=key):
                self.assertIn(f"esc({key})", DASH)

    def test_four_scenarios_have_summary_and_details(self) -> None:
        # Четыре строки таблицы: тексты берутся из details, а не выдуманы в JS.
        self.assertEqual(len(presets.SCENARIOS), 4)
        for item in presets.SCENARIOS:
            with self.subTest(scenario=item["id"]):
                self.assertTrue(str(item.get("summary") or "").strip())
                details = item.get("details") or {}
                for key in ("includes", "needs", "who"):
                    with self.subTest(key=key):
                        self.assertTrue(str(details.get(key) or "").strip())


class ProbeCardTests(unittest.TestCase):
    """Карточка адресата: слово статуса одно, время пробы — из снимка."""

    def test_probe_view_has_no_duplicate_word(self) -> None:
        start = DASH.index("function probeView(")
        end = DASH.index("function renderDestinations(", start)
        block = DASH[start:end]
        self.assertIn("spinner", block)
        self.assertNotIn("работает", block)

    def test_probe_age_from_snapshot(self) -> None:
        self.assertIn("probe_age", DASH)
        self.assertIn("probe_at", DASH)
        self.assertIn("проверено только что", DASH)
        self.assertIn("мин назад", DASH)

    def test_probe_button_keyed_on_item_flag(self) -> None:
        # Кнопка включается полем ``item.probe``, а не списком id: снимок
        # выставляет флаг и для Telegram (tgws), карточка получает кнопку.
        # Карточку собирает destCard, а renderDestinations только раскладывает её
        # по группам — проверяем обе вместе, до renderMap.
        start = DASH.index("function destCard(")
        end = DASH.index("function renderMap(", start)
        block = DASH[start:end]
        self.assertIn('const button = item.probe && phase !== "running"', block)
        self.assertIn('data-probe="${esc(item.id)}"', block)
        self.assertIn("Проверить</button>", block)
        # Telegram идёт общим циклом по снимку — без исключения по id,
        # поэтому флаг из снимка и статус/линия рендерятся как у всех.
        self.assertIn("for (const item of dests)", block)
        self.assertNotIn('item.id === "telegram"', block)


class AppUpdateBannerTests(unittest.TestCase):
    """Баннер обновления программы на Главной и его предупреждающий стиль."""

    def setUp(self) -> None:
        self.css = (WEB / "css" / "app.css").read_text(encoding="utf-8")

    def test_banner_markup_present(self) -> None:
        self.assertIn('id="dash-app-update"', DASH)
        self.assertIn("card banner banner--warn", DASH)
        self.assertIn("renderUpdateBanner(state)", DASH)
        self.assertIn("app_update", DASH)
        self.assertIn("update_available", DASH)

    def test_banner_shows_update_progress(self) -> None:
        # Обновление идёт фоновой задачей: баннер обязан показывать её
        # прогресс и держать кнопку выключенной, иначе клик выглядит мёртвым.
        self.assertIn('item.kind === "update_app"', DASH)
        self.assertIn("Обновляю программу", DASH)
        self.assertIn("button.disabled = running", DASH)

    def test_dismiss_hides_failed_banner(self) -> None:
        # «Позже» после отказа обязано убрать баннер: иначе он перерисовывается
        # заново и кнопка выглядит мёртвой. Ошибка уже показана тостом.
        start = DASH.index('root.querySelector("#dash-app-update-later")')
        block = DASH[start:DASH.index("}, { signal: controller.signal });", start)]
        self.assertIn("appUpdateFailed = \"\";", block)
        self.assertIn("appUpdateDismissed = true;", block)

    def test_task_found_by_kind_remembers_id(self) -> None:
        # Задачу, найденную по kind, запоминаем по id: без этого результат
        # теряется при перерисовке и после возврата на Главную.
        start = DASH.index("function appUpdateTask(state)")
        block = DASH[start:DASH.index("function renderUpdateBanner(state)", start)]
        self.assertIn("appUpdateJob = found.id;", block)

    def test_busy_is_translated(self) -> None:
        self.assertIn('result.error === "busy"', DASH)
        self.assertIn("обновление уже идёт", DASH)

    def test_update_button_calls_backend(self) -> None:
        self.assertIn('api.action("update_app")', DASH)
        self.assertIn('id="dash-app-update-run"', DASH)
        self.assertIn('id="dash-app-update-later"', DASH)

    def test_warn_banner_style(self) -> None:
        self.assertIn(".banner--warn", self.css)
        self.assertIn("var(--warn)", self.css)


class PanicButtonTests(unittest.TestCase):
    """Аварийное «Отключить всё»: подтверждение, один вызов, спиннер."""

    def setUp(self) -> None:
        start = DASH.index("async function runPanic()")
        self.run_panic = DASH[start:DASH.index('root.querySelector("#dash-check-all")',
                                                start)]
        self.render_panic = DASH[
            DASH.index("function renderPanic()"):
            DASH.index("// Линии: viewBox")]

    def test_button_markup(self) -> None:
        self.assertIn('id="dash-panic"', DASH)
        self.assertIn("Отключить всё</button>", DASH)

    def test_confirm_before_action(self) -> None:
        # Действие запускается только после ответа в модальном диалоге.
        self.assertIn("await confirmAction({", self.run_panic)
        self.assertIn('title: "Отключить всё?"', self.run_panic)
        self.assertIn("danger: true,", self.run_panic)
        self.assertIn("if (!confirmed) return;", self.run_panic)
        self.assertLess(self.run_panic.index("await confirmAction("),
                        self.run_panic.index('api.action("disable_all")'))

    def test_single_backend_call(self) -> None:
        self.assertEqual(DASH.count('api.action("disable_all")'), 1)
        self.assertIn('api.action("disable_all")', self.run_panic)

    def test_result_texts(self) -> None:
        self.assertIn("Выключено:", DASH)
        self.assertIn("Отключено, но интернет напрямую не отвечает",
                      self.run_panic)
        self.assertIn("internet_direct === false", self.run_panic)

    def test_partial_failure_draws_all_results(self) -> None:
        # Список шагов рисуется раньше тоста: частичный сбой его не прячет.
        self.assertIn("renderPanicReport(results, result.internet_direct);",
                      self.run_panic)
        self.assertIn("Отключено всё, кроме:", self.run_panic)
        self.assertIn('panicTone(item) === "error"', self.run_panic)
        self.assertLess(self.run_panic.index("renderPanicReport("),
                        self.run_panic.index("Отключено всё, кроме:"))
        # Отказ без списка шагов (изоляция) — единственный случай «не удалось».
        self.assertIn("!Array.isArray(result.results)", self.run_panic)

    def test_report_marks_and_warning_line(self) -> None:
        self.assertIn('id="dash-panic-report"', DASH)
        for marker in ('mark: "✓", word: "остановлено"',
                       'mark: "!", word: "не удалось"',
                       'mark: "–", word: "пропущено"'):
            self.assertIn(marker, DASH)
        # Предупреждение о прямом интернете — отдельная строка списка,
        # независимо от того, упал ли какой-то шаг.
        self.assertIn("интернет напрямую", DASH)
        self.assertIn("не отвечает", DASH)
        self.assertIn(".panic-line--skipped .panic-line__mark", MAP_CSS)
        self.assertIn(".panic-line--warning .panic-line__mark", MAP_CSS)

    def test_disabled_and_spinner_while_busy(self) -> None:
        self.assertIn("button.disabled = panicBusy || pending > 0;", self.render_panic)
        self.assertIn('<span class="spinner spinner--sm"></span><span>отключаю…</span>',
                      self.render_panic)
        # renderPanic вызывается и при старте, и после завершения.
        self.assertGreaterEqual(DASH.count("renderPanic();"), 2)

    def test_busy_reset_in_finally(self) -> None:
        # panicBusy снимается в finally — кнопка не остаётся заблокированной.
        finally_at = self.run_panic.index("} finally {")
        self.assertIn("panicBusy = false;", self.run_panic[finally_at:])


if __name__ == "__main__":
    unittest.main()
