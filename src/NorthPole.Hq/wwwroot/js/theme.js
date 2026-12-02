// The elves' pages in the light or in the dark: the phone's or laptop's own setting, until someone presses the moon in
// the top bar; from then on their choice, remembered on that phone or laptop. Loaded in the head, so that a dark page
// never flashes light first. The children's pages don't load it.
(() => {
  const key = 'elves.theme';
  const root = document.documentElement;
  const device = matchMedia('(prefers-color-scheme: dark)');
  const chosen = () => { try { return localStorage.getItem(key); } catch { return null; } };
  let button = null;

  function apply() {
    const dark = (chosen() ?? (device.matches ? 'dark' : 'light')) === 'dark';
    root.dataset.theme = dark ? 'dark' : 'light';
    if (button) {
      button.setAttribute('aria-pressed', String(dark));
      button.title = dark ? 'Dark mode is on' : 'Dark mode is off';
    }
  }
  apply();
  device.addEventListener('change', apply);

  document.addEventListener('DOMContentLoaded', () => {
    const top = document.querySelector('header.top');
    if (!top) return;
    button = document.createElement('button');
    button.type = 'button';
    button.className = 'theme-toggle';
    button.setAttribute('aria-label', 'Dark mode');
    button.innerHTML = '<svg viewBox="0 0 24 24" aria-hidden="true"><path fill="currentColor" d="M20.4 14.6A8.5 8.5 0 0 1 9.4 3.6a8.5 8.5 0 1 0 11 11Z"/></svg>';
    button.addEventListener('click', () => {
      try { localStorage.setItem(key, root.dataset.theme === 'dark' ? 'light' : 'dark'); } catch { }
      apply();
    });
    top.append(button);
    apply();
  });
})();
