// Точка входа: роутер по location.hash, тема, монтирование раздела.

import * as api from "./api.js";
import * as store from "./store.js";
import { mount as dashboardView } from "./views/dashboard.js";
import { mount as profilesView } from "./views/profiles.js";
import { mount as vpnView } from "./views/vpn.js";
import { mount as diagnosticsView } from "./views/diagnostics.js";
import { mount as journalView } from "./views/journal.js";
import { mount as settingsView } from "./views/settings.js";
import { mount as wizardView } from "./views/wizard.js";

const ROUTES = [
  { id: "dashboard", title: "Главная", view: dashboardView },
  { id: "profiles", title: "Профили", view: profilesView },
  { id: "vpn", title: "VPN", view: vpnView },
  { id: "diagnostics", title: "Диагностика", view: diagnosticsView },
  { id: "journal", title: "Журнал", view: journalView },
  { id: "settings", title: "Настройки", view: settingsView },
  { id: "wizard", title: "Мастер", view: wizardView },
];

const THEME_KEY = "bypass.theme";
const THEMES = ["auto", "dark", "light"];

const root = document.getElementById("view");
const title = document.getElementById("view-title");
const themeButton = document.getElementById("theme-toggle");
const toast = document.getElementById("toast");

let mounted = null;
let configThemeApplied = false;

function normalizeTheme(mode) {
  return THEMES.includes(mode) ? mode : "auto";
}

function currentTheme() {
  try {
    return normalizeTheme(localStorage.getItem(THEME_KEY) || "auto");
  } catch (err) {
    return "auto";
  }
}

function applyTheme(mode) {
  const theme = normalizeTheme(mode);
  const html = document.documentElement;
  if (theme === "auto") html.removeAttribute("data-theme");
  else html.dataset.theme = theme;
  try {
    localStorage.setItem(THEME_KEY, theme);
  } catch (err) {
    // Приватный режим без localStorage: тема всё равно применена.
  }
}

function resolvedDark() {
  const mode = currentTheme();
  if (mode === "dark") return true;
  if (mode === "light") return false;
  return window.matchMedia("(prefers-color-scheme: dark)").matches;
}

async function toggleTheme() {
  const next = resolvedDark() ? "light" : "dark";
  applyTheme(next);
  try {
    await api.action("set_theme", { mode: next });
  } catch (err) {
    showToast(`Тема не сохранена: ${err && err.message ? err.message : err}`, "warn");
  }
}

function showToast(text, kind) {
  if (!toast || !text) return;
  toast.textContent = text;
  toast.className = `toast toast--${kind || "info"}`;
  toast.hidden = false;
  window.clearTimeout(showToast.timer);
  showToast.timer = window.setTimeout(() => {
    toast.hidden = true;
  }, 3500);
}

// Адрес раздела: "#/vpn" и "#vpn" равнозначны, префикс "#/" снимается.
function routeId() {
  const raw = (location.hash || "").replace(/^#\/?/, "").trim().toLowerCase();
  return ROUTES.some((route) => route.id === raw) ? raw : "dashboard";
}

function renderRoute() {
  const id = routeId();
  const route = ROUTES.find((item) => item.id === id) || ROUTES[0];
  // #view общий для всех экранов: innerHTML снимает только дочерние узлы,
  // а обработчики на самом контейнере пережили бы уход и продублировались.
  if (mounted && typeof mounted.destroy === "function") mounted.destroy();
  mounted = null;
  root.innerHTML = "";
  mounted = route.view(root, { id: route.id });
  title.textContent = route.title;
  document.title = `${route.title} — Обходы`;
  for (const item of document.querySelectorAll(".nav__item")) {
    item.classList.toggle("is-active", item.dataset.view === route.id);
  }
  store.setView(route.id);
  if (mounted && mounted.update) mounted.update(store.getState());
}

async function loadConfigTheme() {
  if (configThemeApplied) return;
  configThemeApplied = true;
  try {
    const cfg = await api.call("get_config");
    if (cfg && cfg.theme_mode) applyTheme(cfg.theme_mode);
  } catch (err) {
    // Моста нет: остаёмся на локальной теме.
  }
}

window.addEventListener("hashchange", renderRoute);
window.addEventListener("bypass:theme", (event) => applyTheme(event.detail));
window.addEventListener("bypass:toast", (event) => {
  const payload = event.detail || {};
  showToast(payload.text, payload.kind);
});
document.addEventListener("bypass:error", (event) => {
  showToast(String(event.detail || "Действие не выполнено"), "error");
});

store.subscribe((state) => {
  if (mounted && mounted.update) mounted.update(state);
});

themeButton.addEventListener("click", toggleTheme);

applyTheme(currentTheme());
renderRoute();
store.start().then(loadConfigTheme);
