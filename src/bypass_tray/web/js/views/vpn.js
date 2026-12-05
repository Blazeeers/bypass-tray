// VPN: состояние подключения, импорт подписки и ссылок, список серверов.

import * as api from "../api.js";
import { confirmAction, esc, failure, icon, latencyText, notify } from "../dom.js";

const KIND_LABELS = {
  subscription: "подписка",
  links: "ссылки",
  json: "JSON",
};

function serverWord(total) {
  const rest = total % 100;
  if (rest >= 11 && rest <= 14) return "серверов";
  const last = total % 10;
  if (last === 1) return "сервер";
  if (last >= 2 && last <= 4) return "сервера";
  return "серверов";
}

function hostPort(server) {
  const host = String((server && server.host) || "");
  const port = server && server.port ? `:${server.port}` : "";
  return host ? `${host}${port}` : "";
}

function statusText(proxy) {
  if (!proxy || !proxy.running) return "Отключено";
  return ["Подключено", String(proxy.server || ""), latencyText(proxy.latency)]
    .filter(Boolean)
    .join(" · ");
}

export function mount(root, ctx) {
  const controller = new AbortController();
  let snap = {};
  let servers = [];
  let subscription = false;
  let subscriptionState = { state: "empty", at: 0, error: "" };
  let parsed = null; // последний ответ vpn_import, пока его не сохранили
  let acting = false;
  let checking = false;
  let ready = false;
  let connecting = false; // ждём реального ответа connect_best
  let connectError = "";
  let telegram = null;
  let tgBusy = false;
  let tgLoading = false;
  let tgLoadedAt = 0;
  let tgSignature = "";

  // Ключевой кэш строк: перерисовка снимка раз в 1,5 с не должна терять
  // фокус с кнопок и поле ввода. Узлы пересоздаются, только если изменились.
  const rowCache = new Map(); // key строки -> {node, signature}
  let rowsSignature = "";
  let listMode = "";
  let statusSignature = "";
  let subSignature = "";

  // Форма импорта статична: перерисовка снимка не должна стирать textarea
  // и введённый в неё текст. Перерисовываются только статус, сообщения и список.
  root.innerHTML = `
    <section class="card" id="vpn-status"></section>
    <section class="card vpn-import">
      <h3 class="card__title">Импорт серверов</h3>
      <p class="card__hint">Вставьте ссылку подписки или список ссылок vless, vmess,
        trojan, ss — по одной в строке. Проверка идёт без сети.</p>
      <textarea class="vpn-text" id="vpn-text" spellcheck="false"
                placeholder="vless://…&#10;trojan://…&#10;или адрес подписки"></textarea>
      <div class="toolbar">
        <button class="button" id="vpn-check" type="button">
          ${icon("search", "icon icon--sm")}<span>Проверить</span>
        </button>
        <button class="button button--primary" id="vpn-save" type="button" disabled>Сохранить</button>
        <span class="toolbar__spacer"></span>
      </div>
      <div class="vpn-msg" id="vpn-msg"></div>
    </section>
    <section class="card">
      <div class="toolbar">
        <h3 class="card__title">Серверы</h3>
        <span class="toolbar__spacer"></span>
        <button class="button" id="vpn-clear" type="button" data-vpn="clear" hidden>Очистить список</button>
      </div>
      <div id="vpn-sub-state"></div>
      <div id="vpn-list"></div>
    </section>
    <section class="card" id="tg-card">
      <h3 class="card__title">Telegram</h3>
      <p class="card__hint">Что ввести в Telegram для выбранного маршрута.
        Режим задаёт, какой прокси поднимает трей.</p>
      <div id="tg-body"></div>
    </section>`;

  const textarea = root.querySelector("#vpn-text");
  const statusBox = root.querySelector("#vpn-status");
  const messageBox = root.querySelector("#vpn-msg");
  const subBox = root.querySelector("#vpn-sub-state");
  const list = root.querySelector("#vpn-list");
  const checkButton = root.querySelector("#vpn-check");
  const saveButton = root.querySelector("#vpn-save");
  const clearButton = root.querySelector("#vpn-clear");
  const tgBody = root.querySelector("#tg-body");

  function renderStatus() {
    const proxy = snap.proxy || {};
    const running = Boolean(proxy.running);
    const busy = acting || connecting || Boolean(proxy.busy);
    // «Подключаю…» держится, пока connect_best не вернул реальный итог:
    // proxy.running может быть старым состоянием до завершения переключения.
    const tone = connecting ? "wait" : connectError ? "off"
      : busy && !running ? "wait" : running ? "on" : "off";
    const label = connecting
      ? "Подключаю…"
      : connectError
        ? `не удалось подключиться: ${connectError}`
        : statusText(proxy);
    const bestLabel = connectError ? "Повторить" : "Выбрать лучший";
    const signature = [tone, label, running, busy, bestLabel].join("|");
    if (signature === statusSignature) return;
    statusSignature = signature;
    statusBox.innerHTML = `
      <div class="status">
        <span class="dot dot--${tone}"></span>
        <span class="status__text">${esc(label)}</span>
      </div>
      <div class="vpn-actions">
        <button class="button button--hero ${running ? "button--outline" : "button--primary"}"
                type="button" data-vpn="toggle" ${busy ? "disabled" : ""}>
          ${running ? "Отключить" : "Подключить"}
        </button>
        <button class="button" type="button" data-vpn="best" ${busy ? "disabled" : ""}>
          ${icon("zap", "icon icon--sm")}<span>${esc(bestLabel)}</span>
        </button>
      </div>`;
  }

  function rowKey(server) {
    const index = server && server.index;
    if (index !== undefined && index !== null && index !== "") {
      return String(index);
    }
    return [server.name, server.host, server.port].join("|");
  }

  function rowSignature(server) {
    return JSON.stringify([
      server.index, server.name, server.protocol, server.host, server.port,
      Boolean(server.active), Boolean(server.subscription),
    ]);
  }

  function serverRow(server) {
    const row = document.createElement("div");
    row.className = "vpn-row";
    row.dataset.key = rowKey(server);
    row.innerHTML = `
      <span class="dot"></span>
      <div class="vpn-row__meta">
        <span class="vpn-row__name"></span>
        <span class="vpn-row__sub" hidden>подписка</span>
        <span class="inline-note"></span>
      </div>
      <button class="button button--small" type="button" data-vpn="use"></button>`;
    applyRow(row, server);
    return row;
  }

  function applyRow(row, server) {
    const rawName = String(server.name || "").trim();
    const name = rawName || `сервер ${server.index || ""}`.trim();
    const meta = [String(server.protocol || ""), hostPort(server)]
      .filter(Boolean)
      .join(" · ");
    const active = Boolean(server.active);
    const disabled = active || !rawName;
    const dot = row.querySelector(".dot");
    dot.className = active ? "dot dot--on" : "dot dot--off";
    row.classList.toggle("vpn-row--active", active);
    row.querySelector(".vpn-row__name").textContent = name;
    const badge = row.querySelector(".vpn-row__sub");
    badge.hidden = !server.subscription;
    row.querySelector(".inline-note").textContent = meta;
    const button = row.querySelector('button[data-vpn="use"]');
    button.dataset.name = rawName;
    button.disabled = disabled;
    button.textContent = active ? "Подключён" : "Подключить";
  }

  function renderSubState() {
    const signature = [subscription, subscriptionState.state,
      subscriptionState.error, subscriptionState.at].join("|");
    if (signature === subSignature) return;
    subSignature = signature;
    if (!subscription) {
      subBox.innerHTML = "";
      return;
    }
    if (subscriptionState.state === "loading") {
      subBox.innerHTML = `
        <div class="vpn-row vpn-row--skeleton">
          <span class="spinner"></span>
          <span class="inline-note">загружаю узлы подписки…</span>
        </div>`;
      return;
    }
    if (subscriptionState.state === "failed") {
      subBox.innerHTML = `
        <div class="vpn-row vpn-row--failed">
          <span class="dot dot--off"></span>
          <div class="vpn-row__meta">
            <span class="vpn-row__name">не удалось загрузить:
              ${esc(subscriptionState.error || "ошибка загрузки")}</span>
          </div>
          <button class="button button--small" type="button" data-vpn="sub-retry">
            Повторить
          </button>
        </div>`;
      return;
    }
    if (subscriptionState.state === "empty") {
      subBox.innerHTML = `<div class="vpn-note">в подписке пока нет узлов</div>`;
      return;
    }
    subBox.innerHTML = "";
  }

  function setListMode(mode) {
    if (mode === listMode) return;
    listMode = mode;
    rowCache.clear();
    rowsSignature = "";
    if (mode === "loading") {
      list.innerHTML = `
        <div class="toolbar">
          <span class="spinner"></span>
          <span class="inline-note">загружаю серверы…</span>
        </div>`;
    } else if (mode === "empty") {
      list.innerHTML = `
        <div class="empty">
          ${icon("globe", "icon")}
          <span class="empty__title">Пока нет серверов — вставьте ссылку выше</span>
        </div>`;
    } else {
      list.innerHTML = "";
    }
  }

  function renderServers() {
    if (!ready) {
      setListMode("loading");
      return;
    }
    if (!servers.length) {
      setListMode("empty");
      return;
    }
    setListMode("rows");
    const signature = servers.map(rowSignature).join("\n");
    if (signature === rowsSignature && rowCache.size === servers.length) return;
    // Фокус и каретку сохраняем до правок: если активный узел остался на
    // месте, после раннего возврата выше их вообще не пришлось бы трогать.
    const active = document.activeElement;
    const caret = active && typeof active.selectionStart === "number"
      ? { start: active.selectionStart, end: active.selectionEnd,
          direction: active.selectionDirection }
      : null;
    const nextKeys = new Set(servers.map(rowKey));
    for (const [key, entry] of rowCache) {
      if (!nextKeys.has(key)) {
        entry.node.remove();
        rowCache.delete(key);
      }
    }
    servers.forEach((server, position) => {
      const key = rowKey(server);
      const itemSignature = rowSignature(server);
      let entry = rowCache.get(key);
      if (!entry) {
        entry = { node: serverRow(server), signature: itemSignature };
        rowCache.set(key, entry);
      } else if (entry.signature !== itemSignature) {
        applyRow(entry.node, server);
        entry.signature = itemSignature;
      }
      const current = list.childNodes[position] || null;
      if (current !== entry.node) list.insertBefore(entry.node, current);
    });
    rowsSignature = signature;
    if (active && active !== document.activeElement
        && typeof active.focus === "function") {
      active.focus({ preventScroll: true });
      if (caret && typeof active.setSelectionRange === "function") {
        active.setSelectionRange(caret.start, caret.end, caret.direction);
      }
    }
  }

  // ---- Telegram -----------------------------------------------------------
  // Карточка показывает точные значения для клиента. Секрет приходит из
  // действия (в снимке его нет) и живёт только в этой переменной.
  function tgCopyText(key) {
    const xray = (telegram && telegram.xray) || {};
    const tgws = (telegram && telegram.tgws) || {};
    const values = {
      link: tgws.link,
      secret: tgws.secret,
      "xray-host": xray.host,
      "xray-port": xray.port,
      "xray-type": "SOCKS5",
    };
    return String(values[key] || "");
  }

  function selectField(node) {
    if (!node) return;
    if (typeof node.focus === "function") node.focus();
    if (typeof node.select === "function") {
      node.select();
      return;
    }
    const range = document.createRange();
    range.selectNodeContents(node);
    const selection = window.getSelection();
    if (selection) {
      selection.removeAllRanges();
      selection.addRange(range);
    }
  }

  async function copyValue(key) {
    const text = tgCopyText(key);
    if (!text) return;
    try {
      if (!navigator.clipboard || typeof navigator.clipboard.writeText !== "function") {
        throw new Error("нет буфера обмена");
      }
      await navigator.clipboard.writeText(text);
      notify("Скопировано", "ok");
      return;
    } catch (err) {
      // WebView без разрешения буфера: выделяем поле, дальше — Ctrl+C.
    }
    selectField(root.querySelector(`#tg-${key}`));
    notify("Выделено — нажмите Ctrl+C", "warn");
  }

  function toggleSecret() {
    const input = root.querySelector("#tg-secret");
    if (!input) return;
    const shown = input.type === "password";
    input.type = shown ? "text" : "password";
    const button = root.querySelector('[data-tg="secret-toggle"]');
    if (button) button.textContent = shown ? "Скрыть" : "Показать";
  }

  function tgModeSwitch(mode) {
    const chip = (id, title) => `
      <button class="chip${mode === id ? " is-active" : ""}" type="button"
              data-tg="mode" data-mode="${id}" aria-pressed="${mode === id}"${tgBusy ? " disabled" : ""}>
        ${esc(title)}
      </button>`;
    return `
      <div class="chips">
        ${chip("xray", "Xray · SOCKS5")}${chip("tgws", "tg-ws-proxy · MTProto")}
      </div>`;
  }

  function tgSteps(instructions) {
    const items = Array.isArray(instructions) ? instructions : [];
    if (!items.length) return "";
    return `<ol class="tg-steps">${items.map((item) => `<li>${esc(item)}</li>`).join("")}</ol>`;
  }

  function tgXrayBlock(xray) {
    const row = (label, value, key) => `
      <div class="tg-row">
        <span class="tg-row__label">${esc(label)}</span>
        <input class="tg-row__value" id="tg-${key}" readonly value="${esc(value)}">
        <button class="button button--small" type="button" data-tg="copy" data-copy="${key}">
          Скопировать
        </button>
      </div>`;
    const warn = !xray.running
      ? `<div class="inline-warn">
          ${icon("warn", "icon icon--sm")}
          <span>сначала подключите VPN — порт ${esc(String(xray.port))} не слушает</span>
        </div>`
      : "";
    return `
      ${row("Сервер", xray.host, "xray-host")}
      ${row("Порт", String(xray.port), "xray-port")}
      ${row("Тип", "SOCKS5", "xray-type")}
      <p class="inline-note">Логин и пароль не нужны: Xray принимает соединения без авторизации.</p>
      ${warn}`;
  }

  function tgTgwsBlock(tgws, instructions) {
    if (!tgws.secret) {
      return `
        <div class="inline-warn">
          ${icon("warn", "icon icon--sm")}
          <span>секрет MTProto не найден: запустите tg-ws-proxy, он напишет config.json и proxy.log</span>
        </div>`;
    }
    const status = tgws.running
      ? `<span class="dot dot--on"></span><span>мост запущен, порт ${esc(String(tgws.port))} слушает</span>`
      : `<span class="dot dot--off"></span><span>мост не запущен</span>`;
    return `
      <div class="field">
        <span class="field__label">Ссылка для Telegram</span>
        <div class="field__row">
          <input class="tg-row__value" id="tg-link" readonly value="${esc(tgws.link || "")}">
          <a class="button button--small" href="${esc(tgws.link || "")}" data-tg="link">Открыть</a>
          <button class="button button--small" type="button" data-tg="copy" data-copy="link">
            Скопировать
          </button>
        </div>
      </div>
      <div class="field">
        <span class="field__label">Секрет</span>
        <div class="field__row">
          <input type="password" class="tg-row__value" id="tg-secret" readonly value="${esc(tgws.secret)}">
          <button class="button button--small" type="button" data-tg="secret-toggle">Показать</button>
          <button class="button button--small" type="button" data-tg="copy" data-copy="secret">
            Скопировать
          </button>
        </div>
      </div>
      <div class="tg-status">${status}</div>
      ${tgSteps(instructions)}`;
  }

  function renderTelegram(force) {
    if (!telegram) {
      tgBody.innerHTML = `<p class="inline-note">загружаю настройки Telegram…</p>`;
      return;
    }
    const xray = telegram.xray || {};
    const tgws = telegram.tgws || {};
    const signature = [
      telegram.mode, xray.running, xray.port,
      tgws.running, tgws.port, Boolean(tgws.secret), tgBusy,
    ].join("|");
    if (!force && signature === tgSignature) return;
    tgSignature = signature;
    const notes = (telegram.notes || []).map((note) => `
      <div class="inline-warn">${icon("info", "icon icon--sm")}<span>${esc(note)}</span></div>`).join("");
    const body = telegram.mode === "tgws"
      ? tgTgwsBlock(tgws, telegram.instructions)
      : tgXrayBlock(xray) + tgSteps(telegram.instructions);
    tgBody.innerHTML = `${tgModeSwitch(telegram.mode)}${notes}${body}`;
  }

  async function loadTelegram() {
    if (tgLoading) return;
    tgLoading = true;
    try {
      const data = await api.action("telegram_config");
      telegram = data && data.accepted !== false ? data : null;
      tgLoadedAt = Date.now();
    } catch (err) {
      failure(err, "Настройки Telegram не загружены");
      telegram = null;
    } finally {
      tgLoading = false;
      renderTelegram(true);
    }
  }

  async function setTelegramMode(mode) {
    if (!mode || tgBusy) return;
    if (telegram && telegram.mode === mode) return;
    tgBusy = true;
    renderTelegram(true);
    try {
      const result = await api.action("telegram_mode", { mode });
      if (!result || result.accepted === false) {
        failure((result && result.error) || "режим Telegram не сохранён", "Telegram");
        return;
      }
      // После смены режима значения другие: перечитываем у бэкенда.
      tgLoadedAt = 0;
      await loadTelegram();
    } catch (err) {
      failure(err, "Режим Telegram не сохранён");
    } finally {
      tgBusy = false;
      renderTelegram(true);
    }
  }

  function render() {
    renderStatus();
    renderSubState();
    renderServers();
    clearButton.hidden = !(servers.length || subscription);
    saveButton.disabled = acting || !(parsed && parsed.accepted);
    renderTelegram();
  }

  function renderMessage() {
    if (!parsed) {
      messageBox.innerHTML = "";
      return;
    }
    const warnings = Array.isArray(parsed.warnings) ? parsed.warnings : [];
    const lines = [];
    if (parsed.accepted) {
      const total = Array.isArray(parsed.servers) ? parsed.servers.length : 0;
      const kind = KIND_LABELS[parsed.kind] || String(parsed.kind || "");
      lines.push(`
        <p class="inline-note">распознано ${total} ${serverWord(total)}, тип: ${esc(kind)}</p>`);
    } else {
      const error = String(parsed.error || "").trim();
      lines.push(`
        <p class="vpn-msg--error">${esc(error || "ничего не распознано")}</p>`);
    }
    for (const warning of warnings) {
      lines.push(`
        <div class="inline-warn">
          ${icon("warn", "icon icon--sm")}
          <span>${esc(warning)}</span>
        </div>`);
    }
    messageBox.innerHTML = lines.join("");
  }

  async function loadServers() {
    try {
      const data = await api.action("vpn_servers");
      servers = data && Array.isArray(data.servers) ? data.servers : [];
      subscription = Boolean(data && data.subscription);
      subscriptionState = {
        state: String((data && data.subscription_state) || "empty"),
        at: Number(data && data.subscription_at) || 0,
        error: String((data && data.subscription_error) || ""),
      };
    } catch (err) {
      failure(err, "Не удалось загрузить серверы");
      servers = [];
      subscription = false;
      subscriptionState = { state: "empty", at: 0, error: "" };
    }
    ready = true;
    render();
  }

  async function check() {
    if (checking) return;
    checking = true;
    checkButton.disabled = true;
    try {
      const result = await api.action("vpn_import", { text: textarea.value });
      parsed = result && typeof result === "object" ? result : null;
    } catch (err) {
      parsed = null;
      failure(err, "Не удалось проверить");
    } finally {
      checking = false;
      checkButton.disabled = false;
      renderMessage();
      render();
    }
  }

  async function save() {
    if (!parsed || !parsed.accepted || acting) return;
    const text = textarea.value.trim();
    const links = (parsed.servers || [])
      .map((server) => server.link).filter(Boolean);
    // Пустой список не отправляем: иначе vpn_save затёр бы прежние серверы.
    if (parsed.kind !== "subscription" && !links.length) {
      failure("ни одного сервера не распознано — прежние сохранены", "Серверы");
      return;
    }
    const payload = parsed.kind === "subscription"
      ? { subscription: text }
      : { links };
    acting = true;
    render();
    try {
      const result = await api.action("vpn_save", payload);
      if (!result || result.accepted === false) {
        failure((result && result.error) || "не сохранено", "Серверы");
        return;
      }
      notify("Серверы сохранены", "ok");
      parsed = null;
      renderMessage();
      await loadServers();
    } catch (err) {
      failure(err, "Серверы не сохранены");
    } finally {
      acting = false;
      render();
    }
  }

  async function connect(name) {
    if (!name || acting) return;
    acting = true;
    connectError = "";
    render();
    try {
      const picked = await api.action("select_server", { name });
      if (!picked || picked.accepted === false) {
        failure((picked && picked.error) || "сервер не выбран", "VPN");
        return;
      }
      if (!(snap.proxy && snap.proxy.running)) {
        const started = await api.action("proxy_connect");
        if (!started || started.accepted === false) {
          failure((started && started.error) || "VPN не включён", "VPN");
          return;
        }
      }
      await loadServers();
    } catch (err) {
      failure(err, "Сервер не подключён");
    } finally {
      acting = false;
      render();
    }
  }

  async function toggleProxy() {
    if (acting) return;
    const running = Boolean(snap.proxy && snap.proxy.running);
    acting = true;
    connectError = "";
    render();
    try {
      const result = await api.action(running ? "proxy_disconnect" : "proxy_connect");
      if (!result || result.accepted === false) {
        failure((result && result.error) || "VPN не переключён", "VPN");
        return;
      }
      await loadServers();
    } catch (err) {
      failure(err, "VPN не переключён");
    } finally {
      acting = false;
      render();
    }
  }

  async function connectBest() {
    if (acting) return;
    acting = true;
    connecting = true;
    connectError = "";
    render();
    try {
      // Одна операция: бэкенд ждёт, пока прокси реально поднимется на
      // выбранном сервере. Раньше «подключено» появлялось до ответа Xray.
      const result = await api.action("connect_best");
      if (!result || result.accepted === false) {
        connectError = String((result && result.error) || "не удалось подключиться");
        failure(connectError, "VPN");
        return;
      }
      notify(`Подключено · ${result.server || "сервер"}`, "ok");
      const fresh = await api.snapshot();
      if (fresh && typeof fresh === "object") snap = fresh;
      await loadServers();
    } catch (err) {
      connectError = String(err && err.message ? err.message : err);
      failure(err, "VPN не подключён");
    } finally {
      connecting = false;
      acting = false;
      render();
    }
  }

  async function waitSubscription() {
    const deadline = Date.now() + 30000;
    while (!controller.signal.aborted && Date.now() < deadline) {
      await new Promise((resolve) => setTimeout(resolve, 700));
      await loadServers();
      if (subscriptionState.state !== "loading") return;
    }
  }

  async function retrySubscription() {
    if (acting) return;
    acting = true;
    subscriptionState = { ...subscriptionState, state: "loading", error: "" };
    render();
    try {
      const result = await api.action("vpn_subscription_refresh");
      if (!result || result.accepted === false) {
        subscriptionState = {
          ...subscriptionState,
          state: "failed",
          error: String((result && result.error) || "не удалось загрузить подписку"),
        };
        failure(subscriptionState.error, "Подписка");
        return;
      }
      await waitSubscription();
    } catch (err) {
      subscriptionState = { ...subscriptionState, state: "failed",
        error: String(err && err.message ? err.message : err) };
      failure(err, "Подписка не обновлена");
    } finally {
      acting = false;
      render();
    }
  }

  async function clearList() {
    const confirmed = await confirmAction({
      title: "Очистить список серверов?",
      text: "Подписка и свои ссылки удалятся из конфига. Вернуть их можно, только вставив заново.",
      confirmLabel: "Очистить",
      danger: true,
    });
    if (!confirmed) return;
    try {
      const result = await api.action("vpn_clear");
      if (!result || result.accepted === false) {
        failure((result && result.error) || "список не очищен", "VPN");
        return;
      }
      notify("Список серверов очищен", "ok");
      await loadServers();
    } catch (err) {
      failure(err, "Список не очищен");
    }
  }

  root.addEventListener("click", (event) => {
    const button = event.target.closest("button[data-vpn]");
    if (!button || button.disabled) return;
    const action = button.dataset.vpn;
    if (action === "toggle") toggleProxy();
    else if (action === "best") connectBest();
    else if (action === "use") connect(button.dataset.name || "");
    else if (action === "sub-retry") retrySubscription();
    else if (action === "clear") clearList();
  }, { signal: controller.signal });

  root.addEventListener("click", (event) => {
    const node = event.target.closest("[data-tg]");
    if (!node) return;
    const kind = node.dataset.tg;
    if (kind === "mode") setTelegramMode(node.dataset.mode || "");
    else if (kind === "copy") copyValue(node.dataset.copy || "");
    else if (kind === "secret-toggle") toggleSecret();
    // data-tg="link" — обычная ссылка tg://, её обрабатывает браузер.
  }, { signal: controller.signal });

  checkButton.addEventListener("click", check, { signal: controller.signal });
  saveButton.addEventListener("click", save, { signal: controller.signal });

  // Правка текста отменяет прошлую проверку: сохраняем только то,
  // что пользователь действительно проверил.
  textarea.addEventListener("input", () => {
    if (!parsed) return;
    parsed = null;
    renderMessage();
    saveButton.disabled = true;
  }, { signal: controller.signal });

  loadServers();
  loadTelegram();

  return {
    update(state) {
      snap = (state && state.snapshot) || {};
      render();
      // Статус моста меняется извне; раз в несколько секунд перечитываем,
      // чтобы карточка не врала о запущенном порте.
      if (Date.now() - tgLoadedAt > 5000) loadTelegram();
    },
    destroy() {
      controller.abort();
    },
  };
}
