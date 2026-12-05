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
    "--success", "--warn", "--error", "--radius-panel", "--radius-control",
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

    def test_five_nav_items(self) -> None:
        views = re.findall(r'data-view="([^"]+)"', self.html)
        self.assertEqual(views, ["dashboard", "profiles", "diagnostics",
                                 "journal", "settings"])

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
        for name in ("dashboard", "profiles", "diagnostics", "journal",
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


class SettingsViewTests(unittest.TestCase):
    def test_five_accordions(self) -> None:
        text = asset_text(WEB / "js" / "views" / "settings.js")
        self.assertEqual(text.count('details("'), 5)
        self.assertIn("Расширенные", text)

    def test_settings_use_api_actions_only(self) -> None:
        text = asset_text(WEB / "js" / "views" / "settings.js")
        self.assertIn("api.action(", text)
        for forbidden in ("pywebview.api.", "cfg[", "localStorage"):
            with self.subTest(forbidden=forbidden):
                self.assertNotIn(forbidden, text)


class WizardViewTests(unittest.TestCase):
    def test_four_steps(self) -> None:
        text = asset_text(WEB / "js" / "views" / "wizard.js")
        for step in ("components", "strategy", "verify", "autostart"):
            with self.subTest(step=step):
                self.assertIn(f'"{step}"', text)

    def test_wizard_calls_backend(self) -> None:
        text = asset_text(WEB / "js" / "views" / "wizard.js")
        for action in ("wizard_install", "wizard_test", "wizard_finish",
                       "wizard_skip", "wizard_next", "wizard_back"):
            with self.subTest(action=action):
                self.assertIn(action, text)

    def test_wizard_footer_next_and_back(self) -> None:
        text = asset_text(WEB / "js" / "views" / "wizard.js")
        # На шаге «Компоненты» актуальные компоненты дают «Далее», а не пустой
        # низ: без этого мастер невозможно пройти.
        self.assertIn('button("next", "Далее"', text)
        self.assertIn('button("next", "Продолжить всё равно"', text)
        self.assertIn('button("back", "Назад"', text)
        self.assertIn('class="wizard-footer"', text)

    def test_wizard_steps_are_buttons(self) -> None:
        # Шаги-индикаторы кликабельны: кнопка с data-step, текущий помечен
        # aria-current. Не disabled: отказ бэкенда объясняется тостом.
        text = asset_text(WEB / "js" / "views" / "wizard.js")
        self.assertIn('<button type="button" class="wizard-step ${state}"', text)
        self.assertIn('data-step="${item.id}"', text)
        self.assertIn('aria-current="step"', text)

    def test_wizard_steps_click_handler(self) -> None:
        text = asset_text(WEB / "js" / "views" / "wizard.js")
        self.assertIn('closest("button.wizard-step")', text)
        self.assertIn("async function goToStep(", text)
        self.assertIn('api.action("wizard_next")', text)
        self.assertIn('api.action("wizard_back")', text)
        self.assertIn("MAX_STEP_CALLS", text)


if __name__ == "__main__":
    unittest.main()
