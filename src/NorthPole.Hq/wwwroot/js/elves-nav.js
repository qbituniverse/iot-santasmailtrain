// The elves' pages: shows what belongs to the optional jobs ([data-cipher]: the Elf Cipher's menu link and its idle
// surprise) only while that job is switched on in the settings, and on the cipher's own page says when it's resting.
(() => {
  fetch('/api/features').then(r => r.ok ? r.json() : null).then(f => {
    if (!f) return;
    document.querySelectorAll('[data-cipher]').forEach(el => { el.hidden = !f.cipher; });
    const resting = document.getElementById('cipherResting');
    if (resting) resting.hidden = !!f.cipher;
  }).catch(() => {});
})();
