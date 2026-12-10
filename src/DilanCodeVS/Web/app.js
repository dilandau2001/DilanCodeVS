'use strict';
(function () {
  const host = window.chrome && window.chrome.webview;
  const send = (type, data) => host ? host.postMessage(Object.assign({ type }, data)) : window.claudeSent?.push(Object.assign({ type }, data));
  const $ = id => document.getElementById(id);
  const logs = $('logs'), input = $('input'), suggestions = $('suggestions');
  const EDIT_TOOLS = ['Edit', 'Write', 'MultiEdit', 'NotebookEdit'];

  const tabs = new Map();       // one conversation per tab
  let current = null, nextTab = 0, defaults = { mode: 'default', model: '' }, allowBypass = false;
  let commands = [], images = [], fileSeq = 0, choices = [], active = 0, sessionList = [];
  const submitHooks = [], selectHooks = [], turnEndHooks = [];
  let archivedCount = 0, archivedOpen = 0;
  // Providers configured in Settings and models the Claude Code CLI offers for the Claude provider.
  let providers = [], activeProvider = 'claude', cliModels = [];

  // ---------- utilidades ----------
  function el(tag, className, text) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined) node.textContent = text;
    return node;
  }
  function button(text, onClick, className, title) {
    const node = el('button', className, text);
    if (title) node.title = title;
    node.onclick = onClick;
    return node;
  }
  function append(tab, node) {
    const log = tab.log;
    const atBottom = log.scrollHeight - log.scrollTop - log.clientHeight < 80;
    log.appendChild(node);
    if (atBottom) log.scrollTop = log.scrollHeight;
    return node;
  }
  const note = (tab, text) => append(tab, el('div', 'msg note', text));
  const escapeHtml = s => s.replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const lineCount = text => text ? String(text).replace(/\n$/, '').split('\n').length : 0;
  const fileName = path => String(path).split(/[\\/]/).pop();

  // Minimal Markdown. All the text is escaped before generating tags.
  function inline(text) {
    return text.split(/(`[^`]+`)/).map(part => {
      if (part.length > 1 && part.startsWith('`') && part.endsWith('`')) return '<code>' + escapeHtml(part.slice(1, -1)) + '</code>';
      return escapeHtml(part)
        .replace(/\*\*([^*]+)\*\*/g, '<strong>$1</strong>')
        .replace(/(^|[^*])\*([^*\s][^*]*)\*/g, '$1<em>$2</em>')
        .replace(/\[([^\]]+)\]\(([^)\s]+)\)/g, '<a data-href="$2">$1</a>');
    }).join('');
  }
  function markdown(source) {
    // Small models copy the <ide_state> block into their answer: it is for the model, not for the user (also while it streams).
    source = source.replace(/(```[a-z]*\s*)?<ide_state[^>]*>[\s\S]*?<\/ide_state>(\s*```)?/g, '').replace(/(^|\n)[ \t]*<ide_state\b[\s\S]*$/, '$1');
    const lines = source.replace(/\r/g, '').split('\n');
    let html = '', i = 0;
    const isBlock = l => /^(```|#{1,6}\s|\s*([-*]|\d+\.)\s|\|)/.test(l);
    while (i < lines.length) {
      const line = lines[i];
      if (line.startsWith('```')) {
        const code = [];
        for (i++; i < lines.length && !lines[i].startsWith('```'); i++) code.push(lines[i]);
        i++;
        html += '<div class="code"><span class="codebar"><button class="insert" title="Insert in the editor (replaces the selection)">⤵</button>' +
          '<button class="apply" title="Ask Dilan to apply it">✓</button><button class="copy" title="Copy">⧉</button></span>' +
          '<pre><code>' + escapeHtml(code.join('\n')) + '</code></pre></div>';
      } else if (/^#{1,6}\s/.test(line)) {
        const level = Math.min(line.match(/^#+/)[0].length + 1, 6);
        html += `<h${level}>${inline(line.replace(/^#+\s/, ''))}</h${level}>`;
        i++;
      } else if (/^\s*([-*]|\d+\.)\s/.test(line)) {
        const tag = /^\s*\d/.test(line) ? 'ol' : 'ul';
        html += `<${tag}>`;
        for (; i < lines.length && /^\s*([-*]|\d+\.)\s/.test(lines[i]); i++)
          html += '<li>' + inline(lines[i].replace(/^\s*([-*]|\d+\.)\s/, '')) + '</li>';
        html += `</${tag}>`;
      } else if (line.startsWith('|')) {
        html += '<table>';
        let head = true;
        for (; i < lines.length && lines[i].startsWith('|'); i++) {
          if (/^[|\s:-]+$/.test(lines[i])) continue;
          const cell = head ? 'th' : 'td';
          head = false;
          html += '<tr>' + lines[i].replace(/^\||\|$/g, '').split('|').map(c => `<${cell}>${inline(c.trim())}</${cell}>`).join('') + '</tr>';
        }
        html += '</table>';
      } else if (line.trim() === '') {
        i++;
      } else {
        const paragraph = [line];
        for (i++; i < lines.length && lines[i].trim() && !isBlock(lines[i]); i++) paragraph.push(lines[i]);
        html += '<p>' + paragraph.map(inline).join('<br>') + '</p>';
      }
    }
    return html;
  }

  // ---------- mensajes ----------
  function addStar(node, source) {
    node.dataset.source = source;
    node.dir = 'auto';
    node.appendChild(button('⧉', e => {
      navigator.clipboard.writeText(source).then(() => { e.target.textContent = '✓'; });
    }, 'copyAnswer', 'Copy the whole answer'));
    node.appendChild(button('☆', e => {
      e.target.textContent = node.classList.toggle('starred') ? '★' : '☆';
    }, 'star', 'Bookmark answer'));
  }
  function assistantText(tab, text) {
    if (tab.turn) tab.turn.answered = true;
    const node = el('div', 'msg answer');
    node.innerHTML = markdown(text);
    addStar(node, text);
    return append(tab, node);
  }
  function userMessage(tab, text, messageId) {
    const node = el('div', 'msg user', text);
    node.dataset.source = text;
    node.dir = 'auto';
    if (messageId)
      node.prepend(button('↶', () => { if (!tab.busy) send('rewind', { tab: tab.id, messageId, dryRun: true }); }, '',
        'Undo the file changes made since this message'));
    return append(tab, node);
  }

  // ---------- herramientas ----------
  function toolSummary(name, args) {
    const target = args.file_path || args.command || args.pattern || args.url || args.query || args.description || args.symbolName || args.filter || '';
    return name.replace(/^mcp__/, '').replace('visualstudio__', 'VS · ') + (target ? '  ' + String(target).split('\n')[0].slice(0, 110) : '');
  }
  function diffBlock(removed, added) {
    const pre = el('pre');
    for (const l of removed) pre.appendChild(el('div', 'del', '- ' + l));
    for (const l of added) pre.appendChild(el('div', 'add', '+ ' + l));
    return pre;
  }
  function toolBody(name, args) {
    const box = el('div');
    if (name === 'TodoWrite' && args.todos) {
      const list = el('ul', 'todos');
      for (const t of args.todos) list.appendChild(el('li', '', (t.status === 'completed' ? '☑ ' : t.status === 'in_progress' ? '▶ ' : '☐ ') + t.content));
      box.appendChild(list);
      return box;
    }
    if (args.file_path) {
      const link = el('a', '', args.file_path);
      link.onclick = () => send('openFile', { path: args.file_path, line: args.offset || 0 });
      box.appendChild(link);
    }
    const edits = name === 'Edit' ? [args] : name === 'MultiEdit' ? args.edits || [] : [];
    if (edits.length) {
      for (const e of edits) box.appendChild(diffBlock(String(e.old_string || '').split('\n'), String(e.new_string || '').split('\n')));
    } else if (name === 'ExitPlanMode') {
      const plan = el('div', 'msg');
      plan.innerHTML = markdown(args.plan || '');
      box.appendChild(plan);
    } else {
      const text = name === 'Write' ? args.content : name === 'Bash' || name === 'PowerShell' ? args.command : JSON.stringify(args, null, 2);
      if (text) box.appendChild(el('pre', '', String(text).slice(0, 20000)));
    }
    return box;
  }
  function addTool(tab, block) {
    const node = el('details', 'tool');
    node.appendChild(el('summary', '', toolSummary(block.name, block.input || {})));
    node.appendChild(toolBody(block.name, block.input || {}));
    if (block.name === 'TodoWrite') node.open = true;
    tab.tools.set(block.id, append(tab, node));
  }
  function addResult(tab, block) {
    const node = tab.tools.get(block.tool_use_id);
    if (!node) return;
    const content = typeof block.content === 'string' ? block.content
      : (block.content || []).map(c => c.text || '[' + c.type + ']').join('\n');
    if (block.is_error) node.classList.add('failed');
    node.appendChild(el('pre', '', content.slice(0, 8000)));
  }
  /** Activity of a subagent, inside the tool that started it. */
  function onSubagent(tab, message) {
    const node = tab.tools.get(message.parent_tool_use_id);
    if (!node || message.type !== 'assistant') return;
    for (const block of message.message.content || [])
      if (block.type === 'tool_use') node.appendChild(el('div', 'sub', '↳ ' + toolSummary(block.name, block.input || {})));
  }

  // ---------- turn summary and usage ----------
  function trackEdit(turn, block) {
    if (!turn || !EDIT_TOOLS.includes(block.name)) return;
    const args = block.input || {};
    const path = args.file_path || args.notebook_path;
    if (!path) return;
    const edits = block.name === 'MultiEdit' ? args.edits || [] : [args];
    let add = 0, del = 0;
    for (const e of edits) {
      add += lineCount(block.name === 'Write' ? e.content : e.new_string ?? e.new_source);
      del += lineCount(e.old_string);
    }
    turn.pending.set(block.id, { path, add, del });
  }
  function commitEdit(turn, block) {
    const edit = turn?.pending.get(block.tool_use_id);
    if (!edit || block.is_error) return;
    const file = turn.files.get(edit.path) || { add: 0, del: 0 };
    file.add += edit.add;
    file.del += edit.del;
    turn.files.set(edit.path, file);
  }
  const tokens = n => n >= 1000 ? (n / 1000).toFixed(1) + 'k' : String(n);
  function turnSummary(tab, result) {
    const turn = tab.turn;
    tab.turn = null;
    if (!turn) return;
    const usage = result.usage || {};
    const parts = [];
    if (result.duration_ms) parts.push(Math.round(result.duration_ms / 1000) + ' s');
    if (usage.output_tokens) parts.push(tokens(usage.output_tokens) + ' output tokens');
    if (!turn.files.size) {
      if (parts.length) append(tab, el('div', 'stats', parts.join(' · ')));
      return;
    }
    const card = el('div', 'changes');
    card.appendChild(el('strong', '', `${turn.files.size} file(s) changed`));
    for (const [path, file] of turn.files) {
      const row = el('div');
      const link = el('a', '', fileName(path));
      link.title = path;
      link.onclick = () => send('openFile', { path, line: 0 });
      row.append(link, el('span', 'add', ' +' + file.add), el('span', 'del', ' −' + file.del));
      card.appendChild(row);
    }
    card.appendChild(el('div', 'stats', parts.join(' · ')));
    append(tab, card);
  }
  function showMeter() {
    const meter = $('meter');
    const tab = current;
    meter.hidden = !tab?.used;
    if (meter.hidden) return;
    const percent = Math.min(100, Math.round(tab.used * 100 / tab.window));
    meter.textContent = `Context ${percent}%`;
    meter.classList.toggle('warn', percent >= 80);
    meter.title = `${tokens(tab.used)} of ${tokens(tab.window)} tokens. Click for the breakdown (/context).` + (tab.limit ? '\n' + tab.limit : '');
  }
  // What an error result says, or why it ended when it says nothing; and that writing "continue" picks the work up again.
  function resultError(message) {
    const known = {
      error_max_turns: 'Stopped: the turn reached its maximum number of steps.',
      error_during_execution: 'The turn stopped because of an error.',
      error_max_budget_usd: 'Stopped: the turn reached its cost limit.',
    };
    const text = message.result || (message.errors || []).filter(Boolean).join('\n') || known[message.subtype]
      || `The turn ended with an error (${message.subtype || 'no details'}).`;
    return text + ' Write "continue" to go on from here.';
  }
  function onRateLimit(tab, info) {
    if (!info) return;
    const names = { five_hour: '5-hour limit', seven_day: 'weekly limit', seven_day_opus: 'weekly Opus limit' };
    const reset = info.resetsAt ? new Date(info.resetsAt * 1000).toLocaleString() : '';
    const used = typeof info.utilization === 'number' ? ` ${Math.round(info.utilization * (info.utilization <= 1 ? 100 : 1))}% used` : '';
    tab.limit = `${names[info.rateLimitType] || info.rateLimitType || 'Plan limit'}:${used}${reset ? ' resets ' + reset : ''}`;
    if (info.status && info.status !== 'allowed' && info.status !== tab.limitStatus) note(tab, '⚠ ' + tab.limit);
    tab.limitStatus = info.status;
    if (tab === current) showMeter();
  }

  // ---------- CLI messages ----------
  function onCli(tab, message, history) {
    if (message.parent_tool_use_id) { onSubagent(tab, message); return; }
    const log = tab.log;
    if (message.type === 'stream_event') {
      const event = message.event;
      if (event.type === 'message_start') tab.streamingId = event.message.id;
      else if (event.type === 'content_block_start' && (event.content_block.type === 'text' || event.content_block.type === 'thinking')) {
        tab.streamed.add(tab.streamingId);
        const thinking = event.content_block.type === 'thinking';
        // A streamed answer is an answer: the result at the end must not draw the same text again.
        if (!thinking && tab.turn) tab.turn.answered = true;
        const node = el(thinking ? 'details' : 'div', thinking ? 'msg thinking' : 'msg answer');
        let target = node;
        if (thinking) { node.appendChild(el('summary', '', 'Thinking…')); target = node.appendChild(el('div')); }
        tab.stream = { node: append(tab, node), target, text: '', thinking };
      } else if (event.type === 'content_block_delta' && tab.stream) {
        const stream = tab.stream;
        stream.text += event.delta.text || event.delta.thinking || '';
        const atBottom = log.scrollHeight - log.scrollTop - log.clientHeight < 80;
        if (stream.thinking) stream.target.textContent = stream.text;
        else stream.target.innerHTML = markdown(stream.text);
        if (atBottom) log.scrollTop = log.scrollHeight;
      } else if (event.type === 'content_block_stop' && tab.stream) {
        if (tab.stream.thinking && !tab.stream.text) tab.stream.node.remove();
        else if (!tab.stream.thinking) addStar(tab.stream.node, tab.stream.text);
        tab.stream = null;
      }
    } else if (message.type === 'assistant') {
      const done = tab.streamed.has(message.message.id);
      for (const block of message.message.content || []) {
        if (block.type === 'tool_use') { addTool(tab, block); trackEdit(tab.turn, block); }
        else if (block.type === 'text' && !done) assistantText(tab, block.text);
      }
      // A subagent's usage is its own context, not this conversation's.
      const u = message.parent_tool_use_id ? null : message.message.usage;
      // The built-in agent says its model's window (a local model has far less than Claude's 200k).
      if (message.context_window && !message.parent_tool_use_id) tab.window = message.context_window;
      // The built-in agent says what the conversation takes (what it summarizes by); Claude Code, the usage of the request.
      if (message.context_tokens && !message.parent_tool_use_id) {
        tab.used = message.context_tokens;
        if (tab === current) showMeter();
      } else if (u) {
        tab.used = (u.input_tokens || 0) + (u.cache_read_input_tokens || 0) + (u.cache_creation_input_tokens || 0) + (u.output_tokens || 0) || tab.used;
        if (tab === current) showMeter();
      }
    } else if (message.type === 'user') {
      let content = message.message.content;
      if (typeof content === 'string') content = [{ type: 'text', text: content }];
      for (const block of content || []) {
        if (block.type === 'tool_result') { addResult(tab, block); commitEdit(tab.turn, block); }
        // Own messages are already drawn; they are only redrawn when loading the history.
        else if (history && block.type === 'text' && !block.text.startsWith('<')) {
          setTitle(tab, block.text);
          userMessage(tab, block.text, message.uuid);
          tab.sent.push(block.text);
        }
      }
    } else if (message.type === 'result') {
      // A turn that ends with an error always says so, also when it brings no text (error_max_turns, error_during_execution).
      if (message.is_error) append(tab, el('div', 'msg error', resultError(message)));
      // A turn without an answer of the model (a command such as /context, /cost or /mcp) shows its result. The last
      // element is the user's own message then, so it is the turn, not the log, that says whether something was answered.
      else if (message.result && (tab.turn ? !tab.turn.answered : !log.lastElementChild?.textContent)) assistantText(tab, message.result);
      // Why Dilan stopped the model (repeating itself, too many steps): always visible.
      if (message.dilan_note) note(tab, message.dilan_note);
      // An investigation (Explain, Debug) that ended with a proposal: one click applies it in this conversation.
      if (tab.followUp && !message.is_error && !history) offerFix(tab);
      const windows = Object.values(message.modelUsage || {}).map(m => m.contextWindow).filter(Boolean);
      if (windows.length) tab.window = Math.max(...windows);
      // Before the summary takes the turn: what it changed, for those who follow it (the night shift).
      if (!history) turnEndHooks.forEach(hook => hook(tab, message, tab.turn));
      if (!history && tab.coverageCheck) { send('coverageCheck', { tab: tab.id, id: tab.coverageCheck }); tab.coverageCheck = null; }
      turnSummary(tab, message);
      if (typeof message.total_cost_usd === 'number') $('status').title = 'Equivalent API cost: $' + message.total_cost_usd.toFixed(4);
      setBusy(tab, false);
      if (tab === current) showMeter();
      if (message.is_error) tab.held = true;
      if (!tab.held) sendQueued(tab);
      else if (tab === current) showQueue();
    } else if (message.type === 'rate_limit_event') {
      onRateLimit(tab, message.rate_limit_info);
    } else if (message.type === 'system') {
      if ((message.subtype === 'init' || message.subtype === 'status') && message.permissionMode) {
        tab.mode = message.permissionMode;
        if (tab === current) $('mode').value = tab.mode;
      }
      if (message.subtype === 'api_retry') note(tab, message.message || `The model server is busy (${message.error_status || ''}). Trying again (${message.attempt}/${message.max_retries})…`);
      if (message.subtype === 'compact_boundary') {
        note(tab, 'Conversation compacted.');
        if (message.context_window) tab.window = message.context_window;
        tab.used = message.context_tokens || 0;
        showMeter();
      }
      if (message.subtype === 'local_command_output' && message.content) assistantText(tab, message.content);
    }
  }

  // ---------- permisos ----------
  function addCard(tab, title) {
    const card = el('div', 'card'), actions = el('div', 'actions');
    if (title) card.appendChild(el('strong', '', title));
    return {
      card, actions,
      button(text, onClick, primary) { actions.appendChild(button(text, onClick, primary ? 'primary' : '')); },
      show() { card.appendChild(actions); append(tab, card); return card; },
    };
  }
  function addPermission(tab, request) {
    const view = addCard(tab), card = view.card;
    const answer = data => send('permission', Object.assign({ tab: tab.id, id: request.id }, data));
    if (request.tool === 'AskUserQuestion') {
      const groups = (request.input.questions || []).map((q, index) => {
        card.appendChild(el('strong', '', q.question));
        const inputs = (q.options || []).map(option => {
          const label = el('label'), box = el('input');
          box.type = q.multiSelect ? 'checkbox' : 'radio';
          box.name = request.id + index;
          box.value = option.label;
          label.append(box, ' ' + option.label, el('small', '', option.description || ''));
          card.appendChild(label);
          return box;
        });
        const other = el('input');
        other.type = 'text';
        other.placeholder = 'Other answer…';
        card.appendChild(other);
        return { question: q.question, inputs, other };
      });
      view.button('Answer', () => {
        const answers = {};
        for (const g of groups)
          answers[g.question] = g.other.value.trim() || g.inputs.filter(i => i.checked).map(i => i.value).join(', ');
        if (Object.values(answers).every(Boolean)) answer({ allow: true, answers });
      }, true);
      view.button('Skip', () => answer({ allow: false }));
    } else {
      const plan = request.tool === 'ExitPlanMode';
      const title = el('strong', '', plan ? 'Run this plan?' : 'Allow ' + toolSummary(request.tool, request.input) + '?');
      if (!plan && request.risk && request.risk !== 'low')
        title.prepend(el('span', 'risk ' + request.risk, request.risk === 'high' ? 'High risk' : 'Medium risk'));
      card.appendChild(title);
      if (request.why) card.appendChild(el('div', 'why', '💡 ' + request.why));
      else if (/^(Edit|MultiEdit|Write|NotebookEdit)$/.test(request.tool))
        card.appendChild(el('small', '', 'No reason given. To ask why, write your question below and press Reject.'));
      // Where the change goes, in the editor: the file at the first changed line.
      const file = request.file || request.input?.file_path;
      if (file && /^(Edit|MultiEdit|Write)$/.test(request.tool)) {
        const go = el('a', 'goto', '↗ Show in the code' + (request.line ? ' (line ' + request.line + ')' : ''));
        go.href = '#';
        go.onclick = e => { e.preventDefault(); send('openFile', { path: file, line: request.line || 0 }); };
        card.appendChild(go);
      }
      let boxes = null;
      if (request.hunks) {
        card.appendChild(el('small', '', 'Uncheck the blocks you do not want to apply.'));
        boxes = request.hunks.map(hunk => {
          const label = el('label', 'hunk'), box = el('input');
          box.type = 'checkbox';
          box.checked = true;
          const at = el('a', 'goto', 'Line ' + hunk.line);
          at.href = '#';
          at.onclick = e => { e.preventDefault(); send('openFile', { path: request.file || request.input?.file_path, line: hunk.line }); };
          label.append(box, ' ', at);
          card.append(label, diffBlock(hunk.removed, hunk.added));
          return box;
        });
      } else card.appendChild(toolBody(request.tool, request.input));
      const reason = el('input');
      reason.type = 'text';
      reason.placeholder = plan ? 'Comments on the plan (optional)' : 'If you reject: what to do instead, or a question ("why?") (optional)';
      card.appendChild(reason);
      const chosen = () => boxes ? boxes.map((b, i) => b.checked ? i : -1).filter(i => i >= 0) : undefined;
      view.button(plan ? 'Run plan' : 'Allow', () => {
        const hunks = chosen();
        if (hunks && !hunks.length) answer({ allow: false, reason: reason.value });
        else answer({ allow: true, hunks });
      }, true);
      if (request.canAlways) view.button('Always allow', () => answer({ allow: true, always: true }));
      view.button(plan ? 'Keep planning' : 'Reject', () => answer({ allow: false, reason: reason.value }));
      if (plan) view.button('Open in editor', () => send('openText', { tab: tab.id, name: 'plan.md', text: request.input.plan || '' }));
    }
    tab.cards.set(request.id, view.show());
    // The question is in another conversation: it is brought forward, unless the user is writing in this one.
    if (tab !== current && !input.value.trim() && !current.cards.size) select(tab);
    renderTabs();
    if (tab === current) card.scrollIntoView({ block: 'nearest' });
  }

  function addRewind(tab, m) {
    const result = m.result || {};
    if (!m.dryRun) { note(tab, '↶ File changes undone.'); return; }
    if (!result.canRewind || !(result.filesChanged || []).length) {
      note(tab, result.error || 'There are no file changes to undo since that message.');
      return;
    }
    const view = addCard(tab, `Undo the changes in ${result.filesChanged.length} file(s)?  +${result.insertions || 0} −${result.deletions || 0}`);
    for (const file of result.filesChanged) view.card.appendChild(el('div', '', file));
    view.card.appendChild(el('small', '', 'Only includes the agent\'s edits, not changes made by commands.'));
    view.button('Undo', () => { view.card.remove(); send('rewind', { tab: tab.id, messageId: m.messageId, dryRun: false }); }, true);
    view.button('Cancel', () => view.card.remove());
    view.show().scrollIntoView({ block: 'nearest' });
  }

  // ---------- build, exceptions and configuration ----------
  function addBuildResult(tab, result) {
    if (result.succeeded) { note(tab, '✓ Build succeeded.'); return; }
    const view = addCard(tab, `Build failed (${result.failedProjects} project(s))`);
    view.card.appendChild(el('pre', '', (result.errors || []).slice(0, 15).join('\n') || result.outputTail || ''));
    view.button('Fix with Dilan', () => { view.card.remove(); select(tab); run('Build the solution (an incremental build, as Visual Studio does after a change: not a rebuild) and fix all the errors until it builds without errors.'); }, true);
    view.button('Ignore', () => view.card.remove());
    view.show();
  }
  function addTestResult(tab, result) {
    if (result.succeeded === false) { addBuildResult(tab, result); return; }
    if (!result.failed && !result.outputTail) { note(tab, `✓ Tests passed (${result.passed}/${result.total}).`); return; }
    const view = addCard(tab, result.failed ? `${result.failed} test(s) failed` : 'The tests could not run');
    view.card.appendChild(el('pre', '', (result.failures || []).map(f => f.test + ': ' + (f.message || '')).join('\n') || result.outputTail));
    view.button('Fix with Dilan', () => { view.card.remove(); select(tab); run('Run the tests with runTests and fix the failing ones until they all pass.'); }, true);
    view.button('Ignore', () => view.card.remove());
    view.show();
  }
  function addException() {
    const tab = current;
    tab.log.querySelector('.exception')?.remove();
    const view = addCard(tab, 'The debugger stopped on an exception');
    view.card.classList.add('exception');
    view.button('Analyze with Dilan', () => {
      view.card.remove();
      run('Use debugState to see the exception and stack, find the cause and propose a fix.');
    }, true);
    view.button('Ignore', () => view.card.remove());
    view.show();
  }
  function showSkills(tab, items) {
    tab.log.querySelector('.skills')?.remove();
    const view = addCard(tab, 'Skills, agents, commands and rules');
    view.card.classList.add('skills');
    const change = (action, path) => send('customization', { tab: tab.id, action, path });
    if (!items.length) view.card.appendChild(el('div', '', 'None of your own yet. They live in .claude/skills, agents, commands and rules.'));
    for (const item of items) {
      const row = el('div', 'row'), name = el('span'), link = el('a', '', item.name);
      const off = item.enabled === false;
      link.onclick = () => send('openFile', { path: item.path, line: 0 });
      name.append(link, el('small', '', item.kind + ' · ' + item.scope + (off ? ' · disabled' : '')));
      row.append(name,
        button(off ? 'Enable' : 'Disable', () => change('toggle', item.path)),
        button('×', () => change('remove', item.path), '', 'Remove'));
      view.card.appendChild(row);
    }
    view.card.appendChild(el('small', '', 'Changes apply to new conversations.'));
    view.button('Install skill from folder…', () => change('installFolder'));
    view.button('Install from .zip…', () => change('installZip'));
    view.button('Close', () => view.card.remove());
    view.show();
  }
  function showPending(files) {
    const box = $('pending');
    box.textContent = '';
    box.hidden = !files.length;
    if (!files.length) return;
    const head = el('div', 'row');
    head.append(el('span', '', `${files.length} file(s) to review`),
      button('Keep all', () => send('review', { action: 'keep' })),
      button('Undo all', () => send('review', { action: 'undo' })));
    box.appendChild(head);
    for (const file of files) {
      const row = el('div', 'row'), name = el('span'), link = el('a', '', file.name);
      link.title = file.path;
      link.onclick = () => send('openFile', { path: file.path, line: 0 });
      name.append(link, el('span', 'add', ' +' + file.added), el('span', 'del', ' −' + file.removed));
      row.append(name,
        button('✓', () => send('review', { action: 'keep', path: file.path }), '', 'Keep'),
        button('✗', () => send('review', { action: 'undo', path: file.path }), '', 'Undo'));
      box.appendChild(row);
    }
  }
  function showMcp(tab, status) {
    tab.log.querySelector('.mcp')?.remove();
    const servers = status?.mcpServers || [];
    const view = addCard(tab, 'MCP servers');
    if (!servers.length) view.card.appendChild(el('div', '', 'No servers (or the folder is not trusted yet).'));
    view.card.classList.add('mcp');
    for (const s of servers) {
      const count = s.tools ? ` · ${s.tools.length} tools` : '';
      const row = el('div', 'row'), off = s.status === 'disabled';
      row.append(el('span', '', `${s.status === 'connected' ? '●' : '○'} ${s.name} — ${s.status}${count}`));
      if (s.name !== 'visualstudio') row.appendChild(button(off ? 'Enable' : 'Disable', () => send('mcpToggle', { tab: tab.id, name: s.name, enabled: off })));
      view.card.appendChild(row);
    }
    view.button('Edit .mcp.json', () => send('config', { tab: tab.id, item: 'mcpFile' }));
    view.button('Close', () => view.card.remove());
    view.show();
  }
  function showPlugins(tab, output) {
    let plugins = null;
    try { plugins = JSON.parse(output); } catch { /* el CLI devolvió texto */ }
    tab.log.querySelector('.plugins')?.remove();
    const view = addCard(tab, 'Plugins');
    view.card.classList.add('plugins');
    if (!Array.isArray(plugins)) view.card.appendChild(el('pre', '', output || 'No response.'));
    else if (!plugins.length) view.card.appendChild(el('div', '', 'No plugins installed.'));
    else for (const p of plugins) {
      const row = el('div', 'row');
      row.append(el('span', '', `${p.id || p.name} ${p.version || ''}`),
        button(p.enabled ? 'Disable' : 'Enable', () => send('plugin', { tab: tab.id, name: p.id || p.name, enable: !p.enabled })));
      view.card.appendChild(row);
    }
    view.card.appendChild(el('small', '', 'To install: use Terminal and run /plugin.'));
    view.button('Close', () => view.card.remove());
    view.show();
  }

  // ---------- tabs ----------
  function newTab(options = {}) {
    const tab = {
      id: options.id || 't' + Date.now() + '_' + (++nextTab), title: options.title || 'New', log: el('div', 'log'),
      mode: options.mode || defaults.mode, model: options.model ?? defaults.model, effort: options.effort || '',
      tools: new Map(), cards: new Map(), streamed: new Set(), stream: null, streamingId: null, busy: false, draft: '',
      queue: [], held: false, sent: [], recall: -1, turn: null, used: 0, window: 200000, limit: ''
    };
    tabs.set(tab.id, tab);
    logs.appendChild(tab.log);
    followEnd(tab.log);
    select(tab);
    if (options.open !== false) send('open', { tab: tab.id });
    return tab;
  }
  /**
   * The end of the conversation stays in view when the log changes size (the "Dilan is working" line appears, the input
   * box grows) while the user was at the end; and what is expanded near the bottom scrolls into view instead of opening
   * below the edge.
   */
  function followEnd(log) {
    let atEnd = true;
    log.addEventListener('scroll', () => { if (log.clientHeight) atEnd = log.scrollHeight - log.scrollTop - log.clientHeight < 80; });
    new ResizeObserver(() => { if (atEnd && log.clientHeight) log.scrollTop = log.scrollHeight; }).observe(log);
    // 'toggle' does not bubble: caught on the way down.
    log.addEventListener('toggle', e => {
      const node = e.target;
      if (!(node instanceof HTMLDetailsElement) || !node.open) return;
      requestAnimationFrame(() => {
        const box = log.getBoundingClientRect(), r = node.getBoundingClientRect();
        const below = r.bottom - box.bottom;
        // As much as fits, never pushing its own title out at the top.
        if (below > 0) log.scrollTop += Math.min(below + 8, Math.max(0, r.top - box.top - 8));
      });
    }, true);
  }
  /** A tab with no conversation yet: nothing shown, nothing restored or resumed, not working. */
  function isFresh(tab) {
    return !tab.busy && !tab.hasHistory && !tab.log.childElementCount;
  }
  function select(tab) {
    if (current) current.draft = input.value;
    current = tab;
    for (const other of tabs.values()) other.log.hidden = other !== tab;
    input.value = tab.draft;
    $('mode').value = tab.mode;
    renderModels();
    $('effort').value = tab.effort;
    hideSuggestions();
    showStatus();
    showQueue();
    showMeter();
    renderTabs();
    selectHooks.forEach(hook => hook(tab));
  }
  function closeTab(tab) {
    send('close', { tab: tab.id });
    const index = [...tabs.keys()].indexOf(tab.id);
    tabs.delete(tab.id);
    tab.log.remove();
    if (tab !== current) { renderTabs(); return; }
    current = null;
    const rest = [...tabs.values()];
    if (rest.length) select(rest[Math.max(0, index - 1)]);
    else newTab();
  }
  function setTitle(tab, text) {
    if (tab.title !== 'New') return;
    tab.title = text.length > 24 ? text.slice(0, 24) + '…' : text;
    send('title', { tab: tab.id, title: tab.title });
    renderTabs();
  }
  function renameTab(tab, holder) {
    const box = el('input');
    box.value = tab.title;
    const done = () => {
      if (box.value.trim()) { tab.title = box.value.trim(); send('title', { tab: tab.id, title: tab.title }); }
      renderTabs();
    };
    box.onkeydown = e => { e.stopPropagation(); if (e.key === 'Enter') done(); if (e.key === 'Escape') renderTabs(); };
    box.onblur = done;
    box.onclick = e => e.stopPropagation();
    holder.replaceChildren(box);
    box.select();
  }
  function renderTabs() {
    const bar = $('tabs');
    bar.textContent = '';
    for (const tab of tabs.values()) {
      const node = el('button', tab === current ? 'active' : '');
      const flag = tab.cards.size ? '❗' : tab.busy ? '●' : '';
      if (flag) node.appendChild(el('span', 'flag', flag));
      node.append(tab.title);
      const close = el('span', '', '×');
      close.title = 'Close';
      close.onclick = e => { e.stopPropagation(); closeTab(tab); };
      node.appendChild(close);
      node.onclick = () => { if (tab !== current) select(tab); };
      node.ondblclick = () => renameTab(tab, node);
      node.title = 'Double-click to rename';
      bar.appendChild(node);
    }
    bar.appendChild(button('+', () => newTab(), '', 'New conversation'));
  }

  // ---------- input and queue ----------
  function showStatus() {
    const busy = !!current?.busy;
    $('send').textContent = !busy ? 'Send' : input.value.trim() || images.length ? 'Queue' : 'Stop';
    $('status').hidden = !busy;
    $('status').textContent = 'Dilan is working…  (Esc to stop; what you send is queued)';
  }
  function setBusy(tab, value) {
    tab.busy = value;
    if (tab === current) showStatus();
    renderTabs();
  }
  function showQueue() {
    const box = $('queue');
    box.textContent = '';
    const tab = current;
    for (const item of tab?.queue || []) {
      const row = el('div', 'row');
      row.append(el('span', '', '⏳ ' + (item.text || 'Image').split('\n')[0]));
      if (tab.busy) row.appendChild(button('Send now', () => steer(tab, item), '', 'Send it now to steer what the agent is doing'));
      row.append(button('×', () => { tab.queue.splice(tab.queue.indexOf(item), 1); showQueue(); }, '', 'Remove from queue'));
      box.appendChild(row);
    }
    if (tab?.held && tab.queue.length && !tab.busy) box.appendChild(button('Send queue', () => { tab.held = false; sendQueued(tab); }));
    box.hidden = !box.childElementCount;
  }
  function sendQueued(tab) {
    const next = tab.queue.shift();
    if (next) ask(tab, next.text, next.images, next.includeContext, next.voice);
    if (tab === current) showQueue();
  }
  /** "Fix it" after an Explain or Debug: the same conversation goes on and applies the fix it proposed. */
  function offerFix(tab) {
    tab.log.querySelector('.fixOffer')?.remove();
    const followUp = tab.followUp;
    const view = addCard(tab, 'Apply the fix proposed?');
    view.card.classList.add('fixOffer');
    view.button('Fix it', () => { view.card.remove(); tab.followUp = null; tab.investigated = null; select(tab); ask(tab, followUp, [], true); }, true);
    view.button('Not now', () => view.card.remove());
    view.show();
  }
  function ask(tab, text, attached, includeContext, voice, options = {}) {
    const messageId = crypto.randomUUID();
    setTitle(tab, text || 'Image');
    userMessage(tab, text + (attached.length ? `\n[${attached.length} image(s)]` : ''), messageId);
    if (text) tab.sent.push(text);
    tab.recall = -1;
    tab.held = false;
    tab.turn = { files: new Map(), pending: new Map() };
    tab.log.scrollTop = tab.log.scrollHeight;
    send('send', { tab: tab.id, text, images: attached, includeContext, messageId, voice: !!voice, extra: options.extra, readOnly: !!options.readOnly, requireTool: options.requireTool || null });
    setBusy(tab, true);
    return messageId;
  }
  /** Sends a queued message without waiting for the current turn to end. */
  function steer(tab, item) {
    tab.queue.splice(tab.queue.indexOf(item), 1);
    const messageId = crypto.randomUUID();
    userMessage(tab, item.text, messageId);
    if (item.text) tab.sent.push(item.text);
    send('send', { tab: tab.id, text: item.text, images: item.images, includeContext: item.includeContext, messageId });
    showQueue();
  }
  function stop() {
    current.held = true;
    send('stop', { tab: current.id });
    showQueue();
  }
  function submit() {
    const text = input.value.trim();
    if (!text && !images.length) return;
    input.value = '';
    hideSuggestions();
    if (text === '/clear') { const old = current; newTab(); closeTab(old); return; }
    if (text === '/resume') { send('listSessions'); return; }
    if (submitHooks.some(hook => hook(text))) return;
    const attached = images;
    images = [];
    $('attachments').textContent = '';
    if (current.busy) {
      current.queue.push({ text, images: attached, includeContext: $('includeContext').checked });
      showQueue();
      showStatus();
    } else ask(current, text, attached, $('includeContext').checked);
  }

  // ---------- @ and / completion ----------
  function hideSuggestions() { suggestions.hidden = true; choices = []; }
  function showSuggestions(list) {
    choices = list; active = 0;
    suggestions.textContent = '';
    list.forEach((choice, i) => {
      const row = el('div', i === 0 ? 'active' : '', choice.label);
      if (choice.detail) row.appendChild(el('small', '', choice.detail));
      row.onmousedown = e => { e.preventDefault(); apply(i); };
      suggestions.appendChild(row);
    });
    suggestions.hidden = !list.length;
  }
  function apply(index) {
    const choice = choices[index];
    if (!choice) return;
    const before = input.value.slice(0, input.selectionStart), after = input.value.slice(input.selectionStart);
    const replaced = before.replace(choice.pattern, (m, lead) => lead + choice.insert + ' ');
    input.value = replaced + after;
    input.selectionStart = input.selectionEnd = replaced.length;
    hideSuggestions();
    input.focus();
  }
  function suggest() {
    const before = input.value.slice(0, input.selectionStart);
    const slash = before.match(/^\/([\w:-]*)$/), mention = before.match(/(^|\s)@([^\s@]*)$/), reference = before.match(/(^|\s)#([\w.]*)$/);
    if (slash) {
      showSuggestions(commands.filter(c => c.name.includes(slash[1])).slice(0, 30)
        .map(c => ({ label: '/' + c.name, detail: (c.description || '').slice(0, 80), insert: '/' + c.name, pattern: /()\/[\w:-]*$/ })));
    } else if (mention) {
      send('searchFiles', { query: mention[2], seq: ++fileSeq });
    } else if (reference) {
      send('searchRefs', { query: reference[2], seq: ++fileSeq });
    } else hideSuggestions();
  }
  /** Up and down arrows go through what was sent in this conversation. */
  function recall(step) {
    const sent = current.sent;
    if (!sent.length) return false;
    let index = current.recall < 0 ? sent.length : current.recall;
    index = Math.max(0, Math.min(sent.length, index + step));
    current.recall = index === sent.length ? -1 : index;
    input.value = sent[index] || '';
    showStatus();
    return true;
  }

  // ---------- adjuntos ----------
  function addFile(file) {
    const reader = new FileReader();
    if (/^image\/(png|jpeg|gif|webp)$/.test(file.type)) {
      reader.onload = () => {
        const image = { mediaType: file.type, data: reader.result.split(',')[1] };
        images.push(image);
        const thumb = el('img');
        thumb.src = reader.result;
        thumb.title = 'Click to remove';
        thumb.onclick = () => { images = images.filter(i => i !== image); thumb.remove(); };
        $('attachments').appendChild(thumb);
        showStatus();
      };
    } else {
      if (file.size > 10 * 1024 * 1024) { note(current, file.name + ': larger than 10 MB.'); return; }
      reader.onload = () => send('attach', { tab: current.id, name: file.name, data: reader.result.split(',')[1] || '' });
    }
    reader.readAsDataURL(file);
  }

  // ---------- menu ----------
  function exportConversation() {
    const parts = [...current.log.children].map(node => {
      if (node.classList.contains('user')) return '## You\n\n' + node.dataset.source;
      if (node.classList.contains('answer')) return '## Dilan\n\n' + node.dataset.source;
      if (node.classList.contains('tool')) return '> ' + node.querySelector('summary').textContent;
      return null;
    }).filter(Boolean);
    send('openText', { tab: current.id, name: 'conversation.md', text: parts.join('\n\n') + '\n' });
  }
  function fork() {
    const source = current;
    const tab = newTab({ open: false, title: source.title + ' (2)', mode: source.mode, model: source.model });
    send('fork', { tab: tab.id, from: source.id });
  }
  const menuItems = [
    ['Duplicate conversation', fork],
    ['New in a git worktree', () => { const tab = newTab({ open: false }); send('worktree', { tab: tab.id }); note(tab, 'The first message will create a worktree: this conversation will not touch your working copy.'); }],
    ['Focus view (hide tools)', () => current.log.classList.toggle('focus')],
    ['Bookmarked answers only', () => current.log.classList.toggle('marks')],
    ['Export conversation', exportConversation],
    null,
    ['Build now (no model requests)', () => send('build', { tab: current.id })],
    ['Review changes', () => run('Review the uncommitted changes, staged and not (git diff HEAD, and the new files git status lists), for bugs, risks and code that could be improved. Report each problem with reportFindings (file, line, severity, and what is wrong and how to fix it) and summarize at the end. Do not change anything.', { readOnly: true, requireTool: 'reportFindings' })],
    ['Review branch before PR', () => send('reviewBranch', { tab: current.id })],
    ['Write PR description', () => run('Write the title and description of a pull request for the commits of this branch against the main branch. Do not create it.')],
    ['Resolve merge conflicts', () => run('Find the merge conflicts (git status), resolve them keeping the intent of both sides, and build. Do not commit.')],
    ['Solve a GitHub issue…', () => { input.value = 'Read GitHub issue number  with gh and solve it in a new branch. Do not push without asking me.'; input.focus(); const at = input.value.indexOf('number ') + 7; input.setSelectionRange(at, at); }],
    ['Fix failing tests', () => send('fixFailingTests', { tab: current.id, round: 1, mode: current.mode })],
  ];
  // Explanation of each menu item, shown as a tooltip.
  const menuHelp = {
    'Duplicate conversation': 'Opens a copy of this conversation in a new tab, to try another direction without losing this one.',
    'New in a git worktree': 'A new conversation that works in a separate git worktree, so its changes do not touch your working copy.',
    'Focus view (hide tools)': 'Hides the tool calls and shows only your messages and the answers. Choose it again to show everything.',
    'Bookmarked answers only': 'Shows only the answers you bookmarked. Choose it again to show everything.',
    'Export conversation': 'Saves this conversation as a Markdown file.',
    'Build now (no model requests)': 'Builds the solution with Visual Studio. Makes no model requests and costs nothing.',
    'Review changes': 'Asks the agent to review your uncommitted changes for bugs and risks, without changing anything.',
    'Review branch before PR': 'Reviews the whole branch against the base branch (commits and changes not committed): findings next to the lines and in the Error List, the changes no test runs (measured with a coverage run), and the commit message and pull request it proposes. It changes nothing; Fix it applies the findings.',
    'Write PR description': 'Asks the agent for the title and description of a pull request for this branch. It does not create it.',
    'Resolve merge conflicts': 'Asks the agent to resolve the merge conflicts keeping the intent of both sides, and build. It does not commit.',
    'Solve a GitHub issue…': 'Prepares a request to solve a GitHub issue with gh in a new branch. Type the issue number and send.',
    'Fix failing tests': 'Dilan runs the tests first (no model). With a few failing, the agent fixes them here; with more, Dilan groups them by likely cause and each group is fixed in a conversation of its own (a clean context) and checked by running only its tests, in rounds until they pass or a round fixes none.',
    'Voice settings…': 'Interaction, voice model, language and microphone for talking to Dilan.',
    'MCP servers': 'Lists the MCP servers Claude Code can use in this folder.',
    'Plugins': 'Lists the Claude Code plugins installed.',
    'Skills, agents, commands and rules': 'Your skills, subagents, slash commands and rules, of the user and of this project. You can enable, disable or remove them.',
    'Account': 'Shows which Claude account Claude Code is signed in with.',
    'Sign in…': 'Signs in to your Claude account: a console opens and then your browser. Used by the Claude provider.',
    'User settings (permissions, hooks)': 'Opens your Claude Code settings.json: permission rules, hooks and environment for every project.',
    'Project settings': 'Opens the .claude/settings.json of this project: rules shared with your team.',
    'Project CLAUDE.md': 'Opens the instructions the agent reads in this project (CLAUDE.md).',
    'User CLAUDE.md': 'Opens your personal instructions, read in every project.',
    'Providers and models…': 'Choose Claude (your account) or another provider and its models: local servers, OpenAI, Gemini and more.',
    'Dilan settings…': 'All the settings of Dilan in one window, in blocks, with an explanation of each one.',
    'Settings…': 'Extensions > Dilan > Settings: providers and models, your Claude account, chat preferences, CLAUDE.md and settings files, skills, MCP servers, plugins and more, each with an explanation.',
    'Usage and limits': 'How much of your Claude plan you have used and when it resets. Only with the Claude provider.',
    'Agents and background tasks': 'Subagents and background commands running in this conversation, with Stop.',
    'My prompts': 'Your saved prompts, to reuse them with one click.',
    'Claude Code settings (settings.json)': 'Edits common Claude Code settings: output style, permission rules, hooks and memory.',
    'Panel preferences': 'How the panel behaves: send key, show thinking, text size.',
    'Remote Control…': 'Follow and drive this conversation from claude.ai/code or the Claude app. Only with the Claude provider.',
    'Update Claude Code (terminal)': 'Updates the Claude Code CLI in a terminal window. Needs internet.',
    'Diagnose Claude Code (terminal)': 'Runs claude doctor in a terminal window to find installation or configuration problems.',
    'Create pull request (GitHub)': 'Asks the agent to create a pull request with gh. It shows you everything and asks before pushing.',
    'Create pull request (Azure DevOps)': 'Asks the agent to create a pull request with az repos. It shows you everything and asks before pushing.',
  };
  function toggleMenu() {
    const menu = $('menu');
    if (!menu.hidden) { menu.hidden = true; return; }
    menu.textContent = '';
    // With the built-in agent the actions that need Claude Code are not offered.
    const hidden = window.claudeUi?.hiddenItems || new Set();
    for (const item of menuItems) {
      if (!item) { if (menu.lastChild && menu.lastChild.tagName !== 'HR') menu.appendChild(el('hr')); continue; }
      if (hidden.has(item[0])) continue;
      const row = el('div', '', item[0]);
      row.title = item[2] || menuHelp[item[0]] || '';
      row.onclick = () => { menu.hidden = true; item[1](); };
      menu.appendChild(row);
    }
    $('sessions').hidden = true;
    menu.hidden = false;
  }

  // ---------- historial ----------
  function renderSessions(filter) {
    const list = $('sessionRows');
    list.textContent = '';
    const wanted = filter.toLowerCase();
    const shown = sessionList.filter(s => (s.title + ' ' + (s.group || '')).toLowerCase().includes(wanted))
      .sort((a, b) => !a.group - !b.group || String(a.group).localeCompare(String(b.group)));
    if (!shown.length) list.appendChild(el('div', '', 'No saved conversations.'));
    let group = '';
    for (const s of shown) {
      if ((s.group || '') !== group) {
        group = s.group || '';
        list.appendChild(el('strong', 'group', group || 'Other'));
      }
      const open = s.tab && tabs.has(s.tab);
      const row = el('div', open ? 'row open' : 'row'), name = el('span', '', s.title);
      if (open) name.appendChild(el('em', 'openMark', '● open'));
      name.appendChild(el('small', '', s.date));
      // Open in a tab: a click goes to it (not a second copy of the same conversation).
      row.onclick = () => open ? goToOpen(s.tab) : resume(s);
      if (open) row.title = 'Open in a tab: click to go to it. Close the tab to delete it.';
      row.append(name,
        button('✎', e => {
          e.stopPropagation();
          const box = el('input');
          box.value = s.title;
          box.onclick = ev => ev.stopPropagation();
          box.onkeydown = ev => {
            if (ev.key === 'Enter' && box.value.trim()) send('renameSession', { id: s.id, name: box.value.trim() });
            if (ev.key === 'Escape') { ev.stopPropagation(); renderSessions(filter); }
          };
          name.replaceChildren(box);
          box.select();
        }, '', 'Rename'),
        button('🗀', e => {
          e.stopPropagation();
          const box = el('input');
          box.value = s.group || '';
          box.placeholder = 'Group name (empty: none)';
          box.onclick = ev => ev.stopPropagation();
          box.onkeydown = ev => {
            if (ev.key === 'Enter') send('groupSession', { id: s.id, group: box.value });
            if (ev.key === 'Escape') { ev.stopPropagation(); renderSessions(filter); }
          };
          name.replaceChildren(box);
          box.focus();
        }, '', 'Group'),
        button('🗄', e => { e.stopPropagation(); send('archiveSession', { id: s.id }); }, '', 'Archive (hide from the list)'),
        // Two clicks: the first asks, the second deletes (to the Recycle Bin).
        button('🗑', e => {
          e.stopPropagation();
          if (open) { sessionsNotice('That conversation is open in a tab: close the tab first, then delete it.'); return; }
          const target = e.currentTarget;
          if (target.classList.contains('confirm')) { send('deleteSession', { id: s.id }); return; }
          target.classList.add('confirm');
          target.textContent = 'Delete?';
          target.title = 'Click again to delete this conversation (it goes to the Recycle Bin)';
          setTimeout(() => { target.classList.remove('confirm'); target.textContent = '🗑'; }, 4000);
        }, '', 'Delete (to the Recycle Bin)'));
      list.appendChild(row);
    }
    if (archivedCount) list.appendChild(button(`Show ${archivedCount} archived`, () => send('unarchiveAll')));
  }
  function goToOpen(id) {
    $('sessions').hidden = true;
    select(tabs.get(id));
  }
  /** A message about the list, shown in the list (a note in the tab behind it would not be seen). */
  function sessionsNotice(text) {
    const box = $('sessionsNote');
    box.hidden = false;
    box.appendChild(el('div', '', text));
  }
  function clearSessionsNotice() { $('sessionsNote').textContent = ''; $('sessionsNote').hidden = true; }
  function resume(session) {
    $('sessions').hidden = true;
    const tab = isFresh(current) ? current : newTab();
    tab.hasHistory = true;
    tab.title = 'New';
    setTitle(tab, session.title);
    send('resume', { tab: tab.id, id: session.id });
  }

  // ---------- eventos ----------
  input.addEventListener('input', () => { current.recall = -1; suggest(); showStatus(); });
  input.addEventListener('keydown', e => {
    if (!suggestions.hidden) {
      if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
        e.preventDefault();
        suggestions.children[active].classList.remove('active');
        active = (active + (e.key === 'ArrowDown' ? 1 : choices.length - 1)) % choices.length;
        suggestions.children[active].classList.add('active');
        suggestions.children[active].scrollIntoView({ block: 'nearest' });
        return;
      }
      if (e.key === 'Tab' && !e.shiftKey || e.key === 'Enter') {
        // Enter on a command already typed in full sends it.
        if (e.key === 'Enter' && input.value === choices[active].insert) hideSuggestions();
        else { e.preventDefault(); apply(active); return; }
      }
      if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); hideSuggestions(); return; }
    }
    if (e.key === 'ArrowUp' && (!input.value || current.recall >= 0) && recall(-1)) { e.preventDefault(); return; }
    if (e.key === 'ArrowDown' && current.recall >= 0 && recall(1)) { e.preventDefault(); return; }
    if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) { e.preventDefault(); submit(); }
    if (e.key === 'Tab' && e.shiftKey) {
      e.preventDefault();
      const mode = $('mode');
      mode.selectedIndex = (mode.selectedIndex + 1) % mode.options.length;
      // Never turned on with the shortcut: they do not ask before acting.
      if (mode.value === 'bypassPermissions' || mode.value === 'unattended') mode.selectedIndex = 0;
      current.mode = mode.value;
      send('setMode', { tab: current.id, mode: mode.value });
    }
  });
  input.addEventListener('paste', e => {
    const files = [...e.clipboardData.files];
    if (!files.length) return;
    e.preventDefault();
    files.forEach(addFile);
  });
  document.addEventListener('dragover', e => e.preventDefault());
  document.addEventListener('drop', e => { e.preventDefault(); [...e.dataTransfer.files].forEach(addFile); });
  document.addEventListener('keydown', e => {
    if (e.key !== 'Escape') return;
    if (!$('menu').hidden) $('menu').hidden = true;
    else if (current?.busy) stop();
  });
  document.addEventListener('click', e => {
    if (!e.target.closest('#menu, #more')) $('menu').hidden = true;
    const copy = e.target.closest('button.copy');
    if (copy) {
      navigator.clipboard.writeText(copy.closest('.code').querySelector('code').textContent)
        .then(() => { copy.textContent = '✓'; setTimeout(() => { copy.textContent = '⧉'; }, 1200); });
      return;
    }
    const link = e.target.closest('a[data-href]');
    if (!link) return;
    const href = link.dataset.href;
    if (/^https?:/i.test(href)) window.open(href);
    else {
      const [path, anchor] = href.split('#');
      const line = /^L(\d+)/.exec(anchor || '') || /:(\d+)$/.exec(path);
      send('openFile', { path: path.replace(/:\d+$/, ''), line: line ? Number(line[1]) : 0 });
    }
  });

  $('send').onclick = () => { if (current.busy && !input.value.trim() && !images.length) stop(); else submit(); };
  $('terminal').onclick = () => send('terminal', { tab: current.id });
  $('history').onclick = () => { $('menu').hidden = true; if ($('sessions').hidden) send('listSessions'); else $('sessions').hidden = true; };
  $('more').onclick = toggleMenu;
  $('build').onclick = () => run('Build the solution (an incremental build, as Visual Studio does after a change: not a rebuild) and fix all the errors until it builds without errors.');
  $('mic').onclick = () => { input.focus(); send('voice', { tab: current.id }); };
  $('mic').oncontextmenu = e => { e.preventDefault(); send('voiceOpenSettings'); };

  // ---------- voz ----------
  let voice = null; // last settings received
  const saveVoice = () => send('voiceSet', {
    interaction: $('voiceInteraction').value, model: $('voiceModel').value, language: $('voiceLanguage').value,
    microphone: $('voiceMicrophone').value
  });
  const voiceFields = ['voiceInteraction', 'voiceModel', 'voiceLanguage', 'voiceMicrophone'];
  for (const id of voiceFields) $(id).onchange = saveVoice;
  $('voiceDownload').onclick = () => send(voice.downloading ? 'voiceCancel' : 'voiceDownload');
  $('voiceDelete').onclick = () => send('voiceDelete');
  $('voiceClose').onclick = () => { $('voice').hidden = true; };

  function showVoiceSettings(m) {
    voice = m;
    if (m.open) $('voice').hidden = false;
    const select = $('voiceModel');
    select.textContent = '';
    for (const model of m.models) {
      select.add(new Option(`${model.label} · ${model.megabytes} MB${model.installed ? ' · downloaded' : ''}`, model.value));
    }
    select.value = m.model;
    $('voiceInteraction').value = m.interaction;
    $('voiceLanguage').value = m.language;
    const mics = $('voiceMicrophone');
    mics.textContent = '';
    mics.add(new Option('Windows default', ''));
    for (const name of m.microphones || []) mics.add(new Option(name, name));
    if (m.microphone && !(m.microphones || []).includes(m.microphone)) mics.add(new Option(m.microphone + ' (not connected)', m.microphone));
    mics.value = m.microphone || '';
    const chosen = m.models.find(x => x.value === m.model);
    const windows = m.interaction === 'WindowsDictation';
    for (const node of document.querySelectorAll('#voice .whisper')) node.hidden = windows;
    $('voiceDownload').hidden = windows || (chosen.installed && !m.downloading);
    $('voiceDownload').textContent = m.downloading ? `Cancel (${m.percent}%)` : `Download (${chosen.megabytes} MB)`;
    $('voiceDelete').hidden = windows || !chosen.installed || m.downloading;
    for (const id of voiceFields) $(id).disabled = m.downloading;
    $('voiceNote').textContent = m.message || (windows
      ? 'Uses Windows voice typing (Win+H) in the input box.'
      : 'Speech is transcribed on this computer. The model comes from huggingface.co. Permissions are never approved by voice.');
  }

  const voiceStates = {
    opening: '… Opening the microphone',
    listening: '🎤 Listening… (press again to send)', wake: '🎤 Say “Dilan, …” (press again to turn off)',
    transcribing: '… Transcribing', speaking: '🔊 Speaking (press the microphone to interrupt)'
  };
  function showVoiceState(state) {
    $('voiceStatus').textContent = voiceStates[state] || '';
    $('voiceStatus').hidden = !voiceStates[state];
    $('mic').classList.toggle('on', !!voiceStates[state]);
  }

  /** Dictated text goes to the active tab; if it is busy, to the queue. */
  function sayToClaude(text) {
    const tab = current;
    const includeContext = $('includeContext').checked;
    send('voiceSent', { tab: tab.id });
    if (tab.busy) {
      tab.queue.push({ text, images: [], includeContext, voice: true });
      showQueue();
      showStatus();
    } else ask(tab, text, [], includeContext, true);
  }
  $('attach').onclick = () => $('file').click();
  $('file').onchange = e => { [...e.target.files].forEach(addFile); e.target.value = ''; };
  $('meter').onclick = () => { if (!current.busy) ask(current, '/context', [], false); };
  $('sessionSearch').oninput = e => renderSessions(e.target.value);
  $('sessionsClose').onclick = () => { $('sessions').hidden = true; clearSessionsNotice(); input.focus(); };
  // Two clicks, as deleting one: the first says how many go and how many stay (open in a tab), the second sends them to the Recycle Bin.
  $('sessionsClear').onclick = e => {
    const target = e.currentTarget;
    const reset = () => { target.classList.remove('confirm'); target.textContent = '🗑 Clear all'; };
    if (target.classList.contains('confirm')) { send('deleteAllSessions'); reset(); return; }
    clearSessionsNotice();
    const total = sessionList.length + archivedCount;
    const open = sessionList.filter(s => s.tab && tabs.has(s.tab)).length + archivedOpen;
    if (!total) { sessionsNotice('There are no saved conversations.'); return; }
    if (open >= total) { sessionsNotice(`All ${total} conversation(s) are open in tabs (marked ● open): close their tabs to delete them.`); return; }
    target.classList.add('confirm');
    target.textContent = open ? `Delete ${total - open}? (${open} open kept)` : `Delete all ${total}?`;
    target.title = open ? `${total - open} go to the Recycle Bin; ${open} open in a tab are kept (marked ● open).` : `All ${total} go to the Recycle Bin.`;
    setTimeout(reset, 5000);
  };
  $('sessionSearch').onkeydown = e => { if (e.key === 'Escape') $('sessionsClose').onclick(); };
  $('mode').onchange = e => { current.mode = e.target.value; send('setMode', { tab: current.id, mode: current.mode }); };
  $('model').onchange = e => {
    if (activeProfile().kind === 'Claude') { current.model = e.target.value; send('setModel', { tab: current.id, model: current.model }); }
    else send('useProvider', { id: activeProvider, model: e.target.value });
  };
  $('providerSelect').onchange = e => send('useProvider', { id: e.target.value, model: '' });

  function activeProfile() {
    return providers.find(p => p.id === activeProvider) || { id: 'claude', name: 'Claude', kind: 'Claude', models: [], model: '' };
  }
  /** Provider combo: the providers configured in Settings, Claude first. */
  function renderProviders() {
    const select = $('providerSelect');
    select.length = 0;
    for (const p of providers.length ? providers : [activeProfile()]) select.add(new Option(p.name, p.id));
    select.value = activeProvider;
  }
  /** Model combo: with Claude the models of Claude Code (per conversation); with other providers, the models configured for it. */
  function renderModels() {
    const select = $('model'), p = activeProfile();
    select.length = 0;
    if (p.kind === 'Claude') {
      select.add(new Option('Default model', ''));
      for (const model of cliModels) if (model.value !== 'default') addOption(select, model.value, model.displayName);
      if (defaults.model) addOption(select, defaults.model, defaults.model);
      if (current && current.model) addOption(select, current.model, current.model);
      select.value = current ? current.model : '';
      select.title = 'Model of this conversation';
    } else {
      for (const model of p.models) select.add(new Option(model, model));
      if (!p.models.length) select.add(new Option('No models: add them in Settings', ''));
      select.value = p.model;
      select.title = 'Model of ' + p.name + ' (used by every conversation)';
    }
  }
  $('effort').onchange = e => { current.effort = e.target.value; send('setEffort', { tab: current.id, effort: current.effort }); };

  /** Request started from a button or a menu; if the tab is busy it uses another one. */
  let preparedTab = null, preparedNote = null;

  // ---------- Profile with Dilan: the call tree of a CPU profile, as a profiler shows it ----------
  function showProfile(tab, m) {
    if (m.error) {
      append(tab, el('div', 'msg error', m.error));
      if (m.diagsession) { const view = addCard(tab); view.button('Open in Visual Studio profiler', () => send('openProfile', { path: m.diagsession })); view.show(); }
      return;
    }
    const view = addCard(tab, `⏱ CPU profile of ${m.label}: ${m.cpuMs} ms (${m.samples} samples)`);
    view.card.classList.add('profile');
    view.card.appendChild(el('small', '', 'CPU time: time spent waiting (I/O, sleeps, locks) is not counted. Click a function to open its code.'));
    const bar = el('div', 'profileBar'), body = el('div', 'profileBody');
    let sortBy = 'total', mode = 'tree';
    const total = m.tree.total || 1;
    const percent = ms => (100 * ms / total).toFixed(1) + '%';
    const open = node => { if (node.file) send('openFile', { path: node.file, line: node.line || 0 }); };
    const nameCell = node => {
      const name = el('span', 'fn' + (node.file ? ' link' : ''), node.name);
      if (node.file) { name.title = node.file + ':' + node.line; name.onclick = e => { e.stopPropagation(); open(node); }; }
      return name;
    };
    const sorted = children => [...(children || [])].sort((a, b) => b[sortBy] - a[sortBy]);
    function row(node, depth) {
      const wrap = el('div', 'pnode'), line = el('div', 'prow');
      const has = (node.children || []).length > 0;
      const toggle = el('span', 'ptoggle', has ? '▸' : ' ');
      const meter = el('span', 'pmeter');
      meter.style.width = Math.max(1, Math.round(60 * node.total / total)) + 'px';
      line.style.paddingLeft = (depth * 14) + 'px';
      line.append(toggle, nameCell(node), el('span', 'pnum', node.total + ' ms'), el('span', 'pnum self', node.self + ' ms'), el('span', 'pnum', percent(node.total)), meter);
      wrap.appendChild(line);
      let kids = null;
      wrap.expand = (on = !kids || kids.hidden) => {
        if (!has) return null;
        if (!kids) { kids = el('div', 'pkids'); for (const child of sorted(node.children)) kids.appendChild(row(child, depth + 1)); wrap.appendChild(kids); }
        kids.hidden = !on;
        toggle.textContent = on ? '▾' : '▸';
        return kids;
      };
      line.onclick = () => wrap.expand();
      wrap.node = node;
      return wrap;
    }
    function hotPath() {
      renderTree();
      let wrap = body.querySelector('.pnode');
      body.querySelectorAll('.hot').forEach(r => r.classList.remove('hot'));
      while (wrap && wrap.node) {
        wrap.firstChild.classList.add('hot');
        const kids = wrap.expand(true);
        if (!kids) break;
        const next = [...kids.children].sort((a, b) => b.node.total - a.node.total)[0];
        if (!next || next.node.total * 5 < wrap.node.total) break;
        wrap = next;
      }
    }
    function renderTree() {
      body.textContent = '';
      body.appendChild(header(['Function', 'Total', 'Self', '%']));
      const root = row(m.tree, 0);
      body.appendChild(root);
      root.expand(true);
    }
    function header(names) {
      const h = el('div', 'prow phead');
      h.append(el('span', 'ptoggle', ''));
      names.forEach((n, i) => {
        const cell = el('span', i === 0 ? 'fn' : 'pnum', n + (n.toLowerCase() === sortBy ? ' ▼' : ''));
        if (n === 'Total' || n === 'Self') { cell.classList.add('link'); cell.onclick = () => { sortBy = n.toLowerCase(); mode === 'tree' ? renderTree() : renderFunctions(); }; }
        h.appendChild(cell);
      });
      return h;
    }
    function renderFunctions() {
      body.textContent = '';
      body.appendChild(header(['Function', 'Total', 'Self', '%']));
      for (const f of sorted(m.functions)) {
        const line = el('div', 'prow');
        line.append(el('span', 'ptoggle', ''), nameCell(f), el('span', 'pnum', f.total + ' ms'), el('span', 'pnum self', f.self + ' ms'), el('span', 'pnum', percent(f.total)));
        line.onclick = () => open(f);
        body.appendChild(line);
      }
    }
    const tabButton = (text, action) => { const b = button(text, action); bar.appendChild(b); return b; };
    tabButton('Call tree', () => { mode = 'tree'; renderTree(); });
    tabButton('Hot path', () => { mode = 'tree'; hotPath(); });
    tabButton('Functions', () => { mode = 'functions'; renderFunctions(); });
    view.card.append(bar, body);
    hotPath();
    view.button('Explain with Dilan', () => {
      let target = tab;
      if (target.busy) { newTab(); target = current; }
      select(target);
      ask(target, m.explain, [], true, false, { extra: '<profile>\n' + m.summary + '\n</profile>', readOnly: true });
    }, true);
    if (m.diagsession) view.button('Open in Visual Studio profiler', () => send('openProfile', { path: m.diagsession }));
    view.show();
  }
  function run(text, options) {
    if (current.busy) newTab();
    ask(current, text, [], true, false, options);
  }

  // ---------- plugin messages ----------
  function addOption(select, value, label) {
    if (![...select.options].some(o => o.value === value)) select.add(new Option(label, value));
  }
  const handlers = {
    cli: (m, tab) => onCli(tab, m.message, m.history),
    permission: (m, tab) => addPermission(tab, m),
    permissionResolved: (m, tab) => { tab.cards.get(m.id)?.remove(); tab.cards.delete(m.id); renderTabs(); },
    rewind: (m, tab) => addRewind(tab, m),
    busy: (m, tab) => {
      setBusy(tab, m.busy);
      if (!m.busy) { tab.held = true; if (tab === current) showQueue(); }
    },
    error: (m, tab) => append(tab || current, el('div', 'msg error', m.text)),
    info: (m, tab) => note(tab || current, m.text),
    buildResult: (m, tab) => addBuildResult(tab, m.result),
    testResult: (m, tab) => addTestResult(tab, m.result),
    exception: () => current && addException(),
    mcp: (m, tab) => showMcp(tab, m.status),
    plugins: (m, tab) => showPlugins(tab, m.output),
    skills: (m, tab) => showSkills(tab, m.items),
    pending: m => showPending(m.files),
    references: m => {
      if (m.seq !== fileSeq) return;
      showSuggestions(m.items.map(i => ({ label: i.label, detail: i.detail, insert: i.insert, pattern: /(^|\s)#[\w.]*$/ })));
    },
    // A request of a Visual Studio menu. Test actions come with the run Dilan made first (extra) and say whether it is an
    // investigation (readOnly: no edits, then "Fix it") in the tab that showed "preparing".
    prompt: m => {
      let tab = preparedTab && tabs.has(preparedTab.id) ? preparedTab : current;
      preparedTab = null;
      preparedNote = null;
      if (tab.busy) { newTab(); tab = current; }
      if (tab !== current) select(tab);
      tab.followUp = m.followUp || null;
      tab.investigated = m.followUp ? m.filter : null;
      // Write Unit Tests: Dilan measures the coverage again when this turn ends.
      tab.coverageCheck = m.coverageCheck || null;
      ask(tab, m.text, [], true, false, { extra: m.extra, readOnly: m.readOnly, requireTool: m.requireTool });
    },
    // The agent learned a convention from the user: save it for the next conversations, or not.
    conventionOffer: (m, tab) => {
      tab = tab || current;
      // One card per turn: the model's wording replaces the sentence Dilan took from the message, while it is not answered.
      const open = tab.conventionCard;
      if (open && open.isConnected && open.querySelector('.actions')) {
        if (m.fromModel) { open.querySelector('.rule').textContent = m.rule; open.rule = m.rule; }
        return;
      }
      const view = addCard(tab, '📌 Remember this for the project?');
      tab.conventionCard = view.card;
      view.card.rule = m.rule;
      view.card.classList.add('convention');
      view.card.appendChild(el('div', 'rule', m.rule));
      view.card.appendChild(el('small', '', 'Saved under “## Conventions”: Dilan (and Claude Code) read it at the start of every conversation, so you do not have to say it again.'));
      const save = where => { view.card.querySelector('.actions')?.remove(); send('saveConvention', { tab: tab.id, rule: view.card.rule, where }); };
      if (m.hasFolder) {
        view.button('Save in CLAUDE.md (team)', () => save('project'), true);
        view.button('Only for me (CLAUDE.local.md)', () => save('local'));
      }
      view.button('Not now', () => view.card.remove());
      view.show();
    },
    conventionSaved: (m, tab) => {
      const line = note(tab || current, m.text + ' ');
      const open = el('a', '', 'Open it');
      open.href = '#';
      open.onclick = e => { e.preventDefault(); send('openFile', { path: m.path, line: 0 }); };
      line.appendChild(open);
    },
    preparing: m => {
      // A conversation of its own, unless the current one is still empty.
      if (!isFresh(current)) newTab();
      preparedTab = current;
      preparedNote = note(current, m.text);
    },
    profileProgress: m => { if (preparedNote) preparedNote.textContent = preparedNote.textContent.replace(/(…|: .*)$/, ': ' + m.text); },
    profile: m => {
      const tab = preparedTab && tabs.has(preparedTab.id) ? preparedTab : current;
      preparedTab = null;
      preparedNote?.remove();
      preparedNote = null;
      showProfile(tab, m);
    },
    // Fix with Dilan: in the conversation that investigated these tests, if there is one; else a new request.
    fixTests: m => {
      const tab = [...tabs.values()].find(t => t.investigated === m.filter && !t.busy);
      if (!tab) { send('prepareTests', { action: 'Fix', filter: m.filter }); return; }
      tab.log.querySelector('.fixOffer')?.remove();
      tab.followUp = null;
      tab.investigated = null;
      select(tab);
      ask(tab, m.followUp, [], true);
    },
    remote: m => {
      // The commands of the panel itself, as when typed.
      if (m.text === '/resume') { send('listSessions'); return; }
      if (m.newTab || current.busy) newTab();
      if (m.effort != null) { current.effort = m.effort; $('effort').value = m.effort; send('setEffort', { tab: current.id, effort: m.effort }); }
      if (m.mode) { current.mode = m.mode; $('mode').value = m.mode; send('setMode', { tab: current.id, mode: m.mode }); }
      ask(current, m.text, [], true);
    },
    voiceSettings: m => showVoiceSettings(m),
    voiceProgress: m => {
      if (!voice) return;
      voice.percent = m.percent;
      $('voiceDownload').textContent = `Cancel (${m.percent}%)`;
    },
    voiceState: m => showVoiceState(m.state),
    voiceInput: m => current && sayToClaude(m.text),
    voiceNotice: m => current && note(current, m.text),
    sessionsNotice: m => $('sessions').hidden ? current && note(current, m.text) : sessionsNotice(m.text),
    voiceStop: () => current?.busy && stop(),
    workspace: () => {
      for (const tab of tabs.values()) tab.log.remove();
      tabs.clear();
      current = null;
      $('sessions').hidden = true;
    },
    restore: m => {
      // A restored tab has a conversation even before its messages are shown: it is not a new one.
      for (const saved of m.tabs || []) newTab(Object.assign({ open: false }, saved, { title: saved.title || 'Conversation' })).hasHistory = true;
      if (!current) newTab();
    },
    insert: m => {
      const at = input.selectionStart;
      input.value = input.value.slice(0, at) + m.text + input.value.slice(at);
      input.selectionStart = input.selectionEnd = at + m.text.length;
      input.focus();
    },
    settings: m => {
      defaults = { mode: m.mode || 'default', model: m.model || '' };
      allowBypass = !!m.allowBypass;
      const bypass = [...$('mode').options].find(o => o.value === 'bypassPermissions');
      if (allowBypass) addOption($('mode'), 'bypassPermissions', 'Bypass permissions (dangerous)');
      else bypass?.remove();
      providers = m.providers || [];
      activeProvider = m.activeProvider || 'claude';
      renderProviders();
      renderModels();
      $('title').textContent = m.folder ? m.folder.split('\\').pop() : 'Open a solution or folder';
    },
    capabilities: m => {
      commands = [...(m.commands || []), { name: 'clear', description: 'New conversation' }, { name: 'resume', description: 'Resume a conversation' },
        { name: 'btw', description: 'Ask something on the side without interrupting the work' }];
      cliModels = m.models || [];
      renderModels();
    },
    sessions: m => {
      sessionList = m.sessions;
      archivedCount = m.archived || 0;
      archivedOpen = m.archivedOpen || 0;
      $('sessions').hidden = false;
      renderSessions($('sessionSearch').value);
      $('sessionSearch').focus();
    },
    files: m => {
      if (m.seq !== fileSeq) return;
      showSuggestions(m.files.map(f => ({
        label: f.split('/').pop(), detail: f,
        insert: '@' + (f.includes(' ') ? '"' + f + '"' : f), pattern: /(^|\s)@[^\s@]*$/
      })));
    },
    selection: m => { $('selection').textContent = m.lines ? `${m.file} (${m.lines} lines)` : m.file; },
    theme: m => { for (const key of ['bg', 'fg', 'border', 'input', 'muted']) document.documentElement.style.setProperty('--' + key, m[key]); }
  };
  function receive(data) {
    const tab = data.tab ? tabs.get(data.tab) : null;
    // capabilities applies to every tab; the rest with a target is ignored if the tab was closed.
    if (data.tab && !tab && data.type !== 'capabilities') return;
    handlers[data.type]?.(data, tab);
  }
  // What extras.js uses, which loads afterwards and before any message arrives.
  window.claudeUi = {
    $, el, button, append, note, send, addCard, handlers, menuItems, markdown, ask, run, current: () => current,
    onSubmit: hook => submitHooks.push(hook), onSelect: hook => selectHooks.push(hook),
    onTurnEnd: hook => turnEndHooks.push(hook), newTab, select, setTitle, tabs, fileName
  };
  if (host) host.addEventListener('message', e => receive(e.data));
  else { window.claudeTest = receive; window.claudeSent = []; } // preview outside Visual Studio
  send('ready');
  // The host plays no "done" sound while the user is looking at the chat.
  window.addEventListener('focus', () => send('focus', { focused: true }));
  window.addEventListener('blur', () => send('focus', { focused: false }));
  send('focus', { focused: document.hasFocus() });
})();
