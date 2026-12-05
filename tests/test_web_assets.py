"""Ассеты фронтенда: локальность, существование файлов, палитра токенов."""

from __future__ import annotations

import re
import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import web_window  # noqa: E402

WEB = web_window.web_root()

#: Палитра из ТЗ: каждый цвет обязан быть в tokens.css.
DARK_PALETTE = (
    "#121417", "#1A1D21", "#23272C", "#2C3138", "#31363C", "#6B747D",
    "#E8EAED", "#A8B0B8", "#8B949E", "#6CB0FF", "#3FB950", "#0B0D10",
    "#E3B341", "#F97066",
)
LIGHT_PALETTE = (
    "#F6F7F9", "#FFFFFF", "#E3E6EA", "#7F8A95", "#14181D", "#4C555F",
    "#5C6670", "#0B62D6", "#1A7F37", "#B42318", "#8A5A00", "#E8F3EC",
    "#15682E",
)

#: Имена токенов, на которые опирается app.css.
REQUIRED_TOKENS = (
    "--bg", "--surface", "--surface-2", "--surface-3", "--border",
    "--border-strong", "--text", "--text-2", "--text-muted", "--accent",
    "--success", "--warn", "--error", "--map-direct", "--map-direct-active",
    "--radius-panel", "--radius-control",
    "--radius-button", "--control-h", "--button-lg-h", "--nav-h",
    "--text-base-size", "--text-caption-size", "--text-subtitle-size",
    "--text-title-size", "--space-1", "--space-2", "--space-3", "--space-4",
    "--space-5", "--space-6", "--font-ui",
)


def asset_text(path: Path) -> str:
    return path.read_text(encoding="utf-8")


class IndexTests(unittest.TestCase):
    def setUp(self) -> None:
        self.html = asset_text(WEB / "index.html")

    def test_local_links_exist(self) -> None:
        refs = re.findall(r'(?:href|src)="([^"]+)"', self.html)
        local = [ref for ref in refs
                 if not ref.startswith(("#", "data:", "javascript:"))]
        self.assertTrue(local, "в index.html нет локальных ссылок")
        for ref in local:
            with self.subTest(ref=ref):
                self.assertTrue((WEB / ref).is_file(), f"нет файла {ref}")

    def test_six_nav_items(self) -> None:
        views = re.findall(r'data-view="([^"]+)"', self.html)
        self.assertEqual(views, ["dashboard", "profiles", "vpn",
                                 "diagnostics", "journal", "settings"])

    def test_single_module_entry(self) -> None:
        scripts = re.findall(r"<script[^>]*>", self.html)
        modules = [tag for tag in scripts if 'type="module"' in tag]
        self.assertEqual(len(modules), 1)
        self.assertIn('src="js/app.js"', modules[0])
        # Все скрипты — локальные файлы, без инлайна и CDN.
        for tag in scripts:
            with self.subTest(tag=tag):
                self.assertIn('src="js/', tag)

    def test_theme_toggle_present(self) -> None:
        self.assertIn('id="theme-toggle"', self.html)


class LocalOnlyTests(unittest.TestCase):
    def test_no_external_urls(self) -> None:
        for path in sorted(WEB.rglob("*")):
            if path.suffix.lower() not in (".html", ".css", ".js"):
                continue
            text = asset_text(path)
            with self.subTest(file=str(path.relative_to(WEB))):
                self.assertIsNone(re.search(r"https?://", text),
                                  f"{path.name}: внешняя ссылка недопустима")

    def test_no_cdn_words(self) -> None:
        banned = ("cdn.", "unpkg", "jsdelivr", "fonts.googleapis",
                  "fonts.gstatic", "googleapis")
        for path in sorted(WEB.rglob("*")):
            if path.suffix.lower() not in (".html", ".css", ".js"):
                continue
            text = asset_text(path).lower()
            for word in banned:
                with self.subTest(file=path.name, word=word):
                    self.assertNotIn(word, text)

    def test_js_imports_resolve(self) -> None:
        pattern = re.compile(r'(?:from|import)\s+"(\.{1,2}/[^"]+)"')
        for path in sorted((WEB / "js").rglob("*.js")):
            text = asset_text(path)
            for ref in pattern.findall(text):
                with self.subTest(file=str(path.relative_to(WEB)), ref=ref):
                    target = (path.parent / ref).resolve()
                    self.assertTrue(target.is_file(), f"нет модуля {ref}")

    def test_view_modules_exist(self) -> None:
        for name in ("dashboard", "profiles", "vpn", "diagnostics", "journal",
                     "settings", "wizard"):
            with self.subTest(view=name):
                self.assertTrue((WEB / "js" / "views" / f"{name}.js").is_file())


class TokenTests(unittest.TestCase):
    def setUp(self) -> None:
        self.css = asset_text(WEB / "css" / "tokens.css")

    def test_palette_present(self) -> None:
        upper = self.css.upper()
        for color in DARK_PALETTE + LIGHT_PALETTE:
            with self.subTest(color=color):
                self.assertIn(color.upper(), upper)

    def test_required_tokens_defined(self) -> None:
        for name in REQUIRED_TOKENS:
            with self.subTest(token=name):
                self.assertRegex(self.css, rf"{re.escape(name)}\s*:")

    def test_theme_selectors(self) -> None:
        self.assertIn('[data-theme="light"]', self.css)
        self.assertIn("prefers-color-scheme: light", self.css)


class DashboardScenarioAssetsTests(unittest.TestCase):
    """Главная: подпись сценария и кнопка сравнения сценариев."""

    def test_hint_and_compare_button(self) -> None:
        text = asset_text(WEB / "js" / "views" / "dashboard.js")
        self.assertIn('id="dash-scenario-hint"', text)
        self.assertIn("Чем отличаются?", text)
        self.assertIn('id="dash-scenario-compare"', text)


class ProfilesViewTests(unittest.TestCase):
    """Каталог профилей: бейджи VPN, чип «Вне РФ», античит и статус в РФ."""

    def setUp(self) -> None:
        self.text = asset_text(WEB / "js" / "views" / "profiles.js")
        self.css = asset_text(WEB / "css" / "app.css")

    def test_vpn_badges(self) -> None:
        for label in ("нужен VPN", "VPN при сбоях", "нужен аккаунт региона"):
            with self.subTest(label=label):
                self.assertIn(f'label: "{label}"', self.text)
        self.assertIn(".badge--muted", self.css)

    def test_outside_rf_chip(self) -> None:
        self.assertIn('{ id: "outside", title: "Вне РФ" }', self.text)
        self.assertIn('profile.category === "games"', self.text)
        self.assertIn('String(profile.vpn || "no") !== "no"', self.text)

    def test_anticheat_row(self) -> None:
        self.assertIn("античит: ${esc(profile.anticheat)}", self.text)

    def test_rf_status_and_vpn_note(self) -> None:
        self.assertIn("profile.rf_status", self.text)
        self.assertIn('class="profile-card__meta profile-card__rf"', self.text)
        self.assertIn("profile.vpn_note", self.text)

    def test_anticheat_hidden_for_direct_vpn(self) -> None:
        # Полностью прямой профиль (vpn === "no") не выводит строку античита:
        # WinDivert его не касается.
        self.assertIn('profile.anticheat && String(profile.vpn || "no") !== "no"',
                      self.text)

    def test_custom_profile_form_assets(self) -> None:
        # Форма своего профиля: три варианта пути (радио-карточки), общий
        # стиль поля и действия экспорта/импорта, которые зовёт фронт.
        start = self.text.index("const PATH_OPTIONS = [")
        options = self.text[start:self.text.index("];", start)]
        self.assertEqual(len(re.findall(r'\{ value: "', options)), 3)
        for value in ("direct", "zapret", "vpn"):
            with self.subTest(value=value):
                self.assertIn(f'value: "{value}"', options)
        self.assertIn(".path-card {", self.css)
        self.assertIn(".dialog__textarea", self.css)
        self.assertIn('"profile_import"', self.text)
        self.assertIn('"profile_export"', self.text)


class SettingsViewTests(unittest.TestCase):
    def test_six_accordions(self) -> None:
        text = asset_text(WEB / "js" / "views" / "settings.js")
        self.assertEqual(text.count('details("'), 6)
        self.assertIn("Расширенные", text)
        self.assertIn("Программа", text)
        self.assertIn('details("program", sectionProgram()', text)

    def test_settings_use_api_actions_only(self) -> None:
        text = asset_text(WEB / "js" / "views" / "settings.js")
        self.assertIn("api.action(", text)
        for forbidden in ("pywebview.api.", "cfg[", "localStorage"):
            with self.subTest(forbidden=forbidden):
                self.assertNotIn(forbidden, text)


class SettingsComponentsTests(unittest.TestCase):
    """Блок «Компоненты»: переключатель, таблица и действия обновления."""

    def setUp(self) -> None:
        self.text = asset_text(WEB / "js" / "views" / "settings.js")

    def test_auto_toggle_present(self) -> None:
        self.assertIn('checkbox("auto_components"', self.text)
        self.assertIn('change === "auto_components"', self.text)
        self.assertIn('api.action("set_auto_update_components"', self.text)

    def test_components_table_present(self) -> None:
        self.assertIn("function sectionComponents()", self.text)
        self.assertIn("scenario-table", self.text)
        for header in ("компонент", "установлено", "доступно", "действие"):
            with self.subTest(header=header):
                self.assertIn(header, self.text)

    def test_update_and_check_actions(self) -> None:
        self.assertIn('data-act="component-update"', self.text)
        self.assertIn('data-act="components-check"', self.text)
        self.assertIn('data-act="components-ensure"', self.text)
        for action in ("components_update", "components_check",
                       "components_ensure"):
            with self.subTest(action=action):
                self.assertIn(f'api.action("{action}"', self.text)


class WizardViewTests(unittest.TestCase):
    """Мастер: восемь шагов, действия бэкенда и lifecycle-контракт."""

    def setUp(self) -> None:
        self.text = asset_text(WEB / "js" / "views" / "wizard.js")

    def test_eight_steps_with_labels(self) -> None:
        # Порядок шагов совпадает с wizard.STEPS на бэкенде.
        order = re.findall(r'\{ id: "(\w+)", label: "([^"]+)" \}', self.text)
        self.assertEqual(
            [step for step, _ in order],
            ["transfer", "components", "vpn", "telegram", "profiles",
             "strategy", "verify", "autostart"],
        )
        labels = [label for _, label in order]
        self.assertEqual(
            labels,
            ["Перенос", "Компоненты", "VPN", "Telegram", "Профили",
             "Стратегия", "Проверка", "Готово"],
        )

    def test_wizard_calls_backend(self) -> None:
        for action in ("wizard_install_all", "wizard_transfer_status",
                       "wizard_transfer", "wizard_vpn_save", "telegram_config",
                       "profile_apply", "wizard_finish"):
            with self.subTest(action=action):
                self.assertIn(f'"{action}"', self.text)
        # Живая проба — публичный метод фасада, а не действие белого списка.
        self.assertIn('api.call("probe_destinations", ["telegram"])', self.text)

    def test_wizard_footer_next_and_back(self) -> None:
        self.assertIn('data-action="next"', self.text)
        self.assertIn('data-action="back"', self.text)
        self.assertIn('class="wizard-footer"', self.text)
        # Класс и действие — отдельные признаки: между ними стоит
        # disabled-выражение, порядок атрибутов контрактом не является.
        self.assertIn("button--primary", self.text)
        self.assertIn('data-action="finish"', self.text)

    def test_footer_respects_can_back_and_can_next(self) -> None:
        # Выражение блокировки может быть инлайном или вынесенным в nextState —
        # проверяем сам признак, а не форму записи.
        footer = self.text[
            self.text.index("function renderFooter()"):
            self.text.index("function renderDone(")
        ]
        self.assertRegex(footer, r'!st\.can_back \|\| busy \? "disabled" : ""')
        self.assertRegex(footer, r'!st\.can_next \|\| busy \? "disabled" : ""')

    def test_destroy_aborts_and_signals(self) -> None:
        self.assertIn("new AbortController()", self.text)
        self.assertRegex(self.text, r"destroy\(\)\s*\{\s*controller\.abort\(\);")
        added = len(re.findall(r"\.addEventListener\(", self.text))
        signed = len(re.findall(r"signal:\s*controller\.signal", self.text))
        self.assertGreater(added, 0)
        self.assertEqual(added, signed)

    def test_no_forbidden_apis(self) -> None:
        for forbidden in ("pywebview.api.", "cfg[", "localStorage", "http://"):
            with self.subTest(forbidden=forbidden):
                self.assertNotIn(forbidden, self.text)


class SettingsRemovalTests(unittest.TestCase):
    """Удаление программы из настроек: чекбокс данных и опасная кнопка."""

    def setUp(self) -> None:
        self.text = asset_text(WEB / "js" / "views" / "settings.js")
        start = self.text.index("async function removeProgram()")
        self.remove = self.text[start:self.text.index("// ---- события", start)]

    def test_removal_section_markup(self) -> None:
        self.assertIn('data-act="uninstall"', self.text)
        self.assertIn('id="uninstall-include-data"', self.text)
        self.assertIn("button--danger", self.text)
        self.assertIn("Удалить программу", self.text)

    def test_removal_dialog_shows_folder(self) -> None:
        self.assertIn("snap.app_update || {}", self.text)
        self.assertIn("Будет удалена папка", self.text)
        self.assertIn("папка ${targetDir}", self.remove)

    def test_include_data_sent_to_backend(self) -> None:
        self.assertIn('const includeData = Boolean(', self.remove)
        self.assertIn('api.action("uninstall", { include_data: includeData })',
                      self.remove)

    def test_confirm_twice_for_data(self) -> None:
        # Первый диалог — об удалении, второй (только с данными) — об их потере.
        self.assertEqual(self.remove.count("await confirmAction({"), 2)
        self.assertIn("if (!confirmed) return;", self.remove)
        self.assertIn("if (!sure) return;", self.remove)
        self.assertLess(self.remove.index("if (!confirmed) return;"),
                        self.remove.index('api.action("uninstall"'))

    def test_locked_until_answer(self) -> None:
        # Повторный запуск блокируется флагом, ошибка снимает блокировку.
        self.assertIn("if (uninstallLocked || uninstallStarted) return;", self.remove)
        self.assertIn("uninstallStarted = true;", self.remove)
        self.assertIn("uninstallLocked = false;", self.remove)

    def test_forbidden_apis_absent(self) -> None:
        for forbidden in ("pywebview.api.", "cfg[", "localStorage", "http://",
                          "https://"):
            with self.subTest(forbidden=forbidden):
                self.assertNotIn(forbidden, self.text)


class DialogAssetTests(unittest.TestCase):
    """Модальное подтверждение: нативный <dialog> в dom.js и стили в app.css."""

    def setUp(self) -> None:
        self.dom = asset_text(WEB / "js" / "dom.js")
        self.css = asset_text(WEB / "css" / "app.css")

    def test_dialog_markup(self) -> None:
        self.assertIn('document.createElement("dialog")', self.dom)
        self.assertIn('dialog.className = "dialog";', self.dom)
        self.assertIn('class="dialog__actions"', self.dom)

    def test_native_modal_and_result(self) -> None:
        self.assertIn("dialog.showModal();", self.dom)
        self.assertIn("dialog.returnValue === \"confirm\"", self.dom)
        # Без showModal — запасной window.confirm, а не падение.
        self.assertIn('typeof dialog.showModal !== "function"', self.dom)
        self.assertIn("window.confirm(", self.dom)

    def test_cancel_paths(self) -> None:
        # Escape (нативно) и клик по фону дают close("cancel") и false.
        self.assertIn('dialog.close("cancel")', self.dom)
        self.assertIn("dialog.remove();", self.dom)
        self.assertIn("returnValue", self.dom)

    def test_dialog_css(self) -> None:
        for rule in (".dialog {", ".dialog::backdrop", ".dialog__actions",
                     ".dialog__title", ".dialog__text"):
            with self.subTest(rule=rule):
                self.assertIn(rule, self.css)


if __name__ == "__main__":
    unittest.main()
