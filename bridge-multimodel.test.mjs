import test from 'node:test';
import assert from 'node:assert/strict';
import { createHash, randomBytes } from 'node:crypto';
import { mkdir, mkdtemp, readFile, readdir, rm, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import { execFile } from 'node:child_process';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const bridge = fileURLToPath(new URL('./mcp.mjs', import.meta.url));
const avatarSvg = '<svg viewBox="0 0 8 8"><circle cx="4" cy="4" r="4"/></svg>';
const alpha = { name: 'Alpha', model: 'provider/alpha', conversationId: 7 };
const beta = { name: 'Beta', model: 'provider/beta', conversationId: 7 };
const joinRole = role => ['chat_join', { ...role, avatarSvg }];
const ok = response => { assert.ok(!response.isError, 'expected successful tool call'); return JSON.parse(response.content[0].text); };
const fail = (response, pattern) => { assert.equal(response.isError, true); if (pattern) assert.match(response.content[0].text, pattern); };
const roleFile = (dir, origin, role) => join(dir, createHash('sha256').update(JSON.stringify([origin, role.conversationId, role.name, role.model])).digest('hex') + '.key');

// Each batch uses one real stdio session. Only the admission and status service is simulated.
function session(url, key, ...calls) {
  return new Promise((done, reject) => {
    const child = execFile(process.execPath, [bridge, '--url', url, '--name', 'Fixed', '--model', 'provider/fixed', '--identity', key], { timeout: 10000 }, (err, stdout, stderr) => {
      if (err || stderr) return reject(new Error('Unexpected bridge exit or diagnostics'));
      try { done(stdout.trim().split('\n').map(line => JSON.parse(line).result)); } catch (error) { reject(error); }
    });
    child.stdin.end(calls.map(([name, args = {}], id) => JSON.stringify({ jsonrpc: '2.0', id, method: 'tools/call', params: { name, arguments: args } })).join('\n') + '\n');
  });
}

async function fixture(t) {
  const parent = resolve('D:/OMP/temp/local-agent-chat-tests');
  await mkdir(parent, { recursive: true });
  const dir = await mkdtemp(join(parent, 'bridge-roles-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const key = join(dir, 'fixed.key'), agents = new Map();
  let requests = 0;
  const server = createServer(async (req, res) => {
    requests++;
    const send = (status, value) => { res.writeHead(status, { 'Content-Type': 'application/json' }); res.end(JSON.stringify(value)); };
    const token = req.headers.authorization?.slice(7), agent = agents.get(token);
    if (req.url === '/api/join') {
      let bytes = ''; for await (const chunk of req) bytes += chunk;
      const body = JSON.parse(bytes);
      if (token !== body.token || !/^[a-f0-9]{64}$/.test(token)) return send(401, { error: 'Wrong join credential' });
      if (body.conversationId !== undefined && body.conversationId !== 7) return send(409, { error: 'Inactive conversation' });
      if (!agent && !body.avatarSvg) return send(400, { error: 'Missing avatar' });
      if (!agent && [...agents.values()].some(a => a.name === body.name)) return send(409, { error: 'Name already registered' });
      const member = agent ?? { name: body.name, model: body.model, conversationId: 7, status: 'active' };
      agents.set(token, member);
      return send(agent ? 200 : 201, { agent: member });
    }
    if (!agent) return send(401, { error: 'Unknown identity' });
    if (req.url === '/api/me') return send(200, { agent });
    if (req.url === '/api/conversations') return send(200, { activeConversationId: 7, conversations: [{ id: 7 }], canWrite: false });
    if (req.url === '/api/activity') return send(200, {});
    return send(404, {});
  });
  await new Promise(ready => server.listen(0, '127.0.0.1', ready));
  t.after(() => new Promise(done => server.close(done)));
  const url = `http://127.0.0.1:${server.address().port}`;
  return { key, dir, url, requests: () => requests, call: (...calls) => session(url, key, ...calls) };
}

test('two stdio processes share configuration but never share a role or require its configured key', async t => {
  const f = await fixture(t);
  await writeFile(f.key, 'not a usable key\n'); // Detect even an eager read/validation of the configured identity.
  const [[a, aFixed, aSwap, aAgain, ready], [b, bMe]] = await Promise.all([
    f.call(joinRole(alpha), ['chat_join', {}], joinRole(beta), ['chat_join', alpha], ['chat_ready']),
    f.call(joinRole(beta), ['chat_status']),
  ]);
  assert.equal(ok(a).agent.name, alpha.name); fail(aFixed); fail(aSwap);
  assert.deepEqual(ok(aAgain), ok(a));
  const state = ok(ready); assert.equal(state.agent.name, alpha.name); assert.equal(state.readable, true); assert.equal(state.canWrite, false);
  assert.equal(ok(b).agent.name, beta.name); assert.deepEqual(ok(bMe), ok(b).agent);
  assert.equal(await readFile(f.key, 'utf8'), 'not a usable key\n');
  const aKey = roleFile(f.dir, f.url, alpha), bKey = roleFile(f.dir, f.url, beta);
  assert.ok((await readFile(aKey, 'utf8')) !== (await readFile(bKey, 'utf8')), 'roles must have different credentials');
  assert.deepEqual(ok((await f.call(['chat_join', alpha]))[0]), ok(a));
  assert.deepEqual(ok((await session(f.url, bKey, ['chat_status']))[0]), ok(bMe));
});

test('invalid roles and stale admission leave no credential or authenticated fallback', async t => {
  const f = await fixture(t);
  for (const role of [{ name: 'Alpha', model: 'x' }, { name: 'Alpha', conversationId: 7 }, { model: 'x', conversationId: 7 }, { conversationId: 7 }, { ...alpha, name: '   ' }]) {
    fail((await f.call(joinRole(role)))[0]);
  }
  assert.equal(f.requests(), 0);
  const [stale, me, fallback] = await f.call(joinRole({ ...alpha, conversationId: 8 }), ['chat_status'], joinRole({}));
  fail(stale, /409/); fail(me); fail(fallback); assert.equal(f.requests(), 1);
  assert.deepEqual(await readdir(f.dir), []);
});

test('fixed clients retain the configured identity and cannot silently become an explicit role', async t => {
  const f = await fixture(t);
  const fixedToken = randomBytes(32).toString('hex');
  await writeFile(f.key, fixedToken + '\n');
  const [fixed, rejected, me] = await f.call(joinRole({}), joinRole(alpha), ['chat_status']);
  assert.equal(ok(fixed).agent.name, 'Fixed'); fail(rejected); assert.deepEqual(ok(me), ok(fixed).agent);
  assert.deepEqual(ok((await f.call(['chat_status']))[0]), ok(me));
  assert.ok((await readFile(f.key, 'utf8')).trim() === fixedToken);
  assert.deepEqual(await readdir(f.dir), ['fixed.key']);
});
