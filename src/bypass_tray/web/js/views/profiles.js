// Профили: каталог, включение/выключение, фильтры по группам, TUN и античиты.

import * as api from "../api.js";
import { confirmAction, esc, failure, icon, notify, percentText } from "../dom.js";

const FILTERS = [
  { id: "all", title: "Все" },
  { id: "games", title: "Игры" },
  { id: "launchers", title: "Лаунчеры" },
  { id: "streams", title: "Стримы" },
  { id: "outside", title: "Вне РФ" },
];

const PATH_LABELS = {
  direct: "напрямую",
  zapret: "через обход DPI",
  proxy: "через VPN",
  tun: "нужен TUN",
  vpn: "через VPN",
};

// Бейдж режима VPN: что профиль требует от пользователя.
const VPN_BADGES = {
  always: { label: "нужен VPN", cls: "badge badge--warn" },
  session: { label: "VPN при сбоях", cls: "badge badge--muted" },
  account: { label: "нужен аккаунт региона", cls: "badge badge--warn" },
};

// Иконки путей — те же, что на схеме подключения (dashboard.js).
const PATH_ICONS = { direct: "arrow", zapret: "zap", proxy: "lock", tun: "route" };

// Радио-карточки формы: значение пути и короткое пояснение под подписью.
const PATH_OPTIONS = [
  { value: "direct", title: "Напрямую", hint: "без обхода и без VPN" },
  { value: "zapret", title: "Через обход DPI", hint: "обходит блокировки провайдера" },
  { value: "vpn", title: "Через VPN", hint: "трафик идёт через прокси Xray" },
];

// Легенда под вводным текстом: значок и подпись для каждого пути.
const LEGEND = [
  { icon: "arrow", title: PATH_LABELS.direct },
  { icon: "zap", title: PATH_LABELS.zapret },
  { icon: "lock", title: PATH_LABELS.proxy },
  { icon: "route", title: PATH_LABELS.tun },
];

const KIND_LABELS = {
  game: "игра",
  launcher: "лаунчер",
  stream: "стрим",
  video: "видео",
  voice: "голос",
};

// Предупреждения, которых нет в поле anticheat: профиль мешает сам себе.
const ANTICHEAT = {
  obs: "OBS не умеет системный прокси: RTMP на 1935 идёт только через TUN, а он выключает zapret.",
};

// Сколько доменов показывать чипами, остальные — счётчиком.
const MAX_CHIPS = 6;

function groupOf(profile) {
  if (profile.category === "games") return "games";
  if (profile.category === "launchers") return "launchers";
  if (profile.category === "streams") return "streams";
  if (profile.category) return ""; // services (Discord) — только в «Все»
  // Пользовательские профили без category: группа по виду.
  if (profile.kind === "game") return "games";
  if (profile.kind === "launcher") return "launchers";
  if (profile.kind === "stream" || profile.kind === "video") return "streams";
  return "";
}

// «Вне РФ»: игры, которым VPN действительно нужен (не «no»).
function inOutside(profile) {
  return profile.category === "games"
    && String(profile.vpn || "no") !== "no";
}

function statusOf(profile) {
  const status = profile.status || {};
  if (!status.enabled) return { tone: "off", word: "выключен" };
  if (status.works) return { tone: "ok", word: "работает" };
  if (status.needs_tun && !status.tun_active) {
    return { tone: "warn", word: "ждёт TUN" };
  }
  return { tone: "ok", word: "включён" };
}

function dotClass(tone) {
  return tone === "ok" ? "dot dot--on"
    : tone === "warn" ? "dot dot--wait"
      : tone === "bad" ? "dot dot--bad"
        : "dot dot--off";
}

function asStrings(value) {
  return Array.isArray(value) ? value.map((item) => String(item)).filter(Boolean) : [];
}

function chipsHtml(names) {
  const shown = names.slice(0, MAX_CHIPS);
  const rest = names.length - shown.length;
  const chips = shown.map((name) => `<span class="route-chip">${esc(name)}</span>`);
  if (rest > 0) chips.push(`<span class="route-chip route-chip--more">ещё ${rest}</span>`);
  return chips.join("");
}

function routeRowHtml(label, names) {
  if (!names.length) return "";
  return `
    <div class="route-row">
      <span class="route-row__label">${esc(label)}</span>
      <span class="route-row__chips">${chipsHtml(names)}</span>
    </div>`;
}

function factSectionHtml(modifier, title, items, iconName) {
  if (!items.length) return "";
  return `
    <section class="profile-section profile-section--${modifier}">
      <h4 class="profile-section__title">${esc(title)}</h4>
      <ul class="profile-list">
        ${items.map((text) => `
          <li class="profile-list__item">
            ${icon(iconName, "icon icon--sm")}
            <span>${esc(text)}</span>
          </li>`).join("")}
      </ul>
    </section>`;
}

// Форма своего профиля: поля, радио-карточки пути, шаблон и ошибка над кнопками.
function editorDialogHtml() {
  return `
    <dialog class="dialog dialog--form" id="profile-editor">
      <form class="dialog__form" id="profile-form" novalidate>
        <h2 class="dialog__title" id="profile-editor-title">Новый профиль</h2>
        <div class="field">
          <label class="field__label" for="profile-title">Название</label>
          <input class="search" id="profile-title" name="title" maxlength="60"
                 autocomplete="off" placeholder="например «Мой World of Tanks»">
        </div>
        <div class="field">
          <label class="field__label" for="profile-note">Заметка</label>
          <textarea class="search dialog__textarea" id="profile-note" name="note"
                    rows="2" placeholder="необязательно"></textarea>
        </div>
        <div class="field">
          <span class="field__label">Куда пускать трафик</span>
          <div class="path-cards" role="radiogroup" aria-label="Куда пускать трафик">
            ${PATH_OPTIONS.map((item) => `
              <label class="path-card">
                <input type="radio" name="path" value="${item.value}"
                       ${item.value === "zapret" ? "checked" : ""}>
                <span class="path-card__body">
                  <span class="path-card__title">${esc(item.title)}</span>
                  <span class="path-card__hint">${esc(item.hint)}</span>
                </span>
              </label>`).join("")}
          </div>
        </div>
        <div class="field">
          <label class="field__label" for="profile-domains">Домены</label>
          <textarea class="search dialog__textarea" id="profile-domains"
                    name="domains" rows="4" spellcheck="false"
                    placeholder="example.com"></textarea>
          <span class="field__hint">по одному в строке; можно <code>*.example.com</code>
            и <code>domain:port</code></span>
        </div>
        <div class="field">
          <label class="field__label" for="profile-ports">Порты</label>
          <input class="search" id="profile-ports" name="ports" autocomplete="off"
                 placeholder="например 27015-27050">
          <span class="field__hint">необязательно; через запятую или пробел,
            TCP и UDP сразу</span>
        </div>
        <div class="field__row">
          <label class="switch">
            <input type="checkbox" id="profile-tun" name="tun">
            <span>Нужен TUN (игры с античитом, UDP)</span>
          </label>
          <label class="switch">
            <input type="checkbox" id="profile-game-filter" name="game_filter">
            <span>Игровой фильтр zapret</span>
          </label>
        </div>
        <div class="field">
          <label class="field__label" for="profile-template">Шаблон</label>
          <select class="search" id="profile-template">
            <option value="">— без шаблона —</option>
          </select>
          <span class="field__hint">шаблон заполнит поля, название останется вашим</span>
        </div>
        <div class="inline-warn" id="profile-form-error" role="alert" hidden></div>
        <div class="dialog__actions">
          <button class="button" type="button" data-dialog="cancel">Отмена</button>
          <button class="button button--primary" type="submit">Сохранить</button>
        </div>
      </form>
    </dialog>`;
}

// Экспорт: текст всегда виден и его можно выделить руками, даже без буфера.
// Тот же JSON можно сохранить файлом в «Загрузки» или скопировать в буфер.
function exportDialogHtml() {
  return `
    <dialog class="dialog dialog--form" id="profile-export">
      <div class="dialog__form">
        <h2 class="dialog__title">Экспорт профилей</h2>
        <p class="inline-note" id="profile-export-note"></p>
        <textarea class="search dialog__textarea" id="profile-export-text"
                  rows="10" readonly spellcheck="false"></textarea>
        <p class="inline-note export-saved" id="profile-export-saved" hidden></p>
        <div class="dialog__actions">
          <button class="button button--primary" type="button"
                  id="profile-export-save">Сохранить файл</button>
          <button class="button" type="button" id="profile-export-copy">Скопировать</button>
          <button class="button" type="button" data-dialog="close">Закрыть</button>
        </div>
      </div>
    </dialog>`;
}

// Импорт: тот же JSON, что отдал экспорт; ошибки остаются в диалоге.
function importDialogHtml() {
  return `
    <dialog class="dialog dialog--form" id="profile-import">
      <div class="dialog__form">
        <h2 class="dialog__title">Импорт профилей</h2>
        <p class="inline-note">Вставьте JSON, полученный кнопкой «Экспорт».</p>
        <textarea class="search dialog__textarea" id="profile-import-text"
                  rows="10" spellcheck="false"></textarea>
        <div class="inline-warn" id="profile-import-error" role="alert" hidden></div>
        <ul class="dialog__errors" id="profile-import-errors" hidden></ul>
        <div class="dialog__actions">
          <button class="button" type="button" data-dialog="cancel">Отмена</button>
          <button class="button button--primary" type="button"
                  id="profile-import-run">Импортировать</button>
        </div>
      </div>
    </dialog>`;
}

function skeleton() {
  return `
    <div class="grid-cards">
      ${Array.from({ length: 6 }, () => `
        <div class="skeleton-card" aria-hidden="true">
          <div class="skeleton skeleton--title"></div>
          <div class="skeleton skeleton--row"></div>
          <div class="skeleton skeleton--row"></div>
        </div>`).join("")}
    </div>`;
}

export function mount(root) {
  const controller = new AbortController();
  let profiles = [];
  let filter = "all";
  let ready = false;
  const jobs = new Map(); // id профиля → id задачи
  const handled = new Set();
  const responses = new Map(); // id профиля → фактический ответ profile_apply/remove
  let lastState = null;

  root.innerHTML = `
    <div class="toolbar">
      <span class="inline-note" id="profiles-count"></span>
      <span class="toolbar__spacer"></span>
      <button class="button button--primary" id="profile-new" type="button">
        <span>Сделать свой профиль</span>
      </button>
      <button class="button" id="profile-import-open" type="button">
        <span>Импорт</span>
      </button>
      <button class="button" id="profiles-export" type="button">
        <span>Экспорт всех</span>
      </button>
    </div>
    <div class="toolbar">
      <div class="chips" id="profiles-filters" role="group" aria-label="Группа профилей">
        ${FILTERS.map((item) => `
          <button class="chip${item.id === "all" ? " is-active" : ""}" type="button"
                  data-filter="${item.id}" aria-pressed="${item.id === "all"}">${esc(item.title)}<span class="chip__count">0</span></button>`).join("")}
      </div>
      <span class="toolbar__spacer"></span>
      <button class="button" id="profiles-refresh" type="button">
        ${icon("refresh")}<span>Обновить</span>
      </button>
    </div>
    <div class="panel-intro">
      <p class="panel-intro__text">Профиль — готовый набор правил для одного сервиса:
        как пускать его трафик и что включить.</p>
      <div class="legend" aria-label="Обозначения путей">
        ${LEGEND.map((item) => `
          <span class="legend__item">
            ${icon(item.icon, "icon icon--sm")}<span>${esc(item.title)}</span>
          </span>`).join("")}
      </div>
    </div>
    <section id="profiles-list">
      <div class="toolbar"><span class="spinner"></span><span class="inline-note">загружаю профили…</span></div>
      ${skeleton()}
    </section>
    ${editorDialogHtml()}
    ${exportDialogHtml()}
    ${importDialogHtml()}`;

  const list = root.querySelector("#profiles-list");
  const count = root.querySelector("#profiles-count");
  const editor = root.querySelector("#profile-editor");
  const editorForm = root.querySelector("#profile-form");
  const editorTitle = root.querySelector("#profile-editor-title");
  const titleInput = root.querySelector("#profile-title");
  const noteInput = root.querySelector("#profile-note");
  const domainsInput = root.querySelector("#profile-domains");
  const portsInput = root.querySelector("#profile-ports");
  const tunInput = root.querySelector("#profile-tun");
  const gameInput = root.querySelector("#profile-game-filter");
  const templateSelect = root.querySelector("#profile-template");
  const formError = root.querySelector("#profile-form-error");
  const exportDialog = root.querySelector("#profile-export");
  const exportText = root.querySelector("#profile-export-text");
  const exportNote = root.querySelector("#profile-export-note");
  const exportSaved = root.querySelector("#profile-export-saved");
  const importDialog = root.querySelector("#profile-import");
  const importText = root.querySelector("#profile-import-text");
  const importError = root.querySelector("#profile-import-error");
  const importErrors = root.querySelector("#profile-import-errors");
  let templates = [];
  let editingId = null;
  let exportId = null; // чей текст в диалоге экспорта: null — все профили
  let gameFilterMode = "all"; // tcp/udp/all: чекбокс режим не уточняет

  function jobFor(id) {
    const jobId = jobs.get(id);
    if (!jobId || !lastState) return null;
    return (lastState.jobs || []).find((job) => job.id === jobId) || null;
  }

  // «Что именно изменится»: маршруты, перезапуск и файлы из ответа каталога.
  function detailsHtml(profile) {
    const routes = profile.routes || {};
    const rows = [
      routeRowHtml(PATH_LABELS.direct, asStrings(routes.direct)),
      routeRowHtml(PATH_LABELS.proxy, asStrings(routes.proxy)),
    ].filter(Boolean).join("");
    const restart = asStrings(profile.restart);
    const files = profile.files && typeof profile.files === "object" ? profile.files : {};
    const fileRows = Object.entries(files).map(([key, value]) => `${key} = ${value}`);
    return `
      <details class="profile-details">
        <summary class="profile-details__summary">Что именно изменится</summary>
        ${rows || `<p class="inline-note">домены не меняются — профиль работает стратегией обхода.</p>`}
        <div class="route-detail">перезапустится: ${esc(restart.length ? restart.join(", ") : "ничего перезапускать не нужно")}</div>
        ${fileRows.length ? `<div class="route-detail">файлы: ${esc(fileRows.join(", "))}</div>` : ""}
      </details>`;
  }

  // Фактический ответ последнего включения/выключения этого профиля.
  function resultHtml(id) {
    const result = responses.get(id);
    if (!result) return "";
    const routeText = (items) => items.map((item) => {
      if (!item || typeof item !== "object") return "";
      const label = PATH_LABELS[item.route] || String(item.route || "");
      return `${item.domain || ""}${label ? ` → ${label}` : ""}`;
    }).filter(Boolean).join(", ");
    const lines = [];
    const added = Array.isArray(result.routes_add) ? result.routes_add : [];
    const removed = Array.isArray(result.routes_remove) ? result.routes_remove : [];
    if (added.length) lines.push(`добавлено: ${routeText(added)}`);
    if (removed.length) lines.push(`убрано: ${routeText(removed)}`);
    for (const text of asStrings(result.warnings)) lines.push(`предупреждение: ${text}`);
    if (!lines.length) return "";
    return `
      <details class="profile-details profile-details--result">
        <summary class="profile-details__summary">Что изменилось</summary>
        ${lines.map((line) => `<div class="route-detail">${esc(line)}</div>`).join("")}
      </details>`;
  }

  function card(profile) {
    const status = profile.status || {};
    const state = statusOf(profile);
    const path = PATH_LABELS[profile.path] || profile.path || "путь не указан";
    const kind = KIND_LABELS[profile.kind] || profile.kind || "";
    const vpnBadge = VPN_BADGES[String(profile.vpn || "")] || null;
    const job = jobFor(profile.id);
    const jobHtml = job && !job.done
      ? `<span class="job-inline" data-job>
           <span class="spinner"></span>
           <span>${esc(job.message || "применяю…")}</span>
           <span class="progress"><span class="progress__bar"
                 style="width:${esc(percentText(job.percent) || "35%")}"></span></span>
         </span>`
      : "";
    const tunWarn = status.needs_tun && !status.tun_active
      ? `<div class="inline-warn">
           ${icon("warn", "icon icon--sm")}
           <span>Голос/игра/стрим не заработает без TUN.</span>
           <button class="button button--small" type="button"
                   data-action="tun" data-id="${esc(profile.id)}">Включить TUN</button>
         </div>`
      : "";
    // Предупреждение об античите нужно, только когда трафик куда-то уводят:
    // полностью прямой профиль (vpn === "no") WinDivert не касается.
    const antiWarn = profile.anticheat && String(profile.vpn || "no") !== "no"
      ? `<div class="inline-warn">
           ${icon("shield", "icon icon--sm")}
           <span>⚠ античит: ${esc(profile.anticheat)} — обход DPI может конфликтовать</span>
         </div>`
      : ANTICHEAT[profile.id]
        ? `<div class="inline-warn">
             ${icon("shield", "icon icon--sm")}
             <span>${esc(ANTICHEAT[profile.id])}</span>
           </div>`
        : "";
    const why = String(profile.why || "").trim();
    const explain = String(profile.explain || "").trim();
    const vpnNote = String(profile.vpn_note || "").trim();
    const aboutHtml = why || explain || vpnNote
      ? `<section class="profile-section profile-section--about">
           <h4 class="profile-section__title">Что будет, если включить</h4>
           ${why ? `<p class="profile-section__why">${esc(why)}</p>` : ""}
           ${explain ? `<ul class="profile-list">
             <li class="profile-list__item">
               ${icon("check", "icon icon--sm")}
               <span>${esc(explain)}</span>
             </li>
           </ul>` : ""}
           ${vpnNote ? `<p class="profile-section__why">${esc(vpnNote)}</p>` : ""}
         </section>`
      : "";
    const needsHtml = factSectionHtml("needs", "Требуется", asStrings(profile.needs), "warn");
    const limitsHtml = factSectionHtml("limits", "Известные ограничения", asStrings(profile.limits), "info");
    const toggleLabel = status.enabled ? "Выключить" : "Включить";
    const toggleClass = status.enabled ? "button button--outline" : "button button--primary";
    // Правка и экспорт — только у своих профилей: встроенные не изменяются.
    const editable = String(profile.id || "").startsWith("custom-");
    const editActions = editable
      ? `<button class="button button--small" type="button"
                 data-action="edit" data-id="${esc(profile.id)}">Изменить</button>
         <button class="button button--small" type="button"
                 data-action="export" data-id="${esc(profile.id)}">Экспорт</button>
         <button class="button button--small button--danger" type="button"
                 data-action="delete" data-id="${esc(profile.id)}">Удалить</button>`
      : "";

    return `
      <article class="profile-card" data-card="${esc(profile.id)}">
        <div class="profile-card__head">
          <span class="profile-card__icon">${icon(PATH_ICONS[profile.path] || "info", "icon")}</span>
          <div class="profile-card__titles">
            <h3 class="profile-card__title">${esc(profile.title || profile.id)}</h3>
            <div class="profile-card__meta">${esc(profile.platform || "")} · ${esc(kind)}</div>
            ${profile.rf_status ? `<div class="profile-card__meta profile-card__rf">${esc(profile.rf_status)}</div>` : ""}
          </div>
          <span class="badge">${esc(path)}</span>
          ${vpnBadge ? `<span class="${vpnBadge.cls}">${esc(vpnBadge.label)}</span>` : ""}
        </div>
        <div class="profile-card__status">
          <span class="${dotClass(state.tone)}"></span>
          <span>${esc(state.word)}</span>
        </div>
        ${profile.notes ? `<p class="profile-card__note">${esc(profile.notes)}</p>` : ""}
        ${aboutHtml}
        ${needsHtml}
        ${limitsHtml}
        ${detailsHtml(profile)}
        ${resultHtml(profile.id)}
        ${tunWarn}
        ${antiWarn}
        <div class="profile-card__actions">
          <button class="${toggleClass}" type="button"
                  data-action="toggle" data-id="${esc(profile.id)}"
                  ${job && !job.done ? "disabled" : ""}>${esc(toggleLabel)}</button>
          ${jobHtml}
          ${editActions}
        </div>
      </article>`;
  }

  function updateFilterCounts() {
    for (const chip of root.querySelectorAll("#profiles-filters .chip")) {
      const id = chip.dataset.filter;
      const total = id === "all"
        ? profiles.length
        : id === "outside"
          ? profiles.filter(inOutside).length
          : profiles.filter((profile) => groupOf(profile) === id).length;
      const badge = chip.querySelector(".chip__count");
      if (badge) badge.textContent = String(total);
    }
  }

  function render() {
    if (!ready) return;
    updateFilterCounts();
    const visible = profiles.filter((profile) =>
      filter === "all" ? true
        : filter === "outside" ? inOutside(profile)
          : groupOf(profile) === filter);
    const enabled = profiles.filter((profile) => profile.enabled).length;
    count.textContent = `включено ${enabled} из ${profiles.length}`;
    if (!visible.length) {
      list.innerHTML = `
        <div class="empty">
          ${icon("info", "icon")}
          <span class="empty__title">В этой группе пока нет профилей</span>
          <span class="inline-note">Переключите фильтр — остальные профили на месте.</span>
        </div>`;
      return;
    }
    list.innerHTML = `<div class="grid-cards">${visible.map(card).join("")}</div>`;
  }

  async function load() {
    try {
      const data = await api.call("get_profiles");
      profiles = (data && data.profiles) || [];
    } catch (err) {
      failure(err, "Не удалось загрузить профили");
      profiles = [];
    }
    ready = true;
    render();
  }

  async function toggle(id) {
    const profile = profiles.find((item) => item.id === id);
    const enabling = !(profile && profile.enabled);
    try {
      const result = await api.action(
        enabling ? "profile_apply" : "profile_remove", { id });
      if (!result || result.accepted === false) {
        failure((result && result.error) || "профиль не изменён");
        return;
      }
      const response = result.result && typeof result.result === "object"
        ? result.result
        : null;
      if (response) responses.set(id, response);
      else responses.delete(id);
      const list_ = response && Array.isArray(response.warnings) ? response.warnings : [];
      if (list_.length) notify(list_[0], "warn");
      if (result.job) {
        jobs.set(id, result.job);
        render();
      } else {
        notify(enabling ? "Профиль включён" : "Профиль выключен", "ok");
        await load();
      }
    } catch (err) {
      failure(err, "Профиль не изменён");
    }
  }

  async function enableTun() {
    try {
      const result = await api.action("tun_set", { enabled: true });
      if (!result || result.accepted === false) {
        failure((result && result.error) || "TUN не включён");
        return;
      }
      notify("Включаю полный туннель…", "info");
      window.setTimeout(load, 1500);
    } catch (err) {
      failure(err, "TUN не включён");
    }
  }

  // ---- свой профиль: форма, шаблоны, экспорт и импорт -------------------

  // Путь в форме — три карточки; catalog-пути proxy/tun показываем как vpn:
  // для пользователя это один и тот же «через VPN».
  function setPath(value) {
    const path = value === "direct" ? "direct"
      : value === "zapret" ? "zapret" : "vpn";
    for (const input of editorForm.querySelectorAll('input[name="path"]')) {
      input.checked = input.value === path;
    }
  }

  function pathValue() {
    const checked = editorForm.querySelector('input[name="path"]:checked');
    return checked ? checked.value : "zapret";
  }

  function profileDomains(profile) {
    const own = asStrings(profile.domains);
    if (own.length) return own;
    return [...asStrings(profile.domains_direct), ...asStrings(profile.domains_proxy)];
  }

  // Полосы портов — одна строка: TCP и UDP получают одинаковый набор,
  // как в шаблонах и игровом фильтре.
  function portsText(ports) {
    if (!ports || typeof ports !== "object") {
      return Array.isArray(ports) ? ports.map(String).join(", ") : "";
    }
    const items = [];
    for (const proto of ["tcp", "udp"]) {
      for (const item of asStrings(ports[proto])) {
        if (!items.includes(item)) items.push(item);
      }
    }
    return items.join(", ");
  }

  function portsPayload(text) {
    const items = String(text || "").split(/[\s,;]+/).filter(Boolean);
    return items.length ? { tcp: items, udp: items } : {};
  }

  function showFormError(message, errors) {
    const lines = [message, ...(Array.isArray(errors) ? errors : [])]
      .map((line) => String(line || "").trim()).filter(Boolean);
    formError.textContent = lines.join("\n");
    formError.hidden = false;
  }

  function clearFormError() {
    formError.textContent = "";
    formError.hidden = true;
  }

  function showImportError(message, errors) {
    const lines = Array.isArray(errors) ? errors : [];
    importError.textContent = String(message || "");
    importError.hidden = !message;
    importErrors.innerHTML = lines.map((line) => `<li>${esc(line)}</li>`).join("");
    importErrors.hidden = !lines.length;
  }

  function openEditor(profile) {
    const item = profile && typeof profile === "object" ? profile : null;
    editingId = item ? String(item.id || "") : null;
    editorTitle.textContent = editingId ? "Изменить профиль" : "Новый профиль";
    titleInput.value = item ? String(item.title || "") : "";
    noteInput.value = item ? String(item.note || item.notes || "") : "";
    const domains = item ? profileDomains(item) : [];
    domainsInput.value = domains.join("\n");
    portsInput.value = item ? portsText(item.ports) : "";
    tunInput.checked = Boolean(item && item.tun);
    gameFilterMode = (item && item.game_filter) || "all";
    gameInput.checked = Boolean(item && item.game_filter);
    setPath(item ? String(item.path || "") : "zapret");
    templateSelect.value = "";
    clearFormError();
    if (!editor.open) editor.showModal();
    titleInput.focus();
  }

  async function loadTemplates() {
    try {
      const result = await api.action("profile_templates");
      if (!result || result.accepted === false) {
        failure((result && result.error) || "шаблоны не получены");
        return;
      }
      templates = Array.isArray(result.templates) ? result.templates : [];
    } catch (err) {
      templates = [];
      failure(err, "Шаблоны не загружены");
      return;
    }
    const current = templateSelect.value;
    templateSelect.innerHTML = `<option value="">— без шаблона —</option>`
      + templates.map((item) =>
        `<option value="${esc(item.id)}">${esc(item.title)}</option>`).join("");
    templateSelect.value = current;
  }

  // Шаблон заполняет поля, но не название: его пользователь уже мог задать.
  function fillTemplate() {
    const template = templates.find((item) => item.id === templateSelect.value);
    if (!template) return;
    domainsInput.value = asStrings(template.domains).join("\n");
    portsInput.value = portsText(template.ports);
    noteInput.value = String(template.description || "");
    setPath(String(template.path || "zapret"));
    tunInput.checked = Boolean(template.tun);
    gameFilterMode = template.game_filter || "all";
    gameInput.checked = Boolean(template.game_filter);
    clearFormError();
  }

  async function submitEditor(event) {
    if (event) event.preventDefault();
    const data = {
      title: titleInput.value.trim(),
      note: noteInput.value.trim(),
      path: pathValue(),
      domains: domainsInput.value.split(/\r?\n/)
        .map((line) => line.trim()).filter(Boolean),
      ports: portsPayload(portsInput.value),
      game_filter: gameInput.checked ? (gameFilterMode || "all") : null,
      tun: Boolean(tunInput.checked),
    };
    if (!data.title) {
      showFormError("Укажите название профиля");
      titleInput.focus();
      return;
    }
    const submit = editorForm.querySelector('button[type="submit"]');
    if (submit) submit.disabled = true;
    try {
      const result = editingId
        ? await api.action("profile_update", { id: editingId, profile: data })
        : await api.action("profile_create", { profile: data });
      if (!result || result.accepted === false) {
        showFormError((result && result.error) || "профиль не сохранён",
                      result && result.errors);
        return;
      }
      const warnings = Array.isArray(result.warnings) ? result.warnings : [];
      if (warnings.length) notify(warnings[0], "warn");
      if (result.job) {
        const saved = result.value || result.clean || {};
        if (saved.id) jobs.set(String(saved.id), result.job);
      }
      const created = !editingId;
      editingId = null;
      if (editor.open) editor.close();
      notify(created ? "Профиль создан" : "Профиль изменён", "ok");
      await load();
    } catch (err) {
      failure(err, "Профиль не сохранён");
    } finally {
      if (submit) submit.disabled = false;
    }
  }

  // Экспорт отдаёт готовый JSON: текст виден в readonly-поле, копируется руками
  // или сохраняется файлом. Пустой список — тост, а не пустой диалог.
  async function exportProfiles(id) {
    try {
      const result = await api.action("profile_export", id ? { id } : {});
      if (!result || result.accepted === false) {
        failure((result && result.error) || "экспорт не удался", "Экспорт");
        return;
      }
      const count = Number(result.count) || 0;
      if (!id && !count) {
        notify("Своих профилей нет — экспортировать нечего", "info");
        return;
      }
      exportText.value = String(result.text || "");
      exportId = id || null;
      exportSaved.hidden = true;
      exportSaved.textContent = "";
      exportNote.textContent = count
        ? `Профилей в тексте: ${count}. Сохраните файл, скопируйте текст или закройте диалог.`
        : "Своих профилей нет — экспортировать нечего.";
      if (!exportDialog.open) exportDialog.showModal();
    } catch (err) {
      failure(err, "Экспорт");
    }
  }

  // Сохранение тем же текстом, что в поле: файл кладёт бэкенд в «Загрузки».
  async function saveExportFile() {
    const button = root.querySelector("#profile-export-save");
    if (button) button.disabled = true;
    try {
      const result = await api.action("profile_export_file",
                                      exportId ? { id: exportId } : {});
      if (!result || result.accepted === false) {
        failure((result && result.error) || "файл не сохранён", "Экспорт");
        return;
      }
      const path = String(result.path || "");
      exportSaved.textContent = path ? `Сохранено: ${path}` : "Сохранено.";
      exportSaved.hidden = false;
      notify("Файл профилей сохранён", "ok");
    } catch (err) {
      failure(err, "Экспорт");
    } finally {
      if (button) button.disabled = false;
    }
  }

  async function copyExport() {
    const text = exportText.value;
    if (!text) return;
    try {
      await navigator.clipboard.writeText(text);
      notify("Скопировано в буфер", "ok");
    } catch (err) {
      // Буфер недоступен — оставляем текст выделенным, его скопируют руками.
      exportText.focus();
      exportText.select();
      notify("Выделите текст и скопируйте вручную", "warn");
    }
  }

  function openImport() {
    importText.value = "";
    showImportError("", []);
    if (!importDialog.open) importDialog.showModal();
    importText.focus();
  }

  async function runImport() {
    const text = importText.value.trim();
    if (!text) {
      showImportError("Вставьте JSON из «Экспорта»", []);
      importText.focus();
      return;
    }
    const button = root.querySelector("#profile-import-run");
    if (button) button.disabled = true;
    try {
      const result = await api.action("profile_import", { text });
      if (!result || result.accepted === false) {
        showImportError((result && result.error) || "импорт не удался",
                        result && result.errors);
        return;
      }
      const imported = Number(result.imported) || 0;
      const skipped = Number(result.skipped) || 0;
      const errors = Array.isArray(result.errors) ? result.errors : [];
      if (imported) await load();
      // Пропуски и ошибки остаются в диалоге: их читают, а не промахиваются.
      if (skipped || errors.length) {
        showImportError(`Импортировано: ${imported}, пропущено: ${skipped}`, errors);
        if (imported) notify(`Импортировано профилей: ${imported}`, "ok");
        return;
      }
      if (importDialog.open) importDialog.close();
      notify(imported
        ? `Импортировано профилей: ${imported}`
        : "Новых профилей нет", imported ? "ok" : "info");
    } catch (err) {
      failure(err, "Импорт");
    } finally {
      if (button) button.disabled = false;
    }
  }

  async function deleteProfile(id) {
    const profile = profiles.find((item) => item.id === id);
    const confirmed = await confirmAction({
      title: "Удалить профиль?",
      text: `Профиль «${(profile && profile.title) || id}» исчезнет вместе со своими маршрутами.`,
      confirmLabel: "Удалить",
      cancelLabel: "Отмена",
      danger: true,
    });
    if (!confirmed) return;
    try {
      const result = await api.action("profile_delete", { id });
      if (!result || result.accepted === false) {
        failure((result && result.error) || "профиль не удалён", "Удаление");
        return;
      }
      if (result.job) {
        jobs.set(id, result.job);
        render();
        return;
      }
      notify("Профиль удалён", "ok");
      await load();
    } catch (err) {
      failure(err, "Профиль не удалён");
    }
  }

  list.addEventListener("click", (event) => {
    const button = event.target.closest("button[data-action]");
    if (!button) return;
    const id = button.dataset.id;
    if (!id) return;
    const action = button.dataset.action;
    if (action === "toggle") toggle(id);
    else if (action === "tun") enableTun();
    else if (action === "edit") {
      openEditor(profiles.find((item) => item.id === id) || null);
    } else if (action === "export") exportProfiles(id);
    else if (action === "delete") deleteProfile(id);
  }, { signal: controller.signal });

  root.querySelector("#profiles-filters").addEventListener("click", (event) => {
    const chip = event.target.closest("button[data-filter]");
    if (!chip) return;
    filter = chip.dataset.filter;
    for (const item of root.querySelectorAll("#profiles-filters .chip")) {
      const active = item === chip;
      item.classList.toggle("is-active", active);
      item.setAttribute("aria-pressed", String(active));
    }
    render();
  }, { signal: controller.signal });

  root.querySelector("#profiles-refresh").addEventListener("click", () => {
    load();
  }, { signal: controller.signal });

  root.querySelector("#profile-new").addEventListener("click", () => {
    openEditor(null);
  }, { signal: controller.signal });

  root.querySelector("#profiles-export").addEventListener("click", () => {
    exportProfiles(null);
  }, { signal: controller.signal });

  root.querySelector("#profile-export-save").addEventListener("click", () => {
    saveExportFile();
  }, { signal: controller.signal });

  root.querySelector("#profile-export-copy").addEventListener("click", () => {
    copyExport();
  }, { signal: controller.signal });

  root.querySelector("#profile-import-open").addEventListener("click", () => {
    openImport();
  }, { signal: controller.signal });

  root.querySelector("#profile-import-run").addEventListener("click", () => {
    runImport();
  }, { signal: controller.signal });

  editorForm.addEventListener("submit", submitEditor, { signal: controller.signal });
  templateSelect.addEventListener("change", () => {
    fillTemplate();
  }, { signal: controller.signal });

  // Общее закрытие диалогов: кнопка data-dialog и клик по затемнённому фону.
  for (const dialog of [editor, exportDialog, importDialog]) {
    dialog.addEventListener("click", (event) => {
      const button = event.target.closest("button[data-dialog]");
      if (button) {
        if (dialog.open) dialog.close();
        return;
      }
      if (event.target === dialog) dialog.close("cancel");
    }, { signal: controller.signal });
  }

  load();
  loadTemplates();

  return {
    update(state) {
      lastState = state;
      let rerender = false;
      for (const [id, jobId] of Array.from(jobs.entries())) {
        const job = (state.jobs || []).find((item) => item.id === jobId);
        if (!job || !job.done || handled.has(job.id)) continue;
        handled.add(job.id);
        jobs.delete(id);
        rerender = true;
        if (job.ok === false) failure(job.error || "не удалось", "Профиль");
        else notify(job.message || "Готово", "ok");
        load();
      }
      if (rerender) render();
    },
    destroy() {
      controller.abort();
      for (const dialog of [editor, exportDialog, importDialog]) {
        if (dialog && dialog.open) dialog.close();
      }
    },
  };
}
