// The Elf Cipher's cards, drawn the same on the children's wish page and in the workshop's preview: the story, the
// puzzle, the code (worked out by HQ: the page never gets the plain message) and the key to it.
window.CipherCard = (() => {
  const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const ABC = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ';
  const MORSE = ['.-', '-...', '-.-.', '-..', '.', '..-.', '--.', '....', '..', '.---', '-.-', '.-..', '--',
    '-.', '---', '.--.', '--.-', '.-.', '...', '-', '..-', '...-', '.--', '-..-', '-.--', '--..'];
  const KINDS = {
    Riddle: 'Riddle', Caesar: 'Caesar code', Morse: 'Morse code', Pigpen: 'Pigpen code', Numbers: 'Number code',
    Anagram: 'Anagram', Logic: 'Logic puzzle', Custom: 'Puzzle',
  };

  // The same tokens as HQ's CipherCodes.Pigpen: g0-g8 the grid's cells, x0-x3 the X's top, left, right and bottom,
  // with d for the dotted ones.
  const pigpenToken = i => i < 18 ? `g${i % 9}${i >= 9 ? 'd' : ''}` : `x${(i - 18) % 4}${i >= 22 ? 'd' : ''}`;

  function pigpen(token, label) {
    const dot = token.endsWith('d');
    let lines = '', dx = 20, dy = 20;
    if (token[0] === 'g') {
      const cell = +token[1], r = Math.floor(cell / 3), c = cell % 3;
      if (r > 0) lines += 'M6 6H34';
      if (r < 2) lines += 'M6 34H34';
      if (c > 0) lines += 'M6 6V34';
      if (c < 2) lines += 'M34 6V34';
    } else {
      [lines, dx, dy] = [['M6 8L20 32L34 8', 20, 16], ['M8 6L32 20L8 34', 16, 20],
        ['M32 6L8 20L32 34', 24, 20], ['M6 32L20 8L34 32', 20, 24]][+token[1]];
    }
    return `<svg class="pp" viewBox="0 0 40 40" role="img" aria-label="${esc(label || 'a pigpen symbol')}">` +
      `<path d="${lines}" fill="none" stroke="currentColor" stroke-width="3" stroke-linecap="round" stroke-linejoin="round"/>` +
      (dot ? `<circle cx="${dx}" cy="${dy}" r="3.2" fill="currentColor"/>` : '') + '</svg>';
  }

  const pigpenKey = () => '<div class="cc-key pp-key">' + [...ABC].map((l, i) =>
    `<span class="kk">${pigpen(pigpenToken(i), l)}<b>${l}</b></span>`).join('') + '</div>';

  const morseShow = code => code.replace(/\./g, '•').replace(/-/g, '–');
  const morseKey = () => '<div class="cc-key">' + [...ABC].map((l, i) =>
    `<span class="kk"><b>${l}</b> ${morseShow(MORSE[i])}</span>`).join('') + '</div>';
  const numbersKey = () => '<div class="cc-key">' + [...ABC].map((l, i) => `<span class="kk"><b>${l}</b> ${i + 1}</span>`).join('') + '</div>';
  const alphabet = () => '<div class="cc-abc" aria-label="The alphabet, for counting along">' + [...ABC].map(l => `<span>${l}</span>`).join('') + '</div>';

  // The code itself, by kind, and its key underneath (folded away on a small screen, so the code stays in view).
  function code(card) {
    switch (card.kind) {
      case 'Caesar':
        return `<p class="cc-how">Every letter has moved <b>${card.shift}</b> place${card.shift === 1 ? '' : 's'} forward along the alphabet. Move each one back!</p>` +
          `<p class="cc-code caesar">${esc(card.code)}</p>` + alphabet();
      case 'Morse':
        return `<p class="cc-how">Dots and dashes: each group is one letter, and a slash comes between words.</p>` +
          `<p class="cc-code morse">${(card.code || '').split(' / ').map(w =>
            `<span class="w">${w.split(' ').map(l => `<span class="l">${morseShow(l)}</span>`).join('')}</span>`).join('<span class="sep">/</span>')}</p>` +
          `<details class="cc-keybox" open><summary>The Morse key</summary>${morseKey()}</details>`;
      case 'Numbers':
        return `<p class="cc-how">Each number is a letter: A is 1, B is 2, all the way to Z, which is 26.</p>` +
          `<p class="cc-code numbers">${(card.code || '').split(' / ').map(w => `<span class="w">${esc(w)}</span>`).join('<span class="sep">/</span>')}</p>` +
          `<details class="cc-keybox"><summary>The number key</summary>${numbersKey()}</details>`;
      case 'Pigpen': {
        const words = [];
        let word = [];
        for (const t of card.pigpen || []) {
          if (t === '/') { words.push(word); word = []; } else word.push(t);
        }
        words.push(word);
        return `<p class="cc-how">Each shape is a letter. Find it in the pigpen key below.</p>` +
          `<p class="cc-code pigpen">${words.map(w => `<span class="w">${w.map(t => pigpen(t)).join('')}</span>`).join('')}</p>` +
          `<details class="cc-keybox" open><summary>The pigpen key</summary>${pigpenKey()}</details>`;
      }
      case 'Anagram':
        return `<p class="cc-how">These letters are all jumbled up. Put them back in the right order!</p>` +
          `<p class="cc-code tiles">${[...(card.code || '')].map(l => `<span>${esc(l)}</span>`).join('')}</p>`;
      default:
        return '';
    }
  }

  // The top of a card: its day, title, the elves' story, the puzzle and the code.
  function puzzle(card) {
    return `<p class="cc-day">Card ${card.day} · ${esc(card.date)} · ${esc(KINDS[card.kind] || card.kind)}</p>` +
      `<h3 class="cc-title">${esc(card.title || 'Untitled')}</h3>` +
      (card.story ? `<p class="cc-story">${esc(card.story)}</p>` : '') +
      (card.puzzle ? `<p class="cc-puzzle">${esc(card.puzzle)}</p>` : '') +
      code(card);
  }

  return { puzzle, pigpen, esc, kinds: KINDS };
})();
