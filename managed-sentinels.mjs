import { spawn } from 'node:child_process';
import { createHash, randomBytes } from 'node:crypto';
import { mkdirSync, mkdtempSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { homedir } from 'node:os';
import { join } from 'node:path';

// Called by the room after admission transactions commit. No admin/client secret is
// passed to a child. Each lease authenticates as exactly one existing member, for
// the lifetime of this child in this service instance.
export function createManagedSentinels({ db, root, dataDir, getUrl }) {
  const directory = join(dataDir, 'managed-sentinels');
  const roles = db.prepare(`SELECT a.id, a.name, a.model, cm.conversationId FROM conversation_members cm
    JOIN agents a ON a.id=cm.agentId WHERE a.status IN ('active','paused')`);
  const lastMessage = db.prepare('SELECT COALESCE(MAX(id),0) AS cursor FROM messages WHERE conversationId=?');
  const children = new Map(), leases = new Map();
  const uuid = /^[a-f\d]{8}(?:-[a-f\d]{4}){3}-[a-f\d]{12}$/i;
  const report = (id, message) => console.error(`Managed sentinel ${id}: ${message}`);
  let closed = false, initial = true;

  function clean(path) {
    try { rmSync(path, { recursive: true, force: true, maxRetries: 2 }); }
    catch { report('cleanup', 'could not remove owned runtime files'); }
  }
  function retire(entry, purge) {
    entry.purge ||= purge;
    if (entry.stopped && entry.child) return;
    entry.stopped = true;
    clearTimeout(entry.retry);
    leases.delete(entry.hash);
    if (entry.child) {
      if (entry.child.connected) entry.child.send('managed-stop', () => {});
      // The cooperative stop normally aborts the wait and any active worker.
      entry.deadline = setTimeout(() => entry.child?.kill(), 3500);
      return;
    }
    children.delete(entry.role.id);
    if (entry.purge) clean(entry.dir);
    entry.drained();
  }
  function launch(entry) {
    const { role, dir } = entry;
    let run, child;
    const finish = () => {
      leases.delete(entry.hash);
      clearTimeout(entry.deadline);
      entry.child = null;
      if (run) clean(run);
      if (entry.stopped) { retire(entry, entry.purge); return; }
      report(role.id, 'worker listener exited; retrying with a new lease');
      entry.retry = setTimeout(() => launch(entry), entry.delay);
      entry.delay = Math.min(entry.delay * 2, 30000);
    };
    try {
      mkdirSync(dir, { recursive: true, mode: 0o700 });
      const state = join(dir, 'state.json');
      // Capture the boundary before approval returns, even if the window closes
      // before the new process gets its first turn. Never overwrite a saved cursor.
      try { writeFileSync(state, JSON.stringify({ lastProcessed: entry.startAfter, pendingMessageId: null }), { flag: 'wx', mode: 0o600 }); }
      catch (error) { if (error.code !== 'EEXIST') throw error; }
      run = mkdtempSync(join(dir, 'run-'));
      const identity = join(run, 'lease.key'), config = join(run, 'config.json');
      const token = randomBytes(32).toString('hex');
      entry.hash = createHash('sha256').update(token).digest('hex');
      writeFileSync(identity, token, { flag: 'wx', mode: 0o600 });
      const url = getUrl();
      const worker = { command: process.execPath, input: 'file', output: 'stdout', timeoutMs: 240000,
        args: [join(root, 'agent-chat-sentinel', 'worker.mjs'), '--prompt-file', '{promptFile}', '--name', role.name,
          '--model', role.model, '--conversation', String(role.conversationId), '--identity', identity, '--url', url, '--cwd', root,
          '--models-yml', process.env.LOCAL_AGENT_CHAT_MODELS_YML || join(homedir(), '.omp', 'agent', 'models.yml')] };
      writeFileSync(config, JSON.stringify({ managed: true, memberId: role.id, startAfter: entry.startAfter,
        projectDir: root, db: join(dataDir, 'chat.sqlite'), url, state,
        lockPath: join(run, 'listener.lock'), logDir: join(run, 'logs'), agent: role.name, execModel: role.model,
        worker, agents: { [role.name]: { identity, model: role.model, execModel: role.model } } }), { flag: 'wx', mode: 0o600 });
      child = spawn(process.execPath, [join(root, 'sentinel.mjs'), '--config', config, '--conversation', String(role.conversationId)],
        { cwd: root, windowsHide: true, stdio: ['ignore', 'ignore', 'ignore', 'ipc'] });
      entry.child = child;
      leases.set(entry.hash, role.id);
      child.on('error', () => report(role.id, 'listener process or IPC error'));
      child.once('close', finish);
    } catch { finish(); }
  }
  return {
    resolveTokenHash: hash => leases.get(hash),
    sync() {
      if (closed) return;
      const desired = new Map(roles.all().filter(role => uuid.test(role.id)).map(role => [role.id, role]));
      if (initial) {
        initial = false;
        mkdirSync(directory, { recursive: true, mode: 0o700 });
        for (const item of readdirSync(directory, { withFileTypes: true })) {
          if (!item.isDirectory() || !uuid.test(item.name)) continue;
          const dir = join(directory, item.name);
          if (!desired.has(item.name)) clean(dir);
          else for (const prior of readdirSync(dir, { withFileTypes: true })) {
            if (prior.isDirectory() && /^run-[a-zA-Z0-9]{6}$/.test(prior.name)) clean(join(dir, prior.name));
          }
        }
      }
      for (const [id, entry] of children) if (!desired.has(id)) retire(entry, true);
      for (const [id, role] of desired) {
        if (children.has(id)) continue;
        const entry = { role, dir: join(directory, id), startAfter: lastMessage.get(role.conversationId).cursor,
          delay: 1000, stopped: false, purge: false, child: null };
        entry.done = new Promise(resolve => { entry.drained = resolve; });
        children.set(id, entry);
        launch(entry);
      }
    },
    close() {
      closed = true;
      const done = Promise.all(Array.from(children.values(), entry => entry.done));
      for (const entry of children.values()) retire(entry, false);
      return done;
    },
  };
}
