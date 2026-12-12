// Главный экран: схема WAN → DIRECT / ZAPRET / VPN / TGWS / TUN, сценарии и профили.

import * as api from "../api.js";
import { confirmAction, esc, failure, icon, latencyText, notify, timeText } from "../dom.js";

const PROFILES_TTL = 5000;
// Проба адресатов: первый запрос запускает проверку, дальше опрос раз в 1.5 с,
// но не дольше 20 с — иначе кнопка «Проверить» висела бы вечно.
const PROBE_STEP = 1500;
const PROBE_MAX = 20000;

let lastState = { snapshot: null };
let profiles = [];
let profilesAt = 0;
let scenarios = [];
let scenarioState = { id: "", manual: [] };
let scenarioJob = null;
// Панель «Чем отличаются?»: открыта/закрыта, переживает перерисовку чипов.
let scenarioCompareOpen = false;

function dotClass(tone) {
  return tone === "ok" ? "dot dot--on"
    : tone === "warn" ? "dot dot--wait"
      : tone === "bad" ? "dot dot--bad"
        : "dot dot--off";
}

// Куда идёт трафик: карточка крепится к ветке по факту ``path`` из снимка.
// ``tgws`` — локальный мост Telegram (tg-ws-proxy); незнакомый или пустой
// путь тоже висит на «Напрямую», но карточка говорит об этом.
const DEST_OWNERS = { direct: "direct", zapret: "zapret", vpn: "vpn", tgws: "tgws" };
// Профиль привязан к узлу своим ``path``: ``proxy`` — это ветка VPN, ``tun`` —
// ветка TUN. Иных путей каталог не знает.
const PROFILE_OWNERS = { direct: "direct", zapret: "zapret", proxy: "vpn", vpn: "vpn", tun: "tun" };
// Иконка чипа профиля — по ветке, к которой он привязан.
const PROFILE_ICONS = { direct: "arrow", zapret: "zap", vpn: "lock", tun: "route" };
// Бейдж на карточке включённого профиля: короткая подпись ветки, по которой
// он ходит. У прямого пути бейджа нет — путь и так виден по синей линии.
const PROFILE_PATH_BADGES = { zapret: "Обход DPI",
                              vpn: "VPN", tgws: "мост" };
const DEST_STATES = {
  ok: { tone: "ok", dot: "dot dot--on", word: "работает" },
  fail: { tone: "fail", dot: "dot dot--bad", word: "не отвечает" },
  unknown: { tone: "unknown", dot: "dot dot--off", word: "не проверено" },
};

// Короткие имена шагов panic для итогового тоста «Выключено: …».
const PANIC_NAMES = {
  proxy: "системный прокси",
  vpn: "VPN",
  tun: "TUN",
  zapret: "обход DPI",
  droute: "Droute",
  tgws: "tg-ws-proxy",
};

function disabledText(results) {
  const list = (Array.isArray(results) ? results : [])
    .filter((item) => item && item.ok)
    .map((item) => PANIC_NAMES[item.id] || String(item.title || item.id || ""));
  return list.length ? `Выключено: ${list.join(", ")}` : "Обходы выключены";
}

// Статус шага panic: сервер присылает ok/error/skipped, старые ответы — ok.
// Пропуск (чужой прокси) — не сбой, поэтому отдельный тон и знак.
const PANIC_TONES = {
  ok: { mark: "✓", word: "остановлено", tone: "ok" },
  error: { mark: "!", word: "не удалось", tone: "error" },
  skipped: { mark: "–", word: "пропущено", tone: "skipped" },
};

function panicTone(item) {
  if (item && (item.skipped || item.status === "skipped")) return "skipped";
  return item && item.ok ? "ok" : "error";
}

function panicName(item) {
  return PANIC_NAMES[item.id] || String(item.title || item.id || "шаг");
}

function destView(item) {
  const raw = String((item && item.path) || "").toLowerCase();
  const owner = DEST_OWNERS[raw] || "direct";
  const known = Object.prototype.hasOwnProperty.call(DEST_OWNERS, raw);
  const status = String((item && item.status) || "");
  const state = (known && DEST_STATES[status]) || DEST_STATES.unknown;
  const detail = known ? String((item && item.detail) || "") : "путь неизвестен";
  const probeAt = known && item && item.probe_at != null ? Number(item.probe_at) : null;
  const probeAge = known && item && item.probe_age != null ? Number(item.probe_age) : null;
  return { owner, state, detail, probeAt, probeAge };
}

// «проверено N мин назад»: снимок кладёт probe_age в секундах, поэтому
// строка пересчитывается из него при каждом снимке, а не из своего таймера.
function probeAgeText(view) {
  if (view.probeAt == null) return "";
  const seconds = Number(view.probeAge);
  if (!Number.isFinite(seconds) || seconds < 60) return "проверено только что";
  return `проверено ${Math.floor(seconds / 60)} мин назад`;
}

// Скорость по-человечески: KB = 1024, один знак — как traffic.format_rate.
function rate(value) {
  const number = Number(value);
  if (!Number.isFinite(number) || number <= 0) return "0 B/s";
  const units = ["B/s", "KB/s", "MB/s", "GB/s"];
  let size = number;
  let index = 0;
  while (size >= 1024 && index < units.length - 1) {
    size /= 1024;
    index += 1;
  }
  return `${index === 0 ? Math.round(size) : size.toFixed(1)} ${units[index]}`;
}

function rates(pair) {
  const data = pair || {};
  return [`↓ ${rate(data.in)}`, `↑ ${rate(data.out)}`];
}

// Скорости и пинг — отдельными строками с табличными цифрами: в узле 190 px
// «↓ 11.8 KB/s · ↑ 3.1 KB/s» в одну строку не влезает и ломается по словам.
function metrics(pair, ping) {
  const lines = rates(pair);
  if (ping) lines.push(`пинг ${ping}`);
  return `<div class="map-node__metrics">${
    lines.map((line) => `<span>${esc(line)}</span>`).join("")}</div>`;
}

function renderScenarios(root) {
  const box = root.querySelector("#dash-scenarios");
  const hint = root.querySelector("#dash-scenario-hint");
  const mark = root.querySelector("#dash-scenarios-mark");
  if (!box) return;
  if (!scenarios.length) {
    box.innerHTML = '<span class="inline-note">Сценарии не загрузились.</span>';
    if (hint) hint.textContent = "";
    return;
  }
  const active = scenarioState.id || "";
  const manual = Array.isArray(scenarioState.manual) ? scenarioState.manual : [];
  const applying = Boolean(scenarioJob);
  box.innerHTML = scenarios.map((item) => {
    const isActive = item.id === active;
    const changedByHand = isActive && manual.length > 0;
    return `
      <button class="scenario-chip${isActive ? " is-active" : ""}" type="button"
              data-scenario="${esc(item.id)}" aria-pressed="${isActive}"
              ${applying ? "disabled" : ""}>
        ${esc(item.title || item.id)}
        ${changedByHand ? '<span class="fact">изменено вручную</span>' : ""}
      </button>`;
  }).join("");
  const current = scenarios.find((item) => item.id === active);
  if (hint) {
    // Строка под чипами — короткая суть активного сценария, не весь hint.
    hint.textContent = current && current.summary
      ? current.summary
      : current && current.hint
        ? current.hint
        : "Выберите сценарий — настройки применятся сразу, обход перезапустится.";
  }
  const table = root.querySelector("#dash-scenario-table");
  if (table) {
    table.innerHTML = scenarios.map((item) => {
      const details = item.details || {};
      return `<tr>
        <th scope="row">${esc(item.title || item.id)}</th>
        <td>${esc(details.includes)}</td>
        <td>${esc(details.needs)}</td>
        <td>${esc(details.who)}</td>
      </tr>`;
    }).join("");
  }
  const compare = root.querySelector("#dash-scenario-compare");
  const panel = root.querySelector("#dash-scenario-compare-panel");
  if (compare && panel) {
    panel.hidden = !scenarioCompareOpen;
    compare.setAttribute("aria-expanded", scenarioCompareOpen ? "true" : "false");
  }
  if (mark) {
    mark.textContent = applying ? "применяю…" : (manual.length ? "настройки правлены вручную" : "");
  }
}

async function loadWizard(root) {
  const banner = root.querySelector("#dash-wizard");
  if (!banner) return;
  try {
    const wizard = await api.call("get_wizard");
    const needs = Boolean(wizard && wizard.needs_run && !wizard.done);
    banner.hidden = !needs;
  } catch (err) {
    banner.hidden = true;
  }
}

async function loadScenarios(root) {
  try {
    const data = await api.call("get_scenarios");
    scenarios = (data && data.scenarios) || [];
    scenarioState = (data && data.state) || { id: "", manual: [] };
  } catch (err) {
    scenarios = [];
  }
  renderScenarios(root);
}

async function applyScenario(root, id) {
  if (scenarioJob) return;
  try {
    const result = await api.action("scenario_apply", { id });
    if (!result || result.accepted === false) {
      failure((result && result.error) || "сценарий не применён");
      return;
    }
    const warnings = Array.isArray(result.warnings) ? result.warnings : [];
    if (warnings.length) notify(warnings[0], "warn");
    if (result.job) {
      scenarioJob = { job: result.job, id };
      renderScenarios(root);
    } else {
      notify("Сценарий применён", "ok");
      await loadScenarios(root);
    }
  } catch (err) {
    failure(err, "Сценарий не применён");
  }
}

export function mount(root) {
  // Дочерние узлы уходят с #view, но общий контракт — один destroy на экран.
  const controller = new AbortController();
  let pending = 0;
  let drawFrame = 0;
  let resizeObserver = null;
  let themeObserver = null;
  // Подпись последних адресатов: снимок опрашивается раз в секунду, а DOM
  // карточек перестраиваем только когда данные правда изменились.
  let destSignature = "";
  // Подпись чипов профилей: пересобираем их только при смене набора, статуса
  // или состояния TUN.
  let chipSignature = "";
  // Что сейчас активно на схеме: по этому красим ветки и анимируем поток.
  let lineState = { direct: false, zapret: false, vpn: false, tgws: false, tun: false };
  // Пробы адресатов: состояние по id и один таймер опроса.
  let probeState = {};
  let probeTimer = 0;
  let probeDeadline = 0;
  let probeIds = [];
  // «Позже» прячет баннер обновления до перезапуска приложения.
  let appUpdateDismissed = false;
  // Самообновление идёт фоновой задачей: id запоминаем при клике, прогресс
  // и ошибку показываем в том же баннере.
  let appUpdateJob = null;
  let appUpdateFailed = "";
  // Пока идёт аварийное выключение — спиннер на кнопке, повтор игнорируем.
  let panicBusy = false;
  const reduceMotion = window.matchMedia("(prefers-reduced-motion: reduce)");

  root.innerHTML = `
    <section class="card banner" id="dash-wizard" hidden>
      <span class="banner__text">Настройка не завершена — осталось пройти мастер.</span>
      <div class="field__row">
        <button class="button button--primary" id="dash-wizard-go"
                type="button">Продолжить</button>
        <button class="button" id="dash-wizard-restart"
                type="button">Начать мастер заново</button>
      </div>
    </section>

    <section class="card banner banner--warn" id="dash-app-update" hidden>
      <span class="banner__text" id="dash-app-update-text">Доступна новая версия программы.</span>
      <div class="field__row">
        <button class="button button--primary" type="button"
                id="dash-app-update-run">Обновить</button>
        <button class="button" type="button"
                id="dash-app-update-later">Позже</button>
      </div>
    </section>

    <section class="card map-card">
      <div class="card__head">
        <h2 class="card__title">Схема подключения</h2>
        <span class="card__hint">чип на линии переключает путь</span>
      </div>

      <div class="map-scenarios">
        <div class="scenario-chips" id="dash-scenarios"></div>
        <span class="map-scenarios__mark" id="dash-scenarios-mark"></span>
        <button class="button button--small" type="button"
                id="dash-check-all">Проверить всё</button>
      </div>
      <div class="scenario-hint-row">
        <p class="scenario-hint" id="dash-scenario-hint"></p>
        <button class="button button--small" type="button"
                id="dash-scenario-compare" aria-expanded="false"
                aria-controls="dash-scenario-compare-panel">Чем отличаются?</button>
      </div>
      <div class="scenario-compare" id="dash-scenario-compare-panel" hidden>
        <table class="scenario-table">
          <thead>
            <tr>
              <th scope="col">Сценарий</th>
              <th scope="col">Что включает</th>
              <th scope="col">Что нужно</th>
              <th scope="col">Для кого</th>
            </tr>
          </thead>
          <tbody id="dash-scenario-table"></tbody>
        </table>
      </div>

      <div class="map" id="dash-map">
        <svg class="map-svg" id="dash-lines" preserveAspectRatio="none"
             aria-hidden="true"></svg>
        <div class="map-grid">
          <article class="map-node map-node--wan" id="dash-node-wan">
            <div class="map-node__head">
              <span class="map-node__icon">${icon("globe", "icon icon--sm")}</span>
              <span class="map-node__title">Интернет</span>
              <span class="dot dot--off" id="dash-dot-wan"></span>
            </div>
            <div class="map-node__body" id="dash-body-wan"></div>
          </article>

          <span class="map-dests-title">Куда идёт трафик</span>

          <div class="map-branches">
            <button class="map-chip map-chip--direct is-muted" id="dash-chip-direct"
                    type="button" data-action="direct">
              <span class="map-chip__dot"></span>
              <span class="map-chip__label">Прямой путь</span>
            </button>
            <article class="map-node map-node--direct is-muted" id="dash-node-direct">
              <div class="map-node__head">
                <span class="map-node__icon">${icon("arrow", "icon icon--sm")}</span>
                <span class="map-node__title">Напрямую</span>
                <span class="dot dot--off" id="dash-dot-direct"></span>
              </div>
              <div class="map-node__body" id="dash-body-direct"></div>
              <div class="map-node__profiles" id="dash-profiles-direct"></div>
            </article>
            <div class="map-dests" id="dash-dests-direct" data-owner="direct"></div>

            <button class="map-chip map-chip--zapret is-muted" id="dash-chip-zapret"
                    type="button" data-action="zapret">
              <span class="map-chip__dot"></span>
              <span class="map-chip__label">Включить обход</span>
            </button>
            <article class="map-node map-node--zapret is-muted" id="dash-node-zapret">
              <div class="map-node__head">
                <span class="map-node__icon">${icon("zap", "icon icon--sm")}</span>
                <span class="map-node__title">Через обход DPI</span>
                <span class="dot dot--off" id="dash-dot-zapret"></span>
              </div>
              <div class="map-node__body" id="dash-body-zapret"></div>
              <div class="map-node__profiles" id="dash-profiles-zapret"></div>
            </article>
            <div class="map-dests" id="dash-dests-zapret" data-owner="zapret"></div>

            <button class="map-chip map-chip--vpn is-muted" id="dash-chip-vpn"
                    type="button" data-action="vpn">
              <span class="map-chip__dot"></span>
              <span class="map-chip__label">Подключить VPN</span>
            </button>
            <article class="map-node map-node--vpn is-muted" id="dash-node-vpn">
              <div class="map-node__head">
                <span class="map-node__icon">${icon("lock", "icon icon--sm")}</span>
                <span class="map-node__title">Через VPN</span>
                <span class="dot dot--off" id="dash-dot-vpn"></span>
              </div>
              <div class="map-node__body" id="dash-body-vpn"></div>
              <div class="map-node__profiles" id="dash-profiles-vpn"></div>
            </article>
            <div class="map-dests" id="dash-dests-vpn" data-owner="vpn"></div>

            <button class="map-chip map-chip--tgws is-muted" id="dash-chip-tgws"
                    type="button" data-action="tgws">
              <span class="map-chip__dot"></span>
              <span class="map-chip__label">Включить tg-ws-proxy</span>
            </button>
            <article class="map-node map-node--tgws is-muted" id="dash-node-tgws">
              <div class="map-node__head">
                <span class="map-node__icon">${icon("send", "icon icon--sm")}</span>
                <span class="map-node__title">tg-ws-proxy</span>
                <span class="dot dot--off" id="dash-dot-tgws"></span>
              </div>
              <div class="map-node__body" id="dash-body-tgws"></div>
            </article>
            <div class="map-dests" id="dash-dests-tgws" data-owner="tgws"></div>

            <div class="map-tun-panel">
              <button class="map-chip map-chip--tun is-muted" id="dash-chip-tun"
                      type="button" data-action="tun">
                <span class="map-chip__dot"></span>
                <span class="map-chip__label">Включить TUN</span>
              </button>
              <span class="map-tun-panel__hint">TUN выключает zapret</span>
            </div>
            <article class="map-node map-node--tun is-muted" id="dash-node-tun">
              <div class="map-node__head">
                <span class="map-node__icon">${icon("route", "icon icon--sm")}</span>
                <span class="map-node__title">TUN</span>
                <span class="dot dot--off" id="dash-dot-tun"></span>
              </div>
              <div class="map-node__body" id="dash-body-tun"></div>
              <div class="map-node__profiles" id="dash-profiles-tun"></div>
            </article>
          </div>
        </div>
      </div>

      <div class="map-status-row">
        <div class="map-status" id="dash-status"></div>
        <button class="button button--small button--outline map-status__panic"
                type="button" id="dash-panic">Отключить всё</button>
      </div>
      <ul class="panic-report" id="dash-panic-report" hidden></ul>
    </section>
  `;

  const mapEl = root.querySelector("#dash-map");
  const statusEl = root.querySelector("#dash-status");

  function setNode(name, tone, active, muted, body) {
    const card = root.querySelector(`#dash-node-${name}`);
    const dot = root.querySelector(`#dash-dot-${name}`);
    const box = root.querySelector(`#dash-body-${name}`);
    if (!card || !dot || !box) return;
    card.classList.toggle("is-active", Boolean(active));
    card.classList.toggle("is-muted", Boolean(muted));
    dot.className = dotClass(tone);
    box.innerHTML = body;
  }

  function setChip(id, label, active, disabled, title) {
    const chip = root.querySelector(id);
    if (!chip) return;
    const text = chip.querySelector(".map-chip__label");
    if (text) text.textContent = label;
    chip.classList.toggle("is-active", Boolean(active));
    chip.classList.toggle("is-muted", !active);
    chip.disabled = Boolean(disabled);
    chip.title = title;
    chip.setAttribute("aria-label", title);
    chip.setAttribute("aria-pressed", active ? "true" : "false");
    // Подсказка «уже используется» не прячется выключенной кнопкой от скринридера.
    chip.setAttribute("aria-disabled", disabled ? "true" : "false");
  }

  function renderProfileChips(snap) {
    const tunOn = Boolean(snap && snap.tun && snap.tun.enabled);
    const rows = profiles.filter((item) => item && item.enabled).map((item) => {
      const status = item.status || {};
      const owner = PROFILE_OWNERS[String(status.path || item.path || "")] || "";
      const needsTun = Boolean(status.needs_tun);
      const warn = needsTun && !tunOn;
      return {
        owner,
        warn,
        title: String(item.title || item.name || item.id || "профиль"),
        note: warn ? "нужен TUN" : String(status.badge || status.explain || ""),
      };
    }).filter((row) => row.owner);
    const signature = JSON.stringify([tunOn, rows.map((row) =>
      [row.owner, row.title, row.warn])]);
    if (signature === chipSignature) return;
    chipSignature = signature;
    for (const owner of ["direct", "zapret", "vpn", "tun"]) {
      const box = root.querySelector(`#dash-profiles-${owner}`);
      if (!box) continue;
      box.innerHTML = rows.filter((row) => row.owner === owner).map((row) => `
        <span class="map-profile${row.warn ? " is-warn" : ""}"
              title="${esc(row.note || row.title)}">
          <span class="map-profile__icon">${icon(PROFILE_ICONS[row.owner] || "info")}</span>
          ${row.warn ? '<span class="map-profile__dot"></span>' : ""}
          <span class="map-profile__name">${esc(row.title)}</span>
        </span>`).join("");
    }
  }

  async function loadProfiles() {
    if (Date.now() - profilesAt < PROFILES_TTL) return;
    profilesAt = Date.now();
    try {
      const data = await api.call("get_profiles");
      profiles = (data && data.profiles) || [];
    } catch (err) {
      profiles = [];
    }
    renderProfileChips(lastState.snapshot);
  }

  // Во время пробы — только спиннер. Итог приходит в снимке (``status``,
  // ``detail``, ``probe_at``): своё слово статуса здесь дало бы дубль.
  function probeView(item) {
    const id = String(item.id || "");
    const phase = (probeState[id] || {}).phase || "idle";
    if (phase !== "running") return "";
    return `<span class="map-dest__probe"><span class="spinner spinner--sm"></span>`
      + `<span>проверяю…</span></span>`;
  }

  // Порядок карточек в колонке: обычные адресаты, под ними блоки включённых
  // профилей, хвост «и ещё N» — последним.
  function destRank(item) {
    if (item.profile) return 1;
    return String(item.id) === "profile:more" ? 2 : 0;
  }

  // Карточка одного адресата. Включённый профиль и хвост «и ещё N» —
  // отдельные виды, остальные идут прежним путём с пробой и статусом.
  function destCard(item) {
    const view = destView(item);
    const owner = view.owner;
    const title = String(item.title || item.id || "адресат");
    if (String(item.id) === "profile:more") {
      // Пометка без линии: атрибута data-owner нет — draw() её пропускает.
      return `
        <article class="map-dest map-dest--note" data-dest="${esc(item.id)}">
          <span class="map-dest__title">${esc(title)}</span>
        </article>`;
    }
    if (item.profile) {
      const note = String(item.detail || "").trim();
      // Прямой путь бейджа не получает: он и так виден по синей линии.
      const badge = PROFILE_PATH_BADGES[owner]
        ? `<span class="map-dest__badge">${esc(PROFILE_PATH_BADGES[owner])}</span>` : "";
      return `
        <article class="map-dest map-dest--profile" data-dest="${esc(item.id)}"
                 data-owner="${owner}">
          ${badge}
          <span class="map-dest__title">${esc(title)}</span>
          ${note ? `<span class="map-dest__detail">${esc(note)}</span>` : ""}
        </article>`;
    }
    const { state, detail, probeAt, probeAge } = view;
    // Статус в бейдже уже есть: «не проверено» и в detail, и в бейдже — дубль.
    const note = detail && detail.trim().toLowerCase() !== state.word
      ? `<span class="map-dest__detail">${esc(detail)}</span>` : "";
    const age = probeAgeText({ probeAt, probeAge });
    const phase = (probeState[item.id] || {}).phase || "idle";
    const probe = item.probe ? probeView(item) : "";
    const button = item.probe && phase !== "running"
      ? `<span class="map-dest__probe"><button class="button button--small `
        + `map-dest__probe-btn" type="button" data-probe="${esc(item.id)}">`
        + `Проверить</button></span>` : "";
    return `
      <article class="map-dest" data-dest="${esc(item.id)}" data-owner="${owner}">
        <span class="map-dest__title">${esc(title)}</span>
        <span class="map-dest__state map-dest__state--${state.tone}">
          <span class="${state.dot}"></span>${state.word}
        </span>
        ${note}
        ${age ? `<span class="map-dest__detail">${esc(age)}</span>` : ""}
        ${probe}
        ${button}
      </article>`;
  }

  function renderDestinations(snap) {
    const dests = Array.isArray(snap && snap.destinations) ? snap.destinations : [];
    // Число блоков профилей — в подписи: включили или выключили профиль,
    // и карточка обязана пересобраться даже при том же наборе обычных.
    const profileCount = dests.filter((item) => item && item.profile).length;
    const signature = JSON.stringify([profileCount, dests.map((item) => [
      item && item.id, item && item.path, item && item.status,
      item && item.title, item && item.detail, item && item.probe,
      item && item.probe_at,
      // Возраст пробы перерисовываем раз в минуту, а не каждый тик.
      Math.floor(Number(item && item.probe_age) / 60),
    ]), probeState]);
    if (signature === destSignature) return;
    destSignature = signature;
    const groups = { direct: [], zapret: [], vpn: [], tgws: [] };
    for (const item of dests) {
      if (!item || !item.id) continue;
      groups[destView(item).owner].push(item);
    }
    for (const owner of Object.keys(groups)) {
      const box = root.querySelector(`#dash-dests-${owner}`);
      if (!box) continue;
      // Сортировка стабильна: внутри вида порядок остаётся как в снимке.
      box.innerHTML = groups[owner].slice()
        .sort((a, b) => destRank(a) - destRank(b))
        .map(destCard).join("");
    }
  }

  function renderMap(snap) {
    if (!snap) {
      lineState = { direct: false, zapret: false, vpn: false, tgws: false, tun: false };
      for (const name of ["wan", "tun", "direct", "zapret", "vpn", "tgws"]) {
        setNode(name, "off", false, true,
                '<span class="map-node__meta">нет данных</span>');
      }
      return;
    }
    const status = snap.status || {};
    const zapret = status.zapret || {};
    const proxy = snap.proxy || {};
    const tun = snap.tun || {};
    const traffic = snap.traffic || {};
    const level = String(snap.level || "");

    // WAN честно показывает только то, что есть в снимке: общий уровень проверки.
    const levelWord = level === "ok" ? "всё в порядке"
      : level === "degraded" ? "есть предупреждения"
        : level === "down" ? "есть ошибки"
          : "проверка не проходила";
    const levelTone = level === "ok" ? "ok"
      : level === "degraded" ? "warn"
        : level === "down" ? "bad" : "off";
    setNode("wan", levelTone, level === "ok", false,
            `<div class="map-node__meta">маршрут по умолчанию</div>
             <div class="map-node__main">${esc(levelWord)}</div>`);

    const tunEnabled = Boolean(tun.enabled);
    const tunRunning = Boolean(tun.running);
    let tunBody;
    if (tunRunning) {
      const parts = [];
      if (tun.adapter) parts.push(`адаптер: ${esc(tun.adapter)}`);
      if (tun.address) parts.push(`адрес: ${esc(tun.address)}`);
      tunBody = parts.length
        ? parts.map((line) => `<div class="map-node__meta">${line}</div>`).join("")
        : '<div class="map-node__meta">туннель поднят</div>';
    } else if (tunEnabled) {
      tunBody = '<div class="map-node__main">включается…</div>';
    } else {
      tunBody = '<div class="map-node__main">выключен</div>';
    }
    lineState.tun = tunRunning;
    setNode("tun", tunRunning ? "ok" : tunEnabled ? "warn" : "off",
            tunRunning, !tunEnabled, tunBody);

    // Активность ветвей — только от фактов, без догадок по системному прокси:
    // VPN = proxy.running, ZAPRET = zapret.running, DIRECT — когда не работает
    // ни одна из них. Работающие VPN и zapret вместе — норма.
    const zapretRunning = Boolean(zapret.running);
    const vpnRunning = Boolean(proxy.running);
    const directActive = !vpnRunning && !zapretRunning;
    lineState.direct = directActive;

    // DIRECT — оценка: сеть минус VPN, поэтому подпись «оценка» не убирается.
    setNode("direct", directActive ? "ok" : "off", directActive, !directActive,
            `<div class="map-node__meta">оценка</div>
             ${metrics(traffic.direct)}`);

    // ZAPRET: домены и стратегия, скорость намеренно не показываем.
    const strategy = String(zapret.strategy || "");
    const domains = Number((traffic.zapret || {}).domains) || 0;
    lineState.zapret = zapretRunning;
    setNode("zapret", zapretRunning ? (strategy ? "ok" : "warn") : "off",
            zapretRunning, !zapretRunning,
            `<div class="map-node__main">доменов: ${domains}</div>
             <div class="map-node__meta">стратегия: ${esc(strategy || "не выбрана")}</div>`);

    // VPN: скорости из traffic, недоступная статистика — с причиной, не нулями.
    const vpn = traffic.vpn || {};
    let vpnBody;
    if (vpn.available === false) {
      vpnBody = '<div class="map-node__meta">статистика недоступна</div>';
      if (vpn.reason) {
        vpnBody += `<div class="map-node__meta">${esc(vpn.reason)}</div>`;
      }
    } else {
      // Пинг показываем только вместе с живой статистикой: без неё он врёт.
      const ping = latencyText(proxy.latency);
      vpnBody = metrics(vpn, ping);
    }
    const vpnActive = vpnRunning;
    lineState.vpn = vpnActive;
    setNode("vpn", proxy.busy ? "warn" : vpnActive ? "ok" : "off",
            vpnActive, !vpnActive, vpnBody);

    // TGWS: локальный мост Telegram. Ветка живёт только в режиме tgws;
    // при Telegram через VPN она приглушена и говорит, почему не нужна.
    const tgws = status.tgws || {};
    const tgwsEnabled = Boolean(tgws.enabled);
    const tgwsRunning = Boolean(tgws.running);
    const telegram = (Array.isArray(snap.destinations) ? snap.destinations : [])
      .find((item) => item && item.id === "telegram");
    const telegramPath = String((telegram && telegram.path) || "");
    let tgwsBody;
    if (tgwsRunning) {
      const port = tgws.port ? ` · порт ${esc(tgws.port)}` : "";
      tgwsBody = `<div class="map-node__meta">локальный мост${port}</div>`;
    } else if (tgwsEnabled) {
      tgwsBody = '<div class="map-node__meta">не отвечает: порт закрыт</div>';
    } else {
      const note = telegramPath === "vpn"
        ? "не используется (Telegram через VPN)"
        : "не используется";
      tgwsBody = `<div class="map-node__meta">${note}</div>`;
    }
    const tgwsActive = tgwsEnabled && tgwsRunning;
    lineState.tgws = tgwsActive;
    setNode("tgws", tgwsActive ? "ok" : tgwsEnabled ? "warn" : "off",
            tgwsActive, !tgwsEnabled, tgwsBody);
  }

  function syncChips(snap) {
    const busy = pending > 0;
    if (!snap) {
      setChip("#dash-chip-direct", "—", false, true, "Нет данных");
      setChip("#dash-chip-zapret", "—", false, true, "Нет данных");
      setChip("#dash-chip-vpn", "—", false, true, "Нет данных");
      setChip("#dash-chip-tgws", "—", false, true, "Нет данных");
      setChip("#dash-chip-tun", "TUN", false, true, "Нет данных");
      return;
    }
    const status = snap.status || {};
    const zapret = status.zapret || {};
    const proxy = snap.proxy || {};
    const tun = snap.tun || {};

    // Подписи чипов — глаголы действия; состояние читается по точке и линии.
    const zapretRunning = Boolean(zapret.running);
    const vpnRunning = Boolean(proxy.running);
    const directActive = !vpnRunning && !zapretRunning;

    // Активный прямой путь — рабочее состояние, а не выключенная кнопка:
    // чип горит, но остаётся нажимаемым (повторное нажатие ничего не ломает).
    setChip("#dash-chip-direct", "Прямой путь",
            directActive, busy,
            directActive ? "Прямой путь сейчас работает"
              : "Переключить на прямой путь — выключит VPN и zapret");

    setChip("#dash-chip-zapret",
            zapretRunning ? "Выключить обход" : "Включить обход",
            zapretRunning, busy,
            zapretRunning ? "Выключить обход DPI" : "Включить обход DPI");

    setChip("#dash-chip-vpn",
            vpnRunning ? "Отключить VPN" : "Подключить VPN",
            vpnRunning, busy,
            vpnRunning ? "Отключить VPN" : "Подключить VPN");

    // Чип переключает режим Telegram: tgws ↔ xray (действие ``telegram_mode``).
    const tgws = status.tgws || {};
    const tgwsEnabled = Boolean(tgws.enabled);
    setChip("#dash-chip-tgws",
            tgwsEnabled ? "Выключить" : "Включить tg-ws-proxy",
            tgwsEnabled, busy,
            tgwsEnabled ? "Выключить tg-ws-proxy — Telegram через Xray"
              : "Переключить Telegram на tg-ws-proxy");

    const tunEnabled = Boolean(tun.enabled);
    setChip("#dash-chip-tun",
            tunEnabled ? "Выключить TUN" : "Включить TUN",
            tunEnabled, busy,
            tunEnabled ? "Выключить полный туннель" : "Включить полный туннель");
  }

  function renderStatus(state, snap) {
    if (!snap) {
      const text = state.online ? "нет данных" : "нет связи с ядром";
      const error = state.error ? `<span class="map-status__time">${esc(state.error)}</span>` : "";
      statusEl.innerHTML = `<span class="dot dot--off"></span>
        <span class="map-status__text">${esc(text)}</span>${error}`;
      return;
    }
    const level = String(snap.level || "");
    const ok = level === "ok";
    const dot = ok ? "dot dot--on"
      : level === "degraded" ? "dot dot--wait"
        : level === "down" ? "dot dot--bad" : "dot dot--off";
    const time = timeText(snap.updated_at);
    if (ok) {
      statusEl.innerHTML = `<span class="${dot}"></span>
        <span class="map-status__text">всё работает${time ? `, обновлено ${esc(time)}` : ""}</span>`;
      return;
    }
    const verdict = String(snap.verdict || "").trim()
      || (level ? "проверка нашла проблемы" : "проверка не проходила");
    statusEl.innerHTML = `<span class="${dot}"></span>
      <span class="map-status__text">${esc(verdict)}</span>
      ${time ? `<span class="map-status__time">обновлено ${esc(time)}</span>` : ""}
      <button class="button button--small" type="button" data-action="health"
              ${pending ? "disabled" : ""}>Повторить</button>`;
  }

  // Задача самообновления из снимка: после клика знаем её id, а до первого
  // снимка с этой задачей ищем активную по kind и запоминаем найденный id,
  // иначе результат задачи теряется при перерисовке.
  function appUpdateTask(state) {
    const jobs = (state && state.jobs) || [];
    if (appUpdateJob) {
      const found = jobs.find((item) => item.id === appUpdateJob);
      if (found) return found;
    }
    const found = jobs.find((item) => item.kind === "update_app" && !item.done);
    if (found) {
      appUpdateJob = found.id;
      return found;
    }
    return null;
  }

  function renderUpdateBanner(state) {
    const banner = root.querySelector("#dash-app-update");
    if (!banner) return;
    const snap = state && state.snapshot;
    const info = (snap && snap.app_update) || {};
    const available = Boolean(snap && snap.app_update
      && snap.app_update.update_available);
    const task = appUpdateTask(state);
    const running = Boolean(task && !task.done);
    // Пока идёт скачивание или висит ошибка, баннер виден даже после
    // «Позже»: это прогресс и результат, а не предложение обновиться.
    if (!running && !appUpdateFailed && (appUpdateDismissed || !available)) {
      banner.hidden = true;
      return;
    }
    const latest = String(info.latest || "").trim();
    const text = root.querySelector("#dash-app-update-text");
    const button = root.querySelector("#dash-app-update-run");
    if (text) {
      if (running) {
        const percent = task.percent != null ? ` ${Math.round(task.percent)}%` : "";
        text.textContent = `Обновляю программу${percent}: ${task.message || "подготовка…"}`;
      } else if (appUpdateFailed) {
        text.textContent = `Обновление не удалось: ${appUpdateFailed}`;
      } else {
        text.textContent = latest
          ? `Доступна новая версия программы: ${latest}.`
          : "Доступна новая версия программы.";
      }
    }
    if (button) {
      button.disabled = running;
      button.textContent = running ? "Обновляю…" : "Обновить";
    }
    banner.hidden = false;
  }

  function render(state) {
    const snap = state.snapshot;
    renderUpdateBanner(state);
    renderMap(snap);
    renderDestinations(snap);
    renderProfileChips(snap);
    syncChips(snap);
    renderStatus(state, snap);
    renderPanic();
    const checkAll = root.querySelector("#dash-check-all");
    if (checkAll) checkAll.disabled = pending > 0;
    scheduleDraw();
  }

  // Список итогов аварийного выключения: видно, что остановлено, что не
  // удалось и что пропущено, даже когда часть шагов упала.
  function renderPanicReport(results, internetDirect) {
    const box = root.querySelector("#dash-panic-report");
    if (!box) return;
    const list = Array.isArray(results) ? results : [];
    if (!list.length && internetDirect !== false && internetDirect !== null) {
      box.hidden = true;
      box.innerHTML = "";
      return;
    }
    const lines = list.map((item) => {
      const tone = panicTone(item);
      const view = PANIC_TONES[tone];
      const detail = String(item.message || "");
      return `<li class="panic-line panic-line--${view.tone}">`
        + `<span class="panic-line__mark">${view.mark}</span>`
        + `<span class="panic-line__name">${esc(panicName(item))}</span>`
        + `<span class="panic-line__word">${view.word}</span>`
        + (detail ? `<span class="panic-line__detail">${esc(detail)}</span>` : "")
        + "</li>";
    });
    if (internetDirect === false) {
      lines.push('<li class="panic-line panic-line--warning">'
        + '<span class="panic-line__mark">!</span>'
        + '<span class="panic-line__name">интернет напрямую</span>'
        + '<span class="panic-line__word">не отвечает</span></li>');
    } else if (internetDirect === null) {
      lines.push('<li class="panic-line panic-line--warning">'
        + '<span class="panic-line__mark">–</span>'
        + '<span class="panic-line__name">интернет напрямую</span>'
        + '<span class="panic-line__word">не проверен</span></li>');
    }
    box.innerHTML = lines.join("");
    box.hidden = !lines.length;
  }

  // Кнопка аварийного выключения: disabled и спиннер, пока panic идёт.
  function renderPanic() {
    const button = root.querySelector("#dash-panic");
    if (!button) return;
    button.disabled = panicBusy || pending > 0;
    button.innerHTML = panicBusy
      ? '<span class="spinner spinner--sm"></span><span>отключаю…</span>'
      : "Отключить всё";
  }

  // Чипы веток и панель TUN стоят по центру своей строки сетки, а узлы —
  // по верху: если строку растягивает столбец адресатов, чип уезжает с линии.
  // Сдвиг считаем в draw() каждый раз от нуля, иначе transform накапливается.
  const SHIFT_SELECTORS = ["#dash-chip-direct", "#dash-chip-zapret", "#dash-chip-vpn",
    "#dash-chip-tgws", ".map-tun-panel"];
  const CHIP_SELECTORS = { direct: "#dash-chip-direct", zapret: "#dash-chip-zapret",
    vpn: "#dash-chip-vpn", tgws: "#dash-chip-tgws" };

  function clearShifts() {
    for (const selector of SHIFT_SELECTORS) {
      const el = root.querySelector(selector);
      if (el) el.style.transform = "";
    }
  }

  function shiftY(el, dy) {
    if (!el) return 0;
    const value = Math.round(dy * 10) / 10;
    el.style.transform = value ? `translateY(${value}px)` : "";
    return value;
  }

  // Линии: viewBox = размер контейнера, координаты — CSS-пиксели элементов.
  function draw() {
    const svg = root.querySelector("#dash-lines");
    if (!svg) return;
    // Прошлый сдвиг снимаем до замера: иначе чип «убегает» каждый кадр.
    clearShifts();
    // Мобильная раскладка (<900px): SVG скрыт, чипы стоят в потоке — сдвиг не нужен.
    // offsetParent у SVGElement не работает (undefined), поэтому проверяем по rects.
    if (!svg.getClientRects().length) return;
    const width = mapEl.clientWidth;
    const height = mapEl.clientHeight;
    if (width < 2 || height < 2) return;
    const base = mapEl.getBoundingClientRect();
    const rectOf = (el) => {
      if (!el) return null;
      const box = el.getBoundingClientRect();
      return {
        left: box.left - base.left,
        top: box.top - base.top,
        right: box.right - base.left,
        bottom: box.bottom - base.top,
        cx: (box.left + box.right) / 2 - base.left,
        cy: (box.top + box.bottom) / 2 - base.top,
        width: box.width,
      };
    };
    const rect = (id) => rectOf(root.querySelector(id));
    const wan = rect("#dash-node-wan");
    const tun = rect("#dash-node-tun");
    const direct = rect("#dash-node-direct");
    const zapretNode = rect("#dash-node-zapret");
    const vpn = rect("#dash-node-vpn");
    const tgwsNode = rect("#dash-node-tgws");
    const chips = ["#dash-chip-direct", "#dash-chip-zapret", "#dash-chip-vpn",
      "#dash-chip-tgws"].map(rect).filter(Boolean);
    if (!wan || !tun || !direct || !zapretNode || !vpn || !tgwsNode
        || !chips.length) return;

    // Шина — одна вертикаль в жёлобе между истоком WAN и столбцом чипов.
    const chipLeft = Math.min(...chips.map((chip) => chip.left));
    const spine = chipLeft - 20;
    const branches = [
      ["direct", direct, lineState.direct],
      ["zapret", zapretNode, lineState.zapret],
      ["vpn", vpn, lineState.vpn],
      ["tgws", tgwsNode, lineState.tgws],
    ];
    // Шина выходит из WAN и идёт вниз через четыре основные ветки.
    const spineTop = wan.cy;
    const spineBottom = Math.max(...branches.map(([, box]) => box.cy));
    const n = (value) => Number(value).toFixed(1);
    const line = (d, extra) => `<path class="map-line${extra ? ` ${extra}` : ""}" d="${d}"/>`;

    const parts = [
      line(`M ${n(wan.right)} ${n(wan.cy)} L ${n(spine)} ${n(wan.cy)}`),
      line(`M ${n(spine)} ${n(spineTop)} L ${n(spine)} ${n(spineBottom)}`),
    ];

    for (const [owner, box, active] of branches) {
      // Прямой путь течёт всегда: он есть в любом состоянии. Его линия синяя,
      // а когда прямой путь реально активен — оранжевая (is-active).
      // Остальные ветки: активна — акцент и поток, неактивна — приглушённый пунктир.
      const flow = owner === "direct" || active;
      const tone = owner === "direct"
        ? `map-line--direct${active ? " is-active" : ""}${
          flow && !reduceMotion.matches ? " map-line--flow" : ""}`
        : `${active ? "is-active" : "is-muted"}${
          flow && !reduceMotion.matches ? " map-line--flow" : ""}`;
      parts.push(line(`M ${n(spine)} ${n(box.cy)} L ${n(box.left)} ${n(box.cy)}`, tone));
      // Чип сажаем центром на свою линию: сетка выравнивает его по строке,
      // а не по узлу, поэтому разницу компенсируем сдвигом.
      const chipEl = root.querySelector(CHIP_SELECTORS[owner]);
      const chipBox = rectOf(chipEl);
      if (chipBox) shiftY(chipEl, box.cy - chipBox.cy);
    }

    // Отдельная нижняя линия WAN → TUN: пятая ветвь стоит ниже общей шины.
    const tunTone = lineState.tun
      ? (reduceMotion.matches ? "is-active" : "is-active map-line--flow")
      : "is-muted";
    parts.push(line(`M ${n(wan.cx)} ${n(wan.bottom)} L ${n(wan.cx)} ${n(tun.cy)} `
      + `L ${n(tun.left)} ${n(tun.cy)}`, tunTone));

    // Панель TUN (чип + постоянная подсказка) едет целиком: двигаем её по центру
    // чипа, подсказку «TUN выключает zapret» не отрываем от кнопки.
    const tunPanel = root.querySelector(".map-tun-panel");
    const tunChip = rectOf(root.querySelector("#dash-chip-tun"));
    if (tunPanel && tunChip) shiftY(tunPanel, tun.cy - tunChip.cy);

    // Адресаты: тонкая линия от правого края узла-владельца к карточке.
    // Координаты пересчитываются в каждом draw(): сменился path — карточка
    // ушла в другую группу, и линия честно переехала вместе с ней.
    const ownerNodes = { direct, zapret: zapretNode, vpn, tgws: tgwsNode };
    const ownerActive = {
      direct: lineState.direct, zapret: lineState.zapret, vpn: lineState.vpn,
      tgws: lineState.tgws,
    };
    for (const card of root.querySelectorAll(".map-dest")) {
      const owner = card.dataset.owner;
      const node = ownerNodes[owner];
      const box = rectOf(card);
      if (!node || !box || box.width < 2) continue;
      const elbow = Math.max(node.right + 6, box.left - 14);
      const d = `M ${n(node.right)} ${n(node.cy)} L ${n(elbow)} ${n(node.cy)} `
        + `L ${n(elbow)} ${n(box.cy)} L ${n(box.left)} ${n(box.cy)}`;
      // Линии прямого пути — всегда синие (CSS по data-owner), остальным
      // цвет даёт активность ветки-владельца.
      const tone = owner === "direct"
        ? "map-line--dest"
        : `map-line--dest${ownerActive[owner] ? " is-active" : " is-muted"}`;
      parts.push(`<path class="map-line ${tone}" data-owner="${esc(owner)}"`
                 + ` data-link="${esc(card.dataset.dest || "")}" d="${d}"/>`);
    }

    svg.setAttribute("viewBox", `0 0 ${width} ${height}`);
    svg.innerHTML = parts.join("");
  }

  function scheduleDraw() {
    if (drawFrame) return;
    drawFrame = window.requestAnimationFrame(() => {
      drawFrame = 0;
      draw();
    });
  }

  async function load() {
    try {
      const snap = await api.snapshot();
      lastState = { ...lastState, snapshot: snap, online: true, error: "" };
      render(lastState);
    } catch (err) {
      failure(err, "Снимок не получен");
    }
  }

  async function runAction(prefix, fn) {
    if (pending) return;
    pending = 1;
    render(lastState);
    try {
      const result = await fn();
      // Бэкенд отвечает accepted:false и причиной — её и показываем.
      if (result && result.accepted === false) {
        failure(result.error || "действие отклонено", prefix);
      }
    } catch (err) {
      failure(err, prefix);
    } finally {
      // Ответ задачи приходит сразу; снимок после действия — уже новое состояние.
      await load();
      pending = 0;
      render(lastState);
    }
  }

  // ---- пробы адресатов ---------------------------------------------------

  function setProbeState(id, patch) {
    probeState = { ...probeState, [id]: { ...(probeState[id] || {}), ...patch } };
  }

  function applyProbeResult(result) {
    const data = result || {};
    for (const [id, info] of Object.entries(data)) {
      if (!info) continue;
      if (info.running) {
        setProbeState(id, { phase: "running" });
        continue;
      }
      const state = String(info.state || "");
      setProbeState(id, { phase: state === "ok" ? "ok" : "fail",
                          detail: String(info.detail || "") });
    }
  }

  async function probeStep(force) {
    const running = probeIds.filter((id) => (probeState[id] || {}).phase === "running");
    if (!running.length) return;
    if (Date.now() > probeDeadline) {
      // Проверка затянулась: честно «нет ответа», а не вечный спиннер.
      for (const id of running) setProbeState(id, { phase: "fail", detail: "" });
      renderDestinations(lastState.snapshot);
      return;
    }
    try {
      const result = await api.call("probe_destinations", running, Boolean(force));
      applyProbeResult(result);
    } catch (err) {
      // Проба не запустилась: «нет ответа» выставит таймаут, панель не роняем.
    }
    renderDestinations(lastState.snapshot);
    if (probeIds.some((id) => (probeState[id] || {}).phase === "running")) {
      scheduleProbePoll();
    }
  }

  function scheduleProbePoll() {
    if (probeTimer) return;
    probeTimer = window.setTimeout(() => {
      probeTimer = 0;
      probeStep(false);
    }, PROBE_STEP);
  }

  async function runProbe(ids) {
    const list = (Array.isArray(ids) ? ids : [ids]).map(String).filter(Boolean);
    if (!list.length) return;
    if (probeTimer) {
      window.clearTimeout(probeTimer);
      probeTimer = 0;
    }
    probeIds = list;
    probeDeadline = Date.now() + PROBE_MAX;
    for (const id of list) setProbeState(id, { phase: "running", detail: "" });
    renderDestinations(lastState.snapshot);
    await probeStep(true);
  }

  mapEl.addEventListener("click", (event) => {
    const probe = event.target.closest("button[data-probe]");
    if (probe) {
      runProbe([probe.dataset.probe]);
      return;
    }
    const chip = event.target.closest("button.map-chip[data-action]");
    if (!chip || chip.disabled) return;
    const snap = lastState.snapshot || {};
    const zapret = (snap.status || {}).zapret || {};
    const proxy = snap.proxy || {};
    const tun = snap.tun || {};
    const kind = chip.dataset.action;
    if (kind === "direct") {
      // Прямой путь = ни VPN, ни zapret: иначе ветка не станет активной.
      runAction("Прямой маршрут", async () => {
        await api.action("set_system_proxy", { value: false });
        if (proxy.running) await api.action("proxy_disconnect");
        if (zapret.running) await api.action("zapret_stop");
      });
    } else if (kind === "zapret") {
      runAction("Обход DPI",
                () => api.action(zapret.running ? "zapret_stop" : "zapret_start"));
    } else if (kind === "vpn") {
      runAction("VPN",
                () => api.action(proxy.running ? "proxy_disconnect" : "proxy_connect"));
    } else if (kind === "tgws") {
      // Не отдельное действие: чип переключает режим Telegram, который сам
      // поднимает Xray или tg-ws-proxy в app.set_telegram_mode.
      const tgws = (snap.status || {}).tgws || {};
      const mode = tgws.enabled ? "xray" : "tgws";
      runAction("tg-ws-proxy", () => api.action("telegram_mode", { mode }));
    } else if (kind === "tun") {
      runAction("TUN", () => api.action("tun_set", { enabled: !tun.enabled }));
    }
  }, { signal: controller.signal });

  statusEl.addEventListener("click", (event) => {
    if (!event.target.closest("[data-action='health']")) return;
    runAction("Проверка не запустилась", () => api.action("health_check"));
  }, { signal: controller.signal });

  // ---- аварийное выключение ---------------------------------------------

  async function runPanic() {
    if (panicBusy || pending) return;
    const confirmed = await confirmAction({
      title: "Отключить всё?",
      text: "VPN, обход DPI, TUN и прокси будут выключены, "
        + "системный прокси вернётся в исходное состояние",
      confirmLabel: "Отключить всё",
      cancelLabel: "Отмена",
      danger: true,
    });
    if (!confirmed) return;
    panicBusy = true;
    renderPanic();
    try {
      const result = await api.action("disable_all");
      // Отказ без списка шагов (изоляция, занято) — это ошибка целиком.
      // Частичный сбой, наоборот, приходит с results — его показываем.
      if (!result || (result.accepted === false
        && !Array.isArray(result.results))) {
        failure((result && result.error) || "не удалось", "Отключить всё");
        return;
      }
      const results = Array.isArray(result.results) ? result.results : [];
      renderPanicReport(results, result.internet_direct);
      const failed = results.filter((item) => panicTone(item) === "error");
      let text;
      let tone = "ok";
      if (failed.length) {
        text = `Отключено всё, кроме: ${failed.map(panicName).join(", ")}`;
        tone = "warn";
      } else if (result.internet_direct === false) {
        text = "Отключено, но интернет напрямую не отвечает";
        tone = "warn";
      } else if (result.internet_direct === null) {
        text = "Отключено; проверить прямой интернет не удалось";
        tone = "warn";
      } else {
        text = disabledText(results);
      }
      // Прямой интернет — отдельный факт: он не прячется за списком шагов.
      if (failed.length && result.internet_direct === false) {
        text += " · интернет напрямую не отвечает";
      }
      notify(text, tone);
    } catch (err) {
      failure(err, "Отключить всё");
    } finally {
      panicBusy = false;
      await load();
      render(lastState);
    }
  }

  root.querySelector("#dash-check-all").addEventListener("click", () => {
    runAction("Проверка не запустилась", () => api.action("health_check"));
  }, { signal: controller.signal });

  root.querySelector("#dash-panic").addEventListener("click", () => {
    runPanic();
  }, { signal: controller.signal });

  root.querySelector("#dash-scenarios").addEventListener("click", (event) => {
    const chip = event.target.closest("button[data-scenario]");
    if (!chip) return;
    applyScenario(root, chip.dataset.scenario);
  }, { signal: controller.signal });

  root.querySelector("#dash-scenario-compare").addEventListener("click", () => {
    scenarioCompareOpen = !scenarioCompareOpen;
    renderScenarios(root);
  }, { signal: controller.signal });

  root.querySelector("#dash-wizard-go").addEventListener("click", () => {
    location.hash = "#wizard";
  }, { signal: controller.signal });

  // Мастер можно начать заново: результаты прошлого прохождения стираются,
  // поэтому сначала подтверждение, потом wizard_reset и переход в мастер.
  // Баннер виден только пока мастер не пройден — кнопка и названа «начать
  // заново», а не «пройти повторно».
  root.querySelector("#dash-wizard-restart").addEventListener("click", async () => {
    const sure = await confirmAction({
      title: "Начать мастер заново?",
      text: "Результаты прошлого прохождения и заметки мастера будут стёрты.",
      confirmLabel: "Начать заново",
      cancelLabel: "Отмена",
    });
    if (!sure) return;
    try {
      const result = await api.action("wizard_reset");
      if (!result || result.accepted === false) {
        failure((result && result.error) || "мастер не сброшен");
        return;
      }
      // Мастер живёт на своём экране и перечитает состояние при монтировании;
      // обновлять баннер на размонтированном дашборде незачем.
      location.hash = "#wizard";
    } catch (err) {
      failure(err, "Мастер не сброшен");
    }
  }, { signal: controller.signal });

  root.querySelector("#dash-app-update-run").addEventListener("click", () => {
    runAction("Обновление программы", async () => {
      appUpdateFailed = "";
      const result = await api.action("update_app");
      if (result && result.accepted === false && result.error === "busy") {
        return { ...result, error: "обновление уже идёт" };
      }
      if (result && result.accepted !== false) {
        appUpdateJob = result.job || null;
        notify("Скачиваю обновление в фоне — приложение перезапустится", "info");
        render(lastState);
      }
      return result;
    });
  }, { signal: controller.signal });

  root.querySelector("#dash-app-update-later").addEventListener("click", () => {
    // «Позже» убирает баннер окончательно: отказ уже показан тостом, иначе
    // кнопка выглядит мёртвой — баннер перерисовывался бы снова.
    appUpdateFailed = "";
    appUpdateDismissed = true;
    renderUpdateBanner(lastState);
  }, { signal: controller.signal });

  // Тема меняет только цвет: линии перечерчиваем, чтобы не ждать resize.
  window.matchMedia("(prefers-color-scheme: dark)")
    .addEventListener("change", scheduleDraw, { signal: controller.signal });
  reduceMotion.addEventListener("change", scheduleDraw, { signal: controller.signal });
  themeObserver = new MutationObserver(scheduleDraw);
  themeObserver.observe(document.documentElement,
                        { attributes: true, attributeFilter: ["data-theme", "class"] });

  if (typeof ResizeObserver === "function") {
    resizeObserver = new ResizeObserver(scheduleDraw);
    resizeObserver.observe(mapEl);
  }

  loadProfiles();
  loadScenarios(root);
  loadWizard(root);
  render(lastState);

  return {
    update(state) {
      lastState = state;
      if (scenarioJob) {
        const job = (state.jobs || []).find((item) => item.id === scenarioJob.job);
        if (job && job.done) {
          const failed = job.ok === false;
          scenarioJob = null;
          if (failed) failure(job.error || "не удалось", "Сценарий");
          else notify(job.message || "Сценарий применён", "ok");
          loadScenarios(root);
        }
      }
      // Самообновление завершилось: отказ показываем в баннере и тостом,
      // при успехе приложение всё равно перезапустится само.
      const updateTask = appUpdateTask(state);
      if (updateTask && updateTask.done) {
        appUpdateJob = null;
        if (updateTask.ok === false) {
          appUpdateFailed = updateTask.error || "не удалось";
          failure(appUpdateFailed, "Обновление программы");
        }
      }
      render(state);
      if (state.snapshot) loadProfiles();
    },
    destroy() {
      controller.abort();
      if (probeTimer) window.clearTimeout(probeTimer);
      if (resizeObserver) resizeObserver.disconnect();
      if (themeObserver) themeObserver.disconnect();
      if (drawFrame) window.cancelAnimationFrame(drawFrame);
    },
  };
}
