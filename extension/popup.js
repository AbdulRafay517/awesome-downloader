(() => {
  const api = globalThis.browser || chrome;
  const HEX = /^#[0-9a-f]{6}$/i;
  const root = document.documentElement.style;
  function apply(accent) {
    if (!accent || !HEX.test(accent.light || '') || !HEX.test(accent.dark || '')) return;
    root.setProperty('--win-accent-light', accent.light);
    root.setProperty('--win-accent-dark', accent.dark);
  }
  api.storage?.local?.get?.('accent')?.then(data => apply(data?.accent), () => {});
  api.storage?.onChanged?.addListener?.((changes, area) => {
    if (area === 'local' && changes.accent) apply(changes.accent.newValue);
  });
  try {
    api.runtime?.sendMessage?.({action: 'accent', refresh: true})?.then(res => apply(res?.accent), () => {});
  } catch {}
})();
