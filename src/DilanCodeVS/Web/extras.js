'use strict';
// Functions added on top of app.js through window.claudeUi.
(function () {
  const ui = window.claudeUi;
  const { $, el, button, append, note, send, addCard, handlers, menuItems } = ui;
  const current = ui.current;

  // ---------- panel preferences ----------
  // They are settings (Extensions > Dilan > Settings > Chat panel). Older versions kept them here: imported once.
  const prefs = Object.assign({ ctrlEnter: false, zoom: 100, thinking: true, pinned: true },
    JSON.parse(localStorage.getItem('prefs') || '{}'));
  function applyPrefs() {
    $('logs').style.zoom = prefs.zoom / 100;
    $('logs').classList.toggle('nothink', !prefs.thinking);
    updatePinned();
  }

  /** Only one card of each kind per conversation. */
  function card(tab, kind, title) {
    tab.log.querySelector('.' + kind)?.remove();
    const view = addCard(tab, title);
    view.card.classList.add(kind);
    const show = view.show;
    view.show = () => {
      view.button('Close', () => view.card.remove());
      const node = show();
      node.scrollIntoView({ block: 'nearest' });
      return node;
    };
    return view;
  }

  // ---------- control requests to the CLI ----------
  let nextKey = 0;
  const waiting = new Map();
  /** None of them calls the model except side_question. */
  function control(request, args) {
    return new Promise((resolve, reject) => {
      const key = 'k' + (++nextKey);
      waiting.set(key, { resolve, reject });
      send('control', { tab: current().id, key, request, args });
    });
  }
  handlers.control = m => {
    const pending = waiting.get(m.key);
    if (!pending) return;
    waiting.delete(m.key);
    if (m.error) pending.reject(new Error(m.error));
    else pending.resolve(m.result || {});
  };
  const failed = tab => error => append(tab, el('div', 'msg error', error.message));

  // ---------- code blocks ----------
  document.addEventListener('click', e => {
    const action = e.target.closest('.codebar button');
    if (!action || action.classList.contains('copy')) return;
    const code = action.closest('.code').querySelector('code').textContent;
    if (action.classList.contains('insert')) send('insertCode', { text: code });
    else ui.run('Apply this code to the file it belongs to (the active file unless the conversation says otherwise), then build:\n```\n' + code + '\n```');
  });

  // ---------- preguntas aparte (/btw) ----------
  function sideQuestion(question) {
    const tab = current();
    const view = addCard(tab, 'Side question: ' + question);
    const body = view.card.appendChild(el('div', 'msg', 'Thinking…'));
    view.button('Close', () => view.card.remove());
    view.show().scrollIntoView({ block: 'nearest' });
    control('side_question', { question }).then(
      r => { body.innerHTML = ui.markdown(r.response || 'No answer.'); },
      error => { body.textContent = error.message; });
  }
  ui.onSubmit(text => {
    clearSuggestion(current());
    const btw = /^\/btw\s+([\s\S]+)/.exec(text);
    if (btw) sideQuestion(btw[1].trim());
    return !!btw;
  });

  // ---------- suggestion of the next message ----------
  const input = $('input');
  const placeholder = input.placeholder;
  function showSuggestion() {
    const suggestion = current()?.suggestion;
    input.placeholder = suggestion ? suggestion + '   (Tab to accept)' : placeholder;
  }
  function clearSuggestion(tab) {
    if (tab) tab.suggestion = '';
    showSuggestion();
  }
  input.addEventListener('keydown', e => {
    if (e.key === 'Tab' && !e.shiftKey && !input.value && current().suggestion) {
      e.preventDefault();
      input.value = current().suggestion;
      clearSuggestion(current());
      return;
    }
    // Enter sends or adds a line depending on the preference.
    if (prefs.ctrlEnter && e.key === 'Enter' && !e.ctrlKey && !e.shiftKey && $('suggestions').hidden) e.stopImmediatePropagation();
  }, true);

  // ---------- approximate size of what is going to be sent ----------
  input.addEventListener('input', () => {
    const size = Math.round(input.value.length / 4);
    $('estimate').hidden = size < 100;
    $('estimate').textContent = '~' + (size >= 1000 ? (size / 1000).toFixed(1) + 'k' : size) + ' tokens';
  });

  // ---------- pinned message ----------
  function promptAbove() {
    const log = current()?.log;
    if (!log) return null;
    const top = log.getBoundingClientRect().top;
    let found = null;
    for (const node of log.querySelectorAll(':scope > .user')) {
      if (node.getBoundingClientRect().bottom > top) break;
      found = node;
    }
    return found;
  }
  function updatePinned() {
    const node = prefs.pinned ? promptAbove() : null;
    const pinned = $('pinned');
    pinned.hidden = !node;
    if (!node) return;
    pinned.textContent = '↑ ' + node.dataset.source.split('\n')[0];
    pinned.onclick = () => node.scrollIntoView({ block: 'start' });
  }
  $('logs').addEventListener('scroll', updatePinned, true);
  ui.onSelect(() => { updatePinned(); showSuggestion(); });

  // ---------- agents and background tasks ----------
  function onTask(tab, message) {
    tab.tasks = tab.tasks || new Map();
    const task = tab.tasks.get(message.task_id) || { id: message.task_id, status: 'running', description: '' };
    task.description = message.description || task.description;
    task.type = message.task_type || task.type;
    task.last = message.last_tool_name || task.last;
    task.summary = message.summary || task.summary;
    task.usage = message.usage || task.usage;
    if (message.subtype === 'task_notification') task.status = message.status || 'completed';
    if (message.subtype === 'task_updated' && message.patch?.status) task.status = message.patch.status;
    tab.tasks.set(task.id, task);
    if (tab.log.querySelector('.agents')) showAgents(tab);
    if (tab === current()) showTaskCount();
  }
  function showTaskCount() {
    const running = [...(current()?.tasks?.values() || [])].filter(t => t.status === 'running').length;
    $('tasks').hidden = !running;
    $('tasks').textContent = running + (running === 1 ? ' task' : ' tasks');
  }
  function showAgents(tab) {
    const view = card(tab, 'agents', 'Agents and background tasks');
    const tasks = [...(tab.tasks?.values() || [])];
    if (!tasks.length) view.card.appendChild(el('div', '', 'None in this conversation.'));
    for (const task of tasks) {
      const row = el('div', 'row');
      const mark = task.status === 'running' ? '▶ ' : task.status === 'completed' ? '✓ ' : '✗ ';
      const details = [task.type, task.usage && task.usage.tool_uses + ' tool uses', task.status === 'running' && task.last].filter(Boolean).join(' · ');
      const name = el('span', '', mark + (task.description || task.id));
      if (details) name.appendChild(el('small', '', details));
      name.title = task.summary || '';
      row.appendChild(name);
      if (task.status === 'running')
        row.appendChild(button('Stop', () => control('stop_task', { task_id: task.id }).catch(failed(tab))));
      view.card.appendChild(row);
    }
    view.show();
  }
  $('tasks').onclick = () => showAgents(current());
  ui.onSelect(showTaskCount);

  // ---------- usage and limits ----------
  const limitNames = { five_hour: '5-hour limit', seven_day: 'Weekly limit', seven_day_opus: 'Weekly Opus', seven_day_sonnet: 'Weekly Sonnet' };
  let builtInEngine = false;
  function showUsage() {
    const tab = current();
    if (builtInEngine) {
      // The built-in agent has no plan: it reports the tokens of this conversation.
      control('get_usage').then(r => {
        const view = card(tab, 'usage', 'Usage · ' + (r.model || 'model'));
        view.card.appendChild(el('div', '', `This conversation: ${(r.session?.input_tokens || 0).toLocaleString()} input and ${(r.session?.output_tokens || 0).toLocaleString()} output tokens.`));
        view.button('Context breakdown', () => { if (!tab.busy) ui.ask(tab, '/context', [], false); });
        view.show();
      }, failed(tab));
      return;
    }
    if (claudeOnly('Plan usage')) return;
    control('get_usage').then(r => {
      const view = card(tab, 'usage', 'Usage' + (r.subscription_type ? ' · ' + r.subscription_type + ' plan' : ''));
      let shown = 0;
      for (const [key, name] of Object.entries(limitNames)) {
        const limit = r.rate_limits?.[key];
        if (!limit || typeof limit.utilization !== 'number') continue;
        shown++;
        const percent = Math.round(limit.utilization);
        const reset = limit.resets_at ? ' · resets ' + new Date(limit.resets_at).toLocaleString() : '';
        view.card.appendChild(el('div', '', `${name}: ${percent}%${reset}`));
        const bar = view.card.appendChild(el('div', 'bar'));
        bar.appendChild(el('div', percent >= 80 ? 'high' : '')).style.width = Math.min(100, percent) + '%';
      }
      if (!shown) view.card.appendChild(el('div', '', 'No plan limits reported.'));
      for (const message of r.behaviors?.day?.fix?.messages || []) view.card.appendChild(el('small', '', message));
      view.button('Context breakdown', () => { if (!tab.busy) ui.ask(tab, '/context', [], false); });
      view.show();
    }, failed(tab));
  }

  // ---------- Remote Control ----------
  function remoteControl() {
    if (claudeOnly('Remote Control')) return;
    const tab = current();
    const view = card(tab, 'remote', 'Remote Control');
    view.card.appendChild(el('div', '', 'Lets you follow and drive this conversation from claude.ai/code or the Claude app. The conversation is sent to claude.ai while it is on.'));
    const status = view.card.appendChild(el('div'));
    view.button('Turn on', () => {
      status.textContent = 'Connecting…';
      control('remote_control', { enabled: true }).then(r => {
        status.textContent = '';
        const url = r.session_url;
        if (!url) { status.textContent = 'Connected, but no link was returned.'; return; }
        const link = status.appendChild(el('a', '', url));
        link.onclick = () => window.open(url);
      }, error => { status.textContent = error.message; });
    }, true);
    view.button('Turn off', () => control('remote_control', { enabled: false }).then(
      () => { status.textContent = 'Off.'; }, error => { status.textContent = error.message; }));
    view.show();
  }

  // ---------- peticiones propias ----------
  const loadPrompts = () => JSON.parse(localStorage.getItem('prompts') || '[]');
  const storePrompts = list => localStorage.setItem('prompts', JSON.stringify(list));
  function showPrompts() {
    const tab = current();
    const view = card(tab, 'prompts', 'My prompts');
    const list = loadPrompts();
    if (!list.length) view.card.appendChild(el('div', '', 'None yet. Write one in the input box and press "Save what I wrote".'));
    list.forEach((prompt, index) => {
      const row = el('div', 'row');
      const name = el('span', '', prompt.split('\n')[0]);
      name.title = prompt;
      row.append(name,
        button('Run', () => { view.card.remove(); ui.run(prompt); }),
        button('Edit', () => { view.card.remove(); input.value = prompt; input.focus(); }),
        button('×', () => { list.splice(index, 1); storePrompts(list); showPrompts(); }, '', 'Delete'));
      view.card.appendChild(row);
    });
    view.button('Save what I wrote', () => {
      if (!input.value.trim()) return;
      storePrompts([...list, input.value.trim()]);
      input.value = '';
      showPrompts();
    }, true);
    view.show();
  }

  // ---------- preferencias ----------
  // ---------- model provider ----------
  let provider = { kind: 'Claude', label: 'Claude' };

  // ---------- Claude account ----------
  handlers.account = m => {
    const tab = current();
    if (!tab) return;
    if (m.loggedIn) { tab.log.querySelector('.signin')?.remove(); return; }
    const view = card(tab, 'signin', 'Sign in to your Claude account');
    view.card.appendChild(el('div', '', 'The Claude provider uses Claude Code with your Claude account (Pro, Max, Team or Enterprise), and Claude Code is not signed in. ' +
      'Sign in opens a console and then your browser; Dilan never sees your password. You can also use another provider, such as a local model.'));
    view.button('Sign in…', () => send('config', { tab: tab.id, item: 'login' }), true);
    view.button('Check again', () => send('accountCheck', { tab: tab.id }));
    view.button('Use another provider…', () => send('openSettings', { page: 'providers' }));
    view.show();
  };

  function claudeOnly(what) {
    if (provider.kind === 'Claude') return false;
    note(current(), what + ' is only available with the Claude provider.');
    return true;
  }

  // ---------- primer arranque ----------
  const settings = handlers.settings;
  handlers.settings = m => {
    settings(m);
    if (m.prefs) { Object.assign(prefs, m.prefs); applyPrefs(); }
    else send('importPrefs', prefs);
    provider = { kind: m.provider || 'Claude', label: m.providerLabel || 'Claude' };
    const builtIn = m.engine === 'native';
    builtInEngine = builtIn;
    ui.hiddenItems = new Set(builtIn ? ['Remote Control…'] : []);
    $('terminal').hidden = builtIn;
    if (builtIn && provider.kind === 'Claude') {
      setTimeout(() => {
        const tab = current();
        if (!tab) return;
        const view = card(tab, 'setup', 'Choose a provider for the built-in agent');
        view.card.appendChild(el('div', '', 'Claude Code is not installed (or the built-in agent is selected), so Dilan uses its built-in agent. ' +
          'It works with LM Studio, Ollama, company servers and API keys, but a Claude account only works through Claude Code. ' +
          'Choose another provider at the bottom of the chat, or add one in Settings > Providers and models.'));
        view.button('Providers and models…', () => send('openSettings', { page: 'providers' }), true);
        view.show();
      });
      return;
    }
    $('provider').hidden = true;
    $('provider').textContent = provider.label;
    if (!m.cliMissing) return;
    setTimeout(() => {
      const tab = current();
      if (!tab) return;
      const view = card(tab, 'setup', 'Claude Code is not installed');
      view.card.appendChild(el('div', '', 'The Claude Code engine is selected but the CLI is not installed. Install it and sign in with your Claude account, ' +
        'set its path in Settings > Claude, or choose the built-in agent (Settings > General > Agent engine) to work without it with LM Studio, Ollama or API keys.'));
      const link = view.card.appendChild(el('a', '', 'Installation guide'));
      link.onclick = () => window.open('https://code.claude.com/docs/en/setup');
      view.button('Settings…', () => send('openSettings', { page: 'claude' }));
      view.show();
    });
  };

  // ---------- menu ----------
  $('provider').onclick = () => send('openSettings', { page: 'providers' });
  menuItems.push(
    null,
    ['Usage and limits', showUsage],
    ['Agents and background tasks', () => showAgents(current())],
    ['My prompts', showPrompts],
    ['Remote Control…', remoteControl],
    ['Create pull request (GitHub)', () => ui.run('Create a pull request for this branch with gh. Show me the target branch, title and description and ask before pushing or creating it.')],
    ['Create pull request (Azure DevOps)', () => ui.run('Create a pull request for this branch with "az repos pr create". Show me the target branch, title and description and ask before pushing or creating it.')],
    null,
    ['Settings…', () => send('openSettings', {})],
  );

  const cli = handlers.cli;
  handlers.cli = (m, tab) => {
    const message = m.message;
    if (message.type === 'prompt_suggestion') {
      tab.suggestion = message.suggestion || '';
      if (tab === current()) showSuggestion();
      return;
    }
    if (message.type === 'system' && /^task_(started|progress|notification|updated)$/.test(message.subtype)) onTask(tab, message);
    cli(m, tab);
  };
  applyPrefs();
})();
