// Настройки: аккордеоны от простого к глубокому. Изменения — только через api.action.

import * as api from "../api.js";
import { confirmAction, esc, failure, icon, notify, percentText, relativeTime } from "../dom.js";

const YT_MODES = [
  { id: "disabled", title: "выключен" },
  { id: "ws-fake", title: "ws-fake (мягкий)" },
  { id: "ws-disorder", title: "ws-disorder (по умолчанию)" },
  { id: "ws-disorder2", title: "ws-disorder2 (сильнее)" },
];

const GF_MODES = [
  { id: "disabled", title: "выключен" },
  { id: "all", title: "все игры (TCP и UDP)" },
  { id: "tcp", title: "только TCP" },
  { id: "udp", title: "только UDP" },
];

const THEMES = [
  { id: "auto", title: "Как в системе" },
  { id: "dark", title: "Тёмная" },
  { id: "light", title: "Светлая" },
];

// Запасной текст, если снимок ещё не принёс версию установленной программы.
const VERSION_UNKNOWN = "неизвестна";

const SECTIONS = [
  { id: "connection", title: "Соединение", open: true },
  { id: "dpi", title: "Обход DPI", open: true },
  { id: "ui", title: "Интерфейс", open: false },
  { id: "autostart", title: "Автозапуск", open: false },
  { id: "program", title: "Программа", open: false },
  { id: "advanced", title: "Расширенные — показать дополнительно", open: false },
];

function options(list, value) {
  return list.map((item) => {
    const id = typeof item === "string" ? item : item.id;
    const title = typeof item === "string" ? item : item.title;
    return `<option value="${esc(id)}"${id === value ? " selected" : ""}>${esc(title)}</option>`;
  }).join("");
}

function details(id, body, open) {
  return `
    <details class="accordion" data-section="${esc(id)}"${open ? " open" : ""}>
      <summary class="accordion__head">
        <span>${esc(SECTIONS.find((item) => item.id === id).title)}</span>
        ${icon("chevron", "icon icon--sm accordion__chevron")}
      </summary>
      <div class="accordion__body">${body}</div>
    </details>`;
}

// Версия zapret для настроек: зелёный — только 2.0 и последний релиз.
function zapretVersion(state) {
  state = state || {};
  const core = String(state.core || "");
  const tag = state.tag ? String(state.tag) : "";
  const latest = state.latest ? String(state.latest) : "";
  if (!state.installed) return { tone: "off", text: "не установлен" };
  if (core === "v1") return { tone: "warn", text: "1.x — нужно обновить до 2.0" };
  if (core !== "v2") return { tone: "warn", text: "ядро не распознано — нужно обновить" };
  if (state.update_available === false) {
    return { tone: "ok", text: `${tag || latest} — последняя версия` };
  }
  if (state.update_available === true) {
    return { tone: "warn", text: `есть обновление: ${tag || "?"} → ${latest || "?"}` };
  }
  return { tone: "muted", text: "не удалось проверить обновления" };
}

function versionBadge(view) {
  const cls = view.tone === "ok" ? "badge badge--ok"
    : view.tone === "warn" ? "badge badge--warn" : "badge";
  return `<span class="${cls}">${esc(view.text)}</span>`;
}

// Бейдж строки компонента: ok «актуально», warn «доступно X»,
// muted «не проверено» / «не удалось проверить».
function componentBadge(item) {
  item = item || {};
  if (!item.installed) return { tone: "warn", text: "не установлен" };
  if (item.update_available === true) {
    return { tone: "warn", text: `доступно ${item.latest || "?"}` };
  }
  if (item.update_available === false) return { tone: "ok", text: "актуально" };
  if (item.latest) return { tone: "muted", text: "не удалось проверить" };
  return { tone: "muted", text: "не проверено" };
}

function checkbox(change, checked, label, disabled = "") {
  return `
    <label class="switch">
      <input type="checkbox" data-change="${esc(change)}"
             ${checked ? "checked" : ""} ${disabled}>
      <span>${esc(label)}</span>
    </label>`;
}

export function mount(root) {
  // Делегированные обработчики живут на общем #view и пережили бы уход.
  const controller = new AbortController();
  let cfg = {};
  let snap = {};
  let servers = [];
  let ready = false;
  let loadFailed = false;
  const busy = new Set();
  const jobs = new Map(); // ключ действия → id задачи
  const handled = new Set();
  // Удаление: пока UAC-запрос идёт — кнопка заблокирована; после запуска
  // скрипта приложение вот-вот закроется, повторять удаление уже нельзя.
  let uninstallLocked = false;
  let uninstallStarted = false;
  let stateRef = { jobs: [] };
  let lastRenderKey = "";
  const open = { connection: true, dpi: true, ui: false, autostart: false,
                 program: false, advanced: false };

  root.innerHTML = `<section id="settings-body"></section>`;
  const body = root.querySelector("#settings-body");

  // ---- данные ----------------------------------------------------------
  function routeCounts() {
    const routes = cfg.xray_routes;
    const values = routes && typeof routes === "object"
      ? Object.values(routes)
      : [];
    return {
      direct: values.filter((value) => value === "direct").length,
      proxy: values.filter((value) => value === "proxy").length,
    };
  }

  function activeJob() {
    for (const [key, jobId] of jobs.entries()) {
      const job = (stateRef.jobs || []).find((item) => item.id === jobId);
      if (job && !job.done) return { key, job };
    }
    return null;
  }

  function subscriptionText() {
    if (cfg.has_subscription) {
      const links = Number(cfg.links_count) || 0;
      return `подписка задана${links ? ` · ${links} ссылок` : ""}`;
    }
    if (Number(cfg.links_count) > 0) {
      return `подписка не задана · ${cfg.links_count} своих ссылок`;
    }
    return "подписка не задана — VPN не сможет подключиться";
  }

  // ---- разметка --------------------------------------------------------
  function sectionConnection() {
    const proxy = snap.proxy || {};
    const serverValue = proxy.server || "";
    const serverList = servers.map((item) => ({
      id: item.name,
      title: item.latency >= 0
        ? `${item.name} · ${Math.round(item.latency)} мс`
        : item.name,
    }));
    if (!serverValue) serverList.unshift({ id: "", title: "выберите сервер" });
    if (serverValue && !serverList.some((item) => item.id === serverValue)) {
      serverList.unshift({ id: serverValue, title: serverValue });
    }
    const busyProxy = busy.has("proxy");
    return `
      <div class="field">
        <div class="field__label">Подписка и серверы</div>
        <div class="inline-note">${esc(subscriptionText())}</div>
      </div>
      <div class="field">
        <label class="field__label" for="set-server">Сервер</label>
        <div class="field__row">
          <select class="search" id="set-server" data-change="server"
                  ${serverList.length ? "" : "disabled"}>
            ${options(serverList, serverValue)}
          </select>
          <button class="button" type="button" data-act="best"
                  ${busy.has("best") ? "disabled" : ""}>Выбрать лучший</button>
          <button class="button ${proxy.running ? "button--outline" : "button--primary"}"
                  type="button" data-act="connect" ${busyProxy ? "disabled" : ""}>
            ${proxy.running ? "Отключить" : "Подключить"}
          </button>
        </div>
        <div class="field__hint">${esc(proxy.running
          ? `подключено · ${proxy.server || "сервер не выбран"}`
          : "VPN выключен")}</div>
      </div>
      <div class="field">
        <div class="field__row">
          <span class="field__label">Настройка VPN и серверов</span>
          <span class="toolbar__spacer"></span>
          <button class="button button--small" type="button" data-act="vpn">Открыть раздел</button>
        </div>
      </div>
      <div class="field">
        ${checkbox("sysproxy", Boolean(cfg.xray_system_proxy), "Системный прокси (Windows)")}
        <div class="field__hint">Трафик Windows идёт через локальный прокси Xray.</div>
      </div>
      <div class="field">
        <div class="field__label">Telegram</div>
        <div class="field__row">
          <label class="switch"><input type="radio" name="telegram-mode"
            value="xray" data-change="telegram"
            ${cfg.telegram_mode === "xray" ? "checked" : ""}> через VPN</label>
          <label class="switch"><input type="radio" name="telegram-mode"
            value="tgws" data-change="telegram"
            ${cfg.telegram_mode !== "xray" ? "checked" : ""}> через tg-ws-proxy</label>
        </div>
      </div>
      <div class="field">
        <div class="field__label">Discord</div>
        <div class="field__row">
          <label class="switch"><input type="radio" name="discord-via"
            value="zapret" data-change="discord"
            ${busy.has("discord") ? "disabled" : ""}
            ${cfg.discord_via !== "vpn" ? "checked" : ""}> Через обход DPI (рекомендуется)</label>
          <label class="switch"><input type="radio" name="discord-via"
            value="vpn" data-change="discord"
            ${busy.has("discord") ? "disabled" : ""}
            ${cfg.discord_via === "vpn" ? "checked" : ""}> Через VPN</label>
        </div>
        <div class="field__hint">Обход DPI сохраняет прямой путь и голос по UDP; VPN нужен, если обход не справляется.</div>
      </div>`;
  }

  function sectionDpi() {
    const zapret = (snap.status || {}).zapret || {};
    const version = zapretVersion(snap.zapret_state || cfg.zapret_state || {});
    const bats = Array.isArray(zapret.bats) ? zapret.bats : [];
    const core = zapret.core === "v2" ? "ядро winws2 (2.0)"
      : zapret.core === "v1" ? "ядро winws (1.x)"
        : "ядро не определено";
    const strategy = String(cfg.zapret_bat || "");
    const strategyControl = bats.length
      ? `<select class="search" data-change="strategy" aria-label="Стратегия zapret">
           ${options(bats, strategy)}
         </select>`
      : `<div class="field__row">
           <input class="search" id="strategy-input" type="text"
                  value="${esc(strategy)}" placeholder="имя .bat, например general (ALT).bat"
                  aria-label="Имя стратегии zapret">
           <button class="button" type="button" data-act="apply-strategy">Применить</button>
         </div>`;
    const adminHint = snap.admin
      ? "Перебор занимает несколько минут и перезапускает обход."
      : "Нужны права администратора: без них перебор не запустится.";
    const gfMode = String(cfg.game_filter_mode || "disabled");
    const gfFields = gfMode === "disabled" ? "" : `
      <div class="field__row">
        <label class="field__label" for="gf-tcp">TCP</label>
        <input class="search" id="gf-tcp" type="text"
               value="${esc(cfg.game_filter_tcp || "1024-65535")}"
               aria-label="Диапазон портов TCP">
        <label class="field__label" for="gf-udp">UDP</label>
        <input class="search" id="gf-udp" type="text"
               value="${esc(cfg.game_filter_udp || "1024-65535")}"
               aria-label="Диапазон портов UDP">
        <button class="button" type="button" data-act="apply-gf">Применить</button>
      </div>
      <div class="field__hint">Только цифры, запятые и дефисы. По умолчанию 1024-65535.</div>`;
    return `
      <div class="field">
        <div class="field__label">Версия zapret</div>
        <div class="kv"><span>установлено</span><span>${versionBadge(version)}</span></div>
        <div class="field__row">
          ${version.tone === "warn" ? `<button class="button" type="button"
                  data-act="update-zapret" ${busy.has("update-zapret") ? "disabled" : ""}>Обновить</button>` : ""}
          ${version.tone === "muted" ? `<button class="button" type="button"
                  data-act="zapret-recheck" ${busy.has("zapret-recheck") ? "disabled" : ""}>Проверить снова</button>` : ""}
        </div>
      </div>
      <div class="field">
        <div class="field__label">Текущая стратегия</div>
        <div class="inline-note">${esc(strategy || "не выбрана")} · ${esc(core)}</div>
      </div>
      <div class="field">
        <label class="field__label">Сменить стратегию</label>
        ${strategyControl}
      </div>
      <div class="field">
        <div class="field__row">
          <button class="button" type="button" data-act="sweep"
                  ${busy.has("sweep") ? "disabled" : ""}>Подобрать лучшую</button>
          <span class="field__hint">${esc(adminHint)}</span>
        </div>
      </div>
      <div class="field">
        <label class="field__label" for="set-ytws">YouTube WS</label>
        <select class="search" id="set-ytws" data-change="youtube_ws">
          ${options(YT_MODES, cfg.youtube_ws_mode)}
        </select>
        <div class="field__hint">Обход замедления YouTube: чем правее режим, тем сильнее вмешательство.</div>
      </div>
      <div class="field">
        <label class="field__label" for="set-gf">Игровой фильтр</label>
        <select class="search" id="set-gf" data-change="gf_mode">
          ${options(GF_MODES, gfMode)}
        </select>
        ${gfFields}
      </div>`;
  }

  function sectionUi() {
    return `
      <div class="field">
        <div class="field__label">Тема</div>
        <div class="field__row">
          ${THEMES.map((item) => `
            <label class="switch"><input type="radio" name="theme"
              value="${esc(item.id)}" data-change="theme"
              ${cfg.theme_mode === item.id ? "checked" : ""}> ${esc(item.title)}</label>`).join("")}
        </div>
      </div>
      <div class="field">
        ${checkbox("quiet", Boolean(cfg.quiet_icon), "Тихая иконка в трее")}
        <div class="field__hint">Иконка не мигает при проверках, уведомления остаются.</div>
      </div>`;
  }

  function sectionAutostart() {
    return `
      <div class="field">
        ${checkbox("autostart", Boolean(cfg.autoconnect), "Запускать при входе в Windows")}
        <div class="field__hint">Включает ярлык в автозапуске и автоподключение VPN.</div>
      </div>`;
  }

  function sectionProgram() {
    const info = snap.app_update || {};
    const installed = String(info.installed || "").trim() || VERSION_UNKNOWN;
    const latest = String(info.latest || "").trim();
    const error = String(info.error || "").trim();
    const view = error
      ? { tone: "muted", text: "не удалось проверить" }
      : info.update_available
        ? { tone: "warn", text: `доступна ${latest || "?"}` }
        : { tone: "ok", text: "актуально" };
    // Кнопка обновления только когда бэкенд правда ждёт более новую версию.
    const canUpdate = Boolean(info.update_available) && !error;
    return `
      <div class="field">
        <div class="version-row">
          <span class="version-row__label">Версия программы:</span>
          <span class="version-row__value">${esc(installed)}</span>
          ${versionBadge(view)}
        </div>
        ${canUpdate && latest ? `<div class="version-row">
          <span class="version-row__label">доступно:</span>
          <span class="version-row__value">${esc(latest)}</span>
        </div>` : ""}
        <div class="field__row">
          <button class="button" type="button" data-act="app-check"
                  ${busy.has("app-check") ? "disabled" : ""}>Проверить</button>
          ${canUpdate ? `<button class="button button--primary" type="button"
                  data-act="app-update" ${busy.has("app-update") ? "disabled" : ""}>Обновить программу</button>` : ""}
        </div>
        ${canUpdate ? `<div class="field__hint">Приложение перезапустится, понадобится подтверждение администратора.</div>` : ""}
      </div>
      ${sectionRemoval()}`;
  }

  // Удаление: необратимо, поэтому подтверждение с опасным стилем кнопки.
  function sectionRemoval() {
    const targetDir = String((snap.app_update || {}).dir || "").trim();
    if (uninstallStarted) {
      return `
      <div class="field" data-program="removal">
        <div class="field__label">Удаление</div>
        <div class="inline-note">
          <span class="spinner spinner--sm"></span>
          Приложение закроется — удаление продолжится в отдельном окне.
        </div>
      </div>`;
    }
    return `
      <div class="field" data-program="removal">
        <div class="field__label">Удаление</div>
        <label class="switch">
          <input type="checkbox" id="uninstall-include-data"
                 ${uninstallLocked ? "disabled" : ""}>
          <span>также удалить настройки и журналы</span>
        </label>
        <div class="field__row">
          <button class="button button--danger" type="button" data-act="uninstall"
                  ${uninstallLocked ? "disabled" : ""}>Удалить программу</button>
        </div>
        <div class="field__hint">После подтверждения программа закроется, а файлы
        удалит отдельное окно с правами администратора.</div>
        ${targetDir ? `<div class="field__hint">Будет удалена папка:
        <code>${esc(targetDir)}</code></div>` : ""}
      </div>`;
  }

  // Компоненты: таблица «установлено / доступно», обновление по строке и
  // доустановка отсутствующего. Состояние — из кэша снимка, без сети.
  function sectionComponents() {
    const block = snap.components_auto || {};
    const items = Array.isArray(block.items) ? block.items : [];
    const admin = Boolean(snap.admin);
    const task = activeJob();
    const runningKey = task ? String(task.key) : "";
    const missing = items.some((item) => !item.installed);
    const rows = items.map((item) => {
      const view = componentBadge(item);
      const key = `component:${item.id}`;
      const spinning = runningKey === key;
      const disabled = spinning || item.can_update === false;
      const adminNote = item.needs_admin && !admin
        ? `<div class="field__hint">${icon("warn", "icon icon--sm")} нужны права администратора</div>`
        : "";
      return `
        <tr>
          <td>${esc(item.title || item.id)}</td>
          <td>${esc(item.version || (item.installed ? "?" : "—"))}</td>
          <td>${item.latest ? `${esc(item.latest)} ` : ""}${versionBadge(view)}</td>
          <td>
            <button class="button button--small" type="button"
                    data-act="component-update" data-target="${esc(item.id)}"
                    ${disabled ? "disabled" : ""}>
              ${spinning ? `<span class="spinner spinner--sm"></span>` : "Обновить"}
            </button>
            ${adminNote}
          </td>
        </tr>`;
    }).join("");
    const table = items.length
      ? `<div class="scenario-compare">
           <table class="scenario-table">
             <thead><tr><th>компонент</th><th>установлено</th><th>доступно</th><th>действие</th></tr></thead>
             <tbody>${rows}</tbody>
           </table>
         </div>`
      : `<div class="inline-note">Состояние компонентов ещё не получено.</div>`;
    const jobLine = task && runningKey.startsWith("component:")
      ? `<div class="inline-note settings-task">
           <span class="spinner"></span>
           <span>${esc(task.job.message || "обновляю…")}${task.job.percent != null ? ` · ${esc(percentText(task.job.percent))}` : ""}</span>
         </div>`
      : "";
    return `
      <div class="field" data-advanced="components">
        <div class="field__label">Компоненты</div>
        <div class="kv"><span>zapret</span><span>${esc(cfg.zapret_dir || "путь не задан")}</span></div>
        <div class="kv"><span>xray</span><span>${esc(cfg.xray_exe || "путь не задан")}</span></div>
        ${checkbox("auto_components", Boolean(cfg.auto_update_components),
          "Проверять и обновлять автоматически")}
        <div class="field__hint">Раз в час в фоне: доустановит отсутствующее и обновит устаревшее.</div>
        ${table}
        ${jobLine}
        <div class="field__row">
          <button class="button" type="button" data-act="components-check"
                  ${busy.has("components-check") ? "disabled" : ""}>Проверить обновления</button>
          ${missing ? `<button class="button" type="button" data-act="components-ensure"
                  ${busy.has("components-ensure") ? "disabled" : ""}>Доустановить отсутствующие</button>` : ""}
        </div>
      </div>`;
  }

  function sectionAdvanced() {
    const counts = routeCounts();
    const tun = Boolean(cfg.tun_enabled);
    return `
      <div class="field" data-advanced="tun">
        <div class="inline-warn">
          ${icon("warn", "icon icon--sm")}
          <span>TUN выключает zapret: пока туннель включён, обход DPI не работает.</span>
        </div>
        ${checkbox("tun", tun, "Полный туннель (TUN) для игр")}
      </div>
      <div class="field" data-advanced="droute">
        ${checkbox("droute", Boolean(cfg.droute_enabled), "Droute (обход для игр и голоса)")}
      </div>
      <div class="field" data-advanced="routes">
        <div class="field__label">Маршруты доменов</div>
        <div class="inline-note">напрямую: ${counts.direct} · через прокси: ${counts.proxy}</div>
        <div class="field__row">
          <button class="button" type="button" data-act="journal">Открыть журнал</button>
        </div>
      </div>
      ${sectionComponents()}
      <div class="field" data-advanced="transfer">
        <div class="field__label">Перенос настроек</div>
        <div class="field__row">
          <input class="search" id="transfer-path" type="text"
                 placeholder="C:\\Users\\…\\bypass-settings.json"
                 aria-label="Путь файла настроек">
          <button class="button" type="button" data-act="export">Экспорт</button>
          <button class="button" type="button" data-act="import">Импорт</button>
        </div>
        <div class="field__hint">Экспорт без секретов: серверы и ключи в файл не попадают.</div>
      </div>`;
  }

  function render() {
    if (!ready) {
      body.innerHTML = `
        <div class="card">
          <div class="skeleton skeleton--title"></div>
          <div class="skeleton skeleton--row"></div>
          <div class="skeleton skeleton--row"></div>
        </div>`;
      return;
    }
    if (loadFailed) {
      body.innerHTML = `
        <div class="empty">${icon("alert", "icon")}
          <span class="empty__title">Настройки не загрузились</span>
          <span class="inline-note">Проверьте связь с ядром и обновите раздел.</span>
        </div>`;
      return;
    }
    const task = activeJob();
    const jobLine = task
      ? `<div class="inline-note settings-task">
           <span class="spinner"></span>
           <span>${esc(task.job.title || "задача")}: ${esc(task.job.message || "выполняю…")}
           ${task.job.percent != null ? ` · ${esc(percentText(task.job.percent))}` : ""}</span>
         </div>`
      : "";
    const sections = [
      details("connection", sectionConnection(), open.connection),
      details("dpi", sectionDpi(), open.dpi),
      details("ui", sectionUi(), open.ui),
      details("autostart", sectionAutostart(), open.autostart),
      details("program", sectionProgram(), open.program),
      details("advanced", sectionAdvanced(), open.advanced),
    ];
    body.innerHTML = `
      <section class="card settings-intro">
        <p class="inline-note">Сверху — то, что нужно чаще всего. Глубокие параметры
        спрятаны в «Расширенных»: туда можно не заходить.</p>
        ${jobLine}
      </section>
      ${sections.join("")}`;
    lastRenderKey = signature();
  }

  // ---- загрузка и действия --------------------------------------------
  function signature() {
    const proxy = snap.proxy || {};
    const zapret = (snap.status || {}).zapret || {};
    const task = activeJob();
    return JSON.stringify([
      ready, loadFailed, busy.size, jobs.size,
      task ? [task.key, task.job.percent, task.job.message] : null,
      // Только поля, которые рисуют настройки: снапшот обновляется каждые 1.5 с.
      cfg.zapret_bat, cfg.youtube_ws_mode, cfg.game_filter_mode,
      cfg.game_filter_tcp, cfg.game_filter_udp, cfg.theme_mode,
      cfg.quiet_icon, cfg.autoconnect, cfg.tun_enabled, cfg.droute_enabled,
      cfg.auto_update_components,
      cfg.telegram_mode, cfg.xray_system_proxy, cfg.has_subscription,
      cfg.discord_via,
      cfg.links_count, proxy.running, proxy.server,
      Boolean(snap.admin), Array.isArray(zapret.bats) ? zapret.bats.length : 0,
      zapret.core, JSON.stringify(snap.zapret_state || {}),
      JSON.stringify(snap.app_update || {}),
      JSON.stringify(snap.components_auto || {}),
      uninstallLocked, uninstallStarted,
    ]);
  }

  async function load() {
    try {
      const [config, snapshot, serverList] = await Promise.all([
        api.call("get_config"),
        api.call("snapshot"),
        api.call("get_servers"),
      ]);
      cfg = config || {};
      snap = snapshot || {};
      servers = Array.isArray(serverList) ? serverList : [];
      loadFailed = false;
    } catch (err) {
      loadFailed = true;
      failure(err, "Настройки не загрузились");
    }
    ready = true;
    render();
  }

  async function run(key, fn, okText = "Готово") {
    if (busy.has(key)) return;
    busy.add(key);
    render();
    try {
      const result = await fn();
      if (result && result.accepted === false) {
        failure(result.error || "не выполнено");
      } else if (result && result.job) {
        jobs.set(key, result.job);
        notify("Задача запущена", "info");
      } else {
        notify(okText, "ok");
      }
    } catch (err) {
      failure(err);
    } finally {
      busy.delete(key);
      await load();
    }
  }

  function portValue(id) {
    const input = root.querySelector(`#${id}`);
    return input ? input.value.trim() : "";
  }

  function validPorts(value) {
    return !value || /^[0-9,-]+$/.test(value);
  }

  async function applyGameFilter() {
    const mode = (root.querySelector("#set-gf") || {}).value || cfg.game_filter_mode;
    const tcp = portValue("gf-tcp");
    const udp = portValue("gf-udp");
    if (!validPorts(tcp) || !validPorts(udp)) {
      notify("Порты: только цифры, запятые и дефисы", "warn");
      return;
    }
    await run("gf", () => api.action("set_game_filter",
      { mode, tcp, udp }), "Игровой фильтр обновлён");
  }

  async function applyStrategyInput() {
    const input = root.querySelector("#strategy-input");
    const name = input ? input.value.trim() : "";
    if (!name) {
      notify("Укажите имя стратегии", "warn");
      return;
    }
    await run("strategy", () => api.action("set_strategy", { name }),
      "Стратегия выбрана");
  }

  async function transfer(kind) {
    const input = root.querySelector("#transfer-path");
    const path = input ? input.value.trim() : "";
    if (!path) {
      notify("Укажите путь к файлу настроек", "warn");
      return;
    }
    await run(kind, () => api.action(
      kind === "export" ? "export_settings" : "import_settings", { path }),
    kind === "export" ? "Настройки сохранены" : "Настройки импортированы");
  }

  async function removeProgram() {
    if (uninstallLocked || uninstallStarted) return;
    const includeData = Boolean((root.querySelector("#uninstall-include-data") || {}).checked);
    const targetDir = String((snap.app_update || {}).dir || "").trim();
    const confirmed = await confirmAction({
      title: "Удалить программу?",
      text: targetDir
        ? `Приложение закроется, папка ${targetDir} и автозапуск будут удалены.`
        : "Приложение закроется, папка программы и автозапуск будут удалены.",
      confirmLabel: "Удалить",
      cancelLabel: "Отмена",
      danger: true,
    });
    if (!confirmed) return;
    if (includeData) {
      const sure = await confirmAction({
        title: "Удалить вместе с данными?",
        text: "Будут удалены настройки, профили и журналы. Вернуть их не получится.",
        confirmLabel: "Удалить всё",
        cancelLabel: "Отмена",
        danger: true,
      });
      if (!sure) return;
    }
    uninstallLocked = true;
    render();
    try {
      const result = await api.action("uninstall", { include_data: includeData });
      if (!result || result.accepted === false) {
        uninstallLocked = false;
        failure((result && result.error) || "удаление не запустилось", "Удаление");
        render();
        return;
      }
      uninstallStarted = true;
      notify("Приложение закроется — удаление продолжится в отдельном окне", "ok");
      render();
    } catch (err) {
      uninstallLocked = false;
      failure(err, "Удаление");
      render();
    }
  }

  // ---- события ---------------------------------------------------------
  root.addEventListener("click", (event) => {
    const button = event.target.closest("button[data-act]");
    if (!button) return;
    const act = button.dataset.act;
    if (act === "connect") {
      const running = Boolean((snap.proxy || {}).running);
      run("proxy", () => api.action(running ? "proxy_disconnect" : "proxy_connect"),
        running ? "VPN отключён" : "Подключаю VPN…");
    } else if (act === "best") {
      run("best", () => api.action("pick_best_server"), "Сервер выбран");
    } else if (act === "sweep") {
      run("sweep", () => api.action("sweep_strategies"), "Перебор запущен");
    } else if (act === "apply-strategy") {
      applyStrategyInput();
    } else if (act === "apply-gf") {
      applyGameFilter();
    } else if (act === "install") {
      run("install", () => api.action("install_components"), "Установка запущена");
    } else if (act === "updates") {
      run("updates", () => api.action("updates_check"), "Проверка обновлений запущена");
    } else if (act === "update-all") {
      run("update-all", () => api.action("update_all"), "Обновление запущено");
    } else if (act === "update-zapret") {
      run("update-zapret", () => api.action("update_zapret"), "Обновление zapret запущено");
    } else if (act === "component-update") {
      const target = String(button.dataset.target || "");
      run(`component:${target}`,
        () => api.action("components_update", { target }),
        "Обновление компонента запущено");
    } else if (act === "components-check") {
      run("components-check", () => api.action("components_check"),
        "Проверка обновлений запущена");
    } else if (act === "components-ensure") {
      run("components-ensure", () => api.action("components_ensure"),
        "Доустановка запущена");
    } else if (act === "zapret-recheck") {
      run("zapret-recheck", () => api.action("zapret_recheck"), "Проверка релиза запущена");
    } else if (act === "app-check") {
      run("app-check", () => api.action("check_app_update"), "Проверка обновления запущена");
    } else if (act === "app-update") {
      run("app-update", () => api.action("update_app"), "Обновление программы запущено");
    } else if (act === "export" || act === "import") {
      transfer(act);
    } else if (act === "uninstall") {
      removeProgram();
    } else if (act === "journal") {
      location.hash = "#journal";
    } else if (act === "vpn") {
      location.hash = "#/vpn";
    }
  }, { signal: controller.signal });

  root.addEventListener("change", (event) => {
    const el = event.target.closest("[data-change]");
    if (!el) return;
    const change = el.dataset.change;
    if (change === "server") {
      if (el.value) run("server", () => api.action("select_server", { name: el.value }), "Сервер выбран");
    } else if (change === "sysproxy") {
      run("sysproxy", () => api.action("set_system_proxy", { value: el.checked }));
    } else if (change === "telegram") {
      run("telegram", () => api.action("telegram_mode", { mode: el.value }));
    } else if (change === "discord") {
      run("discord", () => api.action("set_discord_via", { value: el.value }),
        "Маршрут Discord обновлён");
    } else if (change === "strategy") {
      run("strategy", () => api.action("set_strategy", { name: el.value }), "Стратегия выбрана");
    } else if (change === "youtube_ws") {
      run("youtube_ws", () => api.action("set_youtube_ws", { mode: el.value }), "YouTube WS обновлён");
    } else if (change === "gf_mode") {
      run("gf", () => api.action("set_game_filter",
        { mode: el.value, tcp: portValue("gf-tcp"), udp: portValue("gf-udp") }),
      "Игровой фильтр обновлён");
    } else if (change === "theme") {
      run("theme", () => api.action("set_theme", { mode: el.value }));
    } else if (change === "quiet") {
      run("quiet", () => api.action("set_quiet", { value: el.checked }));
    } else if (change === "autostart") {
      run("autostart", () => api.action("set_autostart", { value: el.checked }));
    } else if (change === "tun") {
      run("tun", () => api.action("tun_set", { enabled: el.checked }));
    } else if (change === "droute") {
      run("droute", () => api.action("droute_set", { enabled: el.checked }));
    } else if (change === "auto_components") {
      run("auto_components",
        () => api.action("set_auto_update_components", { value: el.checked }),
        "Автообновление компонентов обновлено");
    }
  }, { signal: controller.signal });

  // Состояние раскрытых секций переживает перерисовку.
  root.addEventListener("toggle", (event) => {
    const node = event.target;
    if (node && node.dataset && node.dataset.section) {
      open[node.dataset.section] = Boolean(node.open);
    }
  }, { capture: true, signal: controller.signal });

  load();

  return {
    update(state) {
      stateRef = state;
      let finished = false;
      for (const [key, jobId] of Array.from(jobs.entries())) {
        const job = (state.jobs || []).find((item) => item.id === jobId);
        if (!job || !job.done || handled.has(job.id)) continue;
        handled.add(job.id);
        jobs.delete(key);
        finished = true;
        if (job.ok === false) failure(job.error || "не удалось", "Задача");
        else notify(job.message || "Готово", "ok");
      }
      if (finished) {
        load();
        return;
      }
      // Перерисовка по опросу иначе сбивала бы фокус в полях ввода.
      if (signature() !== lastRenderKey) render();
    },
    destroy() {
      controller.abort();
    },
  };
}
