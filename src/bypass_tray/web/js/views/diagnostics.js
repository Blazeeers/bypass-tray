// Диагностика: найденные проблемы, исправления одной кнопкой, перепроверка.

import * as api from "../api.js";
import { esc, failure, icon, notify } from "../dom.js";

const SEVERITY = {
  error: { icon: "alert", tone: "error", word: "ошибка" },
  warn: { icon: "warn", tone: "warn", word: "внимание" },
  info: { icon: "info", tone: "info", word: "подсказка" },
};

function plural(count, forms) {
  const value = Math.abs(count) % 100;
  const last = value % 10;
  if (value > 10 && value < 20) return forms[2];
  if (last === 1) return forms[0];
  if (last >= 2 && last <= 4) return forms[1];
  return forms[2];
}

function summary(items) {
  const errors = items.filter((item) => item.severity === "error").length;
  const warns = items.filter((item) => item.severity === "warn").length;
  if (!items.length) {
    return {
      tone: "ok",
      icon: "check",
      title: "Всё в порядке",
      detail: "Проблем не найдено. Проверить сервисы можно кнопкой «Перепроверить».",
    };
  }
  const total = items.length;
  const parts = [];
  if (errors) parts.push(`${errors} ${plural(errors, ["ошибка", "ошибки", "ошибок"])}`);
  if (warns) parts.push(`${warns} ${plural(warns, ["предупреждение", "предупреждения", "предупреждений"])}`);
  return {
    tone: errors ? "bad" : "warn",
    icon: errors ? "alert" : "warn",
    title: `${total} ${plural(total, ["проблема", "проблемы", "проблем"])}`,
    detail: parts.join(" · ") || "требуют внимания",
  };
}

export function mount(root) {
  const controller = new AbortController();
  let items = null;
  let ready = false;
  let fixJob = null; // {job, diag}
  let refreshJob = null;

  root.innerHTML = `
    <div class="toolbar">
      <span class="toolbar__spacer"></span>
      <button class="button" id="diag-refresh" type="button">
        ${icon("refresh")}<span>Перепроверить</span>
      </button>
    </div>
    <section id="diag-summary" class="card"></section>
    <section id="diag-list"></section>`;

  const summaryBox = root.querySelector("#diag-summary");
  const listBox = root.querySelector("#diag-list");
  const refreshButton = root.querySelector("#diag-refresh");

  function renderSummary() {
    if (!ready) {
      summaryBox.innerHTML = `
        <div class="diag-summary">
          <span class="spinner"></span>
          <div><div class="card__title">Проверяю состояние…</div>
          <div class="inline-note">список проблем появится сразу после ответа</div></div>
        </div>`;
      return;
    }
    const info = summary(items);
    const toneClass = info.tone === "ok" ? "diag-summary--ok"
      : info.tone === "bad" ? "diag-summary--bad" : "diag-summary--warn";
    summaryBox.innerHTML = `
      <div class="diag-summary ${toneClass}">
        <span class="diag-summary__icon">${icon(info.icon, "icon")}</span>
        <div>
          <div class="card__title">${esc(info.title)}</div>
          <div class="inline-note">${esc(info.detail)}</div>
        </div>
      </div>`;
  }

  function renderItems() {
    if (!ready) {
      listBox.innerHTML = `
        <div class="card"><div class="skeleton skeleton--title"></div>
        <div class="skeleton skeleton--row"></div>
        <div class="skeleton skeleton--row"></div></div>`;
      return;
    }
    if (!items.length) {
      listBox.innerHTML = `
        <div class="empty">
          <span class="empty__icon">${icon("check", "icon")}</span>
          <span class="empty__title">Всё в порядке</span>
          <span class="inline-note">Проблем не найдено — ничего делать не нужно.</span>
        </div>`;
      return;
    }
    listBox.innerHTML = items.map((item) => {
      const severity = SEVERITY[item.severity] || SEVERITY.info;
      const busy = fixJob && fixJob.diag === item.id;
      const facts = (item.facts || []).map((fact) =>
        `<span class="fact">${esc(fact)}</span>`).join("");
      const fix = item.fix_action && item.fix_label
        ? `<button class="button" type="button" data-fix="${esc(item.id)}"
                  ${busy ? "disabled" : ""}>
             ${busy ? '<span class="spinner"></span>' : ""}${esc(item.fix_label)}
           </button>`
        : "";
      return `
        <article class="diag-item diag-item--${esc(severity.tone)}">
          <span class="diag-item__icon">${icon(severity.icon, "icon")}</span>
          <div class="diag-item__body">
            <h3 class="diag-item__title">${esc(item.title)}</h3>
            <div class="diag-item__detail">${esc(item.detail)}</div>
            ${facts ? `<div class="diag-item__facts">${facts}</div>` : ""}
          </div>
          ${fix}
        </article>`;
    }).join("");
  }

  function render() {
    renderSummary();
    renderItems();
  }

  async function load() {
    try {
      const data = await api.call("get_diagnostics");
      items = Array.isArray(data) ? data : [];
    } catch (err) {
      failure(err, "Не удалось получить диагностику");
      items = [];
    }
    ready = true;
    render();
  }

  async function runFix(id) {
    try {
      const result = await api.call("fix", id);
      if (!result || result.accepted === false) {
        failure((result && result.error) || "исправление не запущено");
        return;
      }
      if (result.job) {
        fixJob = { job: result.job, diag: id };
        render();
      } else {
        notify("Исправление запущено", "info");
        window.setTimeout(load, 1200);
      }
    } catch (err) {
      failure(err, "Исправление не запущено");
    }
  }

  async function refresh() {
    refreshButton.disabled = true;
    try {
      const result = await api.action("health_check");
      if (result && result.job) {
        refreshJob = result.job;
        notify("Проверяю сервисы…", "info");
      } else if (result && result.accepted === false) {
        failure(result.error || "проверка не запущена");
      } else {
        notify("Проверяю сервисы…", "info");
        window.setTimeout(load, 1500);
      }
    } catch (err) {
      failure(err, "Проверка не запущена");
    } finally {
      window.setTimeout(() => {
        refreshButton.disabled = false;
      }, 1200);
    }
  }

  listBox.addEventListener("click", (event) => {
    const button = event.target.closest("button[data-fix]");
    if (!button) return;
    runFix(button.dataset.fix);
  }, { signal: controller.signal });

  refreshButton.addEventListener("click", refresh, { signal: controller.signal });

  load();

  return {
    update(state) {
      const jobs = state.jobs || [];
      if (fixJob) {
        const job = jobs.find((item) => item.id === fixJob.job);
        if (job && job.done) {
          const failed = job.ok === false;
          fixJob = null;
          if (failed) failure(job.error || "не удалось", "Исправление");
          else notify(job.message || "Исправлено", "ok");
          load();
        }
      }
      if (refreshJob) {
        const job = jobs.find((item) => item.id === refreshJob);
        if (job && job.done) {
          refreshJob = null;
          if (job.ok === false) failure(job.error || "проверка не удалась");
          load();
        }
      }
    },
    destroy() {
      controller.abort();
    },
  };
}
