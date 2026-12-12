import test from 'node:test';
import assert from 'node:assert/strict';
import { DatabaseSync } from 'node:sqlite';
import { randomBytes } from 'node:crypto';
import { once } from 'node:events';
import { spawn } from 'node:child_process';
import { createServer } from 'node:http';
import { mkdir, mkdtemp, writeFile, rm } from 'node:fs/promises';
import { join } from 'node:path';
import { existsSync } from 'node:fs';
import { setTimeout as delay } from 'node:timers/promises';
import { collaborationCommand, createCollaboration } from './collaboration.mjs';

const instruction = '每三分钟汇报自己的当前进度，三句话以内概述当前的进度和问题，需要协助解决的内容';

test('three-minute reports: no human prompt, no invented progress, persisted cadence, switch, pause, stop', t => {
  t.mock.timers.enable({ apis: ['Date', 'setTimeout'], now: 10_000_000 });
  const db = new DatabaseSync(':memory:');
  db.exec(`CREATE TABLE conversations(id INTEGER PRIMARY KEY); INSERT INTO conversations VALUES(1),(2);
    CREATE TABLE messages(id INTEGER PRIMARY KEY,conversationId INTEGER,"from" TEXT,"to" TEXT,toAdmin INTEGER DEFAULT 0,text TEXT,createdAt TEXT,replyTo INTEGER,kind TEXT);
    CREATE TABLE tasks(id INTEGER PRIMARY KEY,conversationId INTEGER,owner TEXT,status TEXT,note TEXT,createdBy TEXT,updatedAt TEXT,title TEXT,description TEXT);
    CREATE TABLE task_interruptions(task INTEGER PRIMARY KEY,phase TEXT,reason TEXT);
    INSERT INTO tasks VALUES(1,1,NULL,'open','','admin',NULL,'old',''); CREATE TABLE attachments(messageId INTEGER);
    INSERT INTO messages(id,conversationId,"from",text) VALUES(1,1,'admin','每三分钟汇报');`);
  const members = [{ id: 'a', name: 'A' }, { id: 'b', name: 'B' }];
  let room = 1, events = 0;
  const start = () => createCollaboration({ sql: s => db.prepare(s), transaction: fn => fn(), roomAgents: () => members,
    activeConversationId: () => room, notify: () => events++ });
  let service = start();
  t.after(() => { service.stop(); db.close(); });
  const submit = text => {
    service.command({ conversationId: 1, id: 1, text }, collaborationCommand(text));
    service.sync();
  };
  const reports = () => db.prepare('SELECT text FROM messages WHERE replyTo=1 ORDER BY id').all().map(r => r.text);
  assert.equal(collaborationCommand('请每 3 分钟自动汇报进度。'), 'watch');
  assert.equal(collaborationCommand('每三分钟汇报可以吗？'), undefined);
  assert.equal(collaborationCommand('每三分钟汇报进度，不需要了'), undefined);
  assert.equal(collaborationCommand('用户交代的3分钟自汇报要求，没有被agent执行'), undefined);
  submit(instruction);
  const due = new Date(Date.now() + 180000).toISOString();
  assert.equal(service.progress(1).nextReportAt, due);
  assert.match(reports()[0], /未认领.*未启动自主执行/s);
  assert.match(reports()[0], /下次 \d\d:\d\d:\d\d/);
  t.mock.timers.tick(90000);
  submit('/进度');
  submit('/汇报');
  t.mock.timers.tick(89999);
  assert.equal(events, 0);
  service.stop(); service = start(); service.sync();
  assert.equal(service.progress(1).nextReportAt, due);
  t.mock.timers.tick(1);
  assert.equal(events, 1);
  assert.match(reports().at(-1), /三分钟自动汇报.*无新增可核验产出.*A.*B.*无新增公开附件.*协作 #1/s);
  const insert = db.prepare('INSERT INTO messages(conversationId,"from","to",text,createdAt) VALUES(1,\'a\',?,\'evidence\',?)');
  const attach = to => {
    const id = insert.run(to, new Date().toISOString()).lastInsertRowid;
    db.prepare('INSERT INTO attachments VALUES(?)').run(id);
    return id;
  };
  attach('b');
  const visible = attach(null);
  submit('/进度');
  assert.match(reports().at(-1), /新增公开附件 1 个/);
  members.pop(); service.sync();
  t.mock.timers.tick(180000);
  assert.equal(events, 2);
  assert.doesNotMatch(reports().at(-1), /\*\*B|无新增可核验产出/);
  assert.ok(reports().at(-1).includes(`新增公开附件 1 个（消息 #${visible}）`));
  room = 2; service.sync(); t.mock.timers.tick(540000);
  assert.equal(events, 2);
  room = 1; service.sync(); t.mock.timers.tick(1);
  assert.equal(events, 3, 'one catch-up, not a burst');
  assert.match(reports().at(-1), /无新增可核验产出/);
  const sole = members.pop(); service.sync(); t.mock.timers.tick(180000);
  assert.equal(events, 3, 'no speaking for muted members');
  assert.equal(service.progress(1).reportPaused, true);
  members.push(sole); service.sync(); t.mock.timers.tick(1);
  assert.equal(service.progress(1).reportPaused, false);
  assert.ok(Date.parse(service.progress(1).nextReportAt) > Date.now());
  assert.equal(events, 4);
  submit('/停止汇报'); t.mock.timers.tick(360000);
  assert.equal(service.progress(1).nextReportAt, null);
  assert.equal(events, 4);
  assert.match(reports().at(-1), /已停止/);
});

async function until(f) {
  const deadline = Date.now() + 8000;
  do { const value = await f(); if (value) return value; await delay(30); } while (Date.now() < deadline);
  throw new Error('Workflow did not reach expected state');
}

test('managed team: checkpoint through restart, repair, authenticated download, stop and mute without stale writes', { timeout: 60000 }, async t => {
  const base = 'D:/OMP/temp/local-agent-chat-collaboration';
  await mkdir(base, { recursive: true });
  const data = await mkdtemp(join(base, 'team-'));
  const calls = [], regular = [], pending = new Map();
  let pause = true, reviews = 0, held = 0, finishDraft, firstDraft, rejectReview, finishRepair;
  const checklistGoal = 'checklist-correction';
  let correctPlan, correctReview;
  const provider = createServer(async (req, res) => {
    let raw = ''; for await (const chunk of req) raw += chunk;
    const body = JSON.parse(raw);
    const reply = content => {
      if (content.startsWith('{"criteria"')) {
        const p = JSON.parse(content);
        if (body.messages[0].content.includes('title')) p.title = goal === checklistGoal ? '分章节制作与验收' : '网页交付';
        p.items ??= Array.from({length:6}, (_, i) => ({owner:i % p.parts.length + 1, action:`produce section ${i}`, check:`contains section ${i}`}));
        content = JSON.stringify(p);
      } else if (content.startsWith('{"pass"')) {
        const p = JSON.parse(content);
        p.checks ??= Array.from({length:6}, (_, i) => p.pass || i !== 1 ? `found section ${i}` : null);
        content = JSON.stringify(p);
      }
      res.end(JSON.stringify({ choices: [{ message: { content } }] }));
    };
    const text = body.messages[1].content;
    if (!text.startsWith('{')) { regular.push(text); return reply('```js\nconst answer = 42;\n```'); }
    const request = JSON.parse(text);
    const { stage, goal, feedback } = request;
    calls.push({ model: body.model, ...request });
    if (goal === 'blocked') return reply(JSON.stringify({ blocked: '需要本机测试' }));
    if (goal === checklistGoal) {
      if (stage === 'draft') return reply(JSON.stringify({ draft: 'sections by ' + body.model }));
      if (stage === 'merge') return reply(JSON.stringify({ summary: 'six sections', files: [{ name: 'sections.md', content: 'sections 0 through 5' }] }));
      const first = calls.filter(c => c.goal === goal && c.stage === stage).length === 1;
      if (stage === 'plan') {
        const plan = { criteria: 'six sections', parts: ['even sections', 'odd sections'] };
        if (first) return reply(JSON.stringify({ ...plan, items: plan.parts.map((part, i) => ({ owner: i + 1, action: `write ${part}`, check: `contains ${part}` })) }));
        correctPlan = () => reply(JSON.stringify(plan));
      } else if (stage === 'review') {
        if (first) return reply(JSON.stringify({ pass: true, reason: 'premature approval', checks: request.plan.items.slice(0, -1).map((_, i) => `partial evidence ${i}`) }));
        correctReview = () => reply(JSON.stringify({ pass: true, reason: 'all six verified' }));
      }
      return;
    }
    if (goal.startsWith('【网页实测】')) {
      if (goal.endsWith('repair-timeout') || goal.endsWith('repair-retest')) {
        if (stage==='merge' && feedback) return res.writeHead(504).end();
        if (stage==='review' && goal.endsWith('repair-retest') && calls.filter(c=>c.goal===goal && c.stage==='review').length===2) return reply(JSON.stringify({pass:false,reason:'still unresolved'}));
        if (stage==='draft' && body.model==='beta') return reply(`document.querySelector('button').onclick=function(){ this.textContent='done'; };`);
        if (stage==='draft' && body.model==='gamma') return reply('void 0;');
        if (stage==='review' && calls.filter(c=>c.goal===goal && c.stage==='review').length===1) return reply(JSON.stringify({pass:false,reason:'missing interaction evidence'}));
      }
      if (goal.endsWith('mobile-proof')) {
        if (stage==='draft' && body.model==='beta') return reply(`document.querySelector('button').onclick=function(){ this.textContent=innerWidth+'x'+innerHeight; };`);
        if (stage==='draft' && body.model==='gamma') return reply('void 0;');
        if (stage==='test') return reply((feedback?.includes('check phone') ? '// @viewport 390x844\n' : '') + `const b=document.querySelector('button');b.click();return 'PASS: '+b.textContent;`);
        if (stage==='review') return reply(JSON.stringify({pass:request.evidence.result==='PASS: 390x844',retest:true,reason:'check phone'}));
      }
      if (goal.endsWith('resume-review')) {
        if (stage==='test' && calls.filter(c=>c.goal===goal && c.stage==='test').length <= 2) return res.writeHead(504).end();
        if (stage==='draft' && body.model==='beta') return reply(`document.querySelector('button').onclick=function(){ this.textContent='done'; };`);
        if (stage==='draft' && body.model==='gamma') return reply('void 0;');
      }
      if (goal.endsWith('timeout-review')) {
        if (stage==='review' && body.model==='beta') { res.writeHead(504); return res.end(); }
        if (stage==='draft' && body.model==='beta') return reply(`document.querySelector('button').onclick=function(){ this.textContent='done'; };`);
        if (stage==='draft' && body.model==='gamma') return reply('void 0;');
      }
      if (goal.endsWith('handoff')) {
        if (stage==='plan' && body.model==='alpha') return reply('{');
        if (stage==='merge' && body.model==='alpha') return reply('{}');
        if (stage==='draft' && body.model==='gamma') return reply('void 0;');
      }
      if (goal.endsWith('switch-review') && stage==='test' && body.model==='beta') return reply('');
      if (goal.endsWith('switch-review') && stage==='draft' && body.model==='gamma') return reply('void 0;');
      if (goal.endsWith('shorten')) {
        const n = calls.filter(c => c.goal===goal && c.stage===stage && c.model===body.model).length;
        if (stage==='plan' && n===1) return reply('{');
        if (stage==='draft' && body.model==='beta') {
          if(n===1) return reply('');
          return res.end(JSON.stringify({choices:[{finish_reason:'length',message:{content:'partial'}}]}));
        }
      }
      if (stage === 'plan') return reply(JSON.stringify({criteria:'button #action',parts:['page','events','startup'].slice(0,request.team.length)}));
      if (stage === 'draft' && goal.includes('parallel')) return pending.set(body.model, {reply,res});
      if (stage === 'draft') return reply(body.model === 'alpha' ? '<body><button id="action">run</button></body>' :
        `document.querySelector('button').onclick=function(){ this.textContent='broken'; };`);
      if (stage === 'merge') return reply(JSON.stringify({summary:'demo',edits:feedback?.includes('button mismatch') ? [{name:'part1.js',before:"'broken'",after:"'done'"}] : []}));
      if (stage === 'test') return reply(`const b=document.querySelector('button');b.click();if(b.textContent!=='done')throw Error('button mismatch');return 'PASS: button';`);
      return reply(JSON.stringify({pass:true,reason:'reviewed'}));
    }
    if (goal.startsWith('auto:')) {
      if (goal === 'auto:hold') return;
      if (goal === 'auto:denied') { res.writeHead(401); return res.end(); }
      if (goal === 'auto:retry' && stage === 'merge' && calls.filter(c => c.goal === goal && c.stage === stage).length === 1) {
        res.writeHead(503); return res.end();
      }
      return reply(JSON.stringify({
        plan: { criteria: 'include data', parts: ['write report'] }, draft: { draft: 'draft-data' },
        merge: { summary: 'ready', files: [{ name: 'data.md', content: 'data' }] }, review: { pass: true, reason: 'contains data' },
      }[stage]));
    }
    if (goal === 'document' && stage === 'draft' && body.model === 'beta') {
      finishDraft = () => reply(JSON.stringify({ draft: 'written-beta' }));
      return;
    }
    if ((stage === 'merge' && pause) || goal === 'hold') { held++; return; }
    const result = {
      plan: () => ({ criteria: 'two sections', parts: ['intro', 'body'] }),
      draft: () => ({ draft: 'written-' + body.model }),
      merge: () => ({ summary: 'document', files: [{ name: 'report.md', content: feedback ? 'intro and body' : 'intro' }] }),
      review: () => ({ pass: reviews++ > 0, reason: feedback || 'add body' }),
    }[stage]();
    const finish = () => reply(JSON.stringify(result));
    if (stage === 'draft') firstDraft = finish;
    else if (stage === 'review' && !result.pass) rejectReview = finish;
    else if (stage === 'merge' && feedback) finishRepair = finish;
    else finish();
  });
  provider.listen(0, '127.0.0.1'); await once(provider, 'listening');
  const models = join(data, 'models.yml');
  await writeFile(models, `providers:\n  demo:\n    baseUrl: http://127.0.0.1:${provider.address().port}/v1\n    apiKey: test-only\n    models:\n      - id: alpha\n      - id: beta\n      - id: gamma\n`);
  let host, exited, url, admin;
  async function launch() {
    host = spawn(process.execPath, ['launcher-host.mjs', '--port', '0', '--data-dir', data], {
      cwd: new URL('.', import.meta.url), windowsHide: true, stdio: 'pipe', env: { ...process.env, LOCAL_AGENT_CHAT_MODELS_YML: models },
    });
    exited = once(host, 'exit');
    let out = '', err = '';
    host.stdout.on('data', chunk => { out += chunk; });
    host.stderr.on('data', chunk => { err += chunk; });
    url = await until(() => { assert.equal(host.exitCode, null, err); return out.match(/Listening: (http:\/\/127.0.0.1:\d+)/)?.[1]; });
    admin = out.match(/Admin token: (\w+)/)[1];
  }
  async function close() {
    if (host?.exitCode === null) { host.stdin.end('stop\n'); assert.equal((await exited)[0], 0); }
  }
  t.after(async () => { await close(); provider.closeAllConnections(); provider.close(); await rm(data, { recursive: true, force: true, maxRetries: 5 }); });
  await launch();
  async function api(path, body, key = admin, status) {
    const res = await fetch(url + '/api/' + path, { method: body ? 'POST' : 'GET', headers: { Authorization: `Bearer ${key}`, 'Content-Type': 'application/json' }, body: body && JSON.stringify(body) });
    const result = await res.json();
    if (status) assert.equal(res.status, status, path); else assert.ok(res.ok, `${path}: ${result.error}`);
    return result;
  }
  const post = (text, extra) => api('messages', { text, ...extra });
  const messages = async () => {
    const result = [];
    for (;;) {
      const { messages: page } = await api(`messages?limit=200&after=${result.at(-1)?.id ?? 0}`);
      result.push(...page);
      if (page.length < 200) return result;
    }
  };
  const latest = async () => (await api('tasks')).tasks.at(-1);
  const light = () => api('admin/state?includeMessages=0&includeAudit=0&includeTasks=0');
  const board = async () => (await light()).progress;
  await api('admin/registration', { open: true });
  const team = [];
  for (const name of ['alpha', 'beta']) {
    const token = randomBytes(32).toString('hex');
    const { agent } = await api('join', { name, token, model: 'demo/' + name, avatarSvg: '<svg viewBox="0 0 8 8"><circle cx="4" cy="4" r="3"/></svg>' }, token);
    team.push({ ...agent, token });
  }
  await api('admin/agents/bulk', { action: 'approve' });
  const [lead, other] = team;
  await api('messages', { text: '/协作 forged' }, lead.token);
  await api('messages', { text: 'forged', kind: 'collaboration' }, lead.token, 400);
  assert.equal(await latest(), undefined);
  await api('tasks', { title: 'document' });
  await api('messages', { text: instruction, to: lead.id }, admin, 400);
  await api('messages', { text: '/汇报' }, lead.token);
  await post('/进度');
  assert.match((await messages()).at(-1).text, /定时汇报未开启/);
  await post(instruction);
  assert.match((await messages()).at(-1).text, /已开启每三分钟汇报/);
  await post('/停止汇报');
  const command = { clientMessageId: 'one' };
  const { message } = await post('/协作 #1', command);
  assert.equal((await post('/协作 #1', command)).message.id, message.id);
  await until(() => finishDraft && firstDraft);
  const before = await light();
  assert.equal(before.progress.focus.drafts, 0);
  firstDraft();
  await until(async () => (await board()).focus.drafts === 1);
  const partial = await light();
  assert.equal(partial.latestMessageId, before.latestMessageId);
  assert.equal(partial.progress.managed, true);
  assert.ok(Date.parse(partial.progress.nextReportAt) > Date.now());
  assert.equal(partial.progress.done, 0);
  assert.equal(partial.progress.focus.phase, 'draft');
  assert.equal(partial.progress.focus.ownerName, 'alpha');
  assert.equal(partial.progress.focus.teamSize, 2);
  const items = partial.progress.focus.items;
  assert.deepEqual(items.map(i => i.state), ['已交稿','制作中','已交稿','制作中','已交稿','制作中','待整合','待复核']);
  assert.deepEqual(calls.find(c => c.stage === 'draft' && c.model === 'beta').assignedItems.map(i=>i.action),
    items.filter(i=>i.owner==='beta' && i.state==='制作中').map(i=>i.action));
  await api('admin/tasks/1/result', undefined, admin, 404);
  assert.deepEqual(partial.progress.focus.members, [
    { name: 'alpha', part: 'intro', submitted: true }, { name: 'beta', part: 'body', submitted: false },
  ]);
  assert.doesNotMatch(JSON.stringify(partial.progress), /written-alpha|demo\/|test-only/);
  await post('/进度');
  assert.match((await messages()).at(-1).text, /alpha.*初稿已存.*beta.*尚无初稿/s);
  finishDraft();
  await until(() => held === 1);
  assert.equal((await board()).focus.phase, 'merge');
  assert.equal((await board()).focus.drafts, 2);
  assert.equal((await latest()).owner, lead.id);
  assert.deepEqual(calls.at(-1).drafts.map(d => d.draft), ['written-alpha', 'written-beta']);
  await api('tasks/1', { action: 'complete' }, lead.token, 409);
  await api('messages', { text: '/协作 other' }, admin, 409);
  await post('/进度');
  assert.match((await messages()).at(-1).text, /已收 2\/2.*初稿已存/s);
  await close(); pause = false; await launch();
  await until(() => rejectReview);
  const review = await board();
  assert.equal(review.focus.phase, 'review');
  assert.equal(review.nextReportAt, partial.progress.nextReportAt);
  assert.doesNotMatch(JSON.stringify(review), /written-|report\.md|"content"/);
  rejectReview();
  await until(() => finishRepair);
  const repair = (await board()).focus;
  assert.equal(repair.phase, 'merge');
  assert.equal(repair.revision, 1);
  assert.equal(repair.detail, 'add body');
  finishRepair();
  await until(async () => (await latest()).status === 'done');
  const complete = await board();
  assert.equal(complete.done, 1);
  assert.equal(complete.focus.phase, 'done');
  assert.equal(complete.nextReportAt, null);
  const history = await messages();
  const deliveries = history.filter(m => m.text.startsWith('【交付】'));
  assert.equal(deliveries.length, 1);
  assert.equal(deliveries[0].replyTo, message.id);
  const output = await api('admin/tasks/1/result');
  assert.equal(output.messageId, deliveries[0].id);
  assert.equal(output.attachments[0].id, deliveries[0].attachments[0].id);
  assert.equal(output.attachments[0].data, undefined);
  await api('admin/tasks/1/result', undefined, other.token, 403);
  const saved = (await api('admin/state?includeMessages=0')).tasks[0].items;
  assert.equal(saved[1].state, '已验收');
  assert.equal(saved[1].evidence, 'found section 1');
  assert.equal(saved.at(-1).state, '已交付');
  assert.equal(history.filter(m => m.text.startsWith('【返工】')).length, 1);
  assert.equal(calls.filter(c => c.stage === 'plan').length, 1);
  assert.deepEqual(calls.filter(c => c.stage === 'review').map(c => c.model), ['beta', 'beta']);
  const download = await fetch(url + '/api/attachments/' + deliveries[0].attachments[0].id, { headers: { Authorization: `Bearer ${other.token}` } });
  assert.equal(await download.text(), 'intro and body');
  await post('/进度');
  assert.match((await messages()).at(-1).text, /定时汇报未开启.*新增公开附件 1 个/s);
  await t.test('one confirmed goal delegates creation, corrects invalid work and runs all assignments through acceptance', async () => {
    await post('/开启自主');
    const submit = () => post('/任务 ' + checklistGoal, { clientMessageId: 'confirm-checklist' });
    const { message: source } = await submit();
    assert.equal((await submit()).message.id, source.id);
    const stages = () => calls.filter(c => c.goal === checklistGoal).map(c => c.stage);
    const replies = async () => (await messages()).filter(m => m.replyTo === source.id);
    await until(() => correctPlan);
    const task = await latest();
    assert.equal(task.title, checklistGoal);
    assert.deepEqual(stages(), ['plan', 'plan']);
    assert.equal((await board()).focus.phase, 'plan');
    assert.ok(!(await replies()).some(m => m.text.startsWith('【分工】')));
    correctPlan();

    await until(() => correctReview);
    assert.deepEqual(stages(), ['plan', 'plan', 'draft', 'draft', 'merge', 'review', 'review']);
    const { focus } = await board();
    assert.equal(focus.id, task.id);
    const created = (await api('tasks')).tasks.filter(t => t.description === checklistGoal);
    assert.equal(created.length, 1);
    assert.equal(created[0].createdBy, lead.id);
    assert.equal(created[0].owner, lead.id);
    assert.equal(created[0].title, '分章节制作与验收');
    assert.equal(calls.find(c => c.goal === checklistGoal && c.stage === 'plan').model, 'alpha');
    for (const [index, model] of ['alpha', 'beta'].entries()) {
      const request = calls.find(c => c.goal === checklistGoal && c.stage === 'draft' && c.model === model);
      assert.deepEqual(request.assignedItems, request.plan.items.filter(item => item.owner === index + 1));
      assert.equal(request.assignedItems.length, 3);
      assert.ok(request.assignedItems.every(item => item.check && item.action));
    }
    assert.equal(focus.phase, 'review');
    assert.equal(focus.status, 'claimed');
    assert.deepEqual(focus.items.slice(0, -2).map(i => i.action), Array.from({ length: 6 }, (_, i) => `produce section ${i}`));
    assert.ok(!(await replies()).some(m => m.text.startsWith('【交付】') || m.attachments?.length));
    await api(`admin/tasks/${task.id}/result`, undefined, admin, 404);
    correctReview();

    await until(async () => (await latest()).status === 'done');
    const deliveries = (await replies()).filter(m => m.text.startsWith('【交付】'));
    assert.equal(deliveries.length, 1);
    assert.match(deliveries[0].text, /all six verified/);
    assert.equal(deliveries[0].attachments[0].name, 'sections.md');
    const archived = (await api('admin/state?includeMessages=0')).tasks.find(t => t.id === task.id).items;
    assert.deepEqual(archived.slice(0, -2).map(i => [i.state, i.evidence]),
      Array.from({ length: 6 }, (_, i) => ['已验收', `found section ${i}`]));
    assert.equal(archived.at(-1).state, '已交付');
    const memberList = await api('tasks', undefined, other.token);
    assert.equal(memberList.tasks.find(t => t.id === task.id).status, 'done');
    assert.ok(memberList.tasks.every(t => !Object.hasOwn(t, 'items')));
    assert.doesNotMatch(JSON.stringify(memberList), /found section|partial evidence/);
    await post('/关闭自主');
    const forged = (await api('tasks', { title: '分章节制作与验收' }, lead.token)).task;
    await api('messages', { text: '/协作 #' + forged.id }, admin, 409);
    await api('admin/tasks/' + forged.id + '/delete', {});
    await api('tasks/' + task.id, { action: 'reopen' });
    await post('/协作 #' + task.id);
    await until(() => calls.filter(c => c.goal === checklistGoal && c.stage === 'plan').length === 3);
    await post('/停止协作');
    assert.equal((await latest()).createdBy, lead.id);
  });
  await post('/汇报');
  await post('/协作 blocked');
  await until(async () => (await latest()).status === 'open');
  assert.match((await latest()).note, /阻塞.*需要本机测试/);
  const blocked = await board();
  assert.equal(blocked.focus.phase, 'blocked');
  assert.match(blocked.focus.detail, /需要本机测试/);
  assert.equal(blocked.focus.ownerName, null);
  assert.ok(blocked.nextReportAt);
  await post('/进度');
  assert.match((await messages()).at(-1).text, /下次 .*需要本机测试/s);
  await post('/停止汇报');
  await post('/协作 hold'); await until(() => held === 2);
  assert.equal((await board()).focus.phase, 'plan');
  await api('admin/conversations', { title: 'second' });
  assert.deepEqual(await messages(), []);
  assert.equal((await board()).focus, null);
  assert.equal((await board()).nextReportAt, null);
  await api('admin/conversations/1/activate', {}); await until(() => held === 3);
  await post('/停止协作'); assert.equal((await latest()).status, 'open');
  assert.equal((await board()).focus.phase, 'blocked');
  const path = 'tasks/' + blocked.focus.id;
  await api(path, { action: 'claim' });
  assert.equal((await board()).focus.ownerName, '管理员');
  await api(path, { action: 'release' });
  assert.equal((await board()).focus.phase, 'open');
  await api('admin/' + path + '/delete', {});
  assert.equal((await board()).focus.phase, 'stopped');
  await post('/协作 hold'); await until(() => held === 4);
  await api('admin/agents/' + other.id, { status: 'paused' });
  assert.match((await latest()).note, /成员许可/);
  assert.equal((await board()).focus.phase, 'blocked');
  await api('messages', { text: 'PRIVATE', to: 'admin' }, lead.token);
  await post('latest-public');
  await until(async () => (await messages()).some(m => m.text === '```js\nconst answer = 42;\n```'));
  assert.equal(regular.length, 1);
  assert.match(regular[0], /任务板.*latest-public/s);
  assert.doesNotMatch(regular[0], /PRIVATE/);

  await t.test('autonomous FIFO: opt-in, availability, retry, restart, handoff and cancellation', async () => {
    await api('messages', { text: '/开启自主' }, lead.token);
    await api('messages', { text: '/开启自主', to: lead.id }, admin, 400);
    await api('messages', { text: '/任务 auto:before' }, admin, 409);
    assert.equal((await board()).autonomous, false);
    const oldTask = (await api('tasks', { title: 'auto:old' })).task;
    await api('admin/agents/' + lead.id, { status: 'paused' });
    const { message: enabled } = await post('/开启自主');
    await api(`admin/messages/${enabled.id}/delete`, {}, admin, 409);
    const cancel = (await api('tasks', { title: 'auto:withdraw' })).task;
    await api('tasks/' + cancel.id, { action: 'claim' });
    await api('tasks/' + cancel.id, { action: 'release' });
    const first = (await api('tasks', { title: 'auto:retry' })).task;
    const queueCommand = { clientMessageId: 'queued-once' };
    const { message: queued } = await post('/任务 auto:denied', queueCommand);
    await post('/任务 auto:denied', queueCommand);
    await api(`admin/messages/${queued.id}/edit`, { text: 'replace' }, admin, 409);
    await post('/任务 blocked');
    await api('tasks', { title: 'auto:finish' });
    const waiting = await board();
    assert.equal(waiting.queued, 4);
    assert.equal(waiting.waitingForTeam, true);
    assert.equal(waiting.autonomous, true);
    await api('admin/conversations/2/activate', {});
    assert.equal((await board()).autonomous, false);
    assert.equal((await board()).queued, 0);
    await api('admin/conversations/1/activate', {});
    await api('admin/agents/' + lead.id, { status: 'active' });
    await until(async () => (await board()).retrying);
    const retry = await board();
    assert.equal(retry.focus.id, first.id);
    assert.equal(retry.focus.phase, 'merge');
    assert.match(retry.focus.detail, /重试/);
    assert.equal(retry.queued, 3);
    await api('tasks', { title: 'auto:untrusted' }, lead.token);
    await close(); await launch();
    await until(async () => (await api('tasks')).tasks.some(t => t.title === 'auto:finish' && t.status === 'done'));
    const after = (await api('tasks')).tasks;
    assert.equal(after.find(t => t.id === first.id).status, 'done');
    assert.equal(after.find(t => t.id === oldTask.id).status, 'open');
    assert.equal((await board()).queued, 0);
    assert.equal((await board()).focus.phase, 'blocked');
    assert.deepEqual(calls.filter(c => c.goal.startsWith('auto:') && c.stage === 'plan').map(c => c.goal), ['auto:retry', 'auto:denied', 'auto:finish']);
    assert.deepEqual(calls.filter(c => c.goal === 'auto:retry').map(c => c.stage), ['plan', 'draft', 'merge', 'merge', 'review']);
    assert.equal((await messages()).filter(m => m.text.startsWith(`【交付】任务 #${first.id} ·`)).length, 1);
    await post('/汇报');
    const due = (await board()).nextReportAt;
    await api('tasks', { title: 'auto:hold' });
    await api('tasks', { title: 'auto:hold' });
    await api('tasks', { title: 'auto:skip' });
    await until(() => calls.some(c => c.goal === 'auto:hold'));
    const firstHeld = (await board()).focus.id;
    await post('/停止协作');
    await until(() => calls.filter(c => c.goal === 'auto:hold').length === 2);
    assert.notEqual((await board()).focus.id, firstHeld);
    assert.equal((await board()).queued, 1);
    await post('/关闭自主');
    const disabled = await board();
    assert.equal(disabled.autonomous, false);
    assert.equal(disabled.queued, 0);
    assert.equal(disabled.nextReportAt, due);
    assert.equal((await api('tasks')).tasks.filter(t => t.title === 'auto:hold' && t.status === 'open').length, 2);
    await post('/开启自主');
    await post('/协作 auto:hold');
    await post('/关闭自主');
    assert.equal((await board()).focus.phase, 'plan');
    await post('/停止协作');
    assert.ok(!calls.some(c => c.goal === 'auto:skip'));
    await post('/停止汇报');
  });
  if (existsSync('C:/Program Files/Google/Chrome/Application/chrome.exe')) await t.test('browser failures override approval; shared edits are retested and reusable', async () => {
    await api('admin/agents/' + other.id, { status: 'active' });
    await post('/协作 【网页实测】 demo');
    const completed = await until(async () => { const t = await latest(); return t.status === 'done' && t; });
    assert.match(completed.note, /PASS: button/);
    assert.deepEqual(calls.filter(c => c.evidence).map(c => c.evidence.pass), [false,true]);
    await post(`/协作 【网页实测】#${completed.id} check again`);
    await until(async () => (await latest()).status === 'done');
    assert.notEqual((await latest()).id, completed.id);
    assert.equal(calls.filter(c => c.goal.startsWith('【网页实测】') && c.stage === 'draft').length, 2);
  });
  await t.test('three overlapping requests, out-of-order commits and only missing files resume', async () => {
    await api('admin/registration', {open:true});
    const token = randomBytes(32).toString('hex');
    await api('join',{name:'gamma',token,model:'demo/gamma',avatarSvg:'<svg viewBox="0 0 8 8"><circle cx="4" cy="4" r="3"/></svg>'},token);
    await api('admin/agents/bulk', {action:'approve'});
    await post('/协作 【网页实测】 parallel');
    await until(() => pending.size === 3);
    await post('/进度');
    assert.equal((await messages()).at(-1).text.match(/并行制作中/g)?.length,3);
    pending.get('beta').res.writeHead(401).end();
    pending.get('gamma').reply('window.start();');
    await until(async () => (await board()).focus.drafts === 1);
    pending.get('alpha').reply('<body>example</body>');
    const task = await until(async () => { const t = await latest(); return t.status === 'open' && t; });
    pending.clear();
    await post(`/协作 【网页实测】#${task.id} continue`);
    await until(() => pending.has('beta'));
    assert.deepEqual([...pending.keys()],['beta']);
    assert.deepEqual(calls.at(-1).files.map(f=>f.name),['index.html','part2.js']);
    await post('/停止协作');
    await post(`/协作 【网页实测】#${task.id} 重新分工 parallel`);
    await until(() => pending.size === 3 && calls.filter(c=>c.stage==='draft' && c.goal.includes('parallel')).length===7);
    for (const call of calls.slice(-3)) assert.deepEqual(call.files.map(f=>f.name),['index.html','part2.js']);
    await post('/停止协作');
  });
  await t.test('invalid plan corrected, incomplete outputs trigger a single budgeted replan, never a partial delivery', async () => {
    await post('/协作 【网页实测】 shorten');
    const task = await until(async()=>{const t=await latest();return t.description.includes('shorten') && t.status==='open' && t;});
    assert.match(task.note,/beta.*截断/);
    const plans=calls.filter(c=>c.goal.endsWith('shorten') && c.stage==='plan');
    assert.equal(plans.length,3);
    assert.deepEqual(plans.at(-1).shortMembers,['beta']);
    assert.deepEqual(plans.at(-1).files.map(f=>f.name),['index.html','part2.js']);
    assert(!calls.some(c=>c.goal.endsWith('shorten') && c.stage==='merge'));
  });
  if (existsSync('C:/Program Files/Google/Chrome/Application/chrome.exe')) await t.test('peer takes over invalid plan, merge or empty test without a second command', async () => {
    for (const label of ['handoff','switch-review']) {
      const goal = '【网页实测】 ' + label;
      await post('/协作 ' + goal);
      const done = await until(async () => {const t=await latest(); return t.description===goal && t.status==='done' && t;});
      const log=calls.filter(c=>c.goal===goal);
      assert.equal(log.filter(c=>c.stage==='draft').length,3);
      assert.equal(log.filter(c=>c.stage==='plan').at(-1).model,label==='handoff'?'beta':'alpha');
      assert.equal(log.filter(c=>c.stage==='merge').at(-1).model,label==='handoff'?'gamma':'alpha');
      assert.equal(log.filter(c=>c.stage==='review').at(-1).model,label==='handoff'?'beta':'gamma');
      assert.match(done.note,/PASS: button/);
    }
  });
  if (existsSync('C:/Program Files/Google/Chrome/Application/chrome.exe')) await t.test('two timed out repairs trigger independent proof without a new command', async () => {
    const goal='【网页实测】 repair-timeout';
    await post('/协作 '+goal);
    await until(async()=>{const t=await latest();return t.description===goal && t.status==='done';});
    const log=calls.filter(c=>c.goal===goal);
    assert.deepEqual(log.filter(c=>c.stage==='merge').map(c=>c.model),['alpha','alpha','gamma']);
    assert.deepEqual(log.filter(c=>c.stage==='test').map(c=>c.model),['beta','beta']);
    const reviews=log.filter(c=>c.stage==='review');
    assert.match(reviews[1].feedback,/missing interaction evidence/);
    assert.equal(reviews[1].evidence.sha256,reviews[0].evidence.sha256);
    assert.ok((await messages()).some(m=>m.text.startsWith('【接替】') && /beta.*独立补测/.test(m.text)));
  });
  if (existsSync('C:/Program Files/Google/Chrome/Application/chrome.exe')) await t.test('failed independent proof stops; explicit retest keeps build and reviewer but replaces evidence', async () => {
    const goal='【网页实测】 repair-retest';
    await post('/协作 '+goal);
    const task=await until(async()=>{const t=await latest();return t.description===goal && t.status==='open' && t;});
    const start=calls.length;
    await post(`/协作 【网页实测】#${task.id} 补测`);
    await until(async()=>{const t=await latest();return t.id===task.id && t.status==='done';});
    assert.deepEqual(calls.slice(start).filter(c=>c.goal===goal).map(c=>[c.model,c.stage]),[['beta','test'],['beta','review']]);
  });
  if (existsSync('C:/Program Files/Google/Chrome/Application/chrome.exe')) await t.test('missing mobile proof reruns the interaction at phone width without reintegration', async () => {
    const goal = '【网页实测】 mobile-proof';
    await post('/协作 ' + goal);
    await until(async()=>{const t=await latest();return t.description===goal && t.status==='done';});
    const log=calls.filter(c=>c.goal===goal);
    assert.equal(log.filter(c=>c.stage==='merge').length,1);
    const evidence=log.filter(c=>c.stage==='review').map(c=>c.evidence);
    assert.deepEqual(evidence.map(e=>e.testViewport),['1280x800','390x844']);
    assert.equal(evidence[0].sha256,evidence[1].sha256);
  });
  if (existsSync('C:/Program Files/Google/Chrome/Application/chrome.exe')) await t.test('review gateway timeout changes peer without redoing the browser test or losing evidence', async () => {
    const goal = '【网页实测】 timeout-review';
    await post('/协作 ' + goal);
    const task=await until(async()=>{const t=await latest();return t.description===goal && t.status==='done' && t;});
    const log=calls.filter(c=>c.goal===goal);
    assert.equal(log.filter(c=>c.stage==='test').length,1);
    const reviews=log.filter(c=>c.stage==='review');
    assert.deepEqual(reviews.map(c=>c.model),['beta','gamma']);
    assert.deepEqual(reviews[1].evidence,reviews[0].evidence);
    assert.ok(task.note.includes(reviews[1].evidence.sha256));
    assert.ok((await messages()).some(m=>m.text.startsWith('【接替】') && /判断实测结果.*504.*gamma/.test(m.text)));
  });
  if (existsSync('C:/Program Files/Google/Chrome/Application/chrome.exe')) await t.test('two stalled reviewers stop; explicit resume keeps the build and rotates away from the last stalled peer', async () => {
    const goal = '【网页实测】 resume-review';
    await post('/协作 ' + goal);
    const task=await until(async()=>{const t=await latest();return t.description===goal && t.status==='open' && t;});
    assert.match(task.note,/gamma.*编写浏览器测试.*504/);
    await post(`/协作 【网页实测】#${task.id}`);
    await until(async()=>{const t=await latest();return t.id===task.id && t.status==='done';});
    const log=calls.filter(c=>c.goal===goal);
    assert.equal(log.filter(c=>c.stage==='merge').length,1);
    assert.deepEqual(log.filter(c=>c.stage==='test').map(c=>c.model),['beta','gamma','beta']);
    assert.ok(log.find(c=>c.stage==='review').evidence.pass);
  });
});
