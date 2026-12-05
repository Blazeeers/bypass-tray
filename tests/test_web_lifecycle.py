"""Жизненный цикл экранов: mount возвращает destroy, роутер его вызывает.

#view общий для всех разделов, поэтому innerHTML снимает только дочерние узлы,
а обработчики на самом контейнере живут до явного снятия. Проверяем по тексту
модулей, что такой контракт есть у каждого экрана.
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
VIEWS_DIR = WEB / "js" / "views"

VIEW_NAMES = ("dashboard", "profiles", "diagnostics", "journal",
              "settings", "wizard")


def asset_text(path: Path) -> str:
    return path.read_text(encoding="utf-8")


class RouterCleanupTests(unittest.TestCase):
    def setUp(self) -> None:
        self.app = asset_text(WEB / "js" / "app.js")

    def render_route_body(self) -> str:
        match = re.search(r"function renderRoute\(\)\s*\{", self.app)
        self.assertIsNotNone(match, "в app.js нет renderRoute()")
        start = match.end()
        end = self.app.find("\n}\n", start)
        self.assertGreater(end, start, "не найден конец renderRoute()")
        return self.app[start:end]

    def test_router_calls_destroy(self) -> None:
        body = self.render_route_body()
        self.assertIn('typeof mounted.destroy === "function"', body)
        self.assertIn("mounted.destroy()", body)

    def test_destroy_before_clear(self) -> None:
        # destroy обязан идти до очистки #view, иначе новые обработчики
        # успеют навеситься на тот же общий контейнер.
        body = self.render_route_body()
        destroy_at = body.index("mounted.destroy()")
        clear_at = body.index('root.innerHTML = ""')
        mount_at = body.index("route.view(root")
        self.assertLess(destroy_at, clear_at)
        self.assertLess(clear_at, mount_at)


class ViewCleanupTests(unittest.TestCase):
    def test_every_view_has_module(self) -> None:
        for name in VIEW_NAMES:
            with self.subTest(view=name):
                self.assertTrue((VIEWS_DIR / f"{name}.js").is_file())

    def test_every_view_returns_destroy(self) -> None:
        for name in VIEW_NAMES:
            text = asset_text(VIEWS_DIR / f"{name}.js")
            with self.subTest(view=name):
                self.assertRegex(
                    text, r"destroy\s*\(\)\s*\{\s*controller\.abort\(\);",
                    f"{name}.js: mount должен возвращать destroy()")

    def test_view_listeners_are_abortable(self) -> None:
        # Каждый addEventListener в экране должен получать signal: иначе
        # обработчик переживёт размонтирование.
        for name in VIEW_NAMES:
            text = asset_text(VIEWS_DIR / f"{name}.js")
            added = len(re.findall(r"\.addEventListener\(", text))
            signed = len(re.findall(r"signal:\s*controller\.signal", text))
            with self.subTest(view=name, added=added, signed=signed):
                self.assertEqual(added, signed,
                                 f"{name}.js: не все обработчики с signal")
                if added:
                    self.assertIn("new AbortController()", text)

    def test_views_do_not_bind_globals(self) -> None:
        # Обработчики на window/document — вне области destroy экрана.
        for name in VIEW_NAMES:
            text = asset_text(VIEWS_DIR / f"{name}.js")
            with self.subTest(view=name):
                self.assertIsNone(
                    re.search(r"\b(?:window|document)\.addEventListener\(", text))


if __name__ == "__main__":
    unittest.main()
