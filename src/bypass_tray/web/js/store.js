// Состояние приложения и подписки на его изменения.

import * as api from "./api.js";
import { confirmAction, dismissDialogs } from "./dom.js";

export const POLL_MS = 1500;

const state = {
  snapshot: null,
  jobs: [],
  online: false,
  error: "",
  view: "dashboard",
};

const listeners = new Set();
let timer = null;

export function getState() {
  return state;
}

export function subscribe(fn) {
  listeners.add(fn);
  fn(state);
  return () => listeners.delete(fn);
}

function update(patch) {
  Object.assign(state, patch);
  for (const fn of listeners) {
    try {
      fn(state);
    } catch (err) {
      // Ошибка одного раздела не должна ронять остальные.
      console.error(err);
    }
  }
}

export async function refresh() {
  try {
    const snap = await api.snapshot();
    update({ snapshot: snap, online: true, error: "" });
  } catch (err) {
    update({ online: false, error: String(err && err.message ? err.message : err) });
  }
}

// События из Python (bridge.WebBridge → window.__bypassEmit).
function onEmit(message) {
  if (!message || typeof message !== "object") return;
  if (message.event === "state") {
    update({ snapshot: message.payload || null, online: true });
  } else if (message.event === "job") {
    const job = message.payload || {};
    const jobs = state.jobs.filter((item) => item.id !== job.id);
    jobs.unshift(job);
    update({ jobs: jobs.slice(0, 20) });
  } else if (message.event === "toast") {
    window.dispatchEvent(new CustomEvent("bypass:toast", { detail: message.payload }));
  }
}

export async function start() {
  window.__bypassEmit = onEmit;
  window.__bypassGoto = (view) => {
    if (view) location.hash = `#${String(view)}`;
  };
  window.__bypassSetTheme = (mode) =>
    window.dispatchEvent(new CustomEvent("bypass:theme", { detail: mode }));
  // Подтверждение из Python (WebPanel.ask_yesno): всегда промис — ответ
  // возвращается вызывающему через evaluate_js callback.
  window.__bypassAsk = (title, text) => confirmAction({
    title: String(title || "Подтверждение"),
    text: String(text || ""),
    confirmLabel: "Продолжить",
    cancelLabel: "Отмена",
    marker: "ask",
  });
  // Python не дождался ответа: закрываем только свой диалог, чтобы вопрос
  // не висел на экране без адресата.
  window.__bypassAskDismiss = () => dismissDialogs("ask");

  if (timer === null) {
    timer = setInterval(refresh, POLL_MS);
  }
  await api.ready();
  await refresh();
}

export function setView(view) {
  update({ view });
}
