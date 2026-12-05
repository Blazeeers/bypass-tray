"""Мастер первичной настройки: восемь шагов, действия и порядок вызовов.

Проверки по тексту модуля (как test_web_vpn): JS не исполняется, поэтому
ловим контракт — имена действий из белого списка ``api.ACTIONS``, источник
задач (``state.jobs`` из store) и запреты (никакого pywebview/localStorage).
"""

from __future__ import annotations

import json
import re
import shutil
import subprocess
import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import web_window  # noqa: E402

WEB = web_window.web_root()
WIZARD = (WEB / "js" / "views" / "wizard.js").read_text(encoding="utf-8")
APP = (WEB / "js" / "app.js").read_text(encoding="utf-8")
NODE = shutil.which("node")


def block(start: str, end: str) -> str:
    """Фрагмент текста от ``start`` до следующего ``end``."""
    begin = WIZARD.index(start)
    return WIZARD[begin:WIZARD.index(end, begin)]


class RouteTests(unittest.TestCase):
    def test_router_imports_mount(self) -> None:
        # app.js ждёт именованный экспорт mount; иначе раздел не монтируется.
        self.assertIn('import { mount as wizardView } from "./views/wizard.js";',
                      APP)
        self.assertIn('{ id: "wizard", title: "Мастер", view: wizardView }', APP)
        self.assertIn("export function mount(root)", WIZARD)


class StepsTests(unittest.TestCase):
    def test_order_and_labels(self) -> None:
        pairs = re.findall(r'\{ id: "(\w+)", label: "([^"]+)" \}', WIZARD)
        self.assertEqual(
            pairs,
            [("transfer", "Перенос"), ("components", "Компоненты"),
             ("vpn", "VPN"), ("telegram", "Telegram"),
             ("profiles", "Профили"), ("strategy", "Стратегия"),
             ("verify", "Проверка"), ("autostart", "Готово")],
        )
        # Подписи попадают в индикатор шагов, а не живут в комментарии.
        body = block("function renderSteps()", "// ---- Шаги: тела")
        self.assertIn("step.label", body)
        self.assertIn("wizard-step__num", body)

    def test_body_switch_covers_all_steps(self) -> None:
        body = block("function renderBody()", "// ---- Футер")
        for step in ("transfer", "components", "vpn", "telegram", "profiles",
                     "strategy", "verify", "autostart"):
            with self.subTest(step=step):
                self.assertIn(f'case "{step}":', body)


class TransferTests(unittest.TestCase):
    def setUp(self) -> None:
        self.body = block("function renderTransfer()", "function componentOf(")

    def test_keep_reset_import_for_legacy(self) -> None:
        self.assertIn("if (!transfer.legacy_found)", self.body)
        self.assertIn('data-action="transfer-import"', self.body)
        self.assertIn('data-action="transfer-keep"', self.body)
        self.assertIn('data-action="transfer-reset"', self.body)
        # Запасная ветка «не найдено» возвращается до кнопок.
        clean_at = self.body.index("Прежних настроек не найдено")
        self.assertIn("return", self.body[clean_at:])

    def test_legacy_summary_from_source(self) -> None:
        self.assertIn("transfer.legacy", self.body)
        self.assertIn("transfer.legacy_path", self.body)
        self.assertIn("summary.subscription", self.body)
        self.assertIn("summary.zapret_dir", self.body)
        self.assertIn("Найдены прежние настройки", self.body)
        self.assertIn("серверов", self.body)
        self.assertIn("профилей", self.body)

    def test_modes_are_sent(self) -> None:
        self.assertIn('api.action("wizard_transfer", { mode: "keep" })', WIZARD)
        self.assertIn('api.action("wizard_transfer", { mode: "import" })', WIZARD)
        reset = block('case "transfer-reset":', 'case "install":')
        self.assertIn("await confirmAction({", reset)
        self.assertLess(reset.index("await confirmAction("),
                        reset.index('api.action("wizard_transfer", { mode: "reset" })'))


class ComponentsTests(unittest.TestCase):
    def setUp(self) -> None:
        self.body = block("function renderComponents()", "function vpnSaved(")

    def test_install_button_and_action(self) -> None:
        self.assertIn('data-action="install"', self.body)
        install = block("async function installAll()", "async function saveVpn(")
        self.assertIn('api.action("wizard_install_all")', install)
        self.assertIn("result.job", install)
        self.assertIn("await trackJob(jobId)", install)

    def test_progress_from_jobs(self) -> None:
        self.assertIn("const job = activeJobId ? jobs[activeJobId] : null;",
                      self.body)
        self.assertIn("job.percent", self.body)
        self.assertIn("%</span>", self.body)

    def test_error_line_is_red(self) -> None:
        self.assertIn("job.error", self.body)
        self.assertIn('style="color:var(--danger,#e5484d);margin:0"', self.body)

    def test_jobs_come_from_store(self) -> None:
        # store.js держит массив задач, не словарь: индексация по id
        # через state.jobs[id] всегда давала undefined.
        self.assertIn("Array.isArray(stateRef.jobs) ? stateRef.jobs : []", WIZARD)
        self.assertIn("stateRef = state || stateRef;", WIZARD)
        self.assertIn('api.call("get_jobs")', WIZARD)

    def test_table_reads_installed_contract(self) -> None:
        # Таблица и готовность шага читают одну структуру: installed/version/
        # latest/update_available, а не прежний плоский zapret/core/tgws.
        body = block("function componentCell(", "function renderComponents(")
        self.assertIn("data.installed", body)
        self.assertIn("data.version", body)
        self.assertIn("data.latest", body)
        self.assertIn("data.update_available", body)
        render = block("function renderComponents()", "function vpnSaved(")
        self.assertIn("componentOf(item.id)", render)
        self.assertIn("cells.installedText", render)


@unittest.skipUnless(NODE, "node не установлен")
class ComponentRenderTests(unittest.TestCase):
    """Таблица компонентов: установлено — версия/«да», отсутствует — «нет»."""

    def _cell(self, data: dict) -> dict:
        start = WIZARD.index("function componentCell(")
        end = WIZARD.index("function renderComponents(", start)
        script = (
            "const str = (v) => (v === undefined || v === null ? '' : String(v));"
            "const esc = (s) => String(s);"
            + WIZARD[start:end]
            + "; process.stdout.write(JSON.stringify(componentCell("
            + json.dumps(data, ensure_ascii=False) + ")));"
        )
        done = subprocess.run([NODE, "-e", script], capture_output=True,
                              text=True, encoding="utf-8", timeout=60)
        self.assertEqual(done.returncode, 0, done.stderr)
        return json.loads(done.stdout)

    def test_installed_shows_version(self) -> None:
        cell = self._cell({"installed": True, "version": "2.0.0",
                           "latest": "2.0.9", "update_available": True})
        self.assertEqual(cell["installedText"], "2.0.0")
        self.assertEqual(cell["availableText"], "2.0.9")
        self.assertEqual(cell["badge"], {"tone": "warn",
                                         "text": "есть обновление"})

    def test_missing_shows_no(self) -> None:
        cell = self._cell({"installed": False, "version": "",
                           "latest": None, "update_available": None})
        self.assertEqual(cell["installedText"], "нет")
        self.assertEqual(cell["availableText"], "—")
        self.assertEqual(cell["badge"]["text"], "не установлено")


class VpnTests(unittest.TestCase):
    def test_textarea_created_in_mount(self) -> None:
        body = block("function renderVpn()", "function maskSecret(")
        self.assertNotIn("textarea", body)
        self.assertIn("<div data-vpn-slot></div>", body)
        mount_at = WIZARD.index("export function mount(root)")
        create_at = WIZARD.index('vpnArea = document.createElement("textarea");')
        self.assertGreater(create_at, mount_at)
        self.assertEqual(WIZARD.count('vpnArea.id = "wizard-vpn"'), 1)
        # Поле переезжает в слот при перерисовке, а не создаётся заново.
        self.assertIn("vpnArea.parentNode !== slot", WIZARD)

    def test_save_sends_text(self) -> None:
        body = block("async function saveVpn()", "async function connectBest(")
        self.assertIn("vpnArea.value", body)
        self.assertIn('api.action("wizard_vpn_save", { text })', body)
        self.assertIn("Вставьте ссылку или подписку", body)

    def test_save_refreshes_status(self) -> None:
        # После успешного сохранения «Далее» активна: статус перечитывается,
        # введённый текст и сообщение об успехе остаются.
        body = block("async function saveVpn()", "async function connectBest(")
        self.assertIn('api.call("wizard_status")', body)
        self.assertLess(body.index("vpnSave = await api.action"),
                        body.index('api.call("wizard_status")'))
        self.assertNotIn("vpnArea.value =", body)
        self.assertIn("if (fresh) status = fresh;", body)

    def test_connect_best_server(self) -> None:
        body = block("async function connectBest()", "async function checkTelegram(")
        self.assertIn('api.action("connect_best")', body)
        self.assertIn("result.accepted === false", body)
        self.assertIn("vpnConnecting = true;", body)
        self.assertIn('connected: true', body)

    def test_connecting_state_visible(self) -> None:
        body = block("function renderVpnSave()", "function renderVpn()")
        self.assertIn("if (vpnConnecting) return", body)
        self.assertIn("Подключаю…", body)
        self.assertIn("Подключено · ", body)

    def test_saved_shape_follows_action_result(self) -> None:
        # api.action отдаёт accepted/error, а не ok: проверка по «ok»
        # молча считала бы успех провалом.
        body = block("function vpnSaved()", "function vpnCount(")
        self.assertIn("vpnSave.accepted !== false", body)
        self.assertIn("!vpnSave.error", body)


class VerifyTests(unittest.TestCase):
    """Шаг «Проверка»: строки по сервисам, подсказки, явное «Далее»."""

    def test_rows_show_path_state_time(self) -> None:
        body = block("function verifyRows()", "function renderVerify(")
        self.assertIn("services", body)
        self.assertIn("status.results.verify", body)
        self.assertIn("row.path", body)
        self.assertIn("VERIFY_TEXT[state]", body)
        self.assertIn("verifyTime(row.ms)", body)
        self.assertIn("row.hint", body)

    def test_buttons_and_failed_label(self) -> None:
        body = block("function renderVerify()", "function renderAutostart(")
        self.assertIn("Проверить снова", body)
        self.assertIn('data-action="test"', body)
        self.assertIn('data-action="next"', body)
        self.assertIn("Далее всё равно", body)
        self.assertIn("verifyFailed()", body)

    def test_test_does_not_advance_by_itself(self) -> None:
        # Шаг переходит только явным «Далее»: runVerify не зовёт wizard_next.
        body = block("async function runVerify()", "async function onClick(")
        self.assertIn('api.action("wizard_test")', body)
        self.assertNotIn('wizard_next', body)
        self.assertNotIn('wizard_finish', body)


class TelegramTests(unittest.TestCase):
    def test_config_loaded_on_step(self) -> None:
        body = block("async function loadStep()", "async function refresh()")
        self.assertIn('api.action("telegram_config")', body)

    def test_link_tg_scheme_and_mask(self) -> None:
        body = block("function renderTelegram()", "function renderProfiles(")
        self.assertIn("tg://", body)
        self.assertIn("maskSecret(tgws.link)", body)
        self.assertIn('data-action="tg-copy"', body)
        mask = block("function maskSecret(", "function modeLabel(")
        self.assertIn("(secret=)([^&]+)", mask)
        self.assertIn("••••", mask)

    def test_probe_uses_public_method(self) -> None:
        # probe_destinations нет в api.ACTIONS — это метод фасада.
        body = block("async function checkTelegram()", "async function copyTgLink(")
        self.assertIn('api.call("probe_destinations", ["telegram"])', body)


class ProfilesTests(unittest.TestCase):
    def test_tiles_are_data_driven(self) -> None:
        # Плитки фиксированы константой, но показываются только те, что есть
        # в каталоге get_profiles: иначе клик отправил бы неизвестный id.
        body = block("function renderProfiles()", "function renderStrategy(")
        self.assertIn("availableIds()", body)
        self.assertIn('data-profile="${esc(item.id)}"', body)
        self.assertIn("esc(item.title)", body)
        self.assertIn("esc(item.note)", body)

    def test_only_two_profiles(self) -> None:
        # Шаг «Профили» — минимум выбора: игры с античитом и стримы.
        # Остальное (YouTube, Discord, Telegram) настроено в базовом режиме.
        declared = re.search(r"const WIZARD_PROFILES = \[(.*?)\n\];", WIZARD, re.S)
        self.assertIsNotNone(declared, "в wizard.js нет константы WIZARD_PROFILES")
        body = declared.group(1)
        self.assertEqual(re.findall(r'id: "([a-z0-9-]+)"', body),
                         ["valorant", "obs"])
        for absent in ("youtube", "discord", "steam", "twitch", "minecraft"):
            with self.subTest(absent=absent):
                self.assertNotIn(f'id: "{absent}"', body)
        self.assertIn("Игры с античитом", body)
        self.assertIn("Стримы из OBS", body)

    def test_step_text_explains(self) -> None:
        body = block("function renderProfiles()", "function renderStrategy(")
        self.assertIn("<h2>Профили</h2>", body)
        self.assertIn("Профиль — готовый набор правил под один сервис", body)
        self.assertIn(
            "YouTube, Discord и Telegram уже настроены в базовом режиме", body)
        self.assertIn("Если нужного нет — пропустите", body)

    def test_link_to_profiles_screen(self) -> None:
        body = block("function renderProfiles()", "function renderStrategy(")
        self.assertIn('href="#/profiles"', body)
        self.assertIn("Другой сервис или игра", body)
        self.assertIn("Собрать свой профиль из шаблона", body)

    def test_no_badges_on_tiles(self) -> None:
        # Бейджи VPN/античита с плиток убраны: причина уже в подписи плитки.
        self.assertNotIn("VPN_BADGES", WIZARD)
        body = block("function renderProfiles()", "function renderStrategy(")
        self.assertNotIn("badge", body)
        self.assertNotIn("античит:", body)

    def test_apply_is_sequential_and_waits(self) -> None:
        body = block("async function applyProfiles()", "async function runSweep(")
        self.assertIn("for (const id of ids)", body)
        self.assertIn('api.action("profile_apply", { id })', body)
        self.assertLess(body.index("for (const id of ids)"),
                        body.index("await trackJob(jobId)"))
        track = block("async function trackJob(id)", "function noteFor(")
        self.assertIn("if (job.done) return job;", track)


class FooterTests(unittest.TestCase):
    def setUp(self) -> None:
        self.body = block("function renderFooter()", "function renderDone(")

    def test_nav_respects_flags(self) -> None:
        self.assertIn("st.can_back", self.body)
        self.assertIn("st.can_next", self.body)
        self.assertIn('data-action="back"', self.body)
        self.assertIn('data-action="next"', self.body)

    def test_skip_only_when_skippable(self) -> None:
        self.assertIn("skippable.includes(st.step)", self.body)
        self.assertIn("${canSkip ?", self.body)
        self.assertIn('data-action="skip"', self.body)

    def test_finish_on_last_step(self) -> None:
        self.assertIn('data-action="finish"', self.body)
        self.assertIn("Готово", self.body)
        finish = block('case "finish":', 'case "home":')
        self.assertIn('api.action("wizard_finish", { autostart })', finish)


class FooterReasonTests(unittest.TestCase):
    """Причина недоступной «Далее» видна строкой под кнопками, не только в title."""

    def setUp(self) -> None:
        self.body = block("function renderFooter()", "function renderDone(")
        self.note = block("function reasonNote(st)", "function stepFailed(")

    def test_note_inline_element(self) -> None:
        self.assertIn('class="inline-note"', self.note)
        self.assertIn("${esc(text)}", self.note)
        self.assertIn("${reason}", self.body)

    def test_text_source_notes_then_reason(self) -> None:
        # Сначала заметка шага, иначе reason из wizard_status.
        self.assertIn("notes[st.step]", self.note)
        self.assertIn("text = st.reason || \"\"", self.note)

    def test_hidden_when_can_next(self) -> None:
        self.assertIn('if (!st || st.can_next) return "";', self.note)


@unittest.skipUnless(NODE, "node не установлен")
class ReasonRenderTests(unittest.TestCase):
    """Рендер проверяется запуском reasonNote в node, а не по тексту."""

    def _call(self, calls: list[dict]) -> list[str]:
        start = WIZARD.index("function reasonNote(st)")
        depth, end = 0, len(WIZARD)
        for pos in range(WIZARD.index("{", start), len(WIZARD)):
            if WIZARD[pos] == "{":
                depth += 1
            elif WIZARD[pos] == "}":
                depth -= 1
                if depth == 0:
                    end = pos + 1
                    break
        script = (
            "const make = new Function('esc', " + json.dumps(WIZARD[start:end])
            + " + '; return reasonNote;');"
            "const f = make((s) => String(s));"
            "const args = " + json.dumps(calls, ensure_ascii=False) + ";"
            "process.stdout.write(JSON.stringify(args.map(f)));"
        )
        done = subprocess.run([NODE, "-e", script], capture_output=True,
                              text=True, encoding="utf-8", timeout=60)
        self.assertEqual(done.returncode, 0, done.stderr)
        return json.loads(done.stdout)

    def test_note_only_when_blocked(self) -> None:
        blocked, passed, empty, noted = self._call([
            {"step": "vpn", "can_next": False, "notes": {},
             "reason": "нет сохранённых серверов"},
            {"step": "vpn", "can_next": True, "notes": {},
             "reason": "нет сохранённых серверов"},
            {"step": "vpn", "can_next": False, "notes": {}, "reason": ""},
            {"step": "vpn", "can_next": False,
             "notes": {"vpn": "заметка шага"}, "reason": "иное"},
        ])
        self.assertEqual(
            blocked, '<p class="inline-note">нет сохранённых серверов</p>')
        self.assertEqual(passed, "")
        self.assertEqual(empty, "")
        self.assertEqual(noted, '<p class="inline-note">заметка шага</p>')


class DoneTests(unittest.TestCase):
    def test_is_done_panel(self) -> None:
        body = block("function render()", "// ---- Данные")
        self.assertIn('status.is_done || status.step === "done"', body)

    def test_done_text_and_exit(self) -> None:
        body = block("function renderDone()", "function attachVpnArea(")
        self.assertIn("<h2>Всё настроено</h2>", body)
        self.assertIn('data-action="home"', body)


class LifecycleTests(unittest.TestCase):
    def test_destroy_aborts(self) -> None:
        self.assertIn("new AbortController()", WIZARD)
        self.assertRegex(WIZARD, r"destroy\(\)\s*\{\s*controller\.abort\(\);")
        self.assertIn("vpnArea.remove()", WIZARD)

    def test_every_listener_has_signal(self) -> None:
        added = len(re.findall(r"\.addEventListener\(", WIZARD))
        signed = len(re.findall(r"signal:\s*controller\.signal", WIZARD))
        self.assertGreater(added, 0)
        self.assertEqual(added, signed)

    def test_update_rerenders_on_real_change(self) -> None:
        self.assertIn("if (status && signature() !== lastKey) render();", WIZARD)

    def test_no_double_execution_fallback(self) -> None:
        # Старый query() повторял чтение через command(), а command()
        # откатывался на api.call для имён, которых нет среди методов.
        self.assertNotIn("async function command(", WIZARD)
        self.assertNotIn(".catch(() => command(", WIZARD)


class ForbiddenTests(unittest.TestCase):
    def test_no_forbidden_apis(self) -> None:
        for forbidden in ("pywebview.api.", "cfg[", "localStorage",
                          "http://", "https://"):
            with self.subTest(forbidden=forbidden):
                self.assertNotIn(forbidden, WIZARD)


if __name__ == "__main__":
    unittest.main()
