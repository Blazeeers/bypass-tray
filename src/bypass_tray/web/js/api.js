// Тонкая обёртка над мостом pywebview: window.pywebview.api.
// Никаких сетевых запросов: API появляется только после pywebviewready.

// Таймауты: зависший бэкенд не должен оставлять экран в вечном скелетоне.
// Чтения короткие, действия — дольше (установка, перезапуск, UAC).
const READ_TIMEOUT_MS = 15000;
const ACTION_TIMEOUT_MS = 120000;

let apiReady = null;

export function ready() {
  if (apiReady) return apiReady;
  apiReady = new Promise((resolve) => {
    if (window.pywebview && window.pywebview.api) {
      resolve(window.pywebview.api);
      return;
    }
    window.addEventListener(
      "pywebviewready",
      () => resolve((window.pywebview && window.pywebview.api) || null),
      { once: true },
    );
  });
  return apiReady;
}

// Обещание с дедлайном: по истечении — ошибка, а не вечное ожидание.
function withTimeout(promise, name, ms) {
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => {
      reject(new Error(`api.${name}: нет ответа за ${Math.round(ms / 1000)} с`));
    }, ms);
    promise.then(
      (value) => {
        clearTimeout(timer);
        resolve(value);
      },
      (error) => {
        clearTimeout(timer);
        reject(error);
      },
    );
  });
}

async function invoke(name, args) {
  const api = await ready();
  const fn = api && api[name];
  if (typeof fn !== "function") {
    throw new Error(`api.${name} недоступен`);
  }
  return fn.apply(api, args);
}

export function call(name, ...args) {
  return withTimeout(invoke(name, args), name, READ_TIMEOUT_MS);
}

export function action(name, args = {}) {
  return withTimeout(invoke("action", [name, args]), "action", ACTION_TIMEOUT_MS);
}

export function snapshot() {
  return call("snapshot");
}
