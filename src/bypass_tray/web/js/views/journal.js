// Журнал: лента событий с фильтрами по уровню и поиском по тексту.

import * as api from "../api.js";
import { esc, failure, fullTime, icon, relativeTime } from "../dom.js";

const FILTERS = [
  { id: "all", title: "Все" },
  { id: "errors", title: "Ошибки" },
  { id: "ok", title: "Успех" },
  { id: "info", title: "Инфо" },
];

const LEVELS = {
  ok: { tone: "ok", icon: "check", word: "успех" },
  warn: { tone: "warn", icon: "warn", word: "предупреждение" },
  error: { tone: "error", icon: "alert", word: "ошибка" },
  info: { tone: "info", icon: "info", word: "информация" },
};

function levelOf(row) {
  const kind = String((row && row.kind) || "auto").toLowerCase();
  if (kind === "ok") return LEVELS.ok;
  if (kind === "warn" || kind === "error") {
    return kind === "error" ? LEVELS.error : LEVELS.warn;
  }
  return LEVELS.info;
}

function matchesFilter(row, filter) {
  if (filter === "all") return true;
  const kind = String((row && row.kind) || "auto").toLowerCase();
  if (filter === "errors") return kind === "warn" || kind === "error";
  if (filter === "ok") return kind === "ok";
  return kind === "info" || kind === "auto";
}

export function mount(root) {
  // Единый контракт жизненного цикла: все обработчики экрана снимаются
  // одним abort() при уходе с него.
  const controller = new AbortController();
  let rows = [];
  let filter = "all";
  let query = "";
  let ready = false;

  root.innerHTML = `
    <div class="toolbar">
      <div class="chips" id="journal-filters" role="group" aria-label="Уровень событий">
        ${FILTERS.map((item) => `
          <button class="chip${item.id === "all" ? " is-active" : ""}" type="button"
                  data-filter="${item.id}" aria-pressed="${item.id === "all"}">${esc(item.title)}</button>`).join("")}
      </div>
      <label class="toolbar" for="journal-search">
        ${icon("search", "icon icon--sm")}
        <input class="search" id="journal-search" type="search"
               placeholder="Поиск по тексту" aria-label="Поиск по журналу">
      </label>
      <span class="toolbar__spacer"></span>
      <button class="button" id="journal-refresh" type="button">
        ${icon("refresh")}<span>Обновить</span>
      </button>
    </div>
    <section class="card card--flush" id="journal-list"></section>`;

  const listBox = root.querySelector("#journal-list");
  const search = root.querySelector("#journal-search");

  function visibleRows() {
    const needle = query.trim().toLowerCase();
    return rows.filter((row) => {
      if (!matchesFilter(row, filter)) return false;
      if (!needle) return true;
      return String(row.text || "").toLowerCase().includes(needle);
    });
  }

  function render() {
    if (!ready) {
      listBox.innerHTML = `
        <div class="padded">
          <div class="skeleton skeleton--row"></div>
          <div class="skeleton skeleton--row"></div>
          <div class="skeleton skeleton--row"></div>
        </div>`;
      return;
    }
    const items = visibleRows();
    if (!items.length) {
      listBox.innerHTML = `
        <div class="empty">
          ${icon("info", "icon")}
          <span class="empty__title">Подходящих записей нет</span>
          <span class="inline-note">Измените фильтр или очистите поиск.</span>
        </div>`;
      return;
    }
    listBox.innerHTML = items.map((row) => {
      const level = levelOf(row);
      const text = String(row.text || "");
      const short = text.length > 120 ? `${text.slice(0, 120)}…` : text;
      return `
        <details class="journal-item journal-item--${esc(level.tone)}">
          <summary class="journal-item__summary">
            <span class="journal-item__time">${esc(relativeTime(row.at))}</span>
            ${icon(level.icon, "icon journal-item__icon")}
            <span class="journal-item__text">${esc(short)}</span>
            ${icon("chevron", "icon icon--sm journal-item__chevron")}
          </summary>
          <div class="journal-item__body">
            ${esc(text)}
            <div class="journal-item__meta">
              ${esc(fullTime(row.at))} · ${esc(level.word)}
            </div>
          </div>
        </details>`;
    }).join("");
  }

  async function load() {
    try {
      const result = await api.call("get_activity", 200);
      rows = Array.isArray(result) ? result : [];
    } catch (err) {
      failure(err, "Не удалось загрузить журнал");
      rows = [];
    }
    ready = true;
    render();
  }

  root.querySelector("#journal-filters").addEventListener("click", (event) => {
    const chip = event.target.closest("button[data-filter]");
    if (!chip) return;
    filter = chip.dataset.filter;
    for (const item of root.querySelectorAll("#journal-filters .chip")) {
      const active = item === chip;
      item.classList.toggle("is-active", active);
      item.setAttribute("aria-pressed", String(active));
    }
    render();
  }, { signal: controller.signal });

  search.addEventListener("input", () => {
    query = search.value || "";
    render();
  }, { signal: controller.signal });

  root.querySelector("#journal-refresh").addEventListener("click", () => {
    load();
  }, { signal: controller.signal });

  load();

  return {
    update() {},
    destroy() {
      controller.abort();
    },
  };
}
