// Сборщик ошибок страницы: смоук и консоль видят причину, а не пустой экран.
window.__bypassErrors = [];
window.addEventListener("error", (event) => {
  window.__bypassErrors.push(String(event.message || event.error || "error"));
});
window.addEventListener("unhandledrejection", (event) => {
  const reason = event.reason;
  window.__bypassErrors.push(String((reason && reason.message) || reason));
});
