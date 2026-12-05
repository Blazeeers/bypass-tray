// Тонкая обёртка над мостом pywebview: window.pywebview.api.
// Никаких сетевых запросов: API появляется только после pywebviewready.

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

export async function call(name, ...args) {
  const api = await ready();
  const fn = api && api[name];
  if (typeof fn !== "function") {
    throw new Error(`api.${name} недоступен`);
  }
  return fn.apply(api, args);
}

export function action(name, args = {}) {
  return call("action", name, args);
}

export function snapshot() {
  return call("snapshot");
}
