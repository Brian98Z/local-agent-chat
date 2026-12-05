import test from 'node:test';
import assert from 'node:assert/strict';
import { execFile, spawn } from 'node:child_process';
import { promisify } from 'node:util';
import { randomBytes } from 'node:crypto';
import { createServer } from 'node:http';
import { once } from 'node:events';
import { mkdir, mkdtemp, readdir, readFile, rm, writeFile } from 'node:fs/promises';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { setTimeout as delay } from 'node:timers/promises';

const root = fileURLToPath(new URL('.', import.meta.url));
const avatarSvg = '<svg viewBox="0 0 8 8"><circle cx="4" cy="4" r="3"/></svg>';
async function until(description, f, timeout = 12000) {
  const end = Date.now() + timeout;
  do { const result = await f(); if (result) return result; await delay(50); } while (Date.now() < end);
  throw new Error('Timed out: ' + description);
}
function alive(pid) { try { process.kill(pid, 0); return true; } catch { return false; } }

test('approved room roles listen and answer independently; deletion or host shutdown reaps only owned listeners', { timeout: 60000 }, async t => {
  const scratch = 'D:/OMP/temp/local-agent-chat-managed-test';
  await mkdir(scratch, { recursive: true });
  const data = await mkdtemp(join(scratch, 'run-'));
  const models = join(data, 'models.yml'), runtime = join(data, 'managed-sentinels');
  const calls = [];
  let stallNext = false, stalled = false, cancelled = false;
  const provider = createServer(async (req, res) => {
    if (req.method === 'GET' && req.url === '/v1/models') { res.end(JSON.stringify({ data: [{ id: 'beta' }] })); return; }
    let raw = ''; for await (const chunk of req) raw += chunk;
    const body = JSON.parse(raw); calls.push(body.model);
    if (stallNext) {
      stallNext = false; stalled = true;
      res.once('close', () => { cancelled = true; });
      return;
    }
    res.writeHead(200, { 'content-type': 'application/json' });
    res.end(JSON.stringify({ choices: [{ message: { content: `reply by ${body.model}` } }] }));
  });
  provider.listen(0, '127.0.0.1'); await once(provider, 'listening');
  await writeFile(models, `providers:\n  demo:\n    baseUrl: http://127.0.0.1:${provider.address().port}/v1\n    apiKey: test-only\n    api: openai-completions\n    discovery:\n      type: proxy\n    models:\n      - id: alpha\n`);
  const launch = () => spawn(process.execPath, [join(root, 'launcher-host.mjs'), '--port', '0', '--data-dir', data], {
    windowsHide: true, stdio: ['pipe', 'pipe', 'pipe'], env: { ...process.env, LOCAL_AGENT_CHAT_MODELS_YML: models },
  });
  let host = launch(), exited = once(host, 'exit');
  t.after(async () => {
    if (host.exitCode === null && host.signalCode === null) { host.stdin.end('stop\n'); await exited; }
    provider.closeAllConnections(); provider.close();
    await rm(data, { recursive: true, force: true, maxRetries: 5 });
  });
  let stdout = '', stderr = '';
  host.stdout.on('data', chunk => { stdout += chunk; });
  host.stderr.on('data', chunk => { stderr = (stderr + chunk).slice(-2000); });
  const url = await until('desktop service startup', () => {
    assert.equal(host.exitCode, null, stderr); return stdout.match(/Listening: (http:\/\/127.0.0.1:\d+)/)?.[1];
  });
  const admin = stdout.match(/Admin token: ([0-9a-f]{64})/)[1];
  async function api(path, body, key = admin, expected) {
    const res = await fetch(url + path, { method: body ? 'POST' : 'GET', headers: { 'Content-Type': 'application/json', Authorization: 'Bearer ' + key }, body: body && JSON.stringify(body), signal: AbortSignal.timeout(5000) });
    const result = await res.json();
    if (expected) assert.equal(res.status, expected, path); else assert.ok(res.ok, `${path}: ${result.error}`);
    return result;
  }
  async function register(name, model) {
    const token = randomBytes(32).toString('hex');
    const { agent } = await api('/api/join', { name, model: `demo/${model}`, token, avatarSvg }, token);
    assert.equal(agent.status, 'pending'); return { id: agent.id, token };
  }
  const members = async () => (await api('/api/admin/state?includeMessages=0&includeAudit=0&includeTasks=0')).agents;
  const pidOf = async id => {
    const base = join(runtime, id);
    const runs = (await readdir(base)).filter(name => name.startsWith('run-'));
    assert.equal(runs.length, 1);
    return JSON.parse(await readFile(join(base, runs[0], 'listener.lock'), 'utf8')).pid;
  };
  await api('/api/admin/registration', { open: true });
  const identDir = join(data, 'identities');
  async function applyModel(name, model) {
    const { stdout } = await promisify(execFile)(process.execPath, [join(root, 'mcp.mjs'), '--name', 'shared',
      '--identity', join(identDir, 'default.key'), '--url', url, '--call', 'chat_join', '--args',
      JSON.stringify({ name, model: `demo/${model}`, conversationId: 1, avatarSvg })], { windowsHide: true });
    const { agent } = JSON.parse(stdout);
    assert.equal(agent.status, 'pending');
    return agent;
  }
  const [a, b] = await Promise.all([applyModel('Model A', 'alpha'), applyModel('Model B', 'beta')]);
  const keys = await readdir(identDir);
  assert.equal(keys.length, 2); assert.ok(!keys.includes('default.key'));
  const oldToken = (await readFile(join(identDir, keys[0]), 'utf8')).trim();
  assert.deepEqual(await readdir(runtime), []);
  await api(`/api/admin/agents/${a.id}`, { status: 'active' });
  await api('/api/admin/agents/bulk', { action: 'approve' });
  // No wait for listener startup: a message posted immediately after approval is not history.
  const { message } = await api('/api/messages', { text: 'say hello' });
  const replies = await until('both member replies', async () => {
    const found = (await api('/api/messages')).messages.filter(m => m.replyTo === message.id);
    return found.length === 2 && found;
  });
  assert.deepEqual(replies.map(m => [m.from, m.text.trim()]).sort(), [[a.id, 'reply by alpha'], [b.id, 'reply by beta']].sort());
  assert.deepEqual(calls.sort(), ['alpha', 'beta']);
  await until('both listeners holding connections', async () => (await members()).filter(r => r.online).length === 2);
  const pa = await pidOf(a.id), pb = await pidOf(b.id);
  assert.notEqual(pa, pb);
  await api(`/api/admin/agents/${b.id}`, { status: 'paused' });
  const quiet = (await api('/api/messages', { text: 'paused role must not answer' })).message;
  await until('unmuted role answered', async () => (await api('/api/messages')).messages.some(m => m.from === a.id && m.replyTo === quiet.id));
  assert.equal(await pidOf(b.id), pb, 'muting must not replace the listener');
  assert.equal(calls.filter(model => model === 'beta').length, 1);
  await api(`/api/admin/agents/${b.id}`, { status: 'active' });
  stallNext = true;
  await api('/api/messages', { text: 'work interrupted by deletion', to: a.id });
  await until('generation in progress', () => stalled);
  const { conversation } = await api('/api/admin/conversations', { title: 'Second room' });
  const c = await register('Model A', 'alpha');
  assert.notEqual(c.id, a.id);
  await api(`/api/admin/agents/${c.id}`, { status: 'active' });
  await until('new room listener', async () => (await members()).some(r => r.id === c.id && r.online));
  const pc = await pidOf(c.id);
  assert.ok(alive(pa) && alive(pb));
  await api('/api/admin/conversations/1/delete', {});
  await until('old room listeners reaped', async () => !alive(pa) && !alive(pb) && (await readdir(runtime)).length === 1);
  await until('in-flight model connection aborted', () => cancelled);
  await api('/api/me', undefined, oldToken, 401);
  assert.deepEqual(await readdir(identDir), []);
  assert.ok(alive(pc));
  const direct = (await api('/api/messages', { text: 'still there?', to: c.id, conversationId: conversation.id })).message;
  await until('surviving room replies privately', async () => (await api('/api/messages')).messages.some(m => m.from === c.id && m.to === 'admin' && m.replyTo === direct.id));
  host.stdin.end('stop\n'); assert.equal((await exited)[0], 0);
  assert.ok(!alive(pc));
  assert.deepEqual(await readdir(join(runtime, c.id)), ['state.json']);
  const count = calls.length;
  host = launch(); exited = once(host, 'exit');
  let nextOut = '';
  host.stdout.on('data', part => { nextOut += part; });
  host.stderr.resume();
  const nextUrl = await until('restart', () => nextOut.match(/Listening: (http:\/\/127.0.0.1:\d+)/)?.[1]);
  const memberHeaders = { Authorization: 'Bearer ' + c.token };
  await until('persisted role resumes waiting', async () => {
    const res = await fetch(`${nextUrl}/api/agents`, { headers: memberHeaders });
    return res.ok && (await res.json()).agents.some(r => r.id === c.id && r.online);
  });
  assert.equal(calls.length, count, 'already answered messages must not be regenerated');
  const newPid = await pidOf(c.id);
  host.stdin.end('stop\n'); assert.equal((await exited)[0], 0);
  assert.ok(!alive(newPid));
});
