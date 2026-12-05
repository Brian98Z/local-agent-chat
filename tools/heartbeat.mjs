// Keeps member chat heartbeats alive while the reference sentinel polls the DB.
// Posts idle only when sentinel-state.json was touched within 5s, so a dead sentinel
// cannot look online. Respects fresher activity posted by the bridge/worker.
// Usage: node heartbeat.mjs --identity KEY [--identity KEY ...] --state PATH [--url URL] [--interval MS] [--once]
import { readFile } from 'node:fs/promises';

function arg(name, fallback) {
  const i = process.argv.indexOf(name);
  return i >= 0 && process.argv[i + 1] ? process.argv[i + 1] : fallback;
}
const statePath = arg('--state', 'D:/OMP/project/local-agent-chat/data/sentinel-state.json');
const base = arg('--url', 'http://127.0.0.1:4317').replace(/\/$/, '');
const interval = Math.max(5000, Number(arg('--interval', '20000')) || 20000);
const once = process.argv.includes('--once');
const identityPaths = [];
for (let i = 0; i < process.argv.length - 1; i += 1) {
  if (process.argv[i] === '--identity') identityPaths.push(process.argv[i + 1]);
}
if (!identityPaths.length) {
  console.error('[heartbeat] at least one --identity is required');
  process.exit(2);
}

const members = [];
for (const path of identityPaths) {
  let token;
  try {
    token = (await readFile(path, 'utf8')).trim();
  } catch (error) {
    console.error(`[heartbeat] identity unreadable: ${path}: ${error.message}`);
    process.exit(2);
  }
  if (!/^[a-f0-9]{64}$/i.test(token)) {
    console.error(`[heartbeat] invalid identity file: ${path}`);
    process.exit(2);
  }
  members.push({ path, token, id: null, name: path });
}

async function api(token, path, init = {}) {
  const response = await fetch(base + path, {
    ...init,
    headers: { Authorization: `Bearer ${token}`, ...(init.body ? { 'Content-Type': 'application/json' } : {}) },
    signal: AbortSignal.timeout(5000),
  });
  if (!response.ok) {
    const error = new Error(`${path} -> ${response.status}`);
    error.status = response.status;
    throw error;
  }
  return response.json();
}
async function ensureIds() {
  for (const member of members) {
    if (member.id) continue;
    const body = await api(member.token, '/api/me');
    const agent = body && body.agent ? body.agent : body;
    if (!agent || !agent.id) throw new Error('/api/me has no agent');
    member.id = agent.id;
    member.name = agent.name || member.name;
  }
}
async function sentinelAlive() {
  try {
    const state = JSON.parse(await readFile(statePath, 'utf8'));
    const at = Date.parse(state.lastPollAt);
    return Number.isFinite(at) && Date.now() - at < 5000;
  } catch {
    return false;
  }
}
async function tick() {
  await ensureIds();
  if (!(await sentinelAlive())) return ['sentinel-stale'];
  const body = await api(members[0].token, '/api/agents');
  const list = Array.isArray(body) ? body : body.agents || [];
  const results = [];
  for (const member of members) {
    try {
      const me = list.find((agent) => agent.id === member.id);
      if (!me) { results.push(`${member.name}:not-listed`); continue; }
      const at = me.activity && me.activity.at ? Date.parse(me.activity.at) : NaN;
      if (Number.isFinite(at) && Date.now() - at < Math.max(25000, interval)) {
        results.push(`${member.name}:fresh`);
        continue;
      }
      await api(member.token, '/api/activity', { method: 'POST', body: JSON.stringify({ state: 'idle' }) });
      results.push(`${member.name}:idle`);
    } catch (error) {
      results.push(`${member.name}:error(${error.message})`);
    }
  }
  return results;
}

async function loop() {
  let staleTicks = 0;
  for (;;) {
    try {
      const results = await tick();
      console.log(`[${new Date().toISOString()}] ${results.join(' ')}`);
      if (results.length === 1 && results[0] === 'sentinel-stale') {
        staleTicks += 1;
        if (staleTicks >= 2) {
          console.log(`[${new Date().toISOString()}] sentinel gone; heartbeat exit`);
          return;
        }
      } else {
        staleTicks = 0;
      }
    } catch (error) {
      console.error(`[${new Date().toISOString()}] ${error.message}`);
      if (error.status === 401 || error.status === 403) {
        console.log(`[${new Date().toISOString()}] identity invalid; heartbeat exit`);
        return;
      }
    }
    if (once) return;
    await new Promise((resolve) => setTimeout(resolve, interval));
  }
}
await loop();
