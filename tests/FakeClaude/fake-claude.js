// CLI simulado: habla el protocolo stream-json sin llamar a ningún modelo, para probar la extensión gratis.
// "cambia <fichero> <texto> <nuevo>" simula una edición con aviso previo y permiso.
const fs = require('fs'), path = require('path'), readline = require('readline'), crypto = require('crypto');
const args = process.argv.slice(2);
const option = name => { const i = args.indexOf(name); return i >= 0 ? args[i + 1] : ''; };
const system = option('--system-prompt');
const out = message => process.stdout.write(JSON.stringify(message) + '\n');
const waiting = new Map();
let hooks = [], next = 0, sessionId = option('--resume') || crypto.randomUUID();

const ask = request => new Promise(resolve => {
  const id = 'cli_' + (++next);
  waiting.set(id, resolve);
  out({ type: 'control_request', request_id: id, request });
});
const say = text => out({ type: 'assistant', message: { id: 'm' + (++next), content: [{ type: 'text', text }], usage: { input_tokens: 1000, output_tokens: 10 } } });
const done = text => out({ type: 'result', subtype: 'success', is_error: false, result: text, duration_ms: 100, usage: { output_tokens: 10 }, session_id: sessionId });

// Respuestas de las peticiones aisladas (corregir y chat en línea).
function isolated(prompt) {
  if (system.includes('SEARCH')) {
    const line = /^The line is: (.*)$/m.exec(prompt)[1];
    const file = prompt.slice(prompt.indexOf('<file>\n') + 7, prompt.indexOf('\n</file>')).split(/\r?\n/);
    const full = file.find(l => l.trim() === line);
    return `<<<<<<< SEARCH\n${full}\n=======\n${full} // corregido\n>>>>>>> REPLACE`;
  }
  const region = /<EDIT>([\s\S]*)<\/EDIT>/.exec(prompt);
  return region ? '// editado\n' + region[1] : '';
}

async function turn(text) {
  out({ type: 'system', subtype: 'init', session_id: sessionId, cwd: process.cwd(), permissionMode: option('--permission-mode') || 'default' });
  const match = /^cambia (\S+) (\S+) (\S+)/.exec(text);
  if (!match) { say('Respuesta simulada a: ' + text); return done(''); }

  const file = path.resolve(match[1]);
  const input = { file_path: file, old_string: match[2], new_string: match[3] };
  const toolUse = 'tu_' + (++next);
  out({ type: 'assistant', message: { id: 'm' + next, content: [{ type: 'tool_use', id: toolUse, name: 'Edit', input }] } });
  for (const hook of hooks)
    for (const callback of hook.hookCallbackIds)
      await ask({ subtype: 'hook_callback', callback_id: callback, input: { tool_name: 'Edit', tool_input: input }, tool_use_id: toolUse });
  const answer = await ask({ subtype: 'can_use_tool', tool_name: 'Edit', input });
  const allowed = answer.response && answer.response.behavior === 'allow';
  if (allowed) {
    const used = answer.response.updatedInput;
    fs.writeFileSync(file, fs.readFileSync(file, 'utf8').replace(used.old_string, used.new_string));
  }
  out({ type: 'user', message: { content: [{ type: 'tool_result', tool_use_id: toolUse, content: allowed ? 'ok' : 'denied', is_error: !allowed }] } });
  say(allowed ? 'He hecho el cambio.' : 'No he cambiado nada.');
  done('');
}

readline.createInterface({ input: process.stdin }).on('line', line => {
  const message = JSON.parse(line);
  if (message.type === 'control_response') {
    const resolve = waiting.get(message.response.request_id);
    waiting.delete(message.response.request_id);
    if (resolve) resolve(message.response);
  } else if (message.type === 'control_request') {
    const request = message.request;
    if (request.subtype === 'initialize') hooks = (request.hooks && request.hooks.PreToolUse) || [];
    const response = request.subtype === 'initialize' ? { commands: [], models: [] } : request.subtype === 'mcp_status' ? { mcpServers: [] } : {};
    out({ type: 'control_response', response: { subtype: 'success', request_id: message.request_id, response } });
  } else if (message.type === 'user') {
    const content = message.message.content;
    const text = content.filter(c => c.type === 'text').map(c => c.text)[0] || '';
    if (system) done(isolated(text));
    else turn(text);
  }
}).on('close', () => process.exit(0));
