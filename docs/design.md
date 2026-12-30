# Дизайн-система Rust-клиента BypassTray

Дизайн-система Атласа 3.0 (START.md A1). Файлы: `apps/ui/ui/palette.slint`
(токены), `apps/ui/ui/components.slint` (компоненты), `apps/ui/ui/app.slint`
(оболочка и экраны), `apps/ui/ui/gallery.slint` (витрина компонентов),
`apps/ui/ui/main.slint` (корневое окно).

## Палитра и токены

`palette.slint` — глобальный `Palette`: точные hex двух тем (закреплены тестом
`palette_constants_match_atlas` в `apps/ui/src/model.rs`):

| Токен | dark | light |
|---|---|---|
| bg | `#0E161B` | `#F3F7F8` |
| panel | `#172229` | `#FFFFFF` |
| inset | `#131E24` | `#E9F1F2` |
| text | `#EFF8FA` | `#13232B` |
| text-secondary | `#9EB0BA` | `#455D67` |
| accent | `#64EFCE` | `#006D5A` |
| accent-text | `#09221C` | `#FFFFFF` |
| border | `#30404A` | `#C6D4D9` |
| warning | `#FFCD83` | `#885200` |
| error | `#FF9393` | `#AC2036` |
| data2 | `#92AFFF` | `#3458B4` |

Геометрия: эталон 1360×900 DIP, минимум окна 760×480; header 68, tabs 56,
поле 40, gap 12/20, radius panel 16 / control 10, border 1px. Шрифт Segoe UI:
заголовок 30, секция 18, основной 15, подпись 14, мета 12 (межстрочный
интервал — отступами раскладки, у Slint Text нет line-height).

Тема: `--theme dark|light|system`; system читает
`HKCU\...\Themes\Personalize\AppsUseLightTheme` (ошибка → тёмная). Захват
(`--capture`) по умолчанию тёмный — детерминированный снимок.

## Компоненты

`components.slint` — 20 экспортируемых компонентов: StatusChip, StateBanner,
ActionButton, TabRow, SectionTabs, ActionBar, Panel, Card, DataTable, Modal,
Drawer, SideDrawer, WizardStepper, ProfileCard, ServiceCard, PathCard,
RuleEditor, EmptyState, Chart, FieldEdit. Витрина —
`gallery.slint`, режим `--capture components`.

## Анимации

- SideDrawer: въезд 170 мс (opacity + x, ease-in); флаг `animate: false` —
  без анимации (снимки и «уменьшенное движение»).
- Анимации отключаются системной настройкой Windows (уменьшенное движение).
- В захватах анимации выключены (`why_animate=false` и т.п.) — кадр
  детерминирован.

## 48 экранов и capture

Экраны Атласа «01»…«48» (`SCREEN_IDS` в `fixtures.rs`). Режим `--capture <id>
--out <path.png>`: рендер окна в PNG без подключения к трею, данные — фикстуры;
кадр — Win32 BitBlt из DC окна (Slint 1.19 `take_snapshot()` не реализован для
software/femtovg), PNG кодирует крейт `png`. При успехе — `CAPTURE OK <path>
<w>x<h> theme=…`, код 0; неизвестный id — код 2.

Состав экранов и статусов — `docs/coverage.md` (таблица 01–48). Оболочка
(навигация 5 разделов + вкладки) — `--capture shell`; цели «40», «14», «18» —
экраны оболочки с фикстурами.