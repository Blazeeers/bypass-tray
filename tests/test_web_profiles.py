"""Экран профилей: свой профиль — шапка, форма, экспорт и импорт.

Проверки по тексту модуля, как в test_web_vpn: JS не исполняется, поэтому
контракт — имена функций и селекторов, вызовы ``api.action`` и ``signal``
у каждого слушателя.
"""

from __future__ import annotations

import re
import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "src"))

from bypass_tray import web_window  # noqa: E402

WEB = web_window.web_root()
PROFILES = (WEB / "js" / "views" / "profiles.js").read_text(encoding="utf-8")
CSS = (WEB / "css" / "app.css").read_text(encoding="utf-8")


def block(start: str, end: str) -> str:
    """Кусок текста от ``start`` до следующего ``end``."""
    begin = PROFILES.index(start)
    return PROFILES[begin:PROFILES.index(end, begin)]


class HeaderTests(unittest.TestCase):
    """Шапка: счётчик и три кнопки — создать, импорт, экспорт всех."""

    def test_three_header_buttons(self) -> None:
        for ident, label in (
                ("profile-new", "Сделать свой профиль"),
                ("profile-import-open", "Импорт"),
                ("profiles-export", "Экспорт всех")):
            with self.subTest(ident=ident):
                self.assertIn(f'id="{ident}"', PROFILES)
                self.assertIn(label, PROFILES)

    def test_header_listeners_abortable(self) -> None:
        for ident in ("profile-new", "profile-import-open", "profiles-export"):
            with self.subTest(ident=ident):
                self.assertIn(f'root.querySelector("#{ident}").addEventListener(',
                              PROFILES)

    def test_count_line(self) -> None:
        self.assertIn('id="profiles-count"', PROFILES)
        self.assertIn("включено ${enabled} из ${profiles.length}", PROFILES)


class DialogTests(unittest.TestCase):
    """Три диалога: форма, экспорт, импорт."""

    def test_three_dialogs(self) -> None:
        for ident in ("profile-editor", "profile-export", "profile-import"):
            with self.subTest(ident=ident):
                self.assertIn(
                    f'<dialog class="dialog dialog--form" id="{ident}">',
                    PROFILES)

    def test_editor_fields(self) -> None:
        for ident in ("profile-title", "profile-note", "profile-domains",
                      "profile-ports", "profile-tun", "profile-game-filter",
                      "profile-template"):
            with self.subTest(ident=ident):
                self.assertIn(f'id="{ident}"', PROFILES)
        for name in ("title", "note", "domains", "ports"):
            with self.subTest(name=name):
                self.assertIn(f'name="{name}"', PROFILES)

    def test_path_radio_cards(self) -> None:
        self.assertIn('role="radiogroup"', PROFILES)
        # Три варианта пути заданы массивом PATH_OPTIONS, разметка — одна
        # карточка в map(): считаем варианты, а не повторения шаблона.
        options = block("const PATH_OPTIONS = [", "];")
        self.assertEqual(len(re.findall(r'\{ value: "', options)), 3)
        for value in ("direct", "zapret", "vpn"):
            with self.subTest(value=value):
                self.assertIn(f'value: "{value}"', options)
        self.assertIn('name="path" value="${item.value}"', PROFILES)
        self.assertIn("path-card__title", PROFILES)
        self.assertIn("path-card__hint", PROFILES)

    def test_export_textarea_readonly(self) -> None:
        self.assertRegex(PROFILES, r'id="profile-export-text"[^>]*readonly')

    def test_export_file_buttons(self) -> None:
        for ident, label in (("profile-export-save", "Сохранить файл"),
                             ("profile-export-copy", "Скопировать")):
            with self.subTest(ident=ident):
                self.assertIn(f'id="{ident}"', PROFILES)
                self.assertIn(f'>{label}<', PROFILES)
        # Строка «Сохранено: <путь>» живёт в диалоге и сначала скрыта.
        self.assertIn('id="profile-export-saved"', PROFILES)

    def test_import_run_button(self) -> None:
        self.assertIn('id="profile-import-run"', PROFILES)
        self.assertIn("Импортировать", PROFILES)

    def test_open_uses_show_modal(self) -> None:
        self.assertIn("editor.showModal();", PROFILES)
        self.assertIn("exportDialog.showModal();", PROFILES)
        self.assertIn("importDialog.showModal();", PROFILES)


class ApiCallTests(unittest.TestCase):
    """Вызовы api.action с контрактом бэкенда."""

    def test_create_and_update(self) -> None:
        body = block("async function submitEditor(event)", "  // Экспорт отдаёт")
        self.assertIn('await api.action("profile_update", '
                      '{ id: editingId, profile: data })', body)
        self.assertIn('await api.action("profile_create", { profile: data })',
                      body)
        # Диалог один: id в editingId отличает правку от создания.
        self.assertIn("editingId\n        ? await api.action(", body)

    def test_delete_confirms_first(self) -> None:
        body = block("async function deleteProfile(id)", "  list.addEventListener(")
        self.assertIn("await confirmAction({", body)
        self.assertIn("danger: true,", body)
        self.assertLess(body.index("await confirmAction("),
                        body.index('api.action("profile_delete", { id })'))

    def test_export_action(self) -> None:
        body = block("async function exportProfiles(id)", "  // Сохранение тем же текстом")
        self.assertIn('api.action("profile_export", id ? { id } : {})', body)
        self.assertIn("exportText.value = String(result.text", body)

    def test_export_empty_list_shows_toast(self) -> None:
        # Своих профилей нет — тост вместо пустого диалога.
        body = block("async function exportProfiles(id)", "  // Сохранение тем же текстом")
        self.assertIn('notify("Своих профилей нет — экспортировать нечего", "info")',
                      body)
        self.assertIn("if (!id && !count) {", body)
        self.assertLess(body.index("if (!id && !count) {"),
                        body.index("exportDialog.showModal();"))

    def test_export_file_action_and_saved_path(self) -> None:
        body = block("async function saveExportFile()", "  async function copyExport()")
        self.assertIn('api.action("profile_export_file",', body)
        self.assertIn("exportId ? { id: exportId } : {}", body)
        self.assertIn('exportSaved.textContent = path ? `Сохранено: ${path}`', body)
        self.assertIn("exportSaved.hidden = false;", body)

    def test_copy_export_uses_clipboard(self) -> None:
        body = block("async function copyExport()", "  function openImport()")
        self.assertIn("navigator.clipboard.writeText(text)", body)
        self.assertIn("exportText.select();", body)

    def test_import_action_and_report(self) -> None:
        body = block("async function runImport()", "  async function deleteProfile")
        self.assertIn('api.action("profile_import", { text })', body)
        for field in ("imported", "skipped", "errors"):
            with self.subTest(field=field):
                self.assertIn(f"result.{field}", body)
        self.assertIn("showImportError(", body)

    def test_templates_loaded_on_mount(self) -> None:
        self.assertIn('api.action("profile_templates")', PROFILES)
        self.assertIn("loadTemplates();", PROFILES)
        self.assertIn("templates = Array.isArray(result.templates)", PROFILES)
        self.assertIn('templateSelect.addEventListener("change"', PROFILES)


class TemplateTests(unittest.TestCase):
    def test_template_fills_fields(self) -> None:
        body = block("function fillTemplate()", "  async function submitEditor")
        self.assertIn("template.domains", body)
        self.assertIn("domainsInput.value", body)
        self.assertIn("portsInput.value", body)
        self.assertIn("setPath(", body)
        self.assertIn("template.game_filter", body)
        # Название шаблон не трогает: его оставляет пользователь.
        self.assertNotIn("titleInput.value", body)


class ErrorTests(unittest.TestCase):
    def test_form_error_visible(self) -> None:
        body = block("function showFormError(", "  function clearFormError()")
        self.assertIn("formError.textContent", body)
        self.assertIn("formError.hidden = false", body)

    def test_submit_shows_backend_errors(self) -> None:
        body = block("async function submitEditor(event)", "  // Экспорт отдаёт")
        self.assertIn("result.errors", body)
        self.assertIn("showFormError(", body)

    def test_import_errors_list(self) -> None:
        body = block("function showImportError(", "  function openEditor(")
        self.assertIn("importError.textContent", body)
        self.assertIn("importErrors.innerHTML", body)
        self.assertIn("importErrors.hidden = !lines.length", body)


class CustomActionsTests(unittest.TestCase):
    """Правка, экспорт и удаление — только у своих профилей."""

    def test_buttons_gated_by_custom_prefix(self) -> None:
        self.assertIn('const editable = String(profile.id || "").startsWith("custom-");',
                      PROFILES)
        self.assertIn("const editActions = editable", PROFILES)
        for action in ("edit", "export", "delete"):
            with self.subTest(action=action):
                self.assertIn(f'data-action="{action}"', PROFILES)

    def test_card_renders_edit_actions(self) -> None:
        self.assertIn("${editActions}", PROFILES)
        for label in ("Изменить", "Экспорт", "Удалить"):
            with self.subTest(label=label):
                self.assertIn(label, PROFILES)

    def test_click_branches(self) -> None:
        body = block('list.addEventListener("click"', "root.querySelector(\"#profiles-filters\")")
        for branch in ('action === "edit"', 'action === "export"',
                       'action === "delete"'):
            with self.subTest(branch=branch):
                self.assertIn(branch, body)
        self.assertIn("openEditor(profiles.find((item) => item.id === id) || null);",
                      body)


class LifecycleTests(unittest.TestCase):
    def test_every_listener_has_signal(self) -> None:
        added = len(re.findall(r"\.addEventListener\(", PROFILES))
        signed = len(re.findall(r"signal:\s*controller\.signal", PROFILES))
        self.assertGreater(added, 0)
        self.assertEqual(added, signed)
        # Обработчики на window/document живут вне области destroy экрана.
        self.assertIsNone(
            re.search(r"\b(?:window|document)\.addEventListener\(", PROFILES))

    def test_destroy_closes_dialogs(self) -> None:
        body = block("destroy() {", "},\n  };")
        self.assertIn("controller.abort();", body)
        self.assertIn("[editor, exportDialog, importDialog]", body)
        self.assertIn("dialog.open", body)
        self.assertIn("dialog.close();", body)

    def test_dialog_buttons_close(self) -> None:
        self.assertIn('button[data-dialog]', PROFILES)
        self.assertIn('if (event.target === dialog) dialog.close("cancel");',
                      PROFILES)


class CssTests(unittest.TestCase):
    def test_form_dialog_styles(self) -> None:
        for rule in (".dialog--form {", ".dialog__form {",
                     ".dialog__textarea {", ".path-cards {", ".path-card {",
                     ".path-card__title {", ".path-card__hint {",
                     ".export-saved {", ".dialog__errors {"):
            with self.subTest(rule=rule):
                self.assertIn(rule, CSS)

    def test_hidden_wins_over_display(self) -> None:
        self.assertIn(".inline-warn[hidden],", CSS)
        self.assertIn(".dialog__errors[hidden] {", CSS)
        self.assertIn("display: none;", CSS)


if __name__ == "__main__":
    unittest.main()
