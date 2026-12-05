// Профили: каталог, включение/выключение, фильтры по группам, TUN и античиты.

import * as api from "../api.js";
import { esc, failure, icon, notify, percentText } from "../dom.js";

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
      <div class="chips" id="profiles-filters" role="group" aria-label="Группа профилей">
        ${FILTERS.map((item) => `
          <button class="chip${item.id === "all" ? " is-active" : ""}" type="button"
                  data-filter="${item.id}" aria-pressed="${item.id === "all"}">${esc(item.title)}<span class="chip__count">0</span></button>`).join("")}
      </div>
      <span class="toolbar__spacer"></span>
      <span class="inline-note" id="profiles-count"></span>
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
    </section>`;

  const list = root.querySelector("#profiles-list");
  const count = root.querySelector("#profiles-count");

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

  list.addEventListener("click", (event) => {
    const button = event.target.closest("button[data-action]");
    if (!button) return;
    const id = button.dataset.id;
    if (!id) return;
    if (button.dataset.action === "toggle") toggle(id);
    else if (button.dataset.action === "tun") enableTun();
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

  load();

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
    },
  };
}
