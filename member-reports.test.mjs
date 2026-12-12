import test from 'node:test';
import assert from 'node:assert/strict';
import { DatabaseSync } from 'node:sqlite';
import { setImmediate as settle } from 'node:timers/promises';
import { collaborationCommand, createCollaboration } from './collaboration.mjs';

const period = 180_000;

function setup(t) {
  t.mock.timers.enable({ apis: ['Date', 'setTimeout'], now: 10_000_000 });
  const db = new DatabaseSync(':memory:');
  db.exec(`CREATE TABLE conversations(id INTEGER PRIMARY KEY); INSERT INTO conversations VALUES(1),(2);
    CREATE TABLE messages(id INTEGER PRIMARY KEY,conversationId INTEGER,"from" TEXT,"to" TEXT,toAdmin INTEGER DEFAULT 0,text TEXT,createdAt TEXT,replyTo INTEGER,kind TEXT);
    CREATE TABLE tasks(id INTEGER PRIMARY KEY,conversationId INTEGER,owner TEXT,status TEXT,note TEXT,createdBy TEXT,updatedAt TEXT,title TEXT,description TEXT);
    CREATE TABLE task_interruptions(task INTEGER PRIMARY KEY,phase TEXT,reason TEXT);
    CREATE TABLE attachments(messageId INTEGER);
    INSERT INTO tasks(id,conversationId,owner,status,title) VALUES(731,1,'a','claimed','排版'),(842,1,'b','claimed','校对');`);
  const members = [{ id: 'a', name: '甲', model: 'demo/a' }, { id: 'b', name: '乙', model: 'demo/b' }];
  const calls = [];
  let room = 1;
  const service = createCollaboration({
    sql: s => db.prepare(s), transaction: fn => fn(), activeConversationId: () => room,
    roomAgents: id => id === 1 ? members : [], notify() {},
    reportComplete(options, messages, signal) {
      // Deliberately ignore abort: providers can still settle after cancellation.
      const { promise, resolve, reject } = Promise.withResolvers();
      calls.push({ model: options.model, input: JSON.stringify([options, messages]), signal, resolve, reject });
      return promise;
    },
  });
  t.after(() => { service.stop(); db.close(); });
  function submit(text) {
    const id = db.prepare(`INSERT INTO messages(conversationId,"from",text,createdAt) VALUES(1,'admin',?,?)`)
      .run(text, new Date().toISOString()).lastInsertRowid;
    service.command({ id, text, conversationId: 1 }, collaborationCommand(text));
    service.sync();
    return id;
  }
  const source = submit('请每 3 分钟自动汇报进度。');
  const rows = () => db.prepare('SELECT * FROM messages ORDER BY id').all();
  const switchTo = id => { room = id; service.sync(); };
  async function tick(ms = period) {
    t.mock.timers.tick(ms);
    await settle();
  }
  return { db, members, calls, service, submit, source, rows, switchTo, tick };
}

function pair(calls) {
  assert.deepEqual(calls.map(c => c.model).sort(), ['demo/a', 'demo/b']);
  return ['demo/a', 'demo/b'].map(model => calls.find(c => c.model === model));
}

test('timed reports isolate member facts and failures, preserve summaries and repeat only once per interval', async t => {
  const { db, members, calls, service, submit, source, rows, tick } = setup(t);
  assert.equal(rows().at(-1).replyTo, source);
  assert.match(rows().at(-1).text, /系统汇总/);
  members.push({ id: 'c', name: '丙', model: 'unconfigured' });
  const insert = db.prepare('INSERT INTO messages(conversationId,"from","to",toAdmin,text,createdAt) VALUES(?,?,?,?,?,?)');
  const at = new Date().toISOString();
  insert.run(1, 'a', 'b', 0, '私信暗号', at);
  insert.run(1, 'b', null, 1, '管理员暗号', at);
  insert.run(2, 'admin', null, 0, '外间暗号', at);
  await tick(90_000);
  const once = submit('/汇报');
  assert.equal(rows().at(-1).replyTo, once);
  assert.match(rows().at(-1).text, /系统汇总/);
  const start = rows().length;
  await tick(89_999);
  assert.equal(calls.length, 0);
  assert.equal(rows().length, start);
  await tick(1);
  const [a, b] = pair(calls);
  assert.match(a.input, /731/);
  assert.doesNotMatch(a.input, /842/);
  assert.match(b.input, /842/);
  assert.doesNotMatch(b.input, /731/);
  service.sync(); service.sync();
  b.reject(new Error('provider-detail-938'));
  a.resolve('我正在排版');
  await settle();

  function round(offset) {
    const batch = rows().slice(offset);
    assert.equal(batch.length, 3);
    for (const row of batch) {
      assert.equal(row.conversationId, 1);
      assert.equal(row.kind, 'collaboration');
      assert.equal(row.replyTo, source);
      assert.equal(row.to, null);
      assert.equal(row.toAdmin, 0);
      assert.doesNotMatch(row.text, /暗号|provider-detail/);
    }
    const summaries = batch.filter(r => r.text.includes('三分钟自动汇报') && r.text.includes('系统汇总'));
    assert.equal(summaries.length, 1);
    const reports = batch.filter(r => r !== summaries[0]);
    assert.deepEqual(reports.map(r => r.from).sort(), ['a', 'b']);
    return Object.fromEntries(reports.map(r => [r.from, r.text]));
  }
  const first = round(start);
  assert.match(first.a, /我正在排版/);
  assert.match(first.b, /系统/);
  assert.match(first.b, /842/);
  assert.doesNotMatch(first.b, /731|我正在排版/);
  service.sync(); service.sync();
  await tick(period - 1);
  assert.equal(calls.length, 2);
  const next = rows().length;
  assert.equal(next, start + 3);
  await tick(1);
  const [a2, b2] = pair(calls.slice(2));
  b2.resolve('我正在校对');
  a2.resolve('我继续排版');
  await settle();
  const second = round(next);
  assert.match(second.a, /我继续排版/);
  assert.match(second.b, /我正在校对/);
  for (const call of calls) assert.doesNotMatch(call.input, /暗号|provider-detail/);
});

test('a stalled member gets one factual timeout notice, not a late success', async t => {
  const { calls, rows, tick } = setup(t);
  await tick();
  const [a, b] = pair(calls);
  const before = rows().length;
  a.resolve('完成排版初稿');
  await settle();
  assert.equal(rows().at(-1).from, 'a');
  await tick(45_000);
  assert.equal(b.signal.aborted, true);
  assert.match(rows().at(-1).text, /系统代报.*842/);
  b.resolve('迟到回复');
  await settle();
  assert.equal(rows().length, before + 2);
});

test('pause and reapprove before completion invalidates only that member’s pending report', async t => {
  const { members, calls, service, rows, tick } = setup(t);
  await tick();
  const [a, b] = pair(calls);
  const before = rows().length;
  const paused = members.pop();
  service.sync();
  members.push(paused);
  service.sync();
  assert.equal(b.signal.aborted, true);
  assert.equal(a.signal.aborted, false);
  b.resolve('过期校对进度');
  a.resolve('排版仍在进行');
  await settle();
  const added = rows().slice(before);
  assert.equal(added.length, 1);
  assert.equal(added[0].from, 'a');
  assert.match(added[0].text, /排版仍在进行/);
  assert.equal(calls.length, 2);
  await tick();
  const [freshA, freshB] = pair(calls.slice(2));
  freshA.resolve('继续排版');
  freshB.resolve('已恢复校对');
  await settle();
  assert.ok(rows().some(r => r.from === 'b' && r.text.includes('已恢复校对')));
});

for (const action of ['switch away and back', '/停止汇报', 'service.stop']) {
  test(`${action} aborts in-flight reports without late replies or fallbacks`, async t => {
    const { calls, service, submit, switchTo, rows, tick } = setup(t);
    await tick();
    const [a, b] = pair(calls);
    const before = rows().length;
    if (action === 'switch away and back') {
      switchTo(2);
      switchTo(1);
    } else if (action === '/停止汇报') {
      const stop = submit(action);
      assert.equal(rows().at(-1).replyTo, stop);
      assert.match(rows().at(-1).text, /已停止/);
    } else service.stop();
    assert.equal(a.signal.aborted, true);
    assert.equal(b.signal.aborted, true);
    const stopped = rows();
    assert.equal(stopped.length, before + (action === '/停止汇报' ? 2 : 0));
    a.resolve('失效排版结果');
    b.reject(new Error('late provider failure'));
    await settle();
    await tick(action === 'switch away and back' ? period - 1 : period);
    assert.deepEqual(rows(), stopped);
    assert.equal(calls.length, 2);
  });
}
