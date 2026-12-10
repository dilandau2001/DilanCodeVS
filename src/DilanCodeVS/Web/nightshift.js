// Night shift: a list of tasks that Dilan does one after another, each in its own conversation in Unattended mode (it never
// asks), while the user is away. At the end a report says what each one did: the files it changed, whether it ended well, its
// answer, and what it left for the user; each task can be opened or undone on its own.
(() => {
  const ui = window.claudeUi;
  if (!ui) return;
  const { el, button, addCard, send, note, markdown, fileName } = ui;

  // How each task is asked: alone, verified, and with a summary the report can show.
  const Brief =
    '\n\n[Night shift: the user is away and will read your final answer in a report. Work alone and finish the task. When done, ' +
    'build and run the tests involved, and end with a short summary: what you changed and why, whether it builds and the tests pass, ' +
    'and anything you left for the user (with the exact steps).]';

  let shift = null;
  // A task that takes longer is stopped and the queue goes on (a weaker model can go round in circles for an hour).
  const TaskLimitMs = { night: 40 * 60000, fix: 20 * 60000 };

  /** One task per line; list marks and numbers at the start are left out. */
  function parse(text) {
    return text.split(/\r?\n/).map(line => line.replace(/^\s*(?:[-*•]|\d+[.)])\s*/, '').trim()).filter(Boolean);
  }

  function open() {
    const home = ui.newTab();
    ui.setTitle(home, '🌙 Night shift');
    const view = addCard(home, '🌙 Night shift');
    view.card.classList.add('nightshift');
    view.card.appendChild(el('small', '',
      'One task per line. Dilan does them one after another, each in its own conversation in Unattended mode: it edits, runs ' +
      'commands, builds and tests without asking, and leaves for you only what cannot be undone. When it ends you get a report, ' +
      'and each task can be undone on its own.'));
    const box = el('textarea');
    box.rows = 7;
    box.placeholder = 'Fix the failing tests of ReturnsTests\nAdd tests for Refunds.For\nUpdate Newtonsoft.Json to the latest 13.x and fix the build';
    view.card.appendChild(box);
    view.button('Start', () => {
      const tasks = parse(box.value);
      if (!tasks.length) { box.focus(); return; }
      view.card.remove();
      start(tasks, home);
    }, true);
    view.button('Cancel', () => view.card.remove());
    view.show();
    box.focus();
  }

  /**
   * tasks: texts, or { text (what the report shows), prompt (what is asked), filter (only these tests are checked) }.
   * options.fix: fixing failing tests in groups (in the mode of the tab, in rounds) instead of a night shift.
   */
  function start(tasks, home, options = {}) {
    if (shift && shift.running) { note(ui.current(), 'A queue of tasks is already running: stop it first.'); return; }
    const label = options.fix ? '🧪 Fix failing tests' + (options.round > 1 ? ' (round ' + options.round + ')' : '') : '🌙 Night shift';
    home = home || (() => { const tab = ui.newTab(); ui.setTitle(tab, label); return tab; })();
    shift = {
      home, label, running: true, started: Date.now(), fix: !!options.fix, filter: options.filter || null, round: options.round || 1, failedBefore: options.failed || 0,
      mode: options.mode || 'unattended',
      tasks: tasks.map(t => typeof t === 'string' ? { text: t, prompt: t + Brief, status: 'pending' } : Object.assign({ status: 'pending' }, t)),
    };
    progress();
    next();
  }

  function next() {
    if (!shift || !shift.running) return;
    const task = shift.tasks.find(t => t.status === 'pending');
    if (!task) { finish(); return; }
    // Groups of failing tests often share a cause: one fixed by an earlier group is not given to the model again.
    if (shift.fix && task.filter && !task.prechecked && shift.tasks.indexOf(task) > 0) {
      task.prechecked = true;
      task.status = 'prechecking';
      progress();
      send('verify', { tab: shift.home.id, id: 'pre:' + task.filter, filter: task.filter });
      return;
    }
    // A conversation of its own for each task: a clean context, whatever the earlier ones filled.
    const tab = ui.newTab();
    tab.mode = shift.mode;
    ui.$('mode').value = shift.mode;
    send('setMode', { tab: tab.id, mode: shift.mode });
    task.tab = tab;
    task.status = 'running';
    task.started = Date.now();
    task.messageId = ui.ask(tab, task.prompt, [], true);
    ui.setTitle(tab, (shift.fix ? '🧪 ' : '🌙 ') + task.text);
    const limit = shift.fix ? TaskLimitMs.fix : TaskLimitMs.night;
    task.timer = setTimeout(() => {
      if (task.status !== 'running') return;
      task.timedOut = duration(limit);
      send('stop', { tab: tab.id });
      // If the stop never ends the turn, the queue goes on anyway.
      setTimeout(() => { if (task.status === 'running') endTask(task, { is_error: true, result: 'Stopped: it took more than ' + task.timedOut + '.' }, null); }, 30000);
    }, limit);
    progress();
  }

  // The turn of a task ended: what it changed and what it said, then the next one.
  ui.onTurnEnd((tab, message, turn) => {
    if (!shift || !shift.running) return;
    const task = shift.tasks.find(t => t.tab === tab && t.status === 'running');
    if (task) endTask(task, message, turn);
  });

  function endTask(task, message, turn) {
    const tab = task.tab;
    clearTimeout(task.timer);
    task.ms = Date.now() - task.started;
    task.status = message.is_error ? 'failed' : 'done';
    task.error = message.is_error ? (message.result || message.subtype || 'error') : null;
    if (task.timedOut) task.error = 'Stopped by Dilan: it took more than ' + task.timedOut + '.';
    task.files = turn ? [...turn.files].map(([path, file]) => ({ path, add: file.add, del: file.del })) : [];
    const answers = tab.log.querySelectorAll('.msg.answer');
    task.answer = message.result || (answers.length ? answers[answers.length - 1].textContent : '');
    task.note = message.dilan_note || null;
    // What the model says is not proof: Dilan builds and runs the tests itself (no model requests) before the next task.
    task.status = task.status === 'done' ? 'checking' : task.status;
    progress();
    send('verify', { tab: shift.home.id, id: task.messageId, filter: task.filter });
  }

  ui.handlers.verified = m => {
    const pre = shift?.tasks.find(t => t.status === 'prechecking' && 'pre:' + t.filter === m.id);
    if (pre) {
      // Already passing: fixed by an earlier group. Otherwise it goes to the model as planned.
      if (m.ok) { pre.status = 'already'; pre.verified = { ok: true, text: 'Already passed before its turn (fixed by an earlier group). ' + m.text }; }
      else pre.status = 'pending';
      progress();
      if (shift.running) setTimeout(next, 300);
      return;
    }
    const task = shift?.tasks.find(t => t.messageId === m.id);
    if (!task) return;
    task.verified = { ok: !!m.ok, text: m.text };
    if (task.status === 'checking') task.status = m.ok ? 'done' : 'unverified';
    progress();
    if (shift.running) setTimeout(next, 500);
  };

  function stop() {
    if (!shift || !shift.running) return;
    const running = shift.tasks.find(t => t.status === 'running' || t.status === 'checking');
    if (running) { clearTimeout(running.timer); send('stop', { tab: running.tab.id }); running.status = 'stopped'; }
    for (const task of shift.tasks) if (task.status === 'prechecking') task.status = 'skipped';
    for (const task of shift.tasks) if (task.status === 'pending') task.status = 'skipped';
    shift.stopped = true;
    finish();
  }

  const Icon = { pending: '⏳', prechecking: '🔎', already: '✅', running: '▶', checking: '🔎', done: '✅', unverified: '⚠️', failed: '❌', stopped: '⏹', skipped: '⏭' };
  const duration = ms => ms >= 60000 ? Math.round(ms / 60000) + ' min' : Math.round(ms / 1000) + ' s';

  /** The card in the night shift tab: where it is, while it runs. */
  function progress() {
    shift.card?.remove();
    const view = addCard(shift.home, shift.label + ': ' + shift.tasks.filter(t => !['pending', 'prechecking', 'running', 'checking'].includes(t.status)).length + ' of ' + shift.tasks.length + ' done');
    for (const task of shift.tasks) {
      const row = el('div', 'nsRow');
      row.append(Icon[task.status] + ' ', el('span', '', task.text));
      if (task.ms) row.appendChild(el('small', '', ' · ' + duration(task.ms)));
      if (task.tab) { const go = el('a', 'goto', ' ↗'); go.href = '#'; go.title = 'Open its conversation'; go.onclick = e => { e.preventDefault(); ui.select(task.tab); }; row.appendChild(go); }
      view.card.appendChild(row);
    }
    if (shift.running) view.button('Stop', stop);
    shift.card = view.show();
  }

  function finish() {
    shift.running = false;
    shift.ended = Date.now();
    shift.card?.remove();
    report();
    ui.select(shift.home);
    // Fixing tests: Dilan runs them again and, if some still fail and this round fixed some, starts another round.
    if (shift.fix) { if (!shift.stopped) send('fixFailingTests', { tab: shift.home.id, round: shift.round + 1, previous: shift.failedBefore, mode: shift.mode, filter: shift.filter }); return; }
    // The report opens in the editor too: it is the first thing the user sees when coming back.
    send('openText', { tab: shift.home.id, name: 'night-shift-' + new Date().toISOString().slice(0, 16).replace(/[:T]/g, '') + '.md', text: markdownReport() });
    ui.select(shift.home);
  }

  function report() {
    const done = shift.tasks.filter(t => t.status === 'done' || t.status === 'already').length, unverified = shift.tasks.filter(t => t.status === 'unverified').length;
    const files = shift.tasks.reduce((n, t) => n + (t.files?.length || 0), 0);
    const view = addCard(shift.home, `${shift.label} report: ${done} of ${shift.tasks.length} ${shift.fix ? 'groups fixed' : 'tasks done'}${unverified ? `, ${unverified} ended without passing the check` : ''}, ${files} file(s) changed, ${duration(shift.ended - shift.started)}`);
    view.card.classList.add('nightshift');
    for (const task of shift.tasks) {
      const block = el('div', 'nsTask');
      block.appendChild(el('strong', '', Icon[task.status] + ' ' + task.text + (task.ms ? ' · ' + duration(task.ms) : '')));
      if (task.error) block.appendChild(el('div', 'msg error', task.error));
      if (task.verified) block.appendChild(el('div', task.verified.ok ? 'nsVerified' : 'msg error', 'Checked by Dilan: ' + task.verified.text));
      if (task.note) block.appendChild(el('small', '', task.note));
      for (const file of task.files || []) {
        const row = el('div'), link = el('a', '', fileName(file.path));
        link.title = file.path;
        link.href = '#';
        link.onclick = e => { e.preventDefault(); send('openFile', { path: file.path, line: 0 }); };
        row.append(link, el('span', 'add', ' +' + file.add), el('span', 'del', ' −' + file.del));
        block.appendChild(row);
      }
      if (task.answer) { const answer = el('div', 'msg answer'); answer.innerHTML = markdown(task.answer.length > 1500 ? task.answer.slice(0, 1500) + '…' : task.answer); block.appendChild(answer); }
      const actions = el('div', 'actions');
      if (task.tab) actions.appendChild(button('Open its conversation', () => ui.select(task.tab)));
      // Undo shows first what it would undo, in the task's own conversation.
      if (task.tab && task.files?.length) actions.appendChild(button('Undo its changes…', () => { ui.select(task.tab); send('rewind', { tab: task.tab.id, messageId: task.messageId, dryRun: true }); }));
      block.appendChild(actions);
      view.card.appendChild(block);
    }
    view.button('Open the report', () => send('openText', { tab: shift.home.id, name: 'night-shift.md', text: markdownReport() }));
    view.show();
  }

  function markdownReport() {
    const lines = [`# Night shift ${new Date(shift.started).toLocaleString()}`, '',
      `${shift.tasks.filter(t => t.status === 'done' || t.status === 'already').length} of ${shift.tasks.length} tasks done in ${duration((shift.ended || Date.now()) - shift.started)}.`, ''];
    for (const task of shift.tasks) {
      lines.push(`## ${Icon[task.status]} ${task.text}`, '');
      if (task.status === 'unverified') lines.push('> The agent ended, but the check below did not pass: read its answer with care.', '');
      if (task.ms) lines.push(`Time: ${duration(task.ms)}`, '');
      if (task.error) lines.push(`**Error:** ${task.error}`, '');
      if (task.verified) lines.push(`**Checked by Dilan (build and tests, not the model):** ${task.verified.text}`, '');
      if (task.files?.length) { lines.push('Files changed:', ''); for (const f of task.files) lines.push(`- ${f.path} (+${f.add} −${f.del})`); lines.push(''); }
      if (task.answer) lines.push(task.answer.trim(), '');
    }
    return lines.join('\n');
  }

  ui.menuItems.push(null, ['Night shift (unattended tasks)…', open,
    'A list of tasks that Dilan does one after another while you are away, each in its own conversation in Unattended mode, with a report at the end.']);
  // Started from the remote control (development): the tasks given.
  ui.handlers.nightShift = m => start(m.tasks || []);
  // Dilan ran the tests and grouped the failures: each group in a conversation of its own.
  ui.handlers.fixQueue = m => {
    // Round 1 goes to the tab that showed "running the tests first".
    const tab = m.round > 1 && shift?.home && ui.tabs.has(shift.home.id) ? shift.home : ui.current();
    ui.setTitle(tab, '🧪 Fix failing tests');
    const groups = m.groups || [];
    start(groups.map((g, i) => ({ text: g.title, prompt: g.prompt, filter: g.filter })), tab, { fix: true, round: m.round, failed: m.failed, mode: m.mode || ui.current().mode, filter: m.filter });
    note(shift.home, m.text);
  };
  ui.handlers.fixQueueEnd = m => note(shift?.home && ui.tabs.has(shift.home.id) ? shift.home : ui.current(), m.text);
})();
