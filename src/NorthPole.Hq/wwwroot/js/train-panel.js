// The mail train panel, shared by the elves' workshop (/elves) and the train driver's page (/D/{code}): the hub's link and
// battery, the Listen for the train switch, and the driver's Forward, Reverse, Stop, speed and lights. Each page passes its own
// API, and the panel's buttons say what they do with data-cmd (a train command) or data-drive ("forward" or "reverse",
// at the slider's speed).
(() => {
  // The signal box publishes every 10 s and on every change; a state older than this means it has gone quiet.
  const QuietAfterMs = 30000;
  const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const hms = ms => {
    const t = Math.max(0, Math.floor(ms / 1000));
    return `${Math.floor(t / 3600)}:${String(Math.floor(t / 60) % 60).padStart(2, '0')}:${String(t % 60).padStart(2, '0')}`;
  };
  const ago = ms => { const t = Math.max(0, Math.round(ms / 1000)); return t < 90 ? `${t} s` : `${Math.round(t / 60)} min`; };

  // Every dial's track fills up to its handle (site.css draws it from --fill). Kept up as it moves, and every half second
  // for the values the pages set themselves.
  const fill = r => r.style.setProperty('--fill', `${(r.value - r.min) / ((r.max - r.min) || 1) * 100}%`);
  const fillAll = () => document.querySelectorAll('.speed input[type="range"]').forEach(fill);
  document.addEventListener('input', e => { if (e.target.matches?.('.speed input[type="range"]')) fill(e.target); });
  setInterval(fillAll, 500);
  fillAll();

  // A connection timer and an "updated N s ago", measured on the Pi's clock at fetch time and counted on from there, so
  // the phone's clock doesn't matter. The ids are looked up each second, since the panels redraw them.
  function clock() {
    let c = null;
    const tick = () => {
      if (!c) return;
      const since = performance.now() - c.fetched;
      const up = document.getElementById(c.uptimeId), heard = document.getElementById(c.heardId);
      if (c.connected != null && up) up.textContent = hms(c.connected + since);
      if (heard) {
        const age = c.heard + since;
        heard.textContent = ago(age);
        heard.parentElement.classList.toggle('stale', age > QuietAfterMs);
      }
    };
    setInterval(tick, 1000);
    return { set(next) { c = next ? { fetched: performance.now(), ...next } : null; tick(); } };
  }

  // api(path, options) fetches under the page's API base; onCommand runs after a button's command; onError gets failures.
  function trainPanel({ root, api, onCommand = () => {}, onError = e => console.error(e) }) {
    const $ = id => document.getElementById(id);
    const timer = clock();
    const hasTestRun = !!root.querySelector('#testRunToggle');
    let state = null;
    let lightsHeldUntil = 0, listenHeldUntil = 0;

    function render(t) {
      const s = t.state;
      const now = Date.parse(t.now);
      const quiet = s && now - Date.parse(s.at) > QuietAfterMs;
      renderDriver(t.mqttConnected && !quiet ? s : null, t.sleep, t.listen);
      timer.set(null);
      if (!t.mqttConnected) { $('trainStatus').innerHTML = '<span class="pill bad">MQTT offline</span>'; return; }
      if (!s) { $('trainStatus').innerHTML = '<span class="pill bad">Signal box not seen yet</span>'; return; }
      const awake = s.hubConnected && !quiet;
      const low = s.batteryPercent != null && s.batteryPercent < s.lowBatteryPercent;
      const battery = (s.batteryPercent == null ? '?' : s.batteryPercent + '%') + (s.batteryVolts == null ? '' : ` · ${s.batteryVolts.toFixed(1)} V`);
      const doing = s.busy ? (s.resetting ? 'Going back to the mailbox' : s.idleTrip ? 'Out for a spin' : s.testRun ? 'On a test run' : 'On a mail run') : s.speed > 0 ? `Forward at ${s.speed}` : s.speed < 0 ? `Reverse at ${-s.speed}` : 'Waiting';
      // Where the signal box last knew the train to be (an older signal box doesn't say).
      const where = { Home: 'At the mailbox', NorthPole: 'At the North Pole', Unknown: 'Somewhere on the line' }[s.position];
      const link = quiet ? '<span class="pill bad">Signal box quiet</span>'
        : awake ? '<span class="pill ok">Connected <span id="uptime"></span></span>'
        : s.listening ? (s.asleep ? '<span class="pill">Standby: switched off</span>' : '<span class="pill">Listening for the train</span>')
        : s.asleep ? '<span class="pill">Asleep</span>'
        : '<span class="pill">Not listening</span>';
      const sleepsIn = awake && s.sleepAt ? Math.max(1, Math.ceil((Date.parse(s.sleepAt) - now) / 60000)) : null;
      const dry = s.dryRun && !quiet;
      // Sleep mode: HQ says until when, or all day (24h); the signal box says it's done.
      const sleeping = !quiet && (s.sleeping || t.sleep?.asleep);
      const allDay = !!t.sleep?.allDay;
      const until = allDay ? ' all day' : t.sleep?.until ? ` until ${esc(t.sleep.until)}` : '';
      // Kept connected through the night (the switch under Power and night), or let go.
      const kept = !!t.sleep?.keepTrain;
      const hint = quiet ? ''
        : sleeping ? `The North Pole is asleep${until}: ` +
          (kept ? (awake ? 'the train stays connected and stopped, ready for the morning'
              : s.listening ? 'the train is kept connected, but its hub is off just now: press its green button'
              : 'the train is kept connected, but Listen for the train is off')
            : 'the hub is let go, the Bluetooth radio is off') +
          (allDay ? ', the board says so, and letters wait until it wakes.' : ', the board says when it wakes, and letters wait for the morning.') +
          (hasTestRun ? ` Turn sleep mode${allDay ? ' or its 24h switch' : ''} off under Power and night to wake it now.` : '')
        // The dry run: a pretend train, the real station, and a grown-up playing the sensors.
        : dry ? (awake ? 'The train is pretend; the flag, signal and station board are real. Play the sensors within 60 s ' +
            'each: your hand at the North Pole sensor, then the magnet at the mailbox contact for home.' +
            (sleepsIn ? ` The pretend train sleeps in about ${sleepsIn} min if nothing happens.` : '')
          : s.listening ? 'The pretend train answers in a few seconds.'
          : 'Switch on Listen for the train to bring the pretend train back.')
        : awake ? (sleepsIn ? `Sleeps in about ${sleepsIn} min if nothing happens, to save its batteries.` : '')
        // A flashing hub is already waiting to be found; another press of its button would switch it off.
        : s.listening && s.asleep ? `Switched off after ${s.idleMinutes} min with nothing happening, to save its batteries. ` +
          "Press the hub's green button: it connects by itself."
        : s.listening ? 'If the light on the train\'s hub isn\'t flashing, press its green button.'
        : s.asleep ? `It went to sleep after ${s.idleMinutes} min with nothing happening, to save its batteries. ` +
          'Switch on Listen for the train to wake it, and press the hub\'s green button if its light is off.'
        : 'Listen for the train is off, so the Pi isn\'t looking for it. Switch it on, and press the hub\'s green button ' +
          'if its light isn\'t flashing.';
      // The pills wrap as a row of their own, with room between the rows.
      const pills = [
        ...(sleeping ? [`<span class="pill warn">Sleep mode${until}</span>`] : []),
        ...(dry ? ['<span class="pill warn">Dry run: pretend train</span>'] : []),
        ...(s.driving && !quiet ? ['<span class="pill warn">Driving</span>'] : []),
        ...(s.lowPowerSince && awake && !sleeping ? ['<span class="pill">Low power</span>'] : []),
        sleeping && !kept ? '<span class="pill">Hub let go</span>' : link,
        `<span class="pill ${low ? 'bad' : ''}">Battery ${esc(battery)}</span>`,
        `<span class="pill">${esc(doing)}</span>`,
        ...(where && !s.busy ? [`<span class="pill${s.position === 'Unknown' ? ' warn' : ''}">${esc(where)}</span>`] : []),
      ];
      $('trainStatus').innerHTML = `<div class="pills">${pills.join('')}</div>` +
        (hint ? `<div class="muted" style="margin-top:6px">${hint}</div>` : '') +
        (low && awake ? `<div class="muted" style="margin-top:6px">Below ${s.lowBatteryPercent}% the train stays put: letters ` +
          `go as pretend runs${hasTestRun ? ', and a test run won\'t start' : ''}.</div>` : '') +
        (!awake && !quiet && !dry && !sleeping ? '<div class="muted" style="margin-top:6px">Letters still go meanwhile, as pretend runs: ' +
          'the flag, the signal, the board and the train\'s sounds, with the train left where it is.</div>' : '') +
        `<div class="muted" style="margin-top:6px">Train: ${esc(s.trainMode)} · Track: ${esc(s.tracksideMode)} · ` +
        `<span>updated <span id="heard"></span> ago</span></div>`;
      timer.set({
        uptimeId: 'uptime',
        heardId: 'heard',
        heard: now - Date.parse(s.at),
        connected: awake && s.connectedSince ? now - Date.parse(s.connectedSince) : null,
      });
    }

    // Besides the post, the train does three things: a test run, a dry run and driving. Each waits for the others to
    // end, and none starts in the middle of a run. Stop is a brake, and always works while the train is connected.
    function renderDriver(s, sleep, listenSaved) {
      state = s;
      const sleeping = !!(s?.sleeping || sleep?.asleep);
      const rests = sleep?.allDay ? "the train rests until it's switched off" : 'the train rests until the morning';
      const awake = !!s?.hubConnected && !sleeping;
      const busy = !!s?.busy, testing = !!s?.testRun, dry = !!s?.dryRun, driving = !!s?.driving;
      const canDrive = awake && driving && !busy;
      const slider = $('speed');
      const max = s?.maxSpeed || 70; // an older signal box doesn't say: its default cap
      slider.max = max;
      $('speedMax').textContent = max;
      if (s?.speed && !busy && document.activeElement !== slider) slider.value = Math.abs(s.speed);
      if (+slider.value > max) slider.value = max;
      $('speedOut').textContent = slider.value;
      slider.disabled = !canDrive;
      root.querySelectorAll('[data-drive]').forEach(b => b.disabled = !canDrive);
      // The lights switch: on while the headlights are lit at all (they rest at 30% between runs), and only the train
      // driver's. Just after a flick, the switch keeps its new place until the signal box has caught up.
      const lights = $('lightsSwitch');
      if (lights) {
        lights.disabled = !canDrive;
        if (s?.lights != null && performance.now() > lightsHeldUntil) lights.checked = s.lights > 0;
        $('lightsHint').textContent = !awake ? 'the train\'s headlights'
          : !canDrive ? 'Start driving to switch them' : lights.checked ? 'On' : 'Off';
      }
      root.querySelectorAll('.driver [data-cmd="Stop"]').forEach(b => b.disabled = !awake);
      // Listen for the train: on while the signal box looks for the hub or has it. Asleep, or with the signal box away,
      // the switch as saved in HQ. Just after a flick it keeps its new place until the signal box has caught up.
      const listen = $('listenSwitch');
      if (listen) {
        if (performance.now() > listenHeldUntil)
          listen.checked = s && !sleeping ? !!(s.listening || s.hubConnected) : listenSaved !== false;
        listen.disabled = !s || sleeping;
        $('listenHint').textContent = !s ? 'The signal box isn\'t answering'
          : sleeping ? `Sleep mode: ${rests}`
          : !listen.checked ? 'Off: the Pi isn\'t looking for the train'
          : awake ? 'On: the train is connected'
          : s.asleep ? 'On: the train is switched off, and its green button wakes it'
          : 'On: press the hub\'s green button';
      }
      // Start driving, or Stop driving while the train driver has it.
      const drive = $('driveToggle');
      if (drive) {
        drive.textContent = driving ? 'Stop driving' : 'Start driving';
        drive.dataset.cmd = driving ? 'DrivingOff' : 'DrivingOn';
        drive.classList.toggle('go', !driving);
        drive.disabled = !s || (!driving && (!awake || busy || dry));
      }
      // Start test run, or Stop test run while one goes round (the workshop only). A letter's run isn't a test run: the
      // driver's Stop ends that one.
      const test = $('testRunToggle');
      if (test) {
        test.textContent = testing ? 'Stop test run' : 'Start test run';
        test.dataset.cmd = testing ? 'Stop' : 'TestRun';
        test.classList.toggle('go', !testing);
        test.disabled = !s || (!testing && (!awake || busy || dry || driving));
      }
      // Start dry run, or Stop dry run while one is on (the workshop only), never in the middle of a run.
      const dryStart = $('dryRunStart'), dryStop = $('dryRunStop');
      if (dryStart && dryStop) {
        dryStart.hidden = dry;
        dryStop.hidden = !dry;
        dryStart.disabled = !s || busy || driving || sleeping;
        dryStop.disabled = !s || busy;
      }
      $('driverNote').textContent = !s ? 'The signal box isn\'t answering.'
        : sleeping ? `Sleep mode: ${rests}.`
        : !awake ? (s.listening ? 'Press the hub\'s green button first.' : 'Switch on Listen for the train first.')
        : dry ? 'A dry run is on: stop it to drive.'
        : testing ? 'A test run is going round: stop it to drive.'
        : busy && s.resetting ? 'The train is going back to the mailbox.'
        : busy && s.idleTrip ? 'The train is out for a spin. Stop brakes and ends it.'
        : busy ? 'On a mail run. Stop brakes and ends it, and Rudolph takes the letter.'
        : !driving ? 'Press Start driving to take the controls.' : '';
    }

    async function send(command, query = '') {
      await api('/train/' + command + query, { method: 'POST' });
      setTimeout(onCommand, 700);
    }

    root.addEventListener('click', async e => {
      const b = e.target.closest('button');
      if (!b || !root.contains(b)) return;
      try {
        if (b.dataset.cmd) await send(b.dataset.cmd);
        else if (b.dataset.drive) {
          const speed = +$('speed').value;
          if (speed === 0) $('driverNote').textContent = 'Set a speed above 0 first.';
          else await send('Drive', '?speed=' + (b.dataset.drive === 'reverse' ? -speed : speed));
        }
      } catch (err) { onError(err); }
    });

    // The lights switch sends Lights on or Lights off; if that fails it goes back.
    $('lightsSwitch')?.addEventListener('change', async e => {
      const on = e.target.checked;
      lightsHeldUntil = performance.now() + 4000;
      $('lightsHint').textContent = on ? 'On' : 'Off';
      try { await send(on ? 'LightsOn' : 'LightsOff'); }
      catch (err) { e.target.checked = !on; lightsHeldUntil = 0; onError(err); }
    });

    // Listen for the train sends Connect or Disconnect, which HQ keeps as the switch; if that fails it goes back. Off in
    // the middle of a run stops the run, as a brake would, so it asks first.
    $('listenSwitch')?.addEventListener('change', async e => {
      const on = e.target.checked;
      if (!on && state?.busy && !confirm('The train is on a run. Switch off listening and stop it there?')) {
        e.target.checked = true;
        return;
      }
      listenHeldUntil = performance.now() + 4000;
      $('listenHint').textContent = on ? 'On: looking for the train' : 'Off: the Pi isn\'t looking for the train';
      try { await send(on ? 'Connect' : 'Disconnect'); }
      catch (err) { e.target.checked = !on; listenHeldUntil = 0; onError(err); }
    });

    // While the train moves, letting go of the slider changes its speed the way it's going; standing still, Forward or
    // Reverse sends it.
    $('speed').addEventListener('input', e => { $('speedOut').textContent = e.target.value; });
    $('speed').addEventListener('change', async e => {
      if (!state?.speed || state.busy) return;
      try { await send('Drive', '?speed=' + Math.sign(state.speed) * +e.target.value); } catch (err) { onError(err); }
    });

    return { render };
  }

  window.NorthPole = { clock, trainPanel };
})();
