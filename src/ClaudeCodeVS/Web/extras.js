'use strict';
// Funciones añadidas sobre app.js a través de window.claudeUi.
(function () {
  const ui = window.claudeUi;
  const { $, el, button, append, note, send, addCard, handlers, menuItems } = ui;
  const current = ui.current;

  // ---------- preferencias del panel ----------
  const prefs = Object.assign({ ctrlEnter: false, zoom: 100, thinking: true, pinned: true },
    JSON.parse(localStorage.getItem('prefs') || '{}'));
  function savePrefs() {
    localStorage.setItem('prefs', JSON.stringify(prefs));
    applyPrefs();
  }
  function applyPrefs() {
    $('logs').style.zoom = prefs.zoom / 100;
    $('logs').classList.toggle('nothink', !prefs.thinking);
    updatePinned();
  }

  /** Una sola tarjeta de cada clase por conversación. */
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

  // ---------- peticiones de control al CLI ----------
  let nextKey = 0;
  const waiting = new Map();
  /** Ninguna llama al modelo salvo side_question. */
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

  // ---------- bloques de código ----------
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

  // ---------- sugerencia del siguiente mensaje ----------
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
    // Enter envía o salta de línea según la preferencia.
    if (prefs.ctrlEnter && e.key === 'Enter' && !e.ctrlKey && !e.shiftKey && $('suggestions').hidden) e.stopImmediatePropagation();
  }, true);

  // ---------- tamaño aproximado de lo que se va a enviar ----------
  input.addEventListener('input', () => {
    const size = Math.round(input.value.length / 4);
    $('estimate').hidden = size < 100;
    $('estimate').textContent = '~' + (size >= 1000 ? (size / 1000).toFixed(1) + 'k' : size) + ' tokens';
  });

  // ---------- mensaje fijado ----------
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

  // ---------- agentes y tareas en segundo plano ----------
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

  // ---------- uso y límites ----------
  const limitNames = { five_hour: '5-hour limit', seven_day: 'Weekly limit', seven_day_opus: 'Weekly Opus', seven_day_sonnet: 'Weekly Sonnet' };
  function showUsage() {
    if (claudeOnly('Plan usage')) return;
    const tab = current();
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

  // ---------- ajustes de Claude Code ----------
  let styles = [], style = 'default';
  const capabilities = handlers.capabilities;
  handlers.capabilities = (m, tab) => {
    capabilities(m, tab);
    styles = m.outputStyles || styles;
    style = m.outputStyle || style;
  };

  function section(view, title) {
    view.card.appendChild(el('strong', 'section', title));
  }
  function linkRow(view, label, detail, path) {
    const row = el('div'), link = el(path ? 'a' : 'span', '', label);
    if (path) link.onclick = () => send('openFile', { path, line: 0 });
    row.append(link, el('small', '', detail));
    view.card.appendChild(row);
  }
  async function showClaudeSettings() {
    const tab = current();
    try {
      const [permissions, hooks, memory] = await Promise.all(
        ['list_permission_rules', 'get_hooks_listing', 'get_memory_dialog'].map(r => control(r)));
      const view = card(tab, 'claudeSettings', 'Claude Code settings');

      section(view, 'Output style');
      const select = view.card.appendChild(el('select'));
      for (const name of styles.length ? styles : [style]) select.add(new Option(name, name));
      select.value = style;
      select.onchange = () => control('set_output_style', { style: select.value }).then(
        () => { style = select.value; note(tab, 'Output style for this conversation: ' + style); }, failed(tab));

      section(view, 'Permission rules');
      const rules = permissions.state?.rules || [];
      if (!rules.length) view.card.appendChild(el('div', '', 'No rules.'));
      for (const rule of rules) {
        const value = rule.ruleValue || rule;
        const text = value.toolName ? value.toolName + (value.ruleContent ? `(${value.ruleContent})` : '') : JSON.stringify(rule);
        linkRow(view, text, [rule.ruleBehavior || rule.behavior, rule.source].filter(Boolean).join(' · '));
      }

      section(view, 'Hooks');
      if (!(hooks.hooks || []).length) view.card.appendChild(el('div', '', 'No hooks.'));
      for (const hook of hooks.hooks || [])
        linkRow(view, hook.event + (hook.matcher ? ' · ' + hook.matcher : ''), hook.command || hook.summary || hook.source || '');

      section(view, 'Memory files');
      for (const file of memory.files || [])
        linkRow(view, file.label || file.path, file.exists ? file.kind : file.kind + ' · not created', file.exists ? file.path : null);

      view.button('Edit permissions and hooks', () => send('config', { tab: tab.id, item: 'userSettings' }));
      view.button('Project settings', () => send('config', { tab: tab.id, item: 'projectSettings' }));
      view.show();
    } catch (error) { failed(tab)(error); }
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
  function showPrefs() {
    const tab = current();
    const view = card(tab, 'prefs', 'Panel preferences');
    const check = (key, text) => {
      const label = el('label'), box = el('input');
      box.type = 'checkbox';
      box.checked = prefs[key];
      box.onchange = () => { prefs[key] = box.checked; savePrefs(); };
      label.append(box, ' ' + text);
      view.card.appendChild(label);
    };
    check('ctrlEnter', 'Send with Ctrl+Enter (Enter adds a line)');
    check('thinking', 'Show thinking');
    check('pinned', 'Pin the current request while scrolling');
    const label = el('label'), select = el('select');
    for (const value of [80, 90, 100, 110, 125, 150]) select.add(new Option(value + '%', value));
    select.value = prefs.zoom;
    select.onchange = () => { prefs.zoom = Number(select.value); savePrefs(); };
    label.append('Chat text size ', select);
    view.card.appendChild(label);
    view.button('Visual Studio options…', () => send('options'));
    view.show();
  }

  // ---------- proveedor del modelo ----------
  let provider = { kind: 'Claude', label: 'Claude' }, providerModels = null;
  const presets = [
    { id: 'claude', label: 'Claude (your Claude account)', kind: 'Claude', url: '' },
    { id: 'lmstudio', label: 'LM Studio (local)', kind: 'AnthropicCompatible', url: 'http://localhost:1234' },
    { id: 'ollama', label: 'Ollama (local)', kind: 'AnthropicCompatible', url: 'http://localhost:11434' },
    { id: 'openai', label: 'OpenAI', kind: 'OpenAICompatible', url: 'https://api.openai.com/v1' },
    { id: 'anthropic', label: 'Other server with the Anthropic API', kind: 'AnthropicCompatible', url: '' },
    { id: 'custom', label: 'Other server with the OpenAI API', kind: 'OpenAICompatible', url: '' },
  ];
  function showProvider(saved) {
    const tab = current();
    const view = card(tab, 'provider', 'Model provider');
    const field = (label, input) => {
      const row = el('label', 'field');
      row.append(label, input);
      view.card.appendChild(row);
      return input;
    };
    const preset = field('Provider ', el('select'));
    for (const p of presets) preset.add(new Option(p.label, p.id));
    const url = field('Server ', el('input'));
    url.type = 'text';
    url.placeholder = 'http://localhost:1234';
    const key = field('API key ', el('input'));
    key.type = 'password';
    key.placeholder = saved.hasKey ? 'Saved (leave empty to keep it)' : 'Not needed for local servers';
    const model = field('Model ', el('input'));
    model.type = 'text';
    model.setAttribute('list', 'providerModelList');
    model.placeholder = 'Choose or type the model id';
    const details = view.card.appendChild(el('details', 'advanced'));
    details.appendChild(el('summary', '', 'Company network'));
    const advanced = (label, input) => {
      const row = el('label', 'field');
      row.append(label, input);
      details.appendChild(row);
      return input;
    };
    const caFile = advanced('CA certificate ', el('input'));
    caFile.type = 'text';
    caFile.placeholder = 'Path to the internal CA (.pem), only for HTTPS with a company certificate';
    const maxTokens = advanced('Max output tokens ', el('input'));
    maxTokens.type = 'text';
    maxTokens.placeholder = '0 = default; e.g. 8192 if the server has a small context';
    const useProxy = el('input');
    useProxy.type = 'checkbox';
    const proxyRow = el('label');
    proxyRow.append(useProxy, ' Reach the server through the system proxy (off: direct)');
    details.appendChild(proxyRow);
    caFile.value = saved.caFile || '';
    maxTokens.value = saved.maxTokens || '';
    useProxy.checked = !!saved.useProxy;
    if (saved.caFile || saved.maxTokens || saved.useProxy) details.open = true;
    const list = view.card.appendChild(el('datalist'));
    list.id = 'providerModelList';
    const status = view.card.appendChild(el('small', 'providerStatus'));
    const kindOf = () => presets.find(p => p.id === preset.value).kind;

    const match = presets.find(p => p.kind === saved.kind && p.url && p.url === saved.url)
      || presets.find(p => p.kind === saved.kind && !p.url && p.kind !== 'Claude') || presets[0];
    preset.value = saved.kind === 'Claude' ? 'claude' : match.id;
    url.value = saved.url || match.url;
    model.value = saved.model || '';
    const toggle = () => {
      const claude = kindOf() === 'Claude';
      for (const input of [url, key, model]) input.closest('label').hidden = claude;
      details.hidden = claude;
      status.textContent = claude ? 'Uses Claude Code with your subscription, as before.' :
        kindOf() === 'OpenAICompatible' ? 'Requests go through a local bridge that translates to the OpenAI API. Paid APIs bill your key.' :
        'Claude Code talks to this server directly. Local models need a large context (64k tokens or more) set in the server.';
    };
    preset.onchange = () => { url.value = presets.find(p => p.id === preset.value).url; model.value = ''; list.textContent = ''; toggle(); };
    toggle();
    const message = () => ({
      tab: tab.id, kind: kindOf(), url: url.value, key: key.value, model: model.value,
      caFile: caFile.value, maxTokens: parseInt(maxTokens.value, 10) || 0, useProxy: useProxy.checked
    });

    view.button('List models', () => {
      status.textContent = 'Asking the server…';
      handlers.providerModels = m => {
        if (m.error) { status.textContent = m.error; return; }
        list.textContent = '';
        for (const id of m.models) list.appendChild(new Option(id, id));
        status.textContent = m.models.length + ' model(s). Choose one in the Model box.';
        if (!model.value && m.models.length === 1) model.value = m.models[0];
      };
      send('providerModels', message());
    });
    view.button('Save', () => {
      if (kindOf() !== 'Claude' && !model.value.trim()) { status.textContent = 'Choose a model first.'; return; }
      send('providerSave', message());
      view.card.remove();
    }, true);
    if (saved.hasKey) view.button('Forget the key', () => { send('providerSave', Object.assign(message(), { key: '', clearKey: true })); view.card.remove(); });
    view.show();
  }
  handlers.provider = m => showProvider(m);

  function claudeOnly(what) {
    if (provider.kind === 'Claude') return false;
    note(current(), what + ' is only available with the Claude provider.');
    return true;
  }

  // ---------- primer arranque ----------
  const settings = handlers.settings;
  handlers.settings = m => {
    settings(m);
    provider = { kind: m.provider || 'Claude', label: m.providerLabel || 'Claude' };
    $('provider').hidden = provider.kind === 'Claude';
    $('provider').textContent = provider.label;
    if (!m.cliMissing) return;
    setTimeout(() => {
      const tab = current();
      if (!tab) return;
      const view = card(tab, 'setup', 'Claude Code is not installed');
      view.card.appendChild(el('div', '', 'This extension drives the Claude Code CLI. Install it, sign in with your Claude account, then reopen the solution. ' +
        'If it is installed somewhere else, set its path in the options.'));
      const link = view.card.appendChild(el('a', '', 'Installation guide'));
      link.onclick = () => window.open('https://code.claude.com/docs/en/setup');
      view.button('Visual Studio options…', () => send('options'));
      view.show();
    });
  };

  // ---------- menú ----------
  $('provider').onclick = () => send('providerGet', { tab: current().id });
  menuItems.push(
    null,
    ['Model provider…', () => send('providerGet', { tab: current().id })],
    ['Usage and limits', showUsage],
    ['Agents and background tasks', () => showAgents(current())],
    ['My prompts', showPrompts],
    ['Claude Code settings', showClaudeSettings],
    ['Panel preferences', showPrefs],
    ['Remote Control…', remoteControl],
    ['Update Claude Code (terminal)', () => send('config', { tab: current().id, item: 'update' })],
    ['Diagnose Claude Code (terminal)', () => send('config', { tab: current().id, item: 'doctor' })],
    ['Create pull request (GitHub)', () => ui.run('Create a pull request for this branch with gh. Show me the target branch, title and description and ask before pushing or creating it.')],
    ['Create pull request (Azure DevOps)', () => ui.run('Create a pull request for this branch with "az repos pr create". Show me the target branch, title and description and ask before pushing or creating it.')],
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
