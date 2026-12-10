# Сборка и релиз

Как собрать готовое приложение, как устроен CI и как выпускать релизы.
Версия 2.0.4. Разработка — в [DEVELOPING.md](DEVELOPING.md), тесты —
в [TESTING.md](TESTING.md).

## Сборка из исходников (локально)

Самый простой путь — `build.bat` (делает всё по шагам):

```powershell
build.bat
```

Что он делает:

1. Создаёт venv (если нет) и ставит `requirements.txt` + `requirements-build.txt`
   (включая PyInstaller).
2. Готовит `bin\`: ядро Xray и список Re:filter
   (`blocked.ensure()` + `xray.ensure_core()`).
3. Рисует иконку (`packaging\make_icon.py`).
4. Собирает .exe через `packaging\bypass-tray.spec`.
5. Пакует релизный архив `obhody-<версия>.zip` (`tools\make_release.ps1`).

Результат — папка `dist\Обходы\` (около 105 МБ). Её переносят **целиком**:
рядом с exe лежат `bin\` и `data\`.

## PyInstaller spec

`packaging\bypass-tray.spec` — ONEDIR-сборка (быстрый старт, компоненты рядом
с exe):

- **Точка входа:** `packaging\launcher.py` (без консоли, только GUI-трей).
- **Имя:** `Обходы`, `console=False`, иконка `packaging\bypass-tray.ico`,
  версия из `packaging\version_info.txt`.
- **Данные:** `bin\`, `data\`, `web\` (кладётся в корень сборки —
  `web_window.web_root()` ищет `<_MEIPASS>/web` и `<exe>/web`), `LICENSE`,
  `THIRD_PARTY.md`.
- **Hidden imports:** `pystray`, `webview` (плюс их подмодули и данные —
  pywebview тянет pythonnet/clr в рантайме), `PIL._tkinter_finder`, `clr`,
  `clr_loader`, `pythonnet`.
- **`contents_directory="."`** — web-ассеты в корень onedir.

> **Важно про `bin\`.** Spec ссылается на каталог `bin\`, который **генерируется**
> на этапе сборки (`blocked.ensure()`/`xray.ensure_core()`) и отсутствует в
> репозитории. Прямой запуск PyInstaller без подготовки `bin\` упадёт на
> несуществующем пути. `build.bat` и CI готовят `bin\` заранее. (В планах —
> задача 3.3 / L10: валидация `bin\` в самом spec.)

## Версионирование

Версия задаётся в **двух** местах и должна совпадать:

- `pyproject.toml` → `version = "2.0.4"` (читается `updates.widget_version()`);
- `packaging\version_info.txt` → `filevers`/`prodvers`/`FileVersion`/
  `ProductVersion` (видны в свойствах exe).

При выпуске релиза обновляйте оба файла согласованно (CI берёт версию из
`pyproject.toml` для имени архива).

## CI (GitHub Actions)

`.github\workflows\build-windows.yml` запускается по тегу вида `v*` или вручную
(workflow_dispatch). Шаги:

1. **Checkout** + **Python 3.12** (`PYTHONUTF8=1`).
2. **Проверка синтаксиса:** `python -m compileall -q src packaging`.
3. **Зависимости:** `requirements.txt` + `requirements-build.txt`.
4. **Импорт-проверка** ключевых модулей.
5. **Подготовка `bin\`:** Xray и Re:filter (`blocked.ensure()`,
   `xray.ensure_core()`).
6. **Подготовка `bin\` TUN:** скачивание `tun2socks` (pin `v2.7.0`) и `wintun`
   (pin `0.14.1`) — версии прибиты для предсказуемости, две попытки с таймаутом.
7. **Иконка:** `packaging/make_icon.py`.
8. **Тесты:** `python -m unittest discover -s tests -p "test_*.py"`.
9. **Сборка:** `pyinstaller --clean --noconfirm packaging\bypass-tray.spec`.
10. **Проверка web-ассетов** в сборке (`dist/Обходы/web/index.html`).
11. **Проверка состава:** обязательные файлы (`Обходы.exe`, `web/index.html`,
    `bin/tun2socks.exe`, `bin/wintun.dll`).
12. **Архив:** `dist/obhody-<версия>.zip` (версия из `pyproject.toml`), проверка
    состава архива.
13. **Артефакт** + **прикрепить к релизу** (при теге) через
    `softprops/action-gh-release@v2`.

## Выпуск релиза

1. Убедитесь, что версия в `pyproject.toml` и `version_info.txt` обновлена и
   совпадает.
2. Обновите `CHANGELOG.md`.
3. Прогоните тесты и сборку локально (или доверьтесь CI).
4. Создайте и отправьте тег:
   ```powershell
   git tag v2.0.4
   git push origin v2.0.4
   ```
5. CI соберёт архив и прикрепит его к релизу на GitHub (generate_release_notes).

## Структура собранного приложения

```
dist\Обходы\
├── Обходы.exe          # точка входа (console=False)
├── web\                # web-ассеты интерфейса
├── bin\                # xray.exe, geoip.dat, geosite.dat, tun2socks.exe, wintun.dll
├── data\               # geosite-refilter.dat и прочие данные
├── LICENSE
└── THIRD_PARTY.md
```

Пользовательские данные при этом живут отдельно — в `%APPDATA%\bypass-tray\`
(см. [CONFIG.md](CONFIG.md)), а скачанные компоненты (zapret, tg-ws-proxy) —
в выбранной папке.

## Частые проблемы сборки

- **PyInstaller не видит `bin\`** — не выполнен шаг подготовки `bin\`
  (build.bat/CI делают его автоматически).
- **Web-интерфейс не в сборке** — проверьте, что `web\` попал в корень onedir
  (`contents_directory="."`); CI это проверяет отдельным шагом.
- **Кириллица в bat-скриптах** — `setup.bat`/`build.bat` ставят `chcp 65001`;
  в `install.bat` этого нет (задача 3.1 / M2 в плане).
- **Антивирус ругается на собранный exe** — сборка неподписанная; SmartScreen
  можно «Подробнее → Выполнить всё равно». Подписание кода — отдельная задача.