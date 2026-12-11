// Мастер первичной настройки: перенос настроек, компоненты, VPN, Telegram,
// профили, стратегия, проверка и автозапуск. Возвращает lifecycle-контракт
// { mount, destroy } — все слушатели снимаются через AbortController.

import * as api from "../api.js";
import { confirmAction, esc } from "../dom.js";

const STEPS = [
  { id: "transfer", label: "Перенос" },
  { id: "components", label: "Компоненты" },
  { id: "vpn", label: "VPN" },
  { id: "telegram", label: "Telegram" },
  { id: "profiles", label: "Профили" },
  { id: "strategy", label: "Стратегия" },
  { id: "verify", label: "Проверка" },
  { id: "autostart", label: "Готово" },
];

const COMPONENTS = [
  { id: "zapret", title: "Zapret (обход DPI)" },
  { id: "xray", title: "Ядро Xray" },
  { id: "tgws", title: "TG WS Proxy" },
];

// Шаг «Профили» — не каталог (20 профилей), а только то, что не заработает
// в базовом режиме: игры с античитом и стримы. YouTube, Discord и Telegram
// настроены без выбора, поэтому их плиток здесь нет — за остальным ведёт
// ссылка на экран «Профили».
// Заголовок и подпись заданы здесь, а не взяты из каталога: в мастере важна
// причина, по которой нужен TUN, а не краткое имя профиля для карточки.
const WIZARD_PROFILES = [
  {
    id: "valorant",
    title: "Игры с античитом",
    note:
      "Valorant, League of Legends. Античит Vanguard не дружит с обходом " +
      "DPI — включаем TUN",
  },
  {
    id: "obs",
    title: "Стримы из OBS",
    note: "OBS не умеет системный прокси, RTMP идёт только через TUN",
  },
];

// Подписи шага «Проверка»: telegram — это Bot API через VPN, а не
// tg-ws-proxy (порт), поэтому в подписи видно, что именно проверяется.
const VERIFY_LABELS = {
  youtube: "YouTube",
  discord: "Discord",
  telegram: "Telegram · Bot API",
  tgwsproxy: "tg-ws-proxy · порт",
  zapret: "Обход DPI",
  vpn: "VPN",
};

const VERIFY_TEXT = { ok: "ok", fail: "fail", warn: "не проверено", off: "не проверено" };

function message(err) {
  if (!err) return "Неизвестная ошибка";
  if (typeof err === "string") return err;
  return err.message || String(err);
}

function str(value) {
  return value === undefined || value === null ? "" : String(value);
}

// Состояние шага «Проверка»: и объект отчёта, и простое да/нет/неизвестно.
function verifyState(value) {
  if (value && typeof value === "object") {
    return value.state || (value.ok ? "ok" : "fail");
  }
  if (value === true) return "ok";
  if (value === false) return "fail";
  return "warn";
}

export function mount(root) {
  const controller = new AbortController();
  const host = root;

  let status = null;
  let transfer = null;
  let telegram = null;
  let profiles = null;
  let vpnSave = null;
  let vpnConnecting = false;
  let probe = null;
  let verifyResult = null;
  let strategyMsg = "";
  let errorText = "";

  // Задачи: store держит массив последних задач (store.js), локальная карта
  // нужна только для отрисовки прогресса по activeJobId.
  let stateRef = { jobs: [] };
  const jobs = {};
  let activeJobId = null;
  const selected = new Set();
  let autostart = false;
  let busy = false;

  let vpnArea = null;
  const timers = new Set();
  let lastKey = "";

  function delay(ms) {
    return new Promise((resolve) => {
      const id = setTimeout(() => {
        timers.delete(id);
        resolve();
      }, ms);
      timers.add(id);
    });
  }

  function jobFromState(id) {
    const list = Array.isArray(stateRef.jobs) ? stateRef.jobs : [];
    return list.find((item) => item && String(item.id) === String(id)) || null;
  }

  async function findJob(id) {
    const live = jobFromState(id);
    if (live) return live;
    const list = await api.call("get_jobs");
    const all = Array.isArray(list) ? list : [];
    return all.find((item) => item && String(item.id) === String(id)) || null;
  }

  async function trackJob(id) {
    if (!id) return null;
    let misses = 0;
    for (let i = 0; i < 900; i += 1) {
      if (controller.signal.aborted) return null;
      let job = null;
      try {
        job = await findJob(id);
      } catch (err) {
        errorText = message(err);
        return null;
      }
      if (job) {
        jobs[id] = job;
        misses = 0;
        render();
        if (job.done) return job;
      } else {
        misses += 1;
        if (misses > 10) return null;
      }
      await delay(500);
    }
    return jobs[id] || null;
  }

  function noteFor(step) {
    const notes = status && status.notes;
    if (!notes) return "";
    if (Array.isArray(notes)) return notes.join("; ");
    if (typeof notes === "string") return notes;
    return notes[step] || "";
  }

  // Видимая причина, почему «Далее» недоступна: строкой под кнопками.
  // Пусто — кнопка доступна или текста нет. Текст из notes[шаг], иначе из
  // reason, который отдаёт wizard_status.
  function reasonNote(st) {
    if (!st || st.can_next) return "";
    const notes = st.notes;
    let text = "";
    if (typeof notes === "string") text = notes;
    else if (Array.isArray(notes)) text = notes.join("; ");
    else if (notes && typeof notes === "object") text = notes[st.step] || "";
    if (!text) text = st.reason || "";
    text = String(text).trim();
    return text ? `<p class="inline-note">${esc(text)}</p>` : "";
  }

  function stepFailed(id) {
    const results = status && status.results;
    if (!results) return false;
    const value = Array.isArray(results)
      ? results.find((item) => item && item.step === id)
      : results[id];
    const text =
      value && typeof value === "object"
        ? value.state || value.status || ""
        : value;
    return typeof text === "string" && text.startsWith("failed:");
  }

  function badgeHtml(badge) {
    if (!badge) return "";
    if (typeof badge === "string") {
      return `<span class="badge">${esc(badge)}</span>`;
    }
    const tone =
      badge.tone ||
      badge.kind ||
      (badge.ok === true ? "ok" : badge.ok === false ? "warn" : "");
    const text = str(badge.text || badge.label || badge.title);
    if (!text) return "";
    return `<span class="badge${tone ? ` badge--${esc(tone)}` : ""}">${esc(text)}</span>`;
  }

  // ---- Шаг: индикатор ----------------------------------------------------

  function renderSteps() {
    const current = status && status.step;
    const currentIndex = STEPS.findIndex((step) => step.id === current);
    const skipped = Array.isArray(status && status.skipped)
      ? status.skipped
      : [];
    const items = STEPS.map((step, index) => {
      const classes = ["wizard-step"];
      const isCurrent = step.id === current;
      const isDone = currentIndex >= 0 && index < currentIndex;
      const isSkipped =
        skipped.includes(step.id) || skipped.includes(step.label);
      if (isCurrent) classes.push("is-current");
      else if (isDone) classes.push("is-done");
      if (isSkipped) classes.push("is-skipped");
      if (stepFailed(step.id)) classes.push("is-warn");
      return `<li class="wizard-step-item">
        <div class="${classes.join(" ")}">
          <span class="wizard-step__num">${index + 1}</span>
          <span class="wizard-step__label">${esc(step.label)}</span>
          ${isSkipped ? '<span class="wizard-step__sub">пропущено</span>' : ""}
        </div>
      </li>`;
    });
    return `<ol class="wizard-steps">${items.join("")}</ol>`;
  }

  // ---- Шаги: тела --------------------------------------------------------

  function renderTransfer() {
    if (!transfer) return "<p>Проверяю прежние настройки…</p>";
    if (!transfer.legacy_found) {
      return `<div class="wizard-panel"><p>Прежних настроек не найдено — начинаем с чистого листа.</p></div>`;
    }
    // Сводка — из найденного файла-источника (transfer.legacy); current —
    // запасной вариант, если файл найден, но ещё не разобран.
    const summary =
      transfer.legacy ||
      (transfer.legacy_error ? {} : transfer.current) ||
      {};
    const servers = Number(summary.servers) || 0;
    const profilesCount = Number(summary.profiles) || 0;
    const routes = Number(summary.routes) || 0;
    const subscription = summary.subscription ? "есть" : "нет";
    const zapretDir = summary.zapret_dir ? "найдена" : "нет";
    const broken = transfer.legacy_error
      ? `<p class="inline-note">Прочитать не удалось: ${esc(str(transfer.legacy_error))}</p>`
      : "";
    return `<div class="wizard-panel">
      <p>Найдены прежние настройки: <strong>${servers} серверов</strong>, подписка <strong>${esc(subscription)}</strong>, <strong>${profilesCount} профилей</strong>${routes ? `, <strong>${routes} маршрутов</strong>` : ""}.</p>
      ${transfer.legacy_path ? `<p><code>${esc(str(transfer.legacy_path))}</code></p>` : ""}
      ${broken}
      <ul class="wizard-list">
        <li>Папка обхода: <strong>${esc(zapretDir)}</strong></li>
      </ul>
      <div class="wizard-footer__nav">
        <button class="button button--primary" data-action="transfer-import" ${busy ? "disabled" : ""}>Импортировать</button>
        <button class="button button--outline" data-action="transfer-keep" ${busy ? "disabled" : ""}>Оставить мои настройки</button>
        <button class="button button--outline" data-action="transfer-reset" ${busy ? "disabled" : ""}>Начать с нуля</button>
      </div>
    </div>`;
  }

  function componentOf(id) {
    return (status && status.components && status.components[id]) || {};
  }

  function componentCell(data) {
    const installed = Boolean(data && data.installed);
    const version = data && data.version;
    const latest = data && data.latest;
    return {
      installedText: installed ? (version ? esc(str(version)) : "да") : "нет",
      availableText: latest ? esc(str(latest)) : "—",
      badge: componentState(data),
    };
  }

  // Бейдж из того же контракта, что читает таблица: installed,
  // update_available (true/false/null — «не проверено»).
  function componentState(data) {
    if (!data || !data.installed) return { tone: "warn", text: "не установлено" };
    if (data.update_available === true) return { tone: "warn", text: "есть обновление" };
    if (data.update_available === false) return { tone: "ok", text: "последняя версия" };
    return null;
  }

  function renderComponents() {
    const rows = COMPONENTS.map((item) => {
      const data = componentOf(item.id);
      const cells = componentCell(data);
      return `<tr>
        <td>${esc(item.title)}</td>
        <td>${cells.installedText}</td>
        <td>${cells.availableText}</td>
        <td>${badgeHtml(cells.badge)}</td>
      </tr>`;
    });
    const allInstalled = COMPONENTS.every((item) => componentOf(item.id).installed);
    const label = allInstalled ? "Установить обновления" : "Установить всё";
    const job = activeJobId ? jobs[activeJobId] : null;
    let progress = "";
    if (job) {
      const percent = Math.max(0, Math.min(100, Number(job.percent) || 0));
      progress = `<div class="wizard-progress">
        <span>${esc(str(job.message) || "Установка…")} — ${percent}%</span>
        <div style="height:6px;background:rgba(127,127,127,.2);border-radius:3px;overflow:hidden">
          <div style="height:100%;width:${percent}%;background:var(--accent,#6cf)"></div>
        </div>
      </div>`;
      if (job.error) {
        progress += `<p style="color:var(--danger,#e5484d);margin:0">${esc(str(job.error))}</p>`;
      }
    }
    return `<div class="wizard-panel">
      <table style="width:100%;border-collapse:collapse;text-align:left">
        <thead>
          <tr><th>Компонент</th><th>Установлено</th><th>Доступно</th><th></th></tr>
        </thead>
        <tbody>${rows.join("")}</tbody>
      </table>
      ${progress}
      <div class="wizard-footer__nav">
        <button class="button button--primary" data-action="install" ${busy ? "disabled" : ""}>${esc(label)}</button>
      </div>
    </div>`;
  }

  function vpnSaved() {
    return Boolean(vpnSave) && vpnSave.accepted !== false && !vpnSave.error;
  }

  function vpnCount() {
    return Number(vpnSave && (vpnSave.servers || vpnSave.links_count)) || 0;
  }

  function renderVpnSave() {
    if (vpnConnecting) return `<p>Подключаю…</p>`;
    if (!vpnSave) return "";
    if (vpnSave.error) {
      return `<p style="color:var(--danger,#e5484d);margin:0">${esc(str(vpnSave.error))}</p>`;
    }
    if (!vpnSaved()) return "";
    let html = `<p>Распознано серверов: <strong>${vpnCount()}</strong></p>`;
    if (vpnSave.kind) html += `<p class="field__hint">Тип: ${esc(str(vpnSave.kind))}</p>`;
    if (Array.isArray(vpnSave.warnings) && vpnSave.warnings.length) {
      html += `<ul class="wizard-list">${vpnSave.warnings
        .map((warning) => `<li>${esc(str(warning))}</li>`)
        .join("")}</ul>`;
    }
    if (vpnSave.connected) {
      html += `<p>Подключено · ${esc(str(vpnSave.server))}</p>`;
    }
    return html;
  }

  function renderVpn() {
    const canConnect = vpnSaved() && vpnCount() > 0;
    return `<div class="wizard-panel">
      <p>Вставьте ссылку vless:// или текст подписки — серверы импортируются автоматически.</p>
      <div class="field">
        <label class="field__label" for="wizard-vpn">Ссылки на серверы</label>
        <div data-vpn-slot></div>
      </div>
      <div class="wizard-footer__nav">
        <button class="button button--primary" data-action="vpn-save" ${busy ? "disabled" : ""}>Проверить и сохранить</button>
        ${canConnect ? `<button class="button button--outline" data-action="vpn-connect" ${busy ? "disabled" : ""}>Подключить лучший</button>` : ""}
      </div>
      ${renderVpnSave()}
    </div>`;
  }

  function maskSecret(link) {
    return str(link).replace(/(secret=)([^&]+)/i, (_match, prefix) => `${prefix}••••`);
  }

  function modeLabel(mode) {
    if (mode === "xray") return "через Xray";
    if (mode === "tgws") return "через TG WS Proxy";
    return "не настроен";
  }

  function renderTelegram() {
    if (!telegram) return "<p>Загружаю настройки Telegram…</p>";
    const mode = telegram.mode;
    let html = `<div class="wizard-panel"><p>Режим: <strong>${esc(modeLabel(mode))}</strong></p>`;
    const xray = telegram.xray;
    if ((mode === "xray" || (xray && xray.running)) && xray) {
      html += `<ul class="wizard-list"><li>Xray: <code>${esc(str(xray.host))}:${esc(str(xray.port))}</code> — ${xray.running ? "запущен" : "остановлен"}</li></ul>`;
    }
    const tgws = telegram.tgws;
    if ((mode === "tgws" || (tgws && (tgws.link || tgws.running))) && tgws) {
      html += `<ul class="wizard-list"><li>TG WS Proxy: <code>${esc(str(tgws.host))}:${esc(str(tgws.port))}</code> — ${tgws.running ? "запущен" : "остановлен"}</li></ul>`;
      if (tgws.link) {
        html += `<div class="field">
          <span class="field__label">Ссылка для Telegram</span>
          <code style="word-break:break-all">${esc(maskSecret(tgws.link))}</code>
          <span class="field__hint">Откройте ссылку tg://… в Telegram и подтвердите подключение.</span>
          <button class="button button--small button--outline" data-action="tg-copy" ${busy ? "disabled" : ""}>Копировать</button>
        </div>`;
      }
    }
    if (Array.isArray(telegram.instructions) && telegram.instructions.length) {
      html += `<ol class="wizard-list">${telegram.instructions
        .map((line) => `<li>${esc(str(line))}</li>`)
        .join("")}</ol>`;
    }
    html += `<div class="wizard-footer__nav">
      <button class="button button--primary" data-action="tg-check" ${busy ? "disabled" : ""}>Проверить</button>
    </div>`;
    if (probe && probe.telegram) {
      const state = probe.telegram.state;
      const tone = state === "ok" ? "ok" : state === "fail" ? "bad" : "warn";
      html += `<p>Telegram: <span class="badge badge--${tone}">${esc(str(state))}</span> ${esc(str(probe.telegram.detail))}</p>`;
    }
    html += "</div>";
    return html;
  }

  function availableIds() {
    const list =
      profiles && Array.isArray(profiles.profiles) ? profiles.profiles : [];
    const known = new Set(list.map((profile) => String(profile.id)));
    return WIZARD_PROFILES.map((item) => item.id).filter((id) => known.has(id));
  }

  // Только плитки мастера: включённые раньше из каталога не переприменяются.
  function chosenIds() {
    return availableIds().filter((id) => selected.has(id));
  }

  function renderProfiles() {
    if (!profiles) return "<p>Загружаю профили…</p>";
    const known = availableIds();
    const tiles = WIZARD_PROFILES.filter((item) => known.includes(item.id)).map(
      (item) => {
        const isSelected = selected.has(item.id);
        return `<label class="wizard-tile${isSelected ? " is-selected" : ""}" data-tile="${esc(item.id)}">
        <input type="checkbox" data-profile="${esc(item.id)}" ${isSelected ? "checked" : ""}>
        <span class="wizard-tile__title">${esc(item.title)}</span>
        <span class="wizard-tile__note">${esc(item.note)}</span>
      </label>`;
      },
    );
    return `<div class="wizard-panel">
      <h2>Профили</h2>
      <p>Профиль — готовый набор правил под один сервис: что пускать через обход, что через VPN, что не трогать.</p>
      <p>YouTube, Discord и Telegram уже настроены в базовом режиме — здесь только то, что без отдельного выбора не заработает: игры с античитом и стримы.</p>
      <div class="wizard-tiles">${tiles.join("")}
        <a class="wizard-link-card" href="#/profiles">
          <span class="wizard-tile__title">Другой сервис или игра</span>
          <span class="wizard-tile__note">Собрать свой профиль из шаблона</span>
        </a>
      </div>
      <p class="field__hint">Если нужного нет — пропустите: включите позже на экране «Профили».</p>
      <div class="wizard-footer__nav">
        <button class="button button--primary" data-action="profiles-apply" ${busy || chosenIds().length === 0 ? "disabled" : ""}>Включить выбранные</button>
      </div>
    </div>`;
  }

  function renderStrategy() {
    return `<div class="wizard-panel">
      <p>Подберите стратегию обхода DPI — прогон перебирает варианты и оставляет рабочую.</p>
      <div class="wizard-footer__nav">
        <button class="button button--primary" data-action="sweep" ${busy ? "disabled" : ""}>Подобрать стратегии</button>
      </div>
      ${strategyMsg ? `<p>${esc(strategyMsg)}</p>` : ""}
    </div>`;
  }

  function verifyRows() {
    if (verifyResult && Array.isArray(verifyResult.services)) {
      return verifyResult.services;
    }
    const stored = status && status.results && status.results.verify;
    if (stored && Array.isArray(stored.services)) return stored.services;
    // Результат старого формата (только потоки) не прячем: превращаем в строки.
    const streams =
      verifyResult && verifyResult.streams && typeof verifyResult.streams === "object"
        ? verifyResult.streams
        : null;
    if (!streams) return [];
    return Object.entries(streams).map(([id, value]) => ({
      id,
      title: VERIFY_LABELS[id] || id,
      path: "",
      state: verifyState(value),
      ms: 0,
      detail: value && typeof value === "object" ? str(value.detail) : "",
      hint: "",
    }));
  }

  function verifyFailed() {
    return verifyRows().some((row) => String(row.state) === "fail");
  }

  function verifyTime(ms) {
    const value = Number(ms) || 0;
    return value > 0 ? `${(value / 1000).toFixed(1)} с` : "—";
  }

  function renderVerifyResult() {
    const rows = verifyRows();
    if (!rows.length) return "";
    return `<ul class="wizard-list">${rows
      .map((row) => {
        const state = String(row.state || "warn");
        const tone = state === "ok" ? "ok" : state === "fail" ? "bad" : "warn";
        const path = row.path ? `${esc(str(row.path))} · ` : "";
        const detail = row.detail
          ? ` <span class="field__hint">${esc(str(row.detail))}</span>`
          : "";
        const hint =
          state === "fail" && row.hint
            ? `<div class="field__hint">${esc(str(row.hint))}</div>`
            : "";
        return `<li>${esc(str(row.title || row.id || ""))}: ${path}<span class="badge badge--${tone}">${esc(VERIFY_TEXT[state] || state)}</span> · ${esc(verifyTime(row.ms))}${detail}${hint}</li>`;
      })
      .join("")}</ul>`;
  }

  function renderVerify() {
    const rows = verifyRows();
    const failed = verifyFailed();
    const nextLabel = failed ? "Далее всё равно" : "Далее";
    return `<div class="wizard-panel">
      <p>Проверка доступа к YouTube, Discord и Telegram.</p>
      ${renderVerifyResult()}
      <div class="wizard-footer__nav">
        <button class="button button--primary" data-action="test" ${busy ? "disabled" : ""}>${rows.length ? "Проверить снова" : "Проверить"}</button>
        <button class="button button--outline" data-action="next" ${!status || !status.can_next || busy ? "disabled" : ""}>${nextLabel}</button>
      </div>
    </div>`;
  }

  function renderAutostart() {
    return `<div class="wizard-panel">
      <p>Запускать обход при входе в систему.</p>
      <label class="field__row">
        <input type="checkbox" data-autostart ${autostart ? "checked" : ""}>
        Автозапуск при старте Windows
      </label>
    </div>`;
  }

  function renderBody() {
    const step = status && status.step;
    switch (step) {
      case "transfer":
        return renderTransfer();
      case "components":
        return renderComponents();
      case "vpn":
        return renderVpn();
      case "telegram":
        return renderTelegram();
      case "profiles":
        return renderProfiles();
      case "strategy":
        return renderStrategy();
      case "verify":
        return renderVerify();
      case "autostart":
        return renderAutostart();
      default:
        return "<p>Загрузка…</p>";
    }
  }

  // ---- Футер -------------------------------------------------------------

  function renderFooter() {
    const st = status || {};
    const currentIndex = STEPS.findIndex((step) => step.id === st.step);
    const isLast = currentIndex === STEPS.length - 1;
    const skippable = Array.isArray(st.skippable) ? st.skippable : [];
    const canSkip = !isLast && skippable.includes(st.step);
    const note = noteFor(st.step);
    const reason = isLast ? "" : reasonNote(st);
    const nextState = !st.can_next || busy ? "disabled" : "";
    return `<div class="wizard-footer">
      <div class="wizard-footer__nav">
        <button class="button" data-action="back" ${!st.can_back || busy ? "disabled" : ""}>Назад</button>
        ${canSkip ? `<button class="button button--outline" data-action="skip" ${busy ? "disabled" : ""}>Пропустить</button>` : ""}
      </div>
      <div class="wizard-footer__nav">
        ${
          isLast
            ? `<button class="button button--primary" data-action="finish" ${busy ? "disabled" : ""}>Готово</button>`
            : st.step === "verify"
              ? ""
              : `<button class="button button--primary" data-action="next" ${nextState}${note ? ` title="${esc(note)}"` : ""}>Далее</button>`
        }
      </div>
      ${reason}
    </div>`;
  }

  function renderDone() {
    return `<div class="wizard-panel">
      <h2>Всё настроено</h2>
      <p>Обходы и профили готовы к работе.</p>
      <div class="wizard-footer__nav">
        <button class="button button--primary" data-action="home">На Главную</button>
      </div>
    </div>`;
  }

  function attachVpnArea() {
    const slot = host.querySelector("[data-vpn-slot]");
    if (slot && vpnArea && vpnArea.parentNode !== slot) slot.appendChild(vpnArea);
  }

  function signature() {
    const st = status || {};
    const job = activeJobId ? jobs[activeJobId] : null;
    return [
      st.step,
      Boolean(st.is_done || st.step === "done"),
      st.can_back,
      st.can_next,
      Array.isArray(st.skipped) ? st.skipped.join(",") : "",
      errorText,
      busy,
      job ? `${job.percent}|${job.done}|${job.message}|${job.error}` : "",
    ].join("|");
  }

  function render() {
    if (status && (status.is_done || status.step === "done")) {
      host.innerHTML = `<div class="wizard-card">${renderDone()}</div>`;
    } else if (!status) {
      host.innerHTML = '<div class="wizard-card"><p>Загрузка мастера…</p></div>';
    } else {
      const body = renderBody();
      host.innerHTML = `<div class="wizard-card">
        ${renderSteps()}
        ${errorText ? `<p style="color:var(--danger,#e5484d);margin:0">${esc(errorText)}</p>` : ""}
        <div class="wizard-panel">${body}</div>
        ${renderFooter()}
      </div>`;
      attachVpnArea();
    }
    lastKey = signature();
  }

  // ---- Данные ------------------------------------------------------------

  async function loadStep() {
    const step = status && status.step;
    if (step === "transfer" && !transfer) {
      const data = await api.action("wizard_transfer_status");
      transfer = data && data.accepted === false ? null : data;
    }
    if (step === "telegram" && !telegram) {
      telegram = await api.action("telegram_config");
    }
    if (step === "profiles" && !profiles) {
      profiles = await api.call("get_profiles");
      if (profiles && Array.isArray(profiles.enabled)) {
        selected.clear();
        profiles.enabled.forEach((id) => selected.add(id));
      }
    }
    if (step === "components" && activeJobId && !jobs[activeJobId]) {
      try {
        jobs[activeJobId] = await findJob(activeJobId);
      } catch (err) {
        errorText = message(err);
      }
    }
  }

  async function refresh() {
    try {
      const fresh = await api.call("wizard_status");
      if (fresh) status = fresh;
    } catch (err) {
      errorText = message(err);
    }
    try {
      await loadStep();
    } catch (err) {
      errorText = message(err);
    }
    render();
  }

  async function run(task) {
    if (busy) return;
    busy = true;
    errorText = "";
    render();
    try {
      await task();
    } catch (err) {
      errorText = message(err);
    } finally {
      busy = false;
      render();
    }
  }

  // ---- Действия ----------------------------------------------------------

  async function installAll() {
    const result = await api.action("wizard_install_all");
    if (result && result.accepted === false) {
      errorText = str(result.error) || "Установка не запущена";
      return;
    }
    const jobId = result && result.job;
    if (jobId) {
      activeJobId = jobId;
      await trackJob(jobId);
    }
    await refresh();
  }

  async function saveVpn() {
    const text = vpnArea ? vpnArea.value : "";
    if (!text.trim()) {
      vpnSave = { accepted: false, error: "Вставьте ссылку или подписку" };
      return;
    }
    vpnSave = await api.action("wizard_vpn_save", { text });
    if (!vpnSaved()) return;
    // После сохранения «Далее» становится активной: wizard_status считает
    // готовность шага по конфигу, а он только что изменился. Текст в поле
    // остаётся (vpnArea — тот же элемент), сообщение об успехе тоже.
    try {
      const fresh = await api.call("wizard_status");
      if (fresh) status = fresh;
    } catch (err) {
      errorText = message(err);
    }
  }

  async function connectBest() {
    // Одна операция с ожиданием: бэкенд отвечает, только когда прокси поднят
    // на выбранном сервере. До ответа карточка показывает «Подключаю…».
    vpnConnecting = true;
    vpnSave = Object.assign({}, vpnSave, { error: "", connected: false });
    render();
    try {
      const result = await api.action("connect_best");
      if (!result || result.accepted === false) {
        vpnSave = Object.assign({}, vpnSave, {
          error: (result && result.error) || "Не удалось подключиться",
        });
        return;
      }
      vpnSave = Object.assign({}, vpnSave, {
        connected: true,
        server: result.server || "",
      });
    } catch (err) {
      vpnSave = Object.assign({}, vpnSave, { error: message(err) });
    } finally {
      vpnConnecting = false;
      render();
    }
  }

  async function checkTelegram() {
    probe = await api.call("probe_destinations", ["telegram"]);
  }

  async function copyTgLink() {
    const link = telegram && telegram.tgws && telegram.tgws.link;
    if (!link) return;
    try {
      await navigator.clipboard.writeText(link);
    } catch (err) {
      errorText = message(err);
      render();
    }
  }

  async function applyProfiles() {
    const ids = chosenIds();
    for (const id of ids) {
      if (controller.signal.aborted) break;
      // Последовательно: следующий профиль ждёт завершения предыдущей
      // задачи, иначе JobRunner отказывает вторым «busy».
      const result = await api.action("profile_apply", { id });
      if (result && result.accepted === false) {
        errorText = str(result.error) || `Профиль ${id} не включён`;
        continue;
      }
      const jobId = result && result.job;
      if (jobId) {
        activeJobId = jobId;
        await trackJob(jobId);
      }
    }
    await refresh();
  }

  async function runSweep() {
    strategyMsg = "Подбираю стратегию…";
    render();
    const result = await api.action("sweep_strategies");
    if (result && result.accepted === false) {
      errorText = str(result.error) || "Прогон не запущен";
      strategyMsg = "";
      return;
    }
    const jobId = result && result.job;
    if (jobId) {
      activeJobId = jobId;
      const job = await trackJob(jobId);
      strategyMsg = job && job.message ? job.message : "Прогон завершён";
      // Подсказка о системном DNS: когда цели не прошли из-за сети, а не
      // из-за стратегий — без неё «не найдено» выглядит виной перебора.
      const hint = job && job.result && job.result.hint;
      if (hint) strategyMsg = `${strategyMsg} — ${hint}`;
    } else {
      strategyMsg = "Прогон завершён";
    }
    await refresh();
  }

  async function runVerify() {
    const result = await api.action("wizard_test");
    if (result && result.accepted === false) {
      errorText = str(result.error) || "Проверка не запущена";
      return;
    }
    const jobId = result && result.job;
    if (jobId) {
      activeJobId = jobId;
      const job = await trackJob(jobId);
      verifyResult = (job && job.result) || null;
    }
    await refresh();
  }

  async function onClick(event) {
    const button =
      event.target && event.target.closest
        ? event.target.closest("[data-action]")
        : null;
    if (!button || !host.contains(button)) return;
    const action = button.dataset.action;
    switch (action) {
      case "back":
        return run(async () => {
          await api.action("wizard_back");
          await refresh();
        });
      case "next":
        return run(async () => {
          const result = await api.action("wizard_next");
          if (result && result.accepted === false) {
            errorText = str(result.error) || "Шаг ещё не готов";
          }
          await refresh();
        });
      case "skip":
        return run(async () => {
          await api.action("wizard_skip");
          await refresh();
        });
      case "finish":
        return run(async () => {
          const result = await api.action("wizard_finish", { autostart });
          if (result && result.accepted === false) {
            errorText = str(result.error) || "Мастер не завершён";
            return;
          }
          location.hash = "#/";
        });
      case "home":
        location.hash = "#/";
        return;
      case "transfer-import":
        return run(async () => {
          const result = await api.action("wizard_transfer", { mode: "import" });
          if (result && result.accepted === false) {
            errorText = str(result.error) || "Импорт не выполнен";
            return;
          }
          const fresh = await api.action("wizard_transfer_status");
          transfer = fresh && fresh.accepted === false ? null : fresh;
          await api.action("wizard_next");
          await refresh();
        });
      case "transfer-keep":
        return run(async () => {
          await api.action("wizard_transfer", { mode: "keep" });
          await api.action("wizard_next");
          await refresh();
        });
      case "transfer-reset":
        return run(async () => {
          const confirmed = await confirmAction({
            title: "Начать с нуля",
            text: "Прежние настройки будут сброшены. Продолжить?",
            confirmLabel: "Сбросить",
            danger: true,
          });
          if (!confirmed) return;
          const result = await api.action("wizard_transfer", { mode: "reset" });
          if (result && result.accepted === false) {
            errorText = str(result.error) || "Настройки не сброшены";
            return;
          }
          await api.action("wizard_next");
          await refresh();
        });
      case "install":
        return run(installAll);
      case "vpn-save":
        return run(saveVpn);
      case "vpn-connect":
        return run(connectBest);
      case "tg-check":
        return run(checkTelegram);
      case "tg-copy":
        return copyTgLink();
      case "profiles-apply":
        return run(applyProfiles);
      case "sweep":
        return run(runSweep);
      case "test":
        return run(runVerify);
      default:
        return;
    }
  }

  function onChange(event) {
    const target = event.target;
    if (!target || !target.matches) return;
    if (target.matches("[data-profile]")) {
      const id = target.dataset.profile;
      if (target.checked) selected.add(id);
      else selected.delete(id);
      const tile = target.closest(".wizard-tile");
      if (tile) tile.classList.toggle("is-selected", target.checked);
      const apply = host.querySelector('[data-action="profiles-apply"]');
      if (apply) apply.disabled = busy || chosenIds().length === 0;
      return;
    }
    if (target.matches("[data-autostart]")) {
      autostart = !!target.checked;
      run(async () => {
        await api.action("set_autostart", { value: autostart });
      });
    }
  }

  // Поле VPN создаётся один раз: перерисовка шага не теряет введённый текст.
  vpnArea = document.createElement("textarea");
  vpnArea.id = "wizard-vpn";
  vpnArea.className = "wizard-vpn-input";
  vpnArea.rows = 4;
  vpnArea.spellcheck = false;
  vpnArea.placeholder = "vless://… или ссылка на подписку";

  host.addEventListener("click", onClick, { signal: controller.signal });
  host.addEventListener("change", onChange, { signal: controller.signal });

  render();
  refresh();

  return {
    update(state) {
      stateRef = state || stateRef;
      // store обновляется каждые 1.5 с: перерисовываем только реальные
      // изменения, иначе поле VPN теряло бы фокус на каждом опросе.
      if (status && signature() !== lastKey) render();
    },
    destroy() {
      controller.abort();
      timers.forEach((id) => clearTimeout(id));
      timers.clear();
      if (vpnArea && vpnArea.parentNode) vpnArea.remove();
      vpnArea = null;
      status = null;
      transfer = null;
      telegram = null;
      profiles = null;
      activeJobId = null;
    },
  };
}
