(() => {
  const api = globalThis.browser || chrome;
  const HEX = /^#[0-9a-f]{6}$/i;
  const INTERCEPT_KEY = 'interceptDownloads';
  const root = document.documentElement.style;
  const toggle = document.getElementById('intercept-toggle');
  function apply(accent) {
    if (!accent || !HEX.test(accent.light || '') || !HEX.test(accent.dark || '')) return;
    root.setProperty('--win-accent-light', accent.light);
    root.setProperty('--win-accent-dark', accent.dark);
  }
  api.storage?.local?.get?.(['accent', INTERCEPT_KEY])?.then(data => {
    apply(data?.accent);
    if (toggle) toggle.checked = data?.[INTERCEPT_KEY] !== false;
  }, () => {});
  api.storage?.onChanged?.addListener?.((changes, area) => {
    if (area !== 'local') return;
    if (changes.accent) apply(changes.accent.newValue);
    if (toggle && INTERCEPT_KEY in changes) toggle.checked = changes[INTERCEPT_KEY].newValue !== false;
  });
  toggle?.addEventListener('change', () => {
    api.storage?.local?.set?.({[INTERCEPT_KEY]: toggle.checked})?.catch?.(() => {});
  });
  try {
    api.runtime?.sendMessage?.({action: 'accent', refresh: true})?.then(res => apply(res?.accent), () => {});
  } catch {}
})();
