// Мастер первого запуска: 4 шага внутри окна, состояние хранит бэкенд.

import * as api from "../api.js";
import { esc, failure, icon, notify, percentText } from "../dom.js";

const STEPS = [
  { id: "components", num: 1, title: "Компоненты" },
  { id: "strategy", num: 2, title: "Стратегия" },
  { id: "verify", num: 3, title: "Проверка" },
  { id: "autostart", num: 4, title: "Автозапуск" },
];

//: Переходов за один клик по шагу: назад-вперёд по четырём шагам.
const MAX_STEP_CALLS = 4;

// Причина отказа бэкенда приходит с техническим id шага («strategy»);
// в тосте показываем название, как в интерфейсе.
function humanReason(text) {
  let out = String(text || "недоступен");
  for (const item of STEPS) out = out.split(`«${item.id}»`).join(`«${item.title}»`);
  return out;
}

function stepIndex(status) {
  if (!status) return 0;
  if (status.done) return STEPS.length;
  const index = STEPS.findIndex((item) => item.id === status.step);
  return index < 0 ? 0 : index;
}

// Состояние шага «Компоненты»: зелёный — только 2.0 и последний релиз.
function zapretView(status) {
  const state = (status && status.zapret_state) || {};
  const core = String(state.core || "");
  const latest = state.latest ? String(state.latest) : "";
  const tag = state.tag ? String(state.tag) : "";
  if (!state.installed) {
    return { tone: "off", text: "zapret не установлен", label: "Скачать", act: "install" };
  }
  if (core === "v1") {
    return { tone: "warn", text: "установлен zapret 1.x — нужно обновить до 2.0",
      label: "Обновить", act: "install" };
  }
  if (core !== "v2") {
    return { tone: "warn", text: "ядро zapret не распознано — нужно обновить до 2.0",
      label: "Обновить", act: "install" };
  }
  if (state.update_available === false) {
    return { tone: "ok", text: `zapret ${tag || latest} — последняя версия`,
      label: "", act: "" };
  }
  if (state.update_available === true) {
    return { tone: "warn", text: `есть обновление: ${tag || "?"} → ${latest || "?"}`,
      label: "Обновить", act: "install" };
  }
  return { tone: "muted", text: "не удалось проверить обновления",
    label: "Проверить снова", act: "recheck" };
}

function badge(tone, text) {
  const cls = tone === "ok" ? "badge badge--ok"
    : tone === "warn" ? "badge badge--warn"
      : "badge";
  return `<span class="${cls}">${esc(text)}</span>`;
}

export function mount(root) {
  // Обработчик висит на общем #view: без AbortController он переживёт уход
  // и после возврата сработает вместе с новым, на уже отвязанном DOM.
  const controller = new AbortController();
  let status = null;
  let snap = {};
  let ready = false;
  let active = null; // {key, job}
  let navBusy = false; // идёт переход по клику на шаг
  let lastRenderKey = "";
  let autostart = true;

  root.innerHTML = `<section id="wizard-body"></section>`;
  const body = root.querySelector("#wizard-body");

  function renderSteps() {
    const current = stepIndex(status);
    const zapret = zapretView(status);
    return `
      <ol class="wizard-steps" aria-label="Шаги мастера">
        ${STEPS.map((item, index) => {
          let state = index < current ? "is-done"
            : index === current ? "is-current" : "";
          // Пройденный шаг компонентов зелёный только при 2.0 и последнем
          // релизе; иначе — жёлтый: установка была, но обход не актуален.
          if (index < current && item.id === "components" && zapret.tone !== "ok") {
            state = "is-warn";
          }
          return `<li class="wizard-step-item">
            <button type="button" class="wizard-step ${state}" data-step="${item.id}"${index === current ? ' aria-current="step"' : ""}${navBusy ? " disabled" : ""}>
              <span class="wizard-step__num">${item.num}</span>
              <span class="wizard-step__title">${esc(item.title)}</span>
            </button>
          </li>`;
        }).join("")}
      </ol>`;
  }

  function progressLine() {
    if (!active) return "";
    const job = active.job;
    return `
      <div class="wizard-progress">
        <div class="progress"><div class="progress__bar"
             style="width:${esc(percentText(job.percent) || "35%")}"></div></div>
        <div class="inline-note">${esc(job.message || "выполняю…")}
          ${job.percent != null ? ` · ${esc(percentText(job.percent))}` : ""}</div>
      </div>`;
  }

  function panelComponents() {
    const view = zapretView(status);
    const tgws = tgwsInstalled();
    const hint = view.tone === "ok"
      ? "Компоненты установлены и обновлены до последней версии."
      : view.act === "recheck"
        ? "GitHub не ответил — проверьте связь и попробуйте снова."
        : view.tone === "warn" && String((status && status.zapret_state
          && status.zapret_state.core) || "") !== "v2"
          ? "Без ядра 2.0 обход может не работать — обновите zapret, если обход не заработает."
          : "Скачивание идёт с официальных релизов и занимает пару минут.";
    return `
      <div class="field">
        <div class="field__label">Что установлено</div>
        <div class="kv"><span>zapret</span><span>${badge(view.tone, view.text)}</span></div>
        <div class="kv"><span>tg-ws-proxy</span><span>${badge(tgws ? "ok" : "off",
          tgws ? "установлен" : "не установлен")}</span></div>
        <div class="field__hint">${esc(hint)}</div>
      </div>`;
  }

  function panelStrategy() {
    const admin = Boolean(snap.admin);
    return `
      <div class="field">
        <div class="field__label">Стратегия обхода</div>
        <div class="inline-note">По умолчанию — general (ALT): рабочий вариант для большинства сетей.</div>
      </div>
      <div class="field__hint">${esc(admin
        ? "Перебор проверит несколько стратегий и оставит лучшую — это занимает несколько минут."
        : "Перебор требует прав администратора: перезапустите программу от его имени.")}</div>`;
  }

  function verifyRows() {
    const result = (status && status.results && status.results.verify) || {};
    const rows = [
      ["YouTube видео", result.youtube],
      ["Discord", result.discord],
      ["Служба обхода", result.verdict === "ok" || result.verdict === "warn"],
    ];
    return rows.map(([title, value]) => {
      const ok = value === true || value === "ok";
      const bad = value === false || value === "fail";
      return `
        <div class="kv">
          <span>${esc(title)}</span>
          <span class="${ok ? "kv--ok" : bad ? "kv--bad" : "kv--muted"}">
            ${ok ? "работает" : bad ? "не работает" : "не проверено"}
          </span>
        </div>`;
    }).join("");
  }

  function panelVerify() {
    const result = (status && status.results && status.results.verify) || {};
    const failed = Boolean(result.error)
      || result.verdict === "fail";
    return `
      <div class="field">
        <div class="field__label">Что проверяем</div>
        ${verifyRows()}
      </div>
      ${failed ? `<div class="inline-warn">${icon("warn", "icon icon--sm")}
        <span>Проверка не прошла. Попробуйте другую стратегию или пропустите шаг.</span></div>` : ""}`;
  }

  function panelAutostart() {
    return `
      <div class="field">
        <label class="switch">
          <input type="checkbox" id="wizard-autostart"
                 ${autostart ? "checked" : ""}>
          <span>Запускать при входе в Windows и подключаться</span>
        </label>
      </div>`;
  }

  function tgwsInstalled() {
    return Boolean(status && status.components && status.components.tgws);
  }

  function button(act, label, kind = "", disabled = false) {
    const cls = kind === "primary" ? "button button--primary"
      : kind === "outline" ? "button button--outline" : "button";
    return `<button class="${cls}" type="button" data-act="${act}"
              ${active || disabled ? "disabled" : ""}>${esc(label)}</button>`;
  }

  function actionsFor(index) {
    const id = STEPS[index].id;
    if (id === "components") {
      const view = zapretView(status);
      const core = String((status && status.zapret_state
        && status.zapret_state.core) || "");
      if (view.tone === "off") return [button("install", "Скачать", "primary")];
      if (view.tone === "ok") {
        const actions = [];
        if (!tgwsInstalled()) {
          actions.push(button("install", "Установить tg-ws-proxy", "outline"));
        }
        actions.push(button("next", "Далее", "primary"));
        return actions;
      }
      if (view.tone === "warn" && core !== "v2") {
        return [button("install", "Обновить", "primary"),
          button("next", "Продолжить всё равно", "outline")];
      }
      if (view.tone === "warn") {
        return [button("install", "Обновить", "primary"),
          button("next", "Далее", "outline")];
      }
      return [button("recheck", "Проверить снова", "outline"),
        button("next", "Далее", "primary")];
    }
    if (id === "strategy") {
      return [button("sweep", "Подобрать", "primary", !snap.admin)];
    }
    if (id === "verify") {
      const result = (status && status.results && status.results.verify) || {};
      const failed = Boolean(result.error) || result.verdict === "fail";
      const actions = [button("test", "Проверить")];
      if (failed) {
        actions.push(button("sweep", "Подобрать другую", "", !snap.admin));
      }
      actions.push(button("skip-verify", "Пропустить", "outline"));
      actions.push(button("finish", "Готово", "primary"));
      return actions;
    }
    return [button("skip-autostart", "Пропустить", "outline"),
      button("finish", "Готово", "primary")];
  }

  function footer(index) {
    if (index >= STEPS.length) return "";
    const back = index > 0 ? button("back", "Назад", "outline") : "";
    return `
      <div class="wizard-footer">
        <div class="wizard-footer__nav">${back}</div>
        <div class="field__row">${actionsFor(index).join("")}</div>
      </div>`;
  }

  function panel() {
    const index = stepIndex(status);
    if (index >= STEPS.length) {
      return `
        <div class="empty">
          <span class="empty__icon">${icon("check", "icon")}</span>
          <span class="empty__title">Мастер завершён</span>
          <span class="inline-note">Настройку можно изменить в разделе «Настройки».</span>
        </div>
        <div class="field__row">
          <button class="button button--primary" type="button" data-act="home">На Главную</button>
        </div>`;
    }
    const id = STEPS[index].id;
    if (id === "components") return panelComponents();
    if (id === "strategy") return panelStrategy();
    if (id === "verify") return panelVerify();
    return panelAutostart();
  }

  function render() {
    if (!ready) {
      body.innerHTML = `
        <div class="card"><div class="skeleton skeleton--title"></div>
        <div class="skeleton skeleton--row"></div></div>`;
      return;
    }
    body.innerHTML = `
      <section class="card wizard-card">
        <h2 class="page-title">Мастер настройки</h2>
        ${renderSteps()}
        ${progressLine()}
        <div class="wizard-panel">${panel()}</div>
        ${footer(stepIndex(status))}
      </section>`;
    lastRenderKey = signature();
  }

  function signature() {
    return JSON.stringify([
      ready, Boolean(status), status && status.step, status && status.done,
      status && JSON.stringify(status.results || {}),
      status && JSON.stringify(status.zapret_state || {}),
      status && JSON.stringify(status.components || {}),
      Boolean(snap.admin), active ? [active.key, active.job.percent, active.job.message] : null,
      autostart,
    ]);
  }

  async function load() {
    try {
      const [wizard, snapshot] = await Promise.all([
        api.call("get_wizard"),
        api.call("snapshot"),
      ]);
      status = wizard || null;
      snap = snapshot || {};
    } catch (err) {
      failure(err, "Мастер не загрузился");
      status = null;
    }
    ready = true;
    render();
  }

  // Клик по шагу-индикатору: назад — wizard_back, вперёд — wizard_next по
  // одному. Бэкенд сам решает, куда пускать (нет zapret, шаг failed:); отказ
  // не глотаем: тост с его причиной и остановка, иначе шаг «прыгнет» молча.
  async function goToStep(targetId) {
    if (navBusy || active) return;
    const target = STEPS.findIndex((item) => item.id === targetId);
    let index = stepIndex(status);
    if (target < 0 || target === index) return;
    navBusy = true;
    render();
    let calls = 0;
    try {
      while (index !== target && calls < MAX_STEP_CALLS) {
        const result = target < index
          ? await api.action("wizard_back")
          : await api.action("wizard_next");
        calls += 1;
        if (!result || result.accepted === false) {
          const reason = humanReason(result && result.error);
          notify(`Шаг «${STEPS[target].title}»: ${reason}`, "error");
          break;
        }
        const next = stepIndex(result.result);
        if (!result.result || next === index) break;
        status = result.result;
        index = next;
        render();
      }
    } catch (err) {
      failure(err);
    } finally {
      navBusy = false;
      await load();
    }
  }

  async function run(key, fn, okText) {
    if (active) return;
    active = { key, job: { percent: null, message: "запускаю…" } };
    render();
    try {
      const result = await fn();
      if (result && result.accepted === false) {
        active = null;
        failure(result.error || "не выполнено");
        render();
        return;
      }
      if (result && result.job) {
        active = { key, job: { percent: 0, message: "выполняю…" } };
        jobsTracked.set(result.job, key);
        render();
      } else {
        active = null;
        notify(okText || "Готово", "ok");
        await load();
      }
    } catch (err) {
      active = null;
      failure(err);
      render();
    }
  }

  const jobsTracked = new Map(); // id задачи → ключ шага
  const handled = new Set();
  let stateRef = { jobs: [] };

  root.addEventListener("click", (event) => {
    const step = event.target.closest("button.wizard-step");
    if (step) {
      goToStep(step.dataset.step);
      return;
    }
    const button = event.target.closest("button[data-act]");
    if (!button) return;
    const act = button.dataset.act;
    if (act === "install") {
      run("install", () => api.action("wizard_install"), "Компоненты готовы");
    } else if (act === "recheck") {
      run("recheck", () => api.action("zapret_recheck"), "Проверено");
    } else if (act === "sweep") {
      run("sweep", () => api.action("sweep_strategies"), "Стратегия выбрана");
    } else if (act === "test") {
      run("test", () => api.action("wizard_test"), "Проверка пройдена");
    } else if (act === "finish") {
      const box = root.querySelector("#wizard-autostart");
      autostart = box ? box.checked : true;
      run("finish", () => api.action("wizard_finish", { autostart }),
        "Мастер завершён");
      window.setTimeout(() => {
        if (!active) location.hash = "#dashboard";
      }, 1500);
    } else if (act === "skip-verify" || act === "skip-autostart") {
      const step = act === "skip-verify" ? "verify" : "autostart";
      run("skip", () => api.action("wizard_skip", { step }), "Шаг пропущен");
    } else if (act === "next") {
      run("next", () => api.action("wizard_next"), "Шаг пройден");
    } else if (act === "back") {
      run("back", () => api.action("wizard_back"), "Шаг назад");
    } else if (act === "home") {
      location.hash = "#dashboard";
    }
  }, { signal: controller.signal });

  load();

  return {
    update(state) {
      stateRef = state;
      let refresh = false;
      for (const [jobId, key] of Array.from(jobsTracked.entries())) {
        const job = (state.jobs || []).find((item) => item.id === jobId);
        if (!job) continue;
        if (!job.done) {
          active = { key, job };
        } else if (!handled.has(job.id)) {
          handled.add(job.id);
          jobsTracked.delete(jobId);
          active = null;
          refresh = true;
          if (job.ok === false) failure(job.error || "не удалось", "Мастер");
          else notify(job.message || "Готово", "ok");
        }
      }
      if (refresh) {
        load();
        return;
      }
      if (signature() !== lastRenderKey) render();
    },
    destroy() {
      controller.abort();
    },
  };
}
