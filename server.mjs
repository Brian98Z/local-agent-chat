import http from 'node:http';
import { AsyncLocalStorage } from 'node:async_hooks';
import { createHash, randomBytes, randomUUID, timingSafeEqual } from 'node:crypto';
import { mkdirSync, readdirSync, readFileSync, statSync, unlinkSync } from 'node:fs';
import { readFile, stat } from 'node:fs/promises';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { DatabaseSync } from 'node:sqlite';
import { createScoring } from './scoring.mjs';
import { createGroupTools } from './group-tools.mjs';
import { registerVoteGameTools } from './vote-game-tools.mjs';
import { registerERC20Tools } from './erc20-tools.mjs';
import { createManagedSentinels } from './managed-sentinels.mjs';
import { collaborationCommand, createCollaboration } from './collaboration.mjs';

const ROOT = dirname(fileURLToPath(import.meta.url));
const JSON_HEADERS = { 'Content-Type': 'application/json; charset=utf-8' };
const UTF8_DECODER = new TextDecoder('utf-8', { fatal: true });
const MAX_BODY_BYTES = 64 * 1024;
let packageVersion = 'unknown';
try { packageVersion = JSON.parse(readFileSync(join(ROOT, 'package.json'), 'utf8')).version || 'unknown'; } catch { /* keep unknown */ }
const TOKEN_PATTERN = /^[a-f0-9]{64}$/i;
const AGENT_ID_PATTERN = /^[a-f0-9]{8}-[a-f0-9]{4}-4[a-f0-9]{3}-[89ab][a-f0-9]{3}-[a-f0-9]{12}$/;
const STATIC_FILES = new Map([
  ['/', ['index.html', 'text/html; charset=utf-8']],
  ['/app.js', ['app.js', 'text/javascript; charset=utf-8']],
  ['/style.css', ['style.css', 'text/css; charset=utf-8']],
]);

class HttpError extends Error {
  constructor(status, message) {
    super(message);
    this.status = status;
  }
}

function options(argv) {
  const result = { port: 4317, dataDir: join(ROOT, 'data') };
  const seen = new Set();
  for (let index = 0; index < argv.length; index += 2) {
    const key = argv[index];
    if (key === '--managed-sentinels' && !result.managedSentinels) {
      result.managedSentinels = true;
      index--;
      continue;
    }
    const value = argv[index + 1];
    if (!['--port', '--data-dir'].includes(key) || value === undefined || seen.has(key)) {
      throw new Error('Usage: node server.mjs [--port 0..65535] [--data-dir PATH] [--managed-sentinels]');
    }
    seen.add(key);
    if (key === '--port') {
      if (!/^(0|[1-9]\d{0,4})$/.test(value) || Number(value) > 65535) {
        throw new Error('Port must be an integer from 0 to 65535.');
      }
      result.port = Number(value);
    } else {
      if (!value.trim() || value.includes('\0')) throw new Error('Data directory must be a valid path.');
      result.dataDir = resolve(value);
    }
  }
  return result;
}

// One-time migration for databases created before conversation_members existed.
// Each non-revoked identity gets exactly one temporary permit: the conversation of its
// latest participation, or the active conversation when it never participated.
function backfillConversationMembers(db) {
  const now = new Date().toISOString();
  const active = db.prepare('SELECT activeConversationId FROM conversation_state WHERE id = 1').get().activeConversationId;
  const latestMessage = db.prepare('SELECT conversationId FROM messages WHERE "from" = ? OR "to" = ? ORDER BY id DESC LIMIT 1');
  const latestTask = db.prepare('SELECT conversationId FROM tasks WHERE owner = ? OR createdBy = ? ORDER BY updatedAt DESC, id DESC LIMIT 1');
  const latestScoring = db.prepare('SELECT conversationId FROM scoring_rounds WHERE selectedAgentId = ? ORDER BY selectedAt DESC, id DESC LIMIT 1');
  const insert = db.prepare('INSERT OR IGNORE INTO conversation_members (conversationId, agentId, joinedAt) VALUES (?, ?, ?)');
  db.exec('BEGIN IMMEDIATE');
  try {
    for (const agent of db.prepare("SELECT id FROM agents WHERE status != 'revoked'").all()) {
      const row = latestMessage.get(agent.id, agent.id)
        || latestTask.get(agent.id, agent.id)
        || latestScoring.get(agent.id)
        || { conversationId: active };
      insert.run(row.conversationId, agent.id, now);
    }
    db.exec('COMMIT');
  } catch (error) {
    if (db.isTransaction) db.exec('ROLLBACK');
    throw error;
  }
}

function tokenHash(token) {
  return createHash('sha256').update(token.toLowerCase()).digest('hex');
}

// Delete local secrets for the purged agents: matching key files and their per-member sentinel state.
function purgeAgentFiles(tokenHashes, agentNames) {
  const hashes = new Set(tokenHashes);
  try {
    const identitiesDir = join(config.dataDir, 'identities');
    for (const name of readdirSync(identitiesDir)) {
      if (!name.endsWith('.key')) continue;
      const file = join(identitiesDir, name);
      try {
        const token = readFileSync(file, 'utf8').trim();
        if (TOKEN_PATTERN.test(token) && hashes.has(tokenHash(token))) unlinkSync(file);
      } catch { /* unreadable or already removed */ }
    }
  } catch { /* no identities directory */ }
  for (const name of agentNames) {
    if (typeof name !== 'string' || !name || /[\\/]/.test(name) || name === '.' || name === '..') continue;
    for (const suffix of ['.json', '.json.lock']) {
      try { unlinkSync(join(config.dataDir, `sentinel-state.${name}${suffix}`)); } catch { /* not present or still held */ }
    }
  }
}

function fail(status, message) {
  throw new HttpError(status, message);
}

function fields(body, allowed, required = []) {
  if (!body || typeof body !== 'object' || Array.isArray(body)) fail(400, 'Expected a JSON object.');
  if (Object.keys(body).some((key) => !allowed.includes(key))) fail(400, 'Unknown request field.');
  if (required.some((key) => !Object.hasOwn(body, key))) fail(400, 'Missing required field.');
}

function text(value, field, minimum, maximum, trim = false) {
  if (typeof value !== 'string') fail(400, `${field} must be a string.`);
  const result = trim ? value.trim() : value;
  const length = result.length;
  const blank = trim ? result === '' : value.trim() === '';
  if (length < minimum || length > maximum || (minimum > 0 && blank) || result.includes('\0')) {
    fail(400, `${field} must contain ${minimum}..${maximum} characters, not be blank when required, and contain no NUL.`);
  }
  return result;
}

function agentId(value) {
  if (typeof value !== 'string' || !AGENT_ID_PATTERN.test(value)) fail(400, 'Invalid agent id.');
  return value;
}

const AVATAR_MAX_CHARS = 16000;
const AVATAR_UNSUPPORTED = /<\s*(?:script|foreignObject|image|use|a|animate|animateTransform|set|style|iframe|object|embed|audio|video|filter|mask|pattern|text|tspan)\b/i;
function validateAvatar(value) {
  const svg = text(value, 'avatarSvg', 1, AVATAR_MAX_CHARS);
  if (/<!DOCTYPE|<!ENTITY/i.test(svg)) fail(400, 'avatarSvg must not contain a DOCTYPE or entities.');
  if (!/^\s*(?:<\?xml[^>]*\?>\s*)?<svg[\s>]/i.test(svg)) fail(400, 'avatarSvg must start with an <svg> element.');
  if (!/<\/svg\s*>\s*$/i.test(svg)) fail(400, 'avatarSvg must end with </svg>.');
  if (!/<svg[^>]*\bviewBox\s*=/i.test(svg)) fail(400, 'avatarSvg requires a viewBox attribute.');
  if ((svg.match(/<[a-zA-Z]/g) || []).length > 200) fail(400, 'avatarSvg contains too many elements.');
  if ((svg.match(/<g[\s>]/gi) || []).length > 32) fail(400, 'avatarSvg nests too many groups.');
  if (AVATAR_UNSUPPORTED.test(svg)) fail(400, 'avatarSvg contains an unsupported element.');
  if (/\son[a-z-]+\s*=/i.test(svg)) fail(400, 'avatarSvg must not contain event handlers.');
  if (/\b(?:href|xlink:href|src)\s*=/i.test(svg)) fail(400, 'avatarSvg must not contain references.');
  if (/javascript:|url\s*\(|@import|expression\s*\(/i.test(svg)) fail(400, 'avatarSvg contains an unsafe value.');
  return svg;
}
function avatarHash(svg) {
  return createHash('sha256').update(svg, 'utf8').digest('hex').slice(0, 16);
}

function integer(value, field, minimum, maximum) {
  if (typeof value !== 'string' || value.length === 0 || value.length > 16) fail(400, `Invalid ${field}.`);
  if (value.length > 1 && value.charCodeAt(0) === 48) fail(400, `Invalid ${field}.`);
  let parsed = 0;
  for (let index = 0; index < value.length; index += 1) {
    const code = value.charCodeAt(index);
    if (code < 48 || code > 57) fail(400, `Invalid ${field}.`);
    parsed = parsed * 10 + code - 48;
  }
  if (!Number.isSafeInteger(parsed) || parsed < minimum || parsed > maximum) fail(400, `Invalid ${field}.`);
  return parsed;
}

async function jsonBody(request, maxBytes = MAX_BODY_BYTES) {
  const contentType = request.headers['content-type'];
  if (typeof contentType !== 'string' || contentType.split(';', 1)[0].trim().toLowerCase() !== 'application/json') {
    request.resume();
    fail(415, 'Content-Type must be application/json.');
  }
  if (request.headers['content-encoding'] && request.headers['content-encoding'] !== 'identity') {
    request.resume();
    fail(415, 'Compressed request bodies are not supported.');
  }
  if (request.headers['content-length'] && Number(request.headers['content-length']) > maxBytes) {
    request.resume();
    fail(413, 'Request body is too large.');
  }
  const bytes = await new Promise((resolveBody, rejectBody) => {
    const chunks = [];
    let length = 0;
    let rejected = false;
    request.on('data', (chunk) => {
      if (rejected) return;
      length += chunk.length;
      if (length > maxBytes) {
        rejected = true;
        chunks.length = 0;
        rejectBody(new HttpError(413, 'Request body is too large.'));
        return;
      }
      chunks.push(chunk);
    });
    request.once('end', () => {
      if (rejected) return;
      resolveBody(chunks.length === 1 ? chunks[0] : Buffer.concat(chunks, length));
    });
    request.once('aborted', () => rejectBody(new HttpError(400, 'Request was interrupted.')));
    request.once('error', () => rejectBody(new HttpError(400, 'Request body could not be read.')));
  });
  try {
    return JSON.parse(UTF8_DECODER.decode(bytes));
  } catch {
    fail(400, 'Request body must be valid UTF-8 JSON.');
  }
}

function responseHeaders(response) {
  response.setHeader('Cache-Control', 'no-store');
  response.setHeader('Pragma', 'no-cache');
  response.setHeader('X-Content-Type-Options', 'nosniff');
  response.setHeader('Referrer-Policy', 'no-referrer');
  response.setHeader('X-Frame-Options', 'DENY');
  response.setHeader('Cross-Origin-Opener-Policy', 'same-origin');
  response.setHeader('Content-Security-Policy', "default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'");
}

function send(response, status, value) {
  if (response.destroyed || response.writableEnded) return;
  response.writeHead(status, JSON_HEADERS);
  response.end(JSON.stringify(value));
}

const localHostSets = new Map();
function localHosts(port) {
  let hosts = localHostSets.get(port);
  if (!hosts) {
    hosts = new Set(['127.0.0.1', 'localhost', '[::1]'].map((name) => port === 80 ? name : `${name}:${port}`));
    if (port === 80) for (const name of ['127.0.0.1:80', 'localhost:80', '[::1]:80']) hosts.add(name);
    localHostSets.set(port, hosts);
  }
  return hosts;
}

function localRequest(request, port) {
  const host = request.headers.host;
  if (request.headersDistinct.host?.length !== 1 || typeof host !== 'string') fail(403, 'Local Host required.');
  if (!localHosts(port).has(host.toLowerCase())) fail(403, 'Local Host required.');
  if (request.headers.origin !== undefined) {
    if (request.headersDistinct.origin?.length !== 1) fail(403, 'Cross-origin requests are not allowed.');
    let origin;
    try {
      origin = new URL(request.headers.origin);
    } catch {
      fail(403, 'Cross-origin requests are not allowed.');
    }
    if (origin.origin !== new URL(`http://${host}`).origin || origin.href !== `${origin.origin}/`) {
      fail(403, 'Cross-origin requests are not allowed.');
    }
  }
  // Public static documents can be opened from links/extensions; API cross-site access remains forbidden.
  const publicNavigation = request.method === 'GET' && request.headers['sec-fetch-mode'] === 'navigate'
    && request.headers['sec-fetch-dest'] === 'document' && STATIC_FILES.has(request.url.split('?', 1)[0]);
  if (request.headers['sec-fetch-site'] === 'cross-site' && !publicNavigation) fail(403, 'Cross-origin requests are not allowed.');
}

// Idempotent sends are verified against a digest, not the full request JSON:
// storing the JSON duplicated every message body in the database.
function clientPayloadMatches(stored, expected, digest) {
  if (stored === digest || stored === expected) return true;
  if (typeof stored !== 'string' || !stored.startsWith('{')) return false;
  try { return JSON.stringify(JSON.parse(stored)) === expected; } catch { return false; }
}

function start(config) {
  process.umask(0o077);
  mkdirSync(config.dataDir, { recursive: true, mode: 0o700 });
  // A separate SQLite database holds an OS-backed exclusive lock for our lifetime.
  // Crashes release it automatically; no PID guessing, stale-file deletion, or unlink races.
  const lock = new DatabaseSync(join(config.dataDir, 'service-lock.sqlite'));
  try {
    lock.exec('PRAGMA busy_timeout = 0; PRAGMA journal_mode = PERSIST; BEGIN EXCLUSIVE;');
  } catch {
    lock.close();
    throw new Error('Data directory is already in use, or its service lock is unavailable.');
  }

  let db;
  let hadConversationMembers = false;
  try {
    db = new DatabaseSync(join(config.dataDir, 'chat.sqlite'));
    hadConversationMembers = Boolean(db.prepare("SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'conversation_members'").get());
    db.exec(`
      PRAGMA foreign_keys = ON;
      PRAGMA journal_mode = WAL;
      PRAGMA synchronous = FULL;
      PRAGMA busy_timeout = 3000;
      PRAGMA cache_size = -32768;
      BEGIN IMMEDIATE;
      CREATE TABLE IF NOT EXISTS conversations (
        id INTEGER PRIMARY KEY AUTOINCREMENT,
        title TEXT NOT NULL,
        createdAt TEXT NOT NULL
      );
      CREATE TABLE IF NOT EXISTS conversation_state (
        id INTEGER PRIMARY KEY CHECK (id = 1),
        activeConversationId INTEGER NOT NULL REFERENCES conversations(id)
      );
      CREATE TABLE IF NOT EXISTS agents (
        id TEXT PRIMARY KEY,
        name TEXT NOT NULL,
        nameKey TEXT NOT NULL UNIQUE,
        tokenHash TEXT NOT NULL UNIQUE,
        status TEXT NOT NULL CHECK (status IN ('pending','active','paused','revoked')),
        model TEXT NOT NULL DEFAULT '',
        createdAt TEXT NOT NULL
      );
      CREATE TABLE IF NOT EXISTS retired_member_keys (tokenHash TEXT PRIMARY KEY);
      CREATE TABLE IF NOT EXISTS conversation_members (
        conversationId INTEGER NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
        agentId TEXT NOT NULL REFERENCES agents(id) ON DELETE CASCADE,
        joinedAt TEXT NOT NULL,
        PRIMARY KEY (conversationId, agentId)
      );
      CREATE UNIQUE INDEX IF NOT EXISTS conversation_members_agent ON conversation_members(agentId);
      CREATE TABLE IF NOT EXISTS messages (
        id INTEGER PRIMARY KEY AUTOINCREMENT,
        "from" TEXT NOT NULL,
        "to" TEXT REFERENCES agents(id),
        text TEXT NOT NULL,
        createdAt TEXT NOT NULL
      );
      CREATE TABLE IF NOT EXISTS tasks (
        id INTEGER PRIMARY KEY AUTOINCREMENT,
        title TEXT NOT NULL,
        description TEXT NOT NULL,
        status TEXT NOT NULL CHECK (status IN ('open','claimed','done')),
        owner TEXT,
        createdBy TEXT NOT NULL,
        createdAt TEXT NOT NULL,
        updatedAt TEXT NOT NULL,
        note TEXT NOT NULL DEFAULT '',
        CHECK ((status = 'open' AND owner IS NULL) OR (status IN ('claimed','done') AND owner IS NOT NULL))
      );
      CREATE TABLE IF NOT EXISTS audit (
        id INTEGER PRIMARY KEY AUTOINCREMENT,
        actor TEXT NOT NULL,
        action TEXT NOT NULL,
        target TEXT NOT NULL,
        createdAt TEXT NOT NULL
      );
      CREATE TABLE IF NOT EXISTS settings (
        key TEXT PRIMARY KEY,
        value TEXT NOT NULL
      );
      CREATE INDEX IF NOT EXISTS tasks_owner_status ON tasks(owner, status);
    `);
    db.prepare('INSERT INTO conversations (title,createdAt) SELECT ?,? WHERE NOT EXISTS (SELECT 1 FROM conversations)').run('初始对话', new Date().toISOString());
    db.exec('INSERT OR IGNORE INTO conversation_state (id,activeConversationId) SELECT 1,MIN(id) FROM conversations');
    for (const table of ['messages', 'tasks']) {
      const columns = db.prepare(`PRAGMA table_info(${table})`).all();
      if (!columns.some((column) => column.name === 'conversationId')) {
        db.exec(`ALTER TABLE ${table} ADD COLUMN conversationId INTEGER NOT NULL DEFAULT 1 CHECK (conversationId > 0)`);
      }
    }
    if (!db.prepare('PRAGMA table_info(messages)').all().some((column) => column.name === 'toAdmin')) {
      db.exec('ALTER TABLE messages ADD COLUMN toAdmin INTEGER NOT NULL DEFAULT 0 CHECK (toAdmin IN (0,1))');
    }
    if (!db.prepare('PRAGMA table_info(messages)').all().some((column) => column.name === 'replyTo')) {
      db.exec('ALTER TABLE messages ADD COLUMN replyTo INTEGER');
    }
    if (!db.prepare('PRAGMA table_info(messages)').all().some((column) => column.name === 'clientMessageId')) {
      db.exec('ALTER TABLE messages ADD COLUMN clientMessageId TEXT');
    }
    if (!db.prepare('PRAGMA table_info(messages)').all().some((column) => column.name === 'kind')) {
      db.exec("ALTER TABLE messages ADD COLUMN kind TEXT NOT NULL DEFAULT 'message'");
    }
    if (!db.prepare('PRAGMA table_info(messages)').all().some((column) => column.name === 'clientPayload')) {
      db.exec('ALTER TABLE messages ADD COLUMN clientPayload TEXT');
    }
    if (!db.prepare('PRAGMA table_info(messages)').all().some((column) => column.name === 'editedAt')) {
      db.exec('ALTER TABLE messages ADD COLUMN editedAt TEXT');
    }
    if (!db.prepare('PRAGMA table_info(conversations)').all().some((column) => column.name === 'pinnedMessageId')) {
      db.exec('ALTER TABLE conversations ADD COLUMN pinnedMessageId INTEGER');
    }
    if (!db.prepare('PRAGMA table_info(agents)').all().some((column) => column.name === 'model')) {
      db.exec("ALTER TABLE agents ADD COLUMN model TEXT NOT NULL DEFAULT ''");
    }
    if (!db.prepare('PRAGMA table_info(agents)').all().some((column) => column.name === 'avatarSvg')) {
      db.exec("ALTER TABLE agents ADD COLUMN avatarSvg TEXT NOT NULL DEFAULT ''");
    }
    if (!db.prepare('PRAGMA table_info(agents)').all().some((column) => column.name === 'avatarHash')) {
      db.exec("ALTER TABLE agents ADD COLUMN avatarHash TEXT NOT NULL DEFAULT ''");
    }
    db.exec(`
      CREATE TABLE IF NOT EXISTS attachments (
        id TEXT PRIMARY KEY,
        owner TEXT NOT NULL,
        name TEXT NOT NULL,
        contentType TEXT NOT NULL,
        size INTEGER NOT NULL,
        data BLOB NOT NULL,
        messageId INTEGER REFERENCES messages(id) ON DELETE CASCADE
      );
      CREATE INDEX IF NOT EXISTS attachments_message_id ON attachments(messageId);
      CREATE INDEX IF NOT EXISTS messages_conversation_id ON messages(conversationId,id);
      -- Member visibility is a union of broadcast, directed-to, and authored rows.
      -- These indexes let each branch seek instead of scanning the conversation tail.
      CREATE INDEX IF NOT EXISTS messages_conversation_to ON messages(conversationId,"to",id);
      CREATE INDEX IF NOT EXISTS messages_conversation_from ON messages(conversationId,"from",id);
      CREATE INDEX IF NOT EXISTS messages_conversation_broadcast ON messages(conversationId,id) WHERE "to" IS NULL AND toAdmin = 0;
      CREATE UNIQUE INDEX IF NOT EXISTS messages_client_id ON messages(conversationId,"from",clientMessageId) WHERE clientMessageId IS NOT NULL;
      CREATE INDEX IF NOT EXISTS tasks_conversation_id ON tasks(conversationId,id);
      CREATE TABLE IF NOT EXISTS task_interruptions (
        task INTEGER PRIMARY KEY REFERENCES tasks(id) ON DELETE CASCADE,
        phase TEXT NOT NULL CHECK(phase IN ('blocked','stopped')),
        reason TEXT NOT NULL
      );
      CREATE TRIGGER IF NOT EXISTS clear_task_interruption AFTER UPDATE OF status ON tasks
        WHEN OLD.status='open' AND NEW.status!='open'
        BEGIN DELETE FROM task_interruptions WHERE task=NEW.id; END;
      COMMIT;
    `);
  } catch {
    if (db?.isTransaction) db.exec('ROLLBACK');
    db?.close();
    lock.close();
    throw new Error('Unable to open or initialize the chat database.');
  }

  const scoring = createScoring(db);
  if (!hadConversationMembers) backfillConversationMembers(db);
  // Stage uploads in the room in which they were authorized, including administrator uploads.
  if (!db.prepare('PRAGMA table_info(attachments)').all().some(column => column.name === 'conversationId')) {
    db.exec(`BEGIN IMMEDIATE;
      ALTER TABLE attachments ADD COLUMN conversationId INTEGER REFERENCES conversations(id) ON DELETE CASCADE;
      UPDATE attachments SET conversationId = COALESCE(
        (SELECT conversationId FROM messages WHERE id = attachments.messageId),
        (SELECT conversationId FROM conversation_members WHERE agentId = attachments.owner),
        (SELECT activeConversationId FROM conversation_state WHERE id = 1));
      COMMIT;`);
  }
  const invocation = new AsyncLocalStorage();
  const groupTools = createGroupTools();
  function toolConversation(args, writing) {
    if (stopping) fail(503, 'Server is stopping.');
    // Group handlers call back here after asynchronous RPC as well as on entry.
    const current = authenticate(invocation.getStore(), writing ? 'active' : 'member');
    if (!Number.isSafeInteger(args.conversationId) || args.conversationId < 1) fail(400, 'conversationId is required.');
    if (writing) return writeConversationId(args, current);
    if ((!current.admin && args.conversationId !== current.conversationId) || !knownConversations.has(args.conversationId)) fail(404, 'Conversation not found.');
    return args.conversationId;
  }
  const toolContext = { db, read: args => toolConversation(args, false), write: args => toolConversation(args, true) };
  registerVoteGameTools(groupTools, toolContext);
  registerERC20Tools(groupTools, toolContext);
  groupTools.seal();

  const staticAssets = new Map();
  const statements = new Map();
  function sql(query) {
    if (!statements.has(query)) statements.set(query, db.prepare(query));
    return statements.get(query);
  }
  function transaction(operation) {
    db.exec('BEGIN IMMEDIATE');
    try {
      const result = operation();
      db.exec('COMMIT');
      return result;
    } catch (error) {
      db.exec('ROLLBACK');
      throw error;
    }
  }
  const publicAgent = (row) => ({ id: row.id, name: row.name, status: row.status, model: row.model, conversationId: row.conversationId, createdAt: row.createdAt, avatarHash: row.avatarHash || '' });
  const setAvatar = (id, svg) => {
    const hash = avatarHash(svg);
    sql('UPDATE agents SET avatarSvg = ?, avatarHash = ? WHERE id = ?').run(svg, hash, id);
    avatarBytesCache.delete(id);
    invalidateRoster();
    return hash;
  };
  const roleQuery = `SELECT a.id,a.name,a.status,a.model,a.createdAt,a.avatarHash,cm.conversationId
    FROM agents a LEFT JOIN conversation_members cm ON cm.agentId = a.id`;
  const getAgent = id => sql(`${roleQuery} WHERE a.id = ?`).get(id);
  const roleByHash = hash => sql(`${roleQuery} WHERE a.tokenHash = ?`).get(hash);
  const conversationsCache = new Map();
  const tasksCache = new Map();
  const agentsCache = new Map();
  const placeholderCache = new Map();
  const avatarBytesCache = new Map();
  const authCache = new Map();
  const conversationsByIdCache = new Map();
  const knownConversations = new Set(sql('SELECT id FROM conversations').all().map((row) => row.id));
  const getTask = (id) => sql('SELECT * FROM tasks WHERE id = ?').get(id);
  function taskCache(room) {
    let cache = tasksCache.get(room);
    if (!cache) tasksCache.set(room, cache = {});
    return cache;
  }
  const allTasks = room => taskCache(room).rows ??= sql('SELECT * FROM tasks WHERE conversationId = ? ORDER BY id').all(room);

  function adminTasks(room) {
    if (!collaboration) return allTasks(room);
    const cache = taskCache(room);
    if (!cache.adminRows) {
      const archived = new Map(sql(`SELECT t.id,b.items FROM tasks t JOIN task_breakdowns b ON b.task=t.id AND b.updatedAt=t.updatedAt
        WHERE t.conversationId=? AND t.status IN ('done','open')`).all(room).map(r => [r.id, JSON.parse(r.items)]));
      cache.adminRows = allTasks(room).map(t => archived.has(t.id) ? {...t, items: archived.get(t.id)} : t);
    }
    return cache.adminRows;
  }
  function taskProgress(room) {
    const cache = taskCache(room);
    // Keep descriptions out of light snapshots. A single draft can change without a task write or message.
    const live = collaboration?.progress(room);
    const activeId = live?.work?.id ?? null;
    if (cache.activeId !== activeId) {
      cache.counts = sql(`SELECT count(*) AS total, count(*) FILTER (WHERE status='done') AS done,
        count(*) FILTER (WHERE status='claimed') AS claimed, count(*) FILTER (WHERE status='open') AS open
        FROM tasks WHERE conversationId=?`).get(room);
      cache.focus = sql(`SELECT t.id,t.title,t.status,t.owner,t.updatedAt,coalesce(i.phase,t.status) AS phase,
        substr(coalesce(i.reason,t.note),1,240) AS detail
        FROM tasks t LEFT JOIN task_interruptions i ON i.task=t.id WHERE t.conversationId=?
        ORDER BY CASE WHEN t.id=? THEN 0 WHEN i.phase='blocked' THEN 1 WHEN t.status='claimed' THEN 2
          WHEN t.status='open' THEN 3 ELSE 4 END, t.updatedAt DESC,t.id DESC LIMIT 1`).get(room, activeId);
      cache.activeId = activeId;
    }
    let focus = null;
    if (cache.focus) {
      const { id, title, status, owner, updatedAt, phase, detail } = cache.focus;
      const ownerName = owner === 'admin' ? '管理员' : owner ? roomAgents(room).find(a => a.id === owner)?.name ?? null : null;
      const work = id === activeId ? live.work : null;
      // Ordinary reassignments preserve the note, which can still describe a previous run.
      const note = phase === status && /^【(阻塞|停止|交付|分工|进度|返工|复核)】/.test(detail) && status !== 'done' ? '' : detail;
      focus = { id, title, status, ownerName, updatedAt, phase: work?.phase ?? phase, revision: work?.revision ?? 0,
        drafts: work?.drafts ?? 0, teamSize: work?.members.length ?? 0, members: work?.members ?? [],
        ...(work?.items.length ? { items: work.items } : {}),
        detail: (work?.feedback ?? note).replace(/\s+/g, ' ').trim().slice(0, 240).toWellFormed() };
    }
    return { ...cache.counts, managed: Boolean(collaboration), nextReportAt: live?.nextReportAt ?? null,
      reportPaused: live?.reportPaused ?? false, autonomous: live?.autonomous ?? false, queued: live?.queued ?? 0,
      waitingForTeam: live?.waitingForTeam ?? false, retrying: live?.retrying ?? false, focus };
  }
  const placeholdersFor = (size) => {
    let value = placeholderCache.get(size);
    if (!value) { value = Array.from({ length: size }, () => '?').join(','); placeholderCache.set(size, value); }
    return value;
  };
  let auditCache = null;
  const audit = (actor, action, target, now) => {
    auditCache = null;
    return sql('INSERT INTO audit (actor,action,target,createdAt) VALUES (?,?,?,?)').run(actor, action, String(target), now);
  };
  const getConversation = (id) => sql('SELECT id,title,createdAt FROM conversations WHERE id = ?').get(id);
  const conversationCacheKey = (actor) => actor && actor.admin ? 'admin' : `member:${actor.id}`;
  const allConversations = (actor) => {
    const key = conversationCacheKey(actor);
    let rows = conversationsCache.get(key);
    if (!rows) {
      rows = actor && actor.admin
        ? sql('SELECT c.id,c.title,c.createdAt,c.pinnedMessageId,COALESCE((SELECT MAX(m.id) FROM messages m WHERE m.conversationId = c.id),0) AS latestMessageId FROM conversations c ORDER BY c.id DESC').all()
        : sql(`SELECT c.id,c.title,c.createdAt,
          COALESCE((SELECT MAX(m.id) FROM messages m WHERE m.conversationId = c.id AND ((m."to" IS NULL AND m.toAdmin = 0) OR m."to" = ? OR m."from" = ?)),0) AS latestMessageId,
          CASE WHEN c.pinnedMessageId IS NOT NULL AND EXISTS (SELECT 1 FROM messages p WHERE p.id = c.pinnedMessageId AND p.conversationId = c.id AND ((p."to" IS NULL AND p.toAdmin = 0) OR p."to" = ? OR p."from" = ?)) THEN c.pinnedMessageId ELSE NULL END AS pinnedMessageId
          FROM conversations c WHERE c.id = ?`).all(actor.id, actor.id, actor.id, actor.id, actor.conversationId);
      conversationsCache.set(key, rows);
      conversationsByIdCache.set(key, new Map(rows.map((row) => [row.id, row])));
    }
    return rows;
  };
  function cachedConversation(actor, id) {
    const key = conversationCacheKey(actor);
    if (!conversationsByIdCache.has(key)) allConversations(actor);
    const byId = conversationsByIdCache.get(key);
    return byId ? byId.get(id) || null : null;
  }
  function roomAgents(conversationId, activeOnly = false) {
    const key = `${conversationId}:${activeOnly}`;
    let rows = agentsCache.get(key);
    if (!rows) {
      rows = sql(`${roleQuery} WHERE cm.conversationId = ? ${activeOnly ? "AND a.status = 'active'" : ''} ORDER BY a.createdAt,a.id`).all(conversationId);
      agentsCache.set(key, rows);
    }
    return rows;
  }
  let activeConversationIdValue = sql('SELECT activeConversationId FROM conversation_state WHERE id = 1').get().activeConversationId;
  const activeConversationId = () => activeConversationIdValue;
  const managed = config.managedSentinels ? createManagedSentinels({ db, root: ROOT, dataDir: config.dataDir,
    getUrl: () => `http://127.0.0.1:${actualPort}` }) : null;
  let attachmentsExist = sql('SELECT EXISTS(SELECT 1 FROM attachments) AS present').get().present === 1;
  const collaboration = managed ? createCollaboration({ sql, transaction, audit, getTask, roomAgents, activeConversationId, fail,
    notify(mayHaveFiles) {
      if (mayHaveFiles) attachmentsExist = true;
      tasksCache.clear();
      earliestCache.clear();
      conversationsCache.clear();
      conversationsByIdCache.clear();
      wakeEventWaiters();
    },
  }) : null;

  function readConversationId(searchParams, actor) {
    if (searchParams.getAll('conversationId').length > 1) fail(400, 'Repeated conversationId parameter.');
    const value = searchParams.get('conversationId');
    const ownId = actor.admin ? activeConversationId() : actor.conversationId;
    const id = value === null ? ownId : integer(value, 'conversationId', 1, Number.MAX_SAFE_INTEGER);
    if ((!actor.admin && id !== ownId) || !knownConversations.has(id)) fail(404, 'Conversation not found.');
    return id;
  }

  function writeConversationId(body, actor) {
    const activeId = activeConversationId();
    if (actor && !actor.admin && actor.conversationId !== activeId) fail(409, 'Conversation is no longer active.');
    if (body.conversationId === undefined) return activeId;
    if (!Number.isSafeInteger(body.conversationId) || body.conversationId < 1) fail(400, 'Invalid conversationId.');
    if (body.conversationId !== activeId) fail(409, 'Conversation is no longer active.');
    return activeId;
  }

  function defaultConversationTitle(now) {
    const pad = (value) => String(value).padStart(2, '0');
    return `对话 ${now.getFullYear()}/${pad(now.getMonth() + 1)}/${pad(now.getDate())} ${pad(now.getHours())}:${pad(now.getMinutes())}:${pad(now.getSeconds())}`;
  }

  // Summarize the first human instruction locally; the service never calls a model.
  function deriveConversationTitle(source) {
    let value = String(source)
      .replace(/```[\s\S]*?```/g, ' ')
      .replace(/`[^`]*`/g, ' ')
      .replace(/https?:\/\/\S+/gi, ' ')
      .replace(/[`*_#>~|]/g, ' ')
      .replace(/\s+/g, ' ')
      .trim()
      .replace(/^(?:[-+*]|\d+[.)])\s+/, '');
    if (!value) return null;
    const sentence = value.match(/^[\s\S]*?[。！？!?；;]/);
    if (sentence) value = sentence[0].trim();
    const characters = [...value];
    return characters.length <= 40 ? value : `${characters.slice(0, 40).join('')}…`;
  }

  function autoTitleConversation(conversationId, source) {
    const conversation = getConversation(conversationId);
    if (!conversation) return;
    let eligible = false;
    const created = new Date(conversation.createdAt);
    if (!Number.isNaN(created.getTime()) && conversation.title === defaultConversationTitle(created)) eligible = true;
    if (conversation.title === '初始对话') {
      const counts = sql('SELECT (SELECT COUNT(*) FROM messages WHERE conversationId = ? AND "from" = \'admin\' AND "to" IS NULL AND toAdmin = 0) AS adminMessages, (SELECT COUNT(*) FROM tasks WHERE conversationId = ?) AS tasks').get(conversationId, conversationId);
      eligible = counts.adminMessages <= 1 && counts.tasks <= 1;
    }
    if (!eligible) return;
    const title = deriveConversationTitle(source);
    if (!title || title === conversation.title) return;
    sql('UPDATE conversations SET title = ? WHERE id = ? AND title = ?').run(title, conversationId, conversation.title);
  }

  let rosterRevision = 0;
  let mentionCache = null;
  function invalidateRoster() {
    rosterRevision += 1;
    agentsCache.clear();
    authCache.clear();
  }
  function withAttachments(messages, skipAttachments = false) {
    if (!messages.length) return messages;
    // Only pages that contain '@' need the active roster; names are immutable, so compiled
    // patterns are cached until a join or status change bumps rosterRevision.
    let mentionMatcher = null;
    if (messages.some((message) => message.text.includes('@'))) {
      const conversationId = messages[0].conversationId;
      if (!mentionCache || mentionCache.revision !== rosterRevision || mentionCache.conversationId !== conversationId) {
        const roster = roomAgents(conversationId, true);
        const names = roster.map((agent) => agent.name.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'));
        mentionCache = {
          revision: rosterRevision,
          conversationId,
          pattern: names.length ? new RegExp(`@(${names.join('|')})(?![\\p{L}\\p{N}_])`, 'giu') : null,
          byName: new Map(roster.map((agent) => [agent.name.toLowerCase(), agent.id])),
        };
      }
      mentionMatcher = mentionCache;
    }
    const attachmentsByMessage = new Map();
    if (!skipAttachments && attachmentsExist) {
      // Callers supply at most one page (200 IDs); cache one statement per page size.
      const placeholders = placeholdersFor(messages.length);
      const attachments = sql(`SELECT messageId,id,name,contentType,size FROM attachments WHERE messageId IN (${placeholders}) ORDER BY messageId,rowid`).all(...messages.map((message) => message.id));
      for (const { messageId, ...attachment } of attachments) {
        let list = attachmentsByMessage.get(messageId);
        if (!list) attachmentsByMessage.set(messageId, list = []);
        list.push(attachment);
      }
    }
    return messages.map((message) => {
      const mentions = [];
      if (mentionMatcher?.pattern) {
        const pattern = mentionMatcher.pattern;
        pattern.lastIndex = 0;
        const found = new Set();
        let match;
        while ((match = pattern.exec(message.text))) {
          const id = mentionMatcher.byName.get(match[1].toLowerCase());
          if (id) found.add(id);
        }
        if (found.size) { mentions.push(...found); mentions.sort(); }
      }
      const { clientPayload, ...publicMessage } = message;
      return { ...publicMessage, mentions, attachments: attachmentsByMessage.get(message.id) ?? [] };
    });
  }

  // One explicit "to" column: SELECT * plus a CASE alias duplicates the column name, and a
  // compound UNION keeps the first name table, so the computed value would be lost.
  // clientPayload is write-side idempotency state; every response strips it, so reads skip it.
  const messageColumns = 'id,"from",CASE WHEN toAdmin = 1 THEN \'admin\' ELSE "to" END AS "to",text,createdAt,conversationId,toAdmin,replyTo,clientMessageId,kind,editedAt';
  const messageProjection = `SELECT ${messageColumns} FROM messages`;
  // Member visibility is the union of three indexable branches. A single OR predicate
  // made SQLite scan the whole conversation tail for members with few visible rows:
  // 20k invisible messages cost ~9 ms per poll; the union seeks each branch and costs ~0.2 ms.
  // UNION (not ALL) drops rows matched by two branches, e.g. a broadcast the member authored.
  function memberVisibility(comparator, order) {
    const arm = (condition) => `SELECT * FROM (${messageProjection} WHERE conversationId = ? AND id ${comparator} ? AND ${condition} ORDER BY id ${order} LIMIT ?)`;
    return `${arm('"to" IS NULL AND toAdmin = 0')} UNION ${arm('"to" = ?')} UNION ${arm('"from" = ?')} ORDER BY id ${order} LIMIT ?`;
  }
  const memberAfterSql = memberVisibility('>', 'ASC');
  const memberBeforeSql = memberVisibility('<', 'DESC');
  const memberFirst = (condition) => sql(`SELECT id FROM messages WHERE conversationId = ? AND ${condition} ORDER BY id LIMIT 1`);

  function visibleMessages(actor, conversationId, after, limit) {
    if (!actor.admin) {
      const rows = sql(memberAfterSql).all(conversationId, after, limit, conversationId, after, actor.id, limit, conversationId, after, actor.id, limit, limit);
      return withAttachments(rows);
    }
    const rows = sql(`${messageProjection} WHERE conversationId = ? AND id > ? ORDER BY id LIMIT ?`).all(conversationId, after, limit);
    return withAttachments(rows);
  }

  function visibleMessagesBefore(actor, conversationId, before, limit) {
    if (!actor.admin) {
      return withAttachments(sql(memberBeforeSql).all(conversationId, before, limit, conversationId, before, actor.id, limit, conversationId, before, actor.id, limit, limit));
    }
    return withAttachments(sql(`${messageProjection} WHERE conversationId = ? AND id < ? ORDER BY id DESC LIMIT ?`).all(conversationId, before, limit));
  }

  const earliestCache = new Map();
  let earliestCacheRevision = -1;
  function earliestAvailableId(actor, conversationId) {
    if (earliestCacheRevision !== messageRevision) {
      earliestCache.clear();
      earliestCacheRevision = messageRevision;
    }
    const key = `${actor.admin ? 'admin' : actor.id}:${conversationId}`;
    if (earliestCache.has(key)) return earliestCache.get(key);
    let value = null;
    if (actor.admin) {
      value = memberFirst('1').get(conversationId)?.id ?? null;
    } else {
      const ids = [
        memberFirst('"to" IS NULL AND toAdmin = 0').get(conversationId)?.id,
        memberFirst('"to" = ?').get(conversationId, actor.id)?.id,
        memberFirst('"from" = ?').get(conversationId, actor.id)?.id,
      ].filter((id) => Number.isInteger(id));
      value = ids.length ? Math.min(...ids) : null;
    }
    earliestCache.set(key, value);
    return value;
  }

  let pinnedMessageCache = null;
  function pinnedMessageForAdmin(conversationId, pinnedId) {
    const key = `${conversationId}:${pinnedId}:${messageRevision}`;
    if (pinnedMessageCache && pinnedMessageCache.key === key) return pinnedMessageCache.value;
    const value = sql('SELECT id,"from",CASE WHEN toAdmin = 1 THEN \'admin\' ELSE "to" END AS "to",text,createdAt,toAdmin,editedAt FROM messages WHERE id = ? AND conversationId = ?').get(pinnedId, conversationId) || null;
    pinnedMessageCache = { key, value };
    return value;
  }

  const eventWaiters = new Set();
  let wakeScheduled = false;
  let wakeAgain = false;
  // Heartbeats are process-local observations, not persisted presence claims.
  const heartbeats = new Map();
  const heartbeatMaxGapMs = 45000;
  // Member-declared interaction states. Memory-only and short-lived so a crashed
  // client cannot keep claiming "thinking" after its reports stop.
  const activities = new Map();
  const activityMaxGapMs = 45000;
  const activityStates = ['thinking', 'generating', 'idle'];
  function touchHeartbeat(agentId, at = Date.now()) {
    heartbeats.set(agentId, { at, iso: new Date(at).toISOString() });
  }
  function currentActivity(agentId, now) {
    const entry = activities.get(agentId);
    if (!entry || now - entry.at > activityMaxGapMs) return null;
    return { state: entry.state, detail: entry.detail, at: entry.iso };
  }
  function withPresence(agent, now) {
    const last = heartbeats.get(agent.id);
    const activity = collaboration?.activity(agent.id) ?? currentActivity(agent.id, now);
    const memberStatus = agent.status === 'active' || agent.status === 'paused';
    return {
      ...agent,
      lastHeartbeatAt: last === undefined ? null : last.iso,
      online: memberStatus && ((last !== undefined && now - last.at <= heartbeatMaxGapMs) || activity !== null),
      activity,
    };
  }
  const WAKE_BATCH = 8;
  function wakeEventWaiters() {
    // Fan-out runs after the write response so a sender never waits for every waiter.
    // Waiters are woken in bounded batches: one long synchronous loop over every waiter
    // would stall the event loop (and every other request) for ~0.5 ms per waiter.
    // A write that lands mid-fan-out sets wakeAgain so those waiters see it too.
    if (wakeScheduled) { wakeAgain = true; return; }
    wakeScheduled = true;
    const waiters = [...eventWaiters];
    let index = 0;
    const drain = () => {
      const end = Math.min(index + WAKE_BATCH, waiters.length);
      while (index < end) { waiters[index](); index += 1; }
      if (index < waiters.length) { setImmediate(drain); return; }
      wakeScheduled = false;
      if (wakeAgain) { wakeAgain = false; wakeEventWaiters(); }
    };
    setImmediate(drain);
  }

  const adminToken = randomBytes(32).toString('hex');
  const adminHash = Buffer.from(tokenHash(adminToken), 'hex');
  let registrationOpen = sql("SELECT value FROM settings WHERE key = 'registrationOpen'").get()?.value === '1';
  // In-memory revision bumps when message history is mutated (deletions). Clients reload on change.
  let messageRevision = 0;
  let actualPort;
  let stopping = false;

  function authenticate(request, requirement = 'active') {
    if (stopping) fail(503, 'Server is stopping.');
    const authorization = request.headers.authorization;
    if (request.headersDistinct.authorization?.length !== 1 || typeof authorization !== 'string' || !/^Bearer [a-f0-9]{64}$/i.test(authorization)) {
      fail(401, 'A valid bearer token is required.');
    }
    const hash = tokenHash(authorization.slice(7));
    const leasedId = managed?.resolveTokenHash(hash);
    if (!leasedId && timingSafeEqual(Buffer.from(hash, 'hex'), adminHash)) {
      if (requirement === 'agent') fail(403, 'An agent identity is required.');
      return { id: 'admin', admin: true };
    }
    let row;
    if (leasedId) {
      row = getAgent(leasedId); // A process lease is checked on every use, never cached.
    } else {
      row = authCache.get(hash);
      if (!row) {
        row = roleByHash(hash);
        if (row) authCache.set(hash, row);
      }
    }
    if (!row) fail(401, 'A valid bearer token is required.');
    if (requirement === 'admin') fail(403, 'Administrator authorization is required.');
    // Muted (paused) members keep read access; only active members may write.
    if (requirement === 'active' && row.status !== 'active') {
      if (row.status === 'paused') fail(403, 'Agent is muted; write operations are not allowed.');
      fail(403, 'Agent is not active; administrator approval is required.');
    }
    if (requirement === 'member' && row.status !== 'active' && row.status !== 'paused') fail(403, 'Agent is not active; administrator approval is required.');
    if (requirement !== 'agent' && !row.conversationId) fail(403, 'Conversation membership is required.');
    if (requirement === 'active' && row.conversationId !== activeConversationId()) fail(409, 'Conversation is no longer active.');
    return row;
  }

  function waitForEvents(request, response, conversationId, after, timeout) {
    return new Promise((resolveWait, rejectWait) => {
      let settled = false;
      let deadlineTimer;
      let authorizationTimer;
      function finish(error, result) {
        if (settled) return;
        settled = true;
        eventWaiters.delete(wake);
        clearTimeout(deadlineTimer);
        clearInterval(authorizationTimer);
        request.off('aborted', cancel);
        response.off('close', cancel);
        if (error) rejectWait(error);
        else resolveWait(result);
      }
      function cancel() {
        finish(null, null);
      }
      function check(timedOut = false) {
        if (settled) return;
        try {
          const current = authenticate(request, 'member');
          const activeId = current.admin ? activeConversationId() : current.conversationId;
          if (activeId !== conversationId) {
            finish(null, { conversationId: activeId, changed: true, messages: [], cursor: 0, reason: 'conversation_changed', earliest_available_id: earliestAvailableId(current, activeId) });
            return;
          }
          const messages = visibleMessages(current, activeId, after, 100);
          if (messages.length || timedOut) {
            finish(null, {
              conversationId: activeId,
              changed: false,
              messages,
              cursor: messages.at(-1)?.id ?? after,
              earliest_available_id: earliestAvailableId(current, activeId),
              reason: messages.length ? 'messages' : 'timeout',
            });
          }
        } catch (error) {
          finish(error);
        }
      }
      function wake() {
        check();
      }
      if (request.aborted || response.destroyed) {
        cancel();
        return;
      }
      request.once('aborted', cancel);
      response.once('close', cancel);
      eventWaiters.add(wake);
      // Only authorization is polled; conversation/message reads are event-driven.
      authorizationTimer = setInterval(() => {
        try {
          authenticate(request, 'member');
        } catch (error) {
          finish(error);
        }
      }, 1000);
      deadlineTimer = setTimeout(() => check(true), timeout);
      check();
    });
  }

  async function route(request, response) {
    responseHeaders(response);
    localRequest(request, actualPort);
    if (stopping) fail(503, 'Server is stopping.');
    if (!request.url.startsWith('/') || request.url.startsWith('//')) fail(400, 'Invalid request URL.');
    const url = new URL(request.url, `http://127.0.0.1:${actualPort}`);
    const path = url.pathname;
    const method = request.method;

    if (STATIC_FILES.has(path)) {
      if (method !== 'GET' && method !== 'HEAD') fail(405, 'Method not allowed.');
      const [filename, contentType] = STATIC_FILES.get(path);
      let asset;
      try {
        const file = join(ROOT, 'public', filename);
        const info = await stat(file);
        asset = staticAssets.get(filename);
        if (!asset || asset.mtimeMs !== info.mtimeMs || asset.size !== info.size) {
          asset = { mtimeMs: info.mtimeMs, size: info.size, bytes: await readFile(file) };
          staticAssets.set(filename, asset);
        }
      } catch {
        fail(503, 'Web interface is unavailable.');
      }
      const etag = `"${asset.mtimeMs.toString(16)}-${asset.size.toString(16)}"`;
      const cacheControl = filename === 'index.html' ? 'no-store' : 'no-cache';
      if (filename !== 'index.html' && request.headers['if-none-match'] === etag) {
        response.writeHead(304, { 'ETag': etag, 'Cache-Control': cacheControl });
        response.end();
        return;
      }
      response.writeHead(200, { 'Content-Type': contentType, 'Content-Length': asset.bytes.length, 'Cache-Control': cacheControl, 'ETag': etag });
      response.end(method === 'HEAD' ? undefined : asset.bytes);
      return;
    }

    if (path === '/api/join' && method === 'POST') {
      const body = await jsonBody(request);
      fields(body, ['name', 'token', 'model', 'avatarSvg', 'conversationId'], ['name', 'token', 'model']);
      const conversationId = writeConversationId(body);
      const name = text(body.name, 'name', 1, 64, true);
      const model = text(body.model, 'model', 1, 80, true);
      const avatarSvg = Object.hasOwn(body, 'avatarSvg') ? validateAvatar(body.avatarSvg) : '';
      if (typeof body.token !== 'string' || !TOKEN_PATTERN.test(body.token)) fail(400, 'token must be 64 hexadecimal characters.');
      const hash = tokenHash(body.token);
      if (hash === adminHash.toString('hex') || managed?.resolveTokenHash(hash)) fail(403, 'This token cannot register a role.');
      if (sql('SELECT 1 FROM retired_member_keys WHERE tokenHash = ?').get(hash)) fail(409, 'This role has been deleted.');
      const existing = roleByHash(hash);
      if (existing) {
        if (existing.conversationId !== conversationId || existing.name !== name || (existing.model && existing.model !== model)) fail(409, 'Token is bound to a different role.');
        // Revoked identities cannot write through re-join; only approved/muted members may update their avatar.
        const canUpdate = existing.status === 'active' || existing.status === 'paused';
        if (!existing.model && existing.status !== 'revoked') {
          sql('UPDATE agents SET model = ? WHERE id = ?').run(model, existing.id);
          existing.model = model;
          invalidateRoster();
        }
        if (avatarSvg && canUpdate) {
          existing.avatarHash = setAvatar(existing.id, avatarSvg);
          audit(existing.id, 'agent.avatar', existing.id, new Date().toISOString());
        }
        return send(response, 200, { agent: publicAgent(existing) });
      }
      if (!avatarSvg) fail(400, 'New members must provide an SVG avatar in avatarSvg.');
      if (!registrationOpen) fail(403, 'New registration is closed.');
      // SQLite compares blobs and text distinctly. New scoped keys therefore cannot
      // collide with a legacy text nameKey, even when the old name contains a colon.
      const foldedName = name.toLowerCase(), nameKey = Buffer.from(`${conversationId}:${foldedName}`);
      if (sql(`SELECT 1 FROM agents a JOIN conversation_members cm ON cm.agentId = a.id
        WHERE cm.conversationId = ? AND a.nameKey IN (?,?)`).get(conversationId, nameKey, foldedName)) fail(409, 'Name is already registered in this conversation.');
      const now = new Date().toISOString();
      const id = randomUUID();
      transaction(() => {
        sql("INSERT INTO agents (id,name,nameKey,tokenHash,status,model,createdAt,avatarSvg,avatarHash) VALUES (?,?,?,?,'pending',?,?,?,?)").run(id, name, nameKey, hash, model, now, avatarSvg, avatarHash(avatarSvg));
        sql('INSERT INTO conversation_members (conversationId, agentId, joinedAt) VALUES (?, ?, ?)').run(conversationId, id, now);
        audit(id, 'agent.join', id, now);
      });
      invalidateRoster();
      return send(response, 201, { agent: getAgent(id) });
    }

    if (path === '/api/me' && method === 'GET') {
      return send(response, 200, { agent: publicAgent(authenticate(request, 'agent')) });
    }

    if (path === '/api/avatar' && method === 'POST') {
      authenticate(request, 'member');
      const body = await jsonBody(request);
      const actor = authenticate(request, 'member');
      if (actor.admin) fail(403, 'An agent identity is required.');
      fields(body, ['avatarSvg', 'conversationId'], ['avatarSvg']);
      writeConversationId(body, actor);
      const svg = validateAvatar(body.avatarSvg);
      setAvatar(actor.id, svg);
      audit(actor.id, 'agent.avatar', actor.id, new Date().toISOString());
      return send(response, 200, { avatarHash: avatarHash(svg) });
    }

    if (path.startsWith('/api/avatars/') && method === 'GET') {
      const actor = authenticate(request, 'member');
      const match = /^\/api\/avatars\/([0-9a-f-]{36})$/.exec(path);
      if (!match) fail(404, 'Avatar not found.');
      if (!actor.admin && getAgent(match[1])?.conversationId !== actor.conversationId) fail(404, 'Avatar not found.');
      const row = sql('SELECT avatarSvg,avatarHash FROM agents WHERE id = ?').get(match[1]);
      if (!row || !row.avatarSvg) fail(404, 'Avatar not found.');
      let cached = avatarBytesCache.get(match[1]);
      if (!cached || cached.hash !== (row.avatarHash || '')) {
        cached = { hash: row.avatarHash || avatarHash(row.avatarSvg), bytes: Buffer.from(row.avatarSvg, 'utf8') };
        avatarBytesCache.set(match[1], cached);
      }
      const bytes = cached.bytes;
      const etag = `"${cached.hash}"`;
      if (request.headers['if-none-match'] === etag) {
        response.writeHead(304, { 'ETag': etag, 'Cache-Control': 'private, no-cache' });
        response.end();
        return;
      }
      response.writeHead(200, {
        'Content-Type': 'image/svg+xml; charset=utf-8',
        'Content-Length': bytes.length,
        'X-Content-Type-Options': 'nosniff',
        'Cache-Control': 'private, no-cache',
        'ETag': etag,
      });
      response.end(request.method === 'HEAD' ? undefined : bytes);
      return;
    }

    if (path === '/api/pinned' && method === 'GET') {
      const actor = authenticate(request, 'member');
      for (const key of url.searchParams.keys()) {
        if (key !== 'conversationId') fail(400, 'Unknown pinned parameter.');
        if (url.searchParams.getAll(key).length > 1) fail(400, 'Repeated conversationId parameter.');
      }
      const conversationId = readConversationId(url.searchParams, actor);
      const pinnedSelect = 'SELECT m.id,m."from",CASE WHEN m.toAdmin = 1 THEN \'admin\' ELSE m."to" END AS "to",m.text,m.createdAt,m.toAdmin,m.editedAt FROM conversations c JOIN messages m ON m.id = c.pinnedMessageId AND m.conversationId = c.id WHERE c.id = ?';
      const pinnedMessage = actor.admin
        ? sql(pinnedSelect).get(conversationId) || null
        : sql(pinnedSelect + ' AND ((m."to" IS NULL AND m.toAdmin = 0) OR m."to" = ? OR m."from" = ?)').get(conversationId, actor.id, actor.id) || null;
      return send(response, 200, { conversationId, pinnedMessage });
    }

    if (path === '/api/conversations' && method === 'GET') {
      const actor = authenticate(request, 'member');
      return send(response, 200, { conversations: allConversations(actor), activeConversationId: actor.admin ? activeConversationId() : actor.conversationId,
        canWrite: actor.admin === true || (actor.status === 'active' && actor.conversationId === activeConversationId()) });
    }

    if (path === '/api/admin/conversations' && method === 'POST') {
      authenticate(request, 'admin');
      const body = await jsonBody(request);
      authenticate(request, 'admin');
      fields(body, ['title']);
      const now = new Date();
      const title = body.title === undefined ? defaultConversationTitle(now) : text(body.title, 'title', 1, 80, true);
      const conversation = transaction(() => {
        const result = sql('INSERT INTO conversations (title,createdAt) VALUES (?,?)').run(title, now.toISOString());
        sql('UPDATE conversation_state SET activeConversationId = ? WHERE id = 1').run(result.lastInsertRowid);
        audit('admin', 'conversation.create', result.lastInsertRowid, now.toISOString());
        return getConversation(result.lastInsertRowid);
      });
      activeConversationIdValue = conversation.id;
      collaboration?.sync();
      conversationsCache.clear();
      conversationsByIdCache.clear();
      knownConversations.add(conversation.id);
      wakeEventWaiters();
      return send(response, 201, { conversation, activeConversationId: conversation.id });
    }

    const renameConversationMatch = /^\/api\/admin\/conversations\/([^/]+)\/rename$/.exec(path);
    if (renameConversationMatch && method === 'POST') {
      authenticate(request, 'admin');
      const id = integer(renameConversationMatch[1], 'conversation id', 1, Number.MAX_SAFE_INTEGER);
      const body = await jsonBody(request);
      authenticate(request, 'admin');
      fields(body, ['title'], ['title']);
      const title = text(body.title, 'title', 1, 80, true);
      const conversation = transaction(() => {
        if (!getConversation(id)) fail(404, 'Conversation not found.');
        sql('UPDATE conversations SET title = ? WHERE id = ?').run(title, id);
        audit('admin', 'conversation.rename', id, new Date().toISOString());
        return getConversation(id);
      });
      conversationsCache.clear();
      conversationsByIdCache.clear();
      wakeEventWaiters();
      return send(response, 200, { conversation, conversations: allConversations({ admin: true }) });
    }

    const activateConversationMatch = /^\/api\/admin\/conversations\/([^/]+)\/activate$/.exec(path);
    if (activateConversationMatch && method === 'POST') {
      authenticate(request, 'admin');
      const id = integer(activateConversationMatch[1], 'conversation id', 1, Number.MAX_SAFE_INTEGER);
      const body = await jsonBody(request);
      authenticate(request, 'admin');
      fields(body, []);
      const conversation = transaction(() => {
        const current = getConversation(id);
        if (!current) fail(404, 'Conversation not found.');
        sql('UPDATE conversation_state SET activeConversationId = ? WHERE id = 1').run(id);
        audit('admin', 'conversation.activate', id, new Date().toISOString());
        return current;
      });
      activeConversationIdValue = conversation.id;
      collaboration?.sync();
      wakeEventWaiters();
      return send(response, 200, { conversation, activeConversationId: conversation.id });
    }

    const deleteConversationMatch = /^\/api\/admin\/conversations\/([^/]+)\/delete$/.exec(path);
    if (deleteConversationMatch && method === 'POST') {
      authenticate(request, 'admin');
      const id = integer(deleteConversationMatch[1], 'conversation id', 1, Number.MAX_SAFE_INTEGER);
      const body = await jsonBody(request);
      authenticate(request, 'admin');
      fields(body, []);
      const now = new Date().toISOString();
      const result = transaction(() => {
        const conversation = getConversation(id);
        if (!conversation) fail(404, 'Conversation not found.');
        const count = sql('SELECT COUNT(*) AS count FROM conversations').get().count;
        if (count <= 1) fail(409, 'Cannot delete the last conversation.');
        let nextActive = activeConversationId();
        if (nextActive === id) {
          nextActive = sql('SELECT id FROM conversations WHERE id != ? ORDER BY id DESC LIMIT 1').get(id).id;
          sql('UPDATE conversation_state SET activeConversationId = ? WHERE id = 1').run(nextActive);
        }
        const participants = sql(`
          SELECT a.id, a.name, a.tokenHash
          FROM conversation_members cm
          JOIN agents a ON a.id = cm.agentId
          WHERE cm.conversationId = ?
        `).all(id);
        sql('DELETE FROM messages WHERE conversationId = ?').run(id);
        sql('DELETE FROM tasks WHERE conversationId = ?').run(id);
        scoring.deleteConversation(id);
        // Deleting a conversation removes only its participating identities and their local secrets.
        if (participants.length) {
          for (const member of participants) {
            sql('INSERT INTO retired_member_keys VALUES (?)').run(member.tokenHash);
            sql("UPDATE tasks SET owner = NULL, status = 'open' WHERE owner = ? AND status = 'claimed'").run(member.id);
            sql('DELETE FROM attachments WHERE owner = ? AND messageId IS NULL').run(member.id);
            // Retain an inert, anonymous FK target for pre-isolation private messages and
            // scores in other rooms. Never null a private recipient into a broadcast.
            const referenced = sql(`SELECT EXISTS(SELECT 1 FROM messages WHERE "to" = ?)
              OR EXISTS(SELECT 1 FROM scoring_rounds WHERE selectedAgentId = ?) AS present`).get(member.id, member.id).present;
            if (referenced) {
              const tombstone = `deleted:${member.id}`;
              sql(`UPDATE agents SET status='revoked',tokenHash=?,name='Deleted member',nameKey=?,model='',avatarSvg='',avatarHash='' WHERE id=?`)
                .run(tombstone, Buffer.from(tombstone), member.id);
            } else {
              sql('DELETE FROM agents WHERE id = ?').run(member.id);
            }
          }
          audit('admin', 'agents.purge', 'conversation:' + id, now);
        }
        sql('DELETE FROM conversations WHERE id = ?').run(id);
        audit('admin', 'conversation.delete', id, now);
        return { deletedId: id, activeConversationId: nextActive, tokenHashes: participants.map(row => row.tokenHash), agentNames: participants.map(row => row.name) };
      });
      const survivingNames = new Set(sql('SELECT a.name FROM agents a JOIN conversation_members cm ON cm.agentId=a.id').all().map(row => row.name.toLowerCase()));
      purgeAgentFiles(result.tokenHashes, result.agentNames.filter(name => !survivingNames.has(name.toLowerCase())));
      delete result.tokenHashes;
      delete result.agentNames;
      invalidateRoster();
      activeConversationIdValue = result.activeConversationId;
      conversationsCache.clear();
      conversationsByIdCache.clear();
      tasksCache.clear();
      knownConversations.delete(id);
      avatarBytesCache.clear();
      managed?.sync();
      collaboration?.sync();
      wakeEventWaiters();
      return send(response, 200, { ...result, conversations: allConversations({ admin: true }) });
    }

    const resultMatch = /^\/api\/admin\/tasks\/(\d+)\/result$/.exec(path);
    if (resultMatch) {
      authenticate(request, 'admin');
      if (method !== 'GET') fail(405, 'Method not allowed.');
      const task = getTask(Number(resultMatch[1]));
      if (!task || task.conversationId !== activeConversationId() || task.status !== 'done') fail(404, 'Completed task not found.');
      const message = task.note.startsWith(`【交付】任务 #${task.id} · `) && sql(`SELECT id FROM messages
        WHERE conversationId=? AND "from"=? AND kind='collaboration' AND text=? ORDER BY id DESC LIMIT 1`)
        .get(task.conversationId, task.owner, task.note);
      const attachments = message ? sql(`SELECT id,name,size FROM attachments WHERE messageId=? AND conversationId=? AND owner=? ORDER BY rowid`)
        .all(message.id, task.conversationId, task.owner) : [];
      return send(response, 200, { updatedAt: task.updatedAt, messageId: message?.id ?? null, attachments });
    }

    if (path === '/api/admin/state' && method === 'GET') {
      authenticate(request, 'admin');
      const includeMessagesValue = url.searchParams.get('includeMessages');
      if (includeMessagesValue !== null && includeMessagesValue !== '0' && includeMessagesValue !== '1') fail(400, 'includeMessages must be 0 or 1.');
      const includeMessages = includeMessagesValue !== '0';
      const includeAuditValue = url.searchParams.get('includeAudit');
      if (includeAuditValue !== null && includeAuditValue !== '0' && includeAuditValue !== '1') fail(400, 'includeAudit must be 0 or 1.');
      const includeAudit = includeAuditValue !== '0';
      const includeTasksValue = url.searchParams.get('includeTasks');
      if (includeTasksValue !== null && includeTasksValue !== '0' && includeTasksValue !== '1') fail(400, 'includeTasks must be 0 or 1.');
      const includeTasks = includeTasksValue !== '0';
      const conversationId = activeConversationId();
      const conversations = allConversations({ admin: true });
      const activeConversation = cachedConversation({ admin: true }, conversationId);
      const latestMessageId = activeConversation?.latestMessageId ?? 0;
      const pinnedMessageId = activeConversation?.pinnedMessageId ?? null;
      const pinnedMessage = pinnedMessageId === null ? null : pinnedMessageForAdmin(conversationId, pinnedMessageId);
      const now = Date.now();
      return send(response, 200, {
        registrationOpen,
        conversations,
        activeConversationId: conversationId,
        latestMessageId,
        messageRevision,
        pinnedMessageId,
        pinnedMessage,
        agents: roomAgents(conversationId).map((agent) => withPresence(agent, now)),
        messages: includeMessages ? withAttachments(sql(`${messageProjection} WHERE conversationId = ? ORDER BY id DESC LIMIT 200`).all(conversationId).reverse()) : [],
        tasks: includeTasks ? adminTasks(conversationId) : [],
        progress: taskProgress(conversationId),
        audit: includeAudit ? (auditCache ?? (auditCache = sql('SELECT * FROM audit ORDER BY id DESC LIMIT 200').all().reverse())) : [],
      });
    }

    if (path === '/api/admin/health' && method === 'GET') {
      authenticate(request, 'admin');
      const databasePath = join(config.dataDir, 'chat.sqlite');
      const fileSize = (file) => { try { return statSync(file).size; } catch { return 0; } };
      const memory = process.memoryUsage();
      const counts = sql(`SELECT
        (SELECT COUNT(*) FROM agents) AS agents,
        (SELECT COUNT(*) FROM messages) AS messages,
        (SELECT COUNT(*) FROM tasks) AS tasks,
        (SELECT COUNT(*) FROM conversations) AS conversations,
        (SELECT COUNT(*) FROM attachments) AS attachments`).get();
      return send(response, 200, {
        version: packageVersion,
        node: process.version,
        uptimeSeconds: Math.round(process.uptime()),
        port: actualPort,
        databaseBytes: fileSize(databasePath),
        walBytes: fileSize(databasePath + '-wal'),
        messageRevision,
        counts: {
          agents: counts.agents,
          messages: counts.messages,
          tasks: counts.tasks,
          conversations: counts.conversations,
          attachments: counts.attachments,
        },
        memory: { rss: memory.rss, heapUsed: memory.heapUsed },
      });
    }

    if (path === '/api/admin/registration' && method === 'POST') {
      authenticate(request, 'admin');
      const body = await jsonBody(request);
      authenticate(request, 'admin');
      fields(body, ['open'], ['open']);
      if (typeof body.open !== 'boolean') fail(400, 'open must be a boolean.');
      audit('admin', body.open ? 'registration.open' : 'registration.close', 'registration', new Date().toISOString());
      sql("INSERT INTO settings (key,value) VALUES ('registrationOpen',?) ON CONFLICT(key) DO UPDATE SET value = excluded.value").run(body.open ? '1' : '0');
      registrationOpen = body.open;
      return send(response, 200, { registrationOpen });
    }

    if (path === '/api/admin/agents/bulk' && method === 'POST') {
      authenticate(request, 'admin');
      const body = await jsonBody(request);
      authenticate(request, 'admin');
      fields(body, ['action', 'conversationId'], ['action']);
      const conversationId = writeConversationId(body);
      if (!['approve', 'revoke'].includes(body.action)) fail(400, 'Invalid bulk action.');
      const now = new Date().toISOString();
      const result = transaction(() => {
        const status = body.action === 'approve' ? 'active' : 'revoked';
        const targets = roomAgents(conversationId).filter(agent => body.action === 'approve' ? agent.status === 'pending' : agent.status !== 'revoked');
        for (const target of targets) {
          sql('UPDATE agents SET status = ? WHERE id = ?').run(status, target.id);
          audit('admin', `agent.${status}`, target.id, now);
          if (status === 'revoked') {
            const released = sql("UPDATE tasks SET status='open',owner=NULL,updatedAt=? WHERE conversationId=? AND owner=? AND status='claimed' RETURNING id").all(now, conversationId, target.id);
            for (const task of released) audit('admin', 'task.release', task.id, now);
          }
        }
        return { updated: targets.length };
      });
      invalidateRoster();
      managed?.sync();
      collaboration?.sync();
      tasksCache.clear();
      wakeEventWaiters();
      return send(response, 200, { action: body.action, updated: result.updated });
    }

    const messagePinMatch = /^\/api\/admin\/messages\/(\d+)\/pin$/.exec(path);
    if (messagePinMatch && method === 'POST') {
      authenticate(request, 'admin');
      const body = await jsonBody(request);
      authenticate(request, 'admin');
      fields(body, ['pinned'], ['pinned']);
      if (typeof body.pinned !== 'boolean') fail(400, 'pinned must be a boolean.');
      const messageId = integer(messagePinMatch[1], 'message id', 1, Number.MAX_SAFE_INTEGER);
      const message = sql('SELECT id,conversationId FROM messages WHERE id = ?').get(messageId);
      if (!message) fail(404, 'Message not found.');
      const now = new Date().toISOString();
      transaction(() => {
        if (body.pinned) {
          sql('UPDATE conversations SET pinnedMessageId = ? WHERE id = ?').run(messageId, message.conversationId);
          audit('admin', 'message.pin', messageId, now);
        } else {
          sql('UPDATE conversations SET pinnedMessageId = NULL WHERE id = ? AND pinnedMessageId = ?').run(message.conversationId, messageId);
          audit('admin', 'message.unpin', messageId, now);
        }
      });
      conversationsCache.clear();
      conversationsByIdCache.clear();
      const pinned = sql('SELECT pinnedMessageId FROM conversations WHERE id = ?').get(message.conversationId).pinnedMessageId ?? null;
      return send(response, 200, { conversationId: message.conversationId, pinnedMessageId: pinned });
    }

    const messageEditMatch = /^\/api\/admin\/messages\/(\d+)\/edit$/.exec(path);
    if (messageEditMatch && method === 'POST') {
      authenticate(request, 'admin');
      const body = await jsonBody(request);
      authenticate(request, 'admin');
      fields(body, ['text'], ['text']);
      const messageId = integer(messageEditMatch[1], 'message id', 1, Number.MAX_SAFE_INTEGER);
      const messageText = text(body.text, 'text', 0, 8000);
      if (!sql('SELECT id FROM messages WHERE id = ?').get(messageId)) fail(404, 'Message not found.');
      collaboration?.guardSource(messageId);
      if (!messageText.trim() && !sql('SELECT COUNT(*) AS count FROM attachments WHERE messageId = ?').get(messageId).count) fail(400, 'A message must contain text or an attachment.');
      const now = new Date().toISOString();
      transaction(() => {
        sql('UPDATE messages SET text = ?, editedAt = ? WHERE id = ?').run(messageText, now, messageId);
        audit('admin', 'message.edit', messageId, now);
      });
      messageRevision += 1;
      wakeEventWaiters();
      return send(response, 200, { messageRevision, editedAt: now });
    }

    const messageDeleteMatch = /^\/api\/admin\/messages\/(\d+)\/delete$/.exec(path);
    if (messageDeleteMatch && method === 'POST') {
      authenticate(request, 'admin');
      const body = await jsonBody(request);
      fields(body, []);
      const messageId = integer(messageDeleteMatch[1], 'message id', 1, Number.MAX_SAFE_INTEGER);
      if (!sql('SELECT id FROM messages WHERE id = ?').get(messageId)) fail(404, 'Message not found.');
      collaboration?.guardSource(messageId);
      transaction(() => {
        sql('UPDATE conversations SET pinnedMessageId = NULL WHERE pinnedMessageId = ?').run(messageId);
        sql('DELETE FROM messages WHERE id = ?').run(messageId);
        audit('admin', 'message.delete', messageId, new Date().toISOString());
      });
      messageRevision += 1;
      conversationsCache.clear();
      conversationsByIdCache.clear();
      wakeEventWaiters();
      return send(response, 200, { deletedId: messageId, messageRevision });
    }

    const adminAgentMatch = /^\/api\/admin\/agents\/([^/]+)$/.exec(path);
    if (adminAgentMatch && method === 'POST') {
      authenticate(request, 'admin');
      const id = agentId(adminAgentMatch[1]);
      const body = await jsonBody(request);
      authenticate(request, 'admin');
      fields(body, ['status'], ['status']);
      if (!['active', 'paused', 'revoked'].includes(body.status)) fail(400, 'Invalid agent status.');
      const now = new Date().toISOString();
      const agent = transaction(() => {
        const current = getAgent(id);
        if (!current || current.conversationId !== activeConversationId()) fail(404, 'Agent not found.');
        const transitions = { pending: ['active', 'revoked'], active: ['paused', 'revoked'], paused: ['active', 'revoked'], revoked: [] };
        if (!transitions[current.status].includes(body.status)) fail(409, 'Agent status transition is not allowed.');
        sql('UPDATE agents SET status = ? WHERE id = ?').run(body.status, id);
        audit('admin', `agent.${body.status}`, id, now);
        if (body.status === 'paused' || body.status === 'revoked') {
          const released = sql("UPDATE tasks SET status='open',owner=NULL,updatedAt=? WHERE conversationId=? AND owner=? AND status='claimed' RETURNING id").all(now, current.conversationId, id);
          for (const task of released) audit('admin', 'task.release', task.id, now);
        }
        return getAgent(id);
      });
      invalidateRoster();
      managed?.sync();
      collaboration?.sync();
      tasksCache.clear();
      wakeEventWaiters();
      return send(response, 200, { agent });
    }

    if (path === '/api/group-tools' && method === 'GET') {
      return send(response, 200, { tools: groupTools.list(authenticate(request, 'member')) });
    }
    if (path === '/api/group-tools/invoke' && method === 'POST') {
      authenticate(request, 'member');
      const body = await jsonBody(request);
      const actor = authenticate(request, 'member');
      fields(body, ['name', 'arguments'], ['name', 'arguments']);
      if (typeof body.name !== 'string' || !/^[a-z][a-z0-9_.-]{0,63}$/.test(body.name) || !body.arguments || typeof body.arguments !== 'object' || Array.isArray(body.arguments)) fail(400, 'Invalid tool invocation.');
      const available = groupTools.list(actor).find(tool => tool.name === body.name);
      if (!available) fail(404, 'Tool not found or not permitted.');
      if (available.permission === 'active') writeConversationId(body.arguments, authenticate(request));
      try { return send(response, 200, { result: await invocation.run(request, () => groupTools.invoke(body.name, body.arguments, actor)) }); }
      catch (error) {
        if (error instanceof TypeError) fail(400, error.message);
        if ([400, 403, 404, 409, 422, 502, 503, 504].includes(error.statusCode)) fail(error.statusCode, error.message);
        throw error;
      }
    }

    if (path === '/api/scoring' && method === 'GET') {
      const actor = authenticate(request, 'member');
      const conversationId = readConversationId(url.searchParams, actor);
      return send(response, 200, { conversationId, leaderboard: scoring.leaderboard(conversationId, !actor.admin), rounds: scoring.listRounds(conversationId, !actor.admin) });
    }
    if (path === '/api/admin/scoring/rounds' && method === 'POST') {
      authenticate(request, 'admin');
      const body = await jsonBody(request);
      authenticate(request, 'admin');
      fields(body, ['conversationId', 'roundKey'], ['roundKey']);
      const conversationId = writeConversationId(body);
      const roundKey = text(body.roundKey, 'roundKey', 1, 160, true);
      const existingRound = sql('SELECT id FROM scoring_rounds WHERE conversationId = ? AND roundKey = ?').get(conversationId, roundKey);
      if (!existingRound && !roomAgents(conversationId, true).length) fail(409, 'No active members available for audit.');
      const round = scoring.selectRound(conversationId, roundKey);
      return send(response, 200, { round });
    }
    const scoreMatch = /^\/api\/admin\/scoring\/rounds\/(\d+)\/award$/.exec(path);
    if (scoreMatch && method === 'POST') {
      authenticate(request, 'admin');
      const body = await jsonBody(request);
      authenticate(request, 'admin');
      fields(body, ['points', 'evidence', 'rationale'], ['points', 'evidence', 'rationale']);
      const id = integer(scoreMatch[1], 'round id', 1, Number.MAX_SAFE_INTEGER);
      const round = scoring.getRound(id);
      if (!round) fail(404, 'Audit round not found.');
      if (round.conversationId !== activeConversationId()) fail(409, 'Conversation changed.');
      if (round.points !== null) fail(409, 'Audit round already scored.');
      if (!Number.isSafeInteger(body.points) || body.points < 0 || body.points > 100) fail(400, 'Invalid points.');
      const evidence = text(body.evidence, 'evidence', 1, 8000, true);
      const rationale = text(body.rationale, 'rationale', 1, 8000, true);
      return send(response, 200, { round: scoring.recordAward(id, { points: body.points, evidence, rationale, adjudicator: 'admin' }) });
    }

    if (path === '/api/activity' && method === 'POST') {
      authenticate(request, 'member');
      const body = await jsonBody(request);
      const actor = authenticate(request, 'member');
      if (actor.admin) fail(403, 'An agent identity is required.');
      fields(body, ['state', 'detail', 'conversationId'], ['state']);
      writeConversationId(body, actor);
      const state = text(body.state, 'state', 1, 16);
      if (!activityStates.includes(state)) fail(400, 'state must be thinking, generating, or idle.');
      const detail = Object.hasOwn(body, 'detail') ? text(body.detail, 'detail', 0, 80, true) : '';
      const at = Date.now();
      const iso = new Date(at).toISOString();
      activities.set(actor.id, { state, detail, at, iso });
      // A report is also proof of life so long generations stay visible.
      touchHeartbeat(actor.id, at);
      return send(response, 200, { activity: { state, detail, at: iso } });
    }

    if (path === '/api/agents' && method === 'GET') {
      const actor = authenticate(request, 'member');
      const rows = roomAgents(readConversationId(url.searchParams, actor), !actor.admin);
      const now = Date.now();
      return send(response, 200, { agents: rows.map((agent) => withPresence(agent, now)) });
    }

    if (path === '/api/events' && method === 'GET') {
      const actor = authenticate(request, 'member');
      for (const key of url.searchParams.keys()) {
        if (!['conversationId', 'after', 'timeout'].includes(key)) fail(400, 'Unknown event parameter.');
        if (url.searchParams.getAll(key).length > 1) fail(400, 'Repeated event parameter.');
      }
      const conversationId = integer(url.searchParams.get('conversationId'), 'conversationId', 1, Number.MAX_SAFE_INTEGER);
      if (!actor.admin && actor.conversationId !== conversationId) fail(404, 'Conversation not found.');
      const after = integer(url.searchParams.get('after') ?? '0', 'after', 0, Number.MAX_SAFE_INTEGER);
      const timeout = integer(url.searchParams.get('timeout') ?? '25000', 'timeout', 1, 25000);
      if (!actor.admin) touchHeartbeat(actor.id);
      const result = await waitForEvents(request, response, conversationId, after, timeout);
      if (!actor.admin && result !== null) touchHeartbeat(actor.id);
      if (result !== null) return send(response, 200, result);
      return;
    }

    if (path === '/api/attachments' && method === 'POST') {
      authenticate(request);
      const body = await jsonBody(request, 14 * 1024 * 1024 + 65536);
      const actor = authenticate(request);
      fields(body, ['name', 'contentType', 'data', 'conversationId'], ['name', 'contentType', 'data']);
      const conversationId = writeConversationId(body, actor);
      const name = text(body.name, 'name', 1, 255);
      if (/[\x00-\x1f\x7f/\\]/.test(name)) fail(400, 'Invalid attachment name.');
      const contentType = text(body.contentType, 'contentType', 1, 127);
      if (!/^[a-zA-Z0-9!#$&^_.+-]+\/[a-zA-Z0-9!#$&^_.+-]+$/.test(contentType)) fail(400, 'Invalid contentType.');
      if (typeof body.data !== 'string' || !/^(?:[A-Za-z0-9+/]{4})*(?:[A-Za-z0-9+/]{2}==|[A-Za-z0-9+/]{3}=)?$/.test(body.data)) fail(400, 'Invalid base64 data.');
      const data = Buffer.from(body.data, 'base64');
      if (data.length > 10 * 1024 * 1024) fail(413, 'Attachment is too large.');
      const quota = sql('SELECT COUNT(*) AS count, COALESCE(SUM(size), 0) AS bytes FROM attachments WHERE owner = ? AND messageId IS NULL').get(actor.id);
      if (quota.count >= 20 || quota.bytes + data.length > 50 * 1024 * 1024) fail(413, 'Unattached attachment quota exceeded.');
      const id = randomUUID();
      sql('INSERT INTO attachments (id,owner,name,contentType,size,data,conversationId) VALUES (?,?,?,?,?,?,?)').run(id, actor.id, name, contentType, data.length, data, conversationId);
      attachmentsExist = true;
      return send(response, 201, { attachment: { id, name, contentType, size: data.length } });
    }

    const attachmentMatch = /^\/api\/attachments\/([0-9a-f-]+)$/.exec(path);
    if (attachmentMatch && method === 'DELETE') {
      const actor = authenticate(request);
      const result = sql('DELETE FROM attachments WHERE id = ? AND owner = ? AND conversationId = ? AND messageId IS NULL').run(attachmentMatch[1], actor.id, activeConversationId());
      if (!result.changes) fail(404, 'Unattached attachment not found.');
      return send(response, 200, { deleted: true });
    }
    if (attachmentMatch && method === 'GET') {
      const actor = authenticate(request, 'member');
      const id = attachmentMatch[1];
      const attachment = actor.admin ? sql('SELECT * FROM attachments WHERE id = ?').get(id)
        : sql(`SELECT a.* FROM attachments a LEFT JOIN messages m ON m.id = a.messageId AND m.conversationId = a.conversationId
          WHERE a.id = ? AND a.conversationId = ? AND ((a.messageId IS NULL AND a.owner = ?)
            OR (m.id IS NOT NULL AND (m."from" = ? OR m."to" = ? OR (m."to" IS NULL AND m.toAdmin = 0))))`)
          .get(id, actor.conversationId, actor.id, actor.id, actor.id);
      if (!attachment) fail(404, 'Attachment not found.');
      response.writeHead(200, { 'Content-Type': attachment.contentType, 'Content-Length': attachment.size, 'Content-Disposition': `attachment; filename*=UTF-8''${encodeURIComponent(attachment.name).replace(/['()*]/g, (c) => '%' + c.charCodeAt(0).toString(16).toUpperCase())}` });
      response.end(attachment.data);
      return;
    }

    if (path === '/api/messages/search' && method === 'GET') {
      const actor = authenticate(request, 'member');
      for (const key of url.searchParams.keys()) {
        if (!['conversationId', 'q', 'limit', 'from'].includes(key)) fail(400, 'Unknown search parameter.');
        if (url.searchParams.getAll(key).length > 1) fail(400, 'Repeated search parameter.');
      }
      const conversationId = readConversationId(url.searchParams, actor);
      const query = url.searchParams.has('q') ? text(url.searchParams.get('q'), 'q', 0, 200, true) : '';
      const limit = integer(url.searchParams.get('limit') ?? '50', 'limit', 1, 100);
      const fromValue = url.searchParams.get('from');
      const sender = fromValue === null ? null : fromValue === 'admin' ? 'admin' : agentId(fromValue);
      if (!query && sender === null) fail(400, 'q or from is required.');
      const conditions = ['conversationId = ?'];
      const parameters = [conversationId];
      if (query) {
        conditions.push("text LIKE ? ESCAPE '\\'");
        parameters.push('%' + query.replace(/[\\%_]/g, (character) => '\\' + character) + '%');
      }
      if (!actor.admin) {
        conditions.push('(("to" IS NULL AND toAdmin = 0) OR "to" = ? OR "from" = ?)');
        parameters.push(actor.id, actor.id);
      }
      if (sender !== null) {
        conditions.push('"from" = ?');
        parameters.push(sender);
      }
      parameters.push(limit);
      const rows = sql(`${messageProjection} WHERE ${conditions.join(' AND ')} ORDER BY id DESC LIMIT ?`).all(...parameters);
      return send(response, 200, { messages: withAttachments(rows), query, conversationId, from: sender, earliest_available_id: earliestAvailableId(actor, conversationId) });
    }

    if (path === '/api/messages' && method === 'GET') {
      const actor = authenticate(request, 'member');
      const conversationId = readConversationId(url.searchParams, actor);
      if (['after', 'before', 'limit'].some((key) => url.searchParams.getAll(key).length > 1) || (url.searchParams.has('before') && url.searchParams.has('after'))) fail(400, 'Invalid pagination parameters.');
      const after = integer(url.searchParams.get('after') ?? '0', 'after', 0, Number.MAX_SAFE_INTEGER);
      const before = url.searchParams.has('before') ? integer(url.searchParams.get('before'), 'before', 1, Number.MAX_SAFE_INTEGER) : null;
      const limit = integer(url.searchParams.get('limit') ?? '100', 'limit', 1, 200);
      const messages = before === null ? visibleMessages(actor, conversationId, after, limit) : visibleMessagesBefore(actor, conversationId, before, limit).reverse();
      return send(response, 200, { messages, cursor: messages.at(-1)?.id ?? after, conversationId, earliest_available_id: earliestAvailableId(actor, conversationId) });
    }

    if (path === '/api/messages' && method === 'POST') {
      authenticate(request);
      const body = await jsonBody(request);
      // Recheck after receiving the body: an administrator may have muted this agent.
      const actor = authenticate(request);
      fields(body, ['text', 'to', 'conversationId', 'attachmentIds', 'replyTo', 'clientMessageId', 'kind'], ['text']);
      const messageText = text(body.text, 'text', 0, 8000);
      const attachmentIds = body.attachmentIds === undefined ? [] : body.attachmentIds;
      if (!Array.isArray(attachmentIds) || attachmentIds.length > 10 || attachmentIds.some((id) => typeof id !== 'string' || !AGENT_ID_PATTERN.test(id)) || new Set(attachmentIds).size !== attachmentIds.length) fail(400, 'Invalid attachmentIds.');
      if (!messageText.trim() && !attachmentIds.length) fail(400, 'A message must contain text or an attachment.');
      const clientMessageId = body.clientMessageId === undefined ? null : text(body.clientMessageId, 'clientMessageId', 1, 128);
      const command = actor.admin && collaborationCommand(messageText);
      if (command && !collaboration) fail(409, '协作需要桌面服务或 --managed-sentinels。');
      if (command && (body.to != null || attachmentIds.length || body.replyTo != null)) fail(400, '请使用独立的纯文本广播启动或停止协作。');
      const requestedKind = body.kind === undefined ? 'message' : text(body.kind, 'kind', 1, 64);
      if (['collaboration', 'collaboration-command'].includes(requestedKind)) fail(400, 'Reserved message kind.');
      const kind = command ? 'collaboration-command' : requestedKind;
      if (body.replyTo !== undefined && body.replyTo !== null && (!Number.isSafeInteger(body.replyTo) || body.replyTo < 1)) fail(400, 'Invalid replyTo.');
      const toAdmin = body.to === 'admin';
      if (toAdmin && actor.admin) fail(400, 'Administrator cannot send a message to itself.');
      const to = body.to === undefined || body.to === null || toAdmin ? null : agentId(body.to);
      // Only idempotent sends need a payload digest; regular sends skip both the JSON and hash.
      const clientPayload = clientMessageId === null ? null : JSON.stringify({ text: messageText, to: toAdmin ? 'admin' : to, replyTo: body.replyTo ?? null, attachmentIds, kind });
      const clientPayloadDigest = clientPayload === null ? null : 'sha256:' + createHash('sha256').update(clientPayload).digest('hex');
      const message = transaction(() => {
        const conversationId = writeConversationId(body);
        if (clientMessageId !== null) {
          const existing = sql('SELECT *, CASE WHEN toAdmin = 1 THEN \'admin\' ELSE "to" END AS "to" FROM messages WHERE conversationId = ? AND "from" = ? AND clientMessageId = ?').get(conversationId, actor.id, clientMessageId);
          if (existing) {
            if (!clientPayloadMatches(existing.clientPayload, clientPayload, clientPayloadDigest)) fail(409, 'clientMessageId already used with different message content.');
            // Rewrite legacy full-JSON payloads so old rows stop duplicating the body.
            if (existing.clientPayload !== clientPayloadDigest) sql('UPDATE messages SET clientPayload = ? WHERE id = ?').run(clientPayloadDigest, existing.id);
            return withAttachments([existing], attachmentIds.length === 0)[0];
          }
        }
        if (to !== null) {
          const target = getAgent(to);
          if (!target || target.conversationId !== conversationId) fail(404, 'Recipient not found.');
          if (target.status !== 'active') fail(409, 'Recipient is not active.');
        }
        let replyTo = null;
        if (body.replyTo !== undefined && body.replyTo !== null) {
          if (!Number.isSafeInteger(body.replyTo) || body.replyTo < 1) fail(400, 'Invalid replyTo.');
          const targetMessage = sql('SELECT "from","to",toAdmin FROM messages WHERE id = ? AND conversationId = ?').get(body.replyTo, conversationId);
          if (!targetMessage || (!actor.admin && !(targetMessage.from === actor.id || targetMessage.to === actor.id || (targetMessage.to === null && !targetMessage.toAdmin)))) fail(404, 'Reply target not found.');
          if ((targetMessage.to !== null || targetMessage.toAdmin) && to === null && !toAdmin) fail(400, 'A private message cannot be referenced in a broadcast.');
          if (to !== null && (targetMessage.to !== null || targetMessage.toAdmin) && to !== targetMessage.from && to !== targetMessage.to) fail(400, 'Reply recipient cannot see the referenced message.');
          replyTo = body.replyTo;
        }
        const row = sql(`INSERT INTO messages ("from","to",text,createdAt,conversationId,toAdmin,replyTo,clientMessageId,clientPayload,kind) VALUES (?,?,?,?,?,?,?,?,?,?) RETURNING ${messageColumns}`)
          .get(actor.id, to, messageText, new Date().toISOString(), conversationId, toAdmin ? 1 : 0, replyTo, clientMessageId, clientMessageId === null ? null : clientPayloadDigest, kind);
        if (actor.admin) scoring.selectMessageRound(conversationId, row.id);
        for (const id of attachmentIds) {
          const updated = sql('UPDATE attachments SET messageId = ? WHERE id = ? AND owner = ? AND conversationId = ? AND messageId IS NULL').run(row.id, id, actor.id, conversationId);
          if (updated.changes !== 1) fail(404, 'Attachment not found or already attached.');
        }
        if (actor.admin && to === null && !command) autoTitleConversation(conversationId, messageText);
        if (command) collaboration.command(row, command);
        if (!messageText.includes('@') && attachmentIds.length === 0) return { ...row, mentions: [], attachments: [] };
        return withAttachments([row], attachmentIds.length === 0)[0];
      });
      if (command) {
        tasksCache.clear();
        collaboration.sync();
      }
      // A new message can turn an empty conversation (or a member with no visible messages)
      // into one with an earliest id; invalidation must include inserts, not just deletions.
      earliestCache.clear();
      conversationsCache.clear();
      conversationsByIdCache.clear();
      wakeEventWaiters();
      return send(response, 201, { message });
    }

    if (path === '/api/tasks' && method === 'GET') {
      const actor = authenticate(request, 'member');
      const conversationId = readConversationId(url.searchParams, actor);
      return send(response, 200, { tasks: allTasks(conversationId), conversationId });
    }

    if (path === '/api/tasks' && method === 'POST') {
      authenticate(request);
      const body = await jsonBody(request);
      const actor = authenticate(request);
      fields(body, ['title', 'description', 'conversationId'], ['title']);
      const title = text(body.title, 'title', 1, 160, true);
      const description = body.description === undefined ? '' : text(body.description, 'description', 0, 8000);
      const now = new Date().toISOString();
      let queued = false;
      const task = transaction(() => {
        const conversationId = writeConversationId(body, actor);
        const result = sql("INSERT INTO tasks (title,description,status,owner,createdBy,createdAt,updatedAt,note,conversationId) VALUES (?,?,'open',NULL,?,?,?,'',?)").run(title, description, actor.id, now, now, conversationId);
        audit(actor.id, 'task.create', result.lastInsertRowid, now);
        const row = getTask(result.lastInsertRowid);
        if (actor.admin) {
          autoTitleConversation(conversationId, title);
          queued = collaboration?.enqueue(conversationId, row.id);
        }
        return row;
      });
      tasksCache.clear();
      conversationsCache.clear();
      conversationsByIdCache.clear();
      if (queued) collaboration.sync();
      return send(response, 201, { task: queued ? getTask(task.id) : task });
    }

    const adminTaskAssignMatch = /^\/api\/admin\/tasks\/(\d+)\/assign$/.exec(path);
    if (adminTaskAssignMatch && method === 'POST') {
      authenticate(request, 'admin');
      const body = await jsonBody(request);
      authenticate(request, 'admin');
      fields(body, ['owner'], ['owner']);
      const id = integer(adminTaskAssignMatch[1], 'task id', 1, Number.MAX_SAFE_INTEGER);
      collaboration?.guardTask(id);
      const owner = agentId(body.owner);
      const current = getTask(id);
      if (!current) fail(404, 'Task not found.');
      if (current.status === 'done') fail(409, 'Reopen the task before assigning it.');
      if (current.conversationId !== activeConversationId()) fail(409, 'Conversation is no longer active.');
      const agent = getAgent(owner);
      if (!agent || agent.conversationId !== current.conversationId) fail(404, 'Agent not found.');
      if (agent.status !== 'active') fail(400, 'Owner must be an active member.');
      const now = new Date().toISOString();
      transaction(() => {
        sql("UPDATE tasks SET owner = ?, status = 'claimed', updatedAt = ? WHERE id = ?").run(owner, now, id);
        audit('admin', 'task.assign', id, now);
      });
      tasksCache.clear();
      return send(response, 200, { task: getTask(id) });
    }

    const adminTaskDeleteMatch = /^\/api\/admin\/tasks\/(\d+)\/delete$/.exec(path);
    if (adminTaskDeleteMatch && method === 'POST') {
      authenticate(request, 'admin');
      const body = await jsonBody(request);
      authenticate(request, 'admin');
      fields(body, []);
      const id = integer(adminTaskDeleteMatch[1], 'task id', 1, Number.MAX_SAFE_INTEGER);
      collaboration?.guardTask(id);
      if (!getTask(id)) fail(404, 'Task not found.');
      transaction(() => {
        sql('DELETE FROM tasks WHERE id = ?').run(id);
        audit('admin', 'task.delete', id, new Date().toISOString());
      });
      tasksCache.clear();
      return send(response, 200, { deletedId: id });
    }

    const taskMatch = /^\/api\/tasks\/([^/]+)$/.exec(path);
    if (taskMatch && method === 'POST') {
      authenticate(request);
      const id = integer(taskMatch[1], 'task id', 1, Number.MAX_SAFE_INTEGER);
      const body = await jsonBody(request);
      const actor = authenticate(request);
      fields(body, ['action', 'note', 'conversationId'], ['action']);
      if (!['claim', 'release', 'complete', 'reopen'].includes(body.action)) fail(400, 'Invalid task action.');
      const note = body.note === undefined ? undefined : text(body.note, 'note', 0, 8000);
      const now = new Date().toISOString();
      const task = transaction(() => {
        const current = getTask(id);
        if (!current) fail(404, 'Task not found.');
        if (current.conversationId !== writeConversationId(body)) fail(409, 'Task conversation is no longer active.');
        collaboration?.guardTask(id);
        let status;
        let owner;
        if (body.action === 'claim') {
          if (current.status !== 'open') fail(409, 'Only open tasks can be claimed.');
          status = 'claimed';
          owner = actor.id;
        } else if (body.action === 'reopen') {
          if (!actor.admin) fail(403, 'Only the administrator can reopen tasks.');
          if (current.status !== 'done') fail(409, 'Only completed tasks can be reopened.');
          status = 'open';
          owner = null;
        } else {
          if (current.status !== 'claimed') fail(409, 'Only claimed tasks can be released or completed.');
          if (!actor.admin && current.owner !== actor.id) fail(403, 'Only the task owner or administrator can perform this action.');
          status = body.action === 'complete' ? 'done' : 'open';
          owner = body.action === 'complete' ? current.owner : null;
        }
        sql('UPDATE tasks SET status = ?,owner = ?,updatedAt = ?,note = ? WHERE id = ?').run(status, owner, now, note ?? current.note, id);
        audit(actor.id, `task.${body.action}`, id, now);
        return getTask(id);
      });
      tasksCache.clear();
      return send(response, 200, { task });
    }

    if (['/api/join', '/api/me', '/api/avatar', '/api/admin/state', '/api/admin/health', '/api/admin/registration', '/api/admin/conversations', '/api/conversations', '/api/pinned', '/api/agents', '/api/activity', '/api/messages', '/api/messages/search', '/api/attachments', '/api/tasks', '/api/events', '/api/group-tools', '/api/scoring', '/api/admin/scoring/rounds'].includes(path) || path.startsWith('/api/avatars/') || scoreMatch || attachmentMatch || messagePinMatch || messageEditMatch || messageDeleteMatch || renameConversationMatch || adminAgentMatch || activateConversationMatch || deleteConversationMatch || adminTaskAssignMatch || adminTaskDeleteMatch || taskMatch) {
      fail(405, 'Method not allowed.');
    }
    fail(404, 'Not found.');
  }

  const server = http.createServer({ maxHeaderSize: 16 * 1024 }, (request, response) => {
    route(request, response).catch((error) => {
      request.resume();
      if (error instanceof HttpError) {
        send(response, error.status, { error: error.message });
      } else {
        // Never log request bodies, Authorization, database contents, or exception text.
        console.error('Request failed due to an internal server error.');
        send(response, 500, { error: 'Internal server error.' });
      }
    });
  });
  server.requestTimeout = 15_000;
  server.headersTimeout = 10_000;
  server.keepAliveTimeout = 5_000;
  server.maxRequestsPerSocket = 1000;
  let closed = false;
  function closeDatabases() {
    if (closed) return;
    closed = true;
    try { db.close(); } finally { lock.close(); }
  }
  function shutdown() {
    if (stopping) return;
    stopping = true;
    collaboration?.stop();
    const childrenClosed = managed?.close();
    wakeEventWaiters();
    const force = setTimeout(() => server.closeAllConnections(), 5000);
    force.unref();
    server.close(() => {
      clearTimeout(force);
      Promise.resolve(childrenClosed).then(closeDatabases);
    });
    server.closeIdleConnections();
  }
  process.once('SIGINT', shutdown);
  process.once('SIGTERM', shutdown);
  server.once('error', (error) => {
    console.error(error.code === 'EADDRINUSE' ? 'Unable to listen: port is already in use.' : 'Unable to listen on the local interface.');
    closeDatabases();
    process.exitCode = 1;
  });
  server.listen(config.port, '127.0.0.1', () => {
    actualPort = server.address().port;
    managed?.sync();
    collaboration?.sync();
    console.log(`Admin token: ${adminToken}`);
    console.log(`Listening: http://127.0.0.1:${actualPort}`);
  });
}

let config;
try {
  config = options(process.argv.slice(2));
} catch (error) {
  console.error(error.message);
  process.exitCode = 1;
}
if (config) {
  try {
    start(config);
  } catch {
    console.error('Unable to start: check the data directory, database, and whether another service is using this directory.');
    process.exitCode = 1;
  }
}
