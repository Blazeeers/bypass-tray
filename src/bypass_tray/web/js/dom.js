// Мелкие помощники DOM: экранирование, иконки, время, тосты.

const ICON_PATHS = {
  alert: '<circle cx="12" cy="12" r="10"/><line x1="12" y1="8" x2="12" y2="12"/><line x1="12" y1="16" x2="12.01" y2="16"/>',
  warn: '<path d="m21.73 18-8-14a2 2 0 0 0-3.48 0l-8 14A2 2 0 0 0 4 21h16a2 2 0 0 0 1.73-3z"/><line x1="12" y1="9" x2="12" y2="13"/><line x1="12" y1="17" x2="12.01" y2="17"/>',
  info: '<circle cx="12" cy="12" r="10"/><line x1="12" y1="16" x2="12" y2="12"/><line x1="12" y1="8" x2="12.01" y2="8"/>',
  check: '<path d="M20 6 9 17l-5-5"/>',
  x: '<path d="M18 6 6 18"/><path d="m6 6 12 12"/>',
  refresh: '<path d="M21 12a9 9 0 1 1-2.64-6.36"/><polyline points="21 3 21 9 15 9"/>',
  search: '<circle cx="11" cy="11" r="8"/><line x1="21" y1="21" x2="16.65" y2="16.65"/>',
  chevron: '<polyline points="9 18 15 12 9 6"/>',
  shield: '<path d="M20 13c0 5-3.5 7.5-8 9-4.5-1.5-8-4-8-9V6l8-3 8 3z"/>',
  globe: '<circle cx="12" cy="12" r="10"/><line x1="2" y1="12" x2="22" y2="12"/><path d="M12 2a15.3 15.3 0 0 1 4 10 15.3 15.3 0 0 1-4 10 15.3 15.3 0 0 1-4-10 15.3 15.3 0 0 1 4-10z"/>',
  route: '<circle cx="6" cy="19" r="3"/><path d="M9 19h8.5a3.5 3.5 0 0 0 0-7h-11a3.5 3.5 0 0 1 0-7H15"/><circle cx="18" cy="5" r="3"/>',
  zap: '<polygon points="13 2 3 14 12 14 11 22 21 10 12 10 13 2"/>',
  lock: '<rect width="18" height="11" x="3" y="11" rx="2" ry="2"/><path d="M7 11V7a5 5 0 0 1 10 0v4"/>',
  arrow: '<line x1="5" y1="12" x2="19" y2="12"/><polyline points="12 5 19 12 12 19"/>',
  send: '<path d="m22 2-7 20-4-9-9-4Z"/><path d="M22 2 11 13"/>',
};

export function esc(value) {
  if (value === null || value === undefined) return "";
  return String(value)
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;")
    .replaceAll("'", "&#39;");
}

export function icon(name, cls = "icon") {
  const body = ICON_PATHS[name] || ICON_PATHS.info;
  return `<svg class="${cls}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${body}</svg>`;
}

export function timeText(epochSeconds) {
  const value = Number(epochSeconds) || 0;
  if (!value) return "";
  const date = new Date(value * 1000);
  return date.toLocaleTimeString("ru-RU", {
    hour: "2-digit",
    minute: "2-digit",
    second: "2-digit",
  });
}

export function latencyText(latency) {
  const value = Number(latency);
  if (!Number.isFinite(value) || value < 0) return "";
  return `${Math.round(value)} мс`;
}

function startOfDay(date) {
  return new Date(date.getFullYear(), date.getMonth(), date.getDate()).getTime();
}

// «сегодня, 18:12» / «вчера, 09:40» / «04.12, 18:12» — без библиотек.
export function relativeTime(epochSeconds) {
  const value = Number(epochSeconds) || 0;
  if (!value) return "";
  const date = new Date(value * 1000);
  const now = new Date();
  const clock = date.toLocaleTimeString("ru-RU", {
    hour: "2-digit",
    minute: "2-digit",
  });
  const days = Math.round((startOfDay(now) - startOfDay(date)) / 86400000);
  if (days === 0) return `сегодня, ${clock}`;
  if (days === 1) return `вчера, ${clock}`;
  const sameYear = date.getFullYear() === now.getFullYear();
  const day = date.toLocaleDateString(
    "ru-RU",
    sameYear
      ? { day: "2-digit", month: "2-digit" }
      : { day: "2-digit", month: "2-digit", year: "numeric" },
  );
  return `${day}, ${clock}`;
}

export function fullTime(epochSeconds) {
  const value = Number(epochSeconds) || 0;
  if (!value) return "";
  return new Date(value * 1000).toLocaleString("ru-RU");
}

// Все ошибки фронтенда идут одним тостом, а не в консоль.
export function notify(text, kind = "info") {
  if (!text) return;
  window.dispatchEvent(
    new CustomEvent("bypass:toast", { detail: { text: String(text), kind } }),
  );
}

export function failure(err, prefix = "Не получилось") {
  const message = err && err.message ? err.message : String(err);
  notify(`${prefix}: ${message}`, "error");
}

export function percentText(percent) {
  const value = Number(percent);
  return Number.isFinite(value) ? `${Math.max(0, Math.min(100, Math.round(value)))}%` : "";
}

// Модальное подтверждение на нативном <dialog>: Escape и клик по фону — отмена.
// Возвращает Promise<boolean>, чтобы действие выполнялось только после ответа.
// marker — метка на диалоге: по ней dismissDialogs закрывает только «свои».
export function confirmAction({
  title = "Подтверждение",
  text = "",
  confirmLabel = "Подтвердить",
  cancelLabel = "Отмена",
  danger = false,
  marker = "",
} = {}) {
  return new Promise((resolve) => {
    const dialog = document.createElement("dialog");
    dialog.className = "dialog";
    if (marker) dialog.dataset.marker = marker;
    dialog.innerHTML = `
      <form method="dialog" class="dialog__form">
        <h2 class="dialog__title">${esc(title)}</h2>
        ${text ? `<p class="dialog__text">${esc(text)}</p>` : ""}
        <div class="dialog__actions">
          <button class="button" type="submit" value="cancel">${esc(cancelLabel)}</button>
          <button class="button ${danger ? "button--danger" : "button--primary"}"
                  type="submit" value="confirm">${esc(confirmLabel)}</button>
        </div>
      </form>`;
    if (typeof dialog.showModal !== "function") {
      resolve(window.confirm(text ? `${title}\n\n${text}` : title));
      return;
    }
    dialog.addEventListener("click", (event) => {
      // Клик по затемнённому фону приходит с target === dialog.
      if (event.target === dialog) dialog.close("cancel");
    });
    dialog.addEventListener("close", () => {
      const answer = dialog.returnValue === "confirm";
      dialog.remove();
      resolve(answer);
    });
    document.body.append(dialog);
    dialog.showModal();
  });
}

// Закрыть открытые модалки (Python мог отменить подтверждение по таймауту:
// висящий вопрос без ответа хуже, чем закрытый). Пустой marker — все диалоги.
export function dismissDialogs(marker = "") {
  const selector = marker
    ? `dialog.dialog[data-marker="${marker}"]`
    : "dialog.dialog";
  document.querySelectorAll(selector).forEach((dialog) => {
    try {
      dialog.close("cancel");
    } catch (err) {
      dialog.remove();
    }
  });
}
