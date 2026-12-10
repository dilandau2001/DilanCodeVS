// Remote control of Dilan in the running Visual Studio (started with DILAN_REMOTE=1). Never prints the token.
// node dilan.js status
// node dilan.js ask "prompt" [--new] [--allow] [--timeout=600] [--effort=low|medium|high|xhigh|max] [--mode=default|acceptEdits|plan|auto|unattended]   sends the prompt, waits for the turn, answers permissions with --allow
// node dilan.js wait [--allow] [--timeout=600]
// node dilan.js answer <id> [deny]   |  stop  |  keepAll  |  undoAll
// node dilan.js quickFix <path> <line> [problem]
// node dilan.js tool <name> '<json args>'   calls an IDE tool (readOutput, getIdeState, captureWindow...)
const fs = require('fs'), path = require('path'), os = require('os');
const args = process.argv.slice(2).filter(a => !a.startsWith('--'));
const flags = Object.fromEntries(process.argv.slice(2).filter(a => a.startsWith('--')).map(a => { const [k, v] = a.slice(2).split('='); return [k, v ?? true]; }));
const dir = path.join(os.homedir(), '.claude', 'ide');
const locks = fs.readdirSync(dir).filter(f => f.endsWith('.lock')).map(f => {
  try { return { f, d: JSON.parse(fs.readFileSync(path.join(dir, f))), t: fs.statSync(path.join(dir, f)).mtimeMs }; } catch { return null; }
}).filter(x => x && x.d.ideName === 'Visual Studio' && (x.d.workspaceFolders || []).some(w => w.includes(flags.folder || 'ShopSample')))
  .filter(x => { try { process.kill(x.d.pid, 0); return true; } catch { return false; } })
  .sort((a, b) => b.t - a.t);
if (!locks.length) { console.log('No running Visual Studio with that solution.'); process.exit(2); }
const lock = locks[0];
const ws = new WebSocket('ws://127.0.0.1:' + parseInt(lock.f), { headers: { 'x-claude-code-ide-authorization': lock.d.authToken } });
let id = 0; const pending = new Map();
ws.onmessage = e => { const m = JSON.parse(e.data); pending.get(m.id)?.(m); };
ws.onerror = e => { console.log('WebSocket error', e.message || ''); process.exit(3); };
const rpc = (method, params, ms = 600000) => new Promise((res, rej) => {
  const i = ++id; pending.set(i, res); ws.send(JSON.stringify({ jsonrpc: '2.0', id: i, method, params }));
  setTimeout(() => rej(new Error('timeout ' + method)), ms);
});
const remote = async (action, extra = {}) => {
  const m = await rpc('dilan/remote', { action, ...extra });
  if (m.error) throw new Error(m.error.message);
  return m.result;
};
const sleep = ms => new Promise(r => setTimeout(r, ms));
const short = (o, n = 300) => { const s = typeof o === 'string' ? o : JSON.stringify(o); return s.length > n ? s.slice(0, n) + '…' : s; };

// idlePolls: how many polls in a row (3 s each) with no tab working mean it ended; a queue of tasks rests between them.
async function waitTurn(allow, timeoutSec, idlePolls = 2) {
  const end = Date.now() + timeoutSec * 1000;
  let sawBusy = false, idle = 0;
  while (Date.now() < end) {
    const s = await remote('status');
    const busy = s.tabs.some(t => t.busy);
    for (const t of s.tabs) for (const p of t.permissions || []) {
      console.log(`permission ${p.id}: ${p.tool} ${short(p.input, 200)}`);
      if (allow) { await remote('answer', { id: p.id, allow: true }); console.log('  -> allowed'); }
    }
    if (busy) { sawBusy = true; idle = 0; } else if (++idle >= (sawBusy ? idlePolls : Math.max(10, idlePolls))) return s;
    await sleep(3000);
  }
  console.log('Timed out waiting; the turn is still running.');
  return remote('status');
}

ws.onopen = async () => {
  try {
    await rpc('initialize', { protocolVersion: '2025-03-26' });
    const cmd = args[0] || 'status';
    let result;
    switch (cmd) {
      case 'status': result = await remote('status'); break;
      case 'ask':
        await remote('ask', { text: args[1], newTab: !!flags.new, effort: flags.effort, mode: flags.mode });
        result = await waitTurn(!!flags.allow, +(flags.timeout || 600));
        break;
      // night "task 1" "task 2" ...: a night shift with those tasks; waits until all of them end.
      case 'night':
        await remote('nightShift', { tasks: args.slice(1) });
        result = await waitTurn(!!flags.allow, +(flags.timeout || 3600), 40);
        break;
      case 'wait': result = await waitTurn(!!flags.allow, +(flags.timeout || 600)); break;
      // answer <id> [allow|deny] ["what the user writes with the rejection"]
      case 'answer': result = await remote('answer', { id: args[1], allow: args[2] !== 'deny', reason: args[3] }); break;
      case 'stop': case 'keepAll': case 'undoAll': result = await remote(cmd); break;
      case 'suggest': result = await remote('suggest', { path: args[1], line: +args[2], column: args[3] ? +args[3] : undefined }); break;
      case 'editorCommand': result = await remote('editorCommand', { name: args[1], args: args[2] }); break;
      case 'use': result = await remote('use', { provider: args[1], model: args[2] }); break;
      // testAction Explain|Debug|Profile|Fix "Suite.Test" [more tests]: as from Test Explorer; waits for the turn unless Profile.
      case 'testAction':
        await remote('testAction', { kind: args[1], tests: args.slice(2) });
        result = args[1] === 'Profile' ? 'started' : await waitTurn(!!flags.allow, +(flags.timeout || 600));
        break;
      // fixFailingTests [--mode=unattended]: Fix failing tests, as from the menu (grouped by cause when there are many); waits.
      case 'fixFailingTests':
        await remote('fixFailingTests', { mode: flags.mode, filter: args[1] });
        result = await waitTurn(!!flags.allow, +(flags.timeout || 3600), 40);
        break;
      // reviewBranch: Review branch before PR, as from the menu; waits for the review.
      case 'reviewBranch':
        await remote('reviewBranch');
        result = await waitTurn(!!flags.allow, +(flags.timeout || 1800));
        break;
      // writeTests <file> [first last]: Write Unit Tests from the lines no test runs; waits for the turn and Dilan's coverage check.
      case 'writeTests':
        await remote('writeTests', { path: args[1], first: args[2] ? +args[2] : undefined, last: args[3] ? +args[3] : undefined });
        result = await waitTurn(!!flags.allow, +(flags.timeout || 1800));
        break;
      case 'quickFix': result = await remote('quickFix', { path: args[1], line: +args[2], problem: args[3] }); break;
      case 'tool': {
        const m = await rpc('tools/call', { name: args[1], arguments: JSON.parse(args[2] || '{}') });
        result = m.error ? 'RPC ERROR ' + m.error.message : (m.result.isError ? 'TOOL ERROR ' : '') + m.result.content.map(c => c.text ?? `[${c.type}]`).join('\n');
        if (flags.save && m.result) for (const c of m.result.content) if (c.type === 'image') fs.writeFileSync(flags.save, Buffer.from(c.data, 'base64'));
        break;
      }
      default: throw new Error('unknown command ' + cmd);
    }
    console.log(typeof result === 'string' ? result : JSON.stringify(result, null, 1));
  } catch (e) { console.log('FAILED', e.message); process.exitCode = 1; }
  ws.close();
  setTimeout(() => process.exit(process.exitCode || 0), 100);
};
