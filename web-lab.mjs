import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { existsSync } from 'node:fs';
import { mkdir, mkdtemp, rm } from 'node:fs/promises';
import { join } from 'node:path';
import { tmpdir } from 'node:os';
import { setTimeout as delay } from 'node:timers/promises';

const binaries = ['C:/Program Files/Google/Chrome/Application/chrome.exe',
  'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe'];
const origin = 'https://preview.invalid/';
const policy = "sandbox allow-scripts; default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data:; media-src data:; base-uri 'none'; form-action 'none'; frame-src 'none'";

// Only the fresh browser receives the candidate. No temporary web server, file: URL, shell or Node evaluation.
export async function runPreview(html, test, cancel, inspect) {
  cancel.throwIfAborted();
  const exe = binaries.find(path => existsSync(path));
  if (!exe) throw Error('未找到本机 Chrome 或 Edge');
  const root = join(tmpdir(), 'chat-preview');
  await mkdir(root, { recursive: true });
  const profile = await mkdtemp(join(root, 'isolated-'));
  const signal = AbortSignal.any([cancel, AbortSignal.timeout(45000)]);
  const child = spawn(exe, ['--headless=new', '--no-first-run', '--no-default-browser-check', '--disable-background-networking',
    '--disable-extensions', '--disable-sync', '--disable-component-update', '--disable-breakpad', '--disable-gpu',
    '--host-resolver-rules=MAP * ~NOTFOUND', '--proxy-server=127.0.0.1:0', '--force-webrtc-ip-handling-policy=disable_non_proxied_udp',
    '--remote-debugging-port=0', `--user-data-dir=${profile}`, 'about:blank'], {
    cwd: profile, windowsHide: true, stdio: ['ignore', 'ignore', 'pipe'],
    env: { SystemRoot: process.env.SystemRoot, windir: process.env.SystemRoot, TEMP: profile, TMP: profile,
      ProgramFiles: process.env.ProgramFiles, LOCALAPPDATA: process.env.LOCALAPPDATA, USERPROFILE: process.env.USERPROFILE },
  });
  const exit = new Promise(resolve => { child.once('error', resolve); child.once('exit', resolve); });
  let socket, send;
  try {
    const port = await new Promise((resolve, reject) => {
      const fail = () => reject(Error('浏览器未就绪'));
      signal.throwIfAborted();
      signal.addEventListener('abort', fail, { once: true });
      exit.then(fail);
      child.stderr.on('data', data => {
        if (String(data).includes('requires a non-default')) fail();
        const match = String(data).match(/DevTools listening on ws:\/\/127\.0\.0\.1:(\d+)\//);
        if (match) resolve(match[1]);
      });
    });
    const tabs = await (await fetch(`http://127.0.0.1:${port}/json/list`, { signal, redirect: 'error' })).json();
    const page = tabs.find(t => t.type === 'page' && t.url === 'about:blank');
    socket = new WebSocket(page.webSocketDebuggerUrl);
    await once(socket, 'open', { signal });
    let serial = 0, served = false, nodes = 0;
    const pending = new Map(), errors = [];
    const record = message => { if (errors.length < 4) errors.push(String(message).slice(0, 420)); };
    const interrupt = () => { for (const p of pending.values()) p.reject(Error('浏览器中断或超时')); pending.clear(); };
    signal.addEventListener('abort', interrupt, { once: true });
    socket.onclose = interrupt;
    send = (method, params = {}) => new Promise((resolve, reject) => {
      signal.throwIfAborted();
      if (socket.readyState !== WebSocket.OPEN) throw Error('浏览器已退出');
      pending.set(++serial, { resolve, reject });
      socket.send(JSON.stringify({ id: serial, method, params }));
    });
    socket.onmessage = event => {
      const { id, method, params, result, error } = JSON.parse(event.data);
      if (id) {
        const p = pending.get(id); pending.delete(id);
        if (error) p?.reject(Error(error.message)); else p?.resolve(result);
      } else if (method === 'Fetch.requestPaused') {
        const { requestId, request } = params;
        if (!served && request.url === origin && params.resourceType === 'Document') {
          served = true;
          send('Fetch.fulfillRequest', { requestId, responseCode: 200, responseHeaders: [
            { name: 'Content-Type', value: 'text/html;charset=utf-8' }, { name: 'Content-Security-Policy', value: policy },
            { name: 'X-DNS-Prefetch-Control', value: 'off' }, { name: 'Permissions-Policy', value: 'camera=(),microphone=(),geolocation=(),usb=(),payment=()' },
          ], body: Buffer.from(html).toString('base64') }).catch(record);
        } else {
          if (!request.url.endsWith('/favicon.ico')) record('拒绝外部请求');
          send('Fetch.failRequest', { requestId, errorReason: 'BlockedByClient' }).catch(record);
        }
      } else if (method === 'Runtime.exceptionThrown') {
        const e = params.exceptionDetails;
        record(`L${e.lineNumber+1}: ${e.exception?.description || e.text}`);
      } else if (method === 'Runtime.consoleAPICalled' && ['error','assert'].includes(params.type)) {
        record(params.args[0]?.value ?? '控制台错误');
      } else if (method === 'WebAudio.audioNodeCreated') nodes++;
      else if (method === 'Page.javascriptDialogOpening') {
        record('原生弹窗阻塞'); send('Page.handleJavaScriptDialog', { accept: false }).catch(record);
      }
    };
    for (const domain of ['Page','Runtime','WebAudio','Network','Fetch']) await send(domain + '.enable');
    await send('Browser.setDownloadBehavior', { behavior: 'deny' });
    await send('Network.emulateNetworkConditions', { offline: true, latency: 0, downloadThroughput: 0, uploadThroughput: 0 });
    const resize = (width, height) => send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile: false });
    const evaluate = async expression => {
      const r = await send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true, timeout: 15000 });
      if (r.exceptionDetails) { record(r.exceptionDetails.exception?.description || r.exceptionDetails.text); return null; }
      return r.result.value;
    };
    await resize(1280, 800);
    const nav = await send('Page.navigate', { url: origin });
    if (!served || nav.errorText) throw Error('离线预览加载失败');
    await delay(300, undefined, { signal });
    const sample = () => evaluate(`({text:document.body.innerText.slice(0,240), width:innerWidth, overflow:document.documentElement.scrollWidth-innerWidth, buttons:document.querySelectorAll('button').length})`);
    const desktop = await sample();
    await resize(390, 844); await delay(180, undefined, { signal });
    const phone = await sample();
    // Test code has no CDP access. Only allow selection of the predefined viewport sizes.
    const viewports = [[1280,800], [844,390], [390,844]];
    const requested = /^\s*\/\/\s*@viewport\s+(\d+x\d+)\s*(?:\n|$)/.exec(test)?.[1];
    const viewport = viewports.find(v => v.join('x') === requested) ?? viewports[0];
    if (requested && viewport.join('x') !== requested) record('测试视口不支持：' + requested);
    await resize(...viewport); await delay(300, undefined, { signal });
    if (inspect) await inspect({ send, evaluate, resize, signal });
    const tree = await send('Page.getFrameTree');
    if (tree.frameTree.frame.url !== origin) throw Error('预览页面已离开沙箱');
    const testViewport = await evaluate(`innerWidth+'x'+innerHeight`);
    if (requested && testViewport !== requested) record('测试视口不符：' + testViewport);
    const result = test && !errors.length ? await evaluate(`(async()=>{\n${test}\n})().then(x=>typeof x==='string'?x.slice(0,600):'')`) : '';
    const interactive = [];
    if (result && !errors.length) {
      for (const [width, height] of viewports) {
        await resize(width, height);
        await delay(300, undefined, { signal });
        const view = await sample();
        if (!view) { record('交互后无法读取视口'); break; }
        interactive.push({ width, height, overflow: view.overflow });
        if (view.overflow > 1) record(`交互后 ${width}×${height} 横向溢出 ${view.overflow}px，检查容器和内容最小宽度`);
      }
    }
    for (const view of [desktop, phone]) if (view?.overflow > 1) record(`首屏 ${view.width}px 横向溢出 ${view.overflow}px`);
    const pass = Boolean(desktop && phone && typeof result === 'string' && result.startsWith('PASS:') && !errors.length);
    return { pass, desktop, phone, testViewport, interactive, result, errors, audioNodes: nodes };
  } finally {
    if (socket?.readyState === WebSocket.OPEN) {
      socket.send(JSON.stringify({ id: 0, method: 'Browser.close' }));
      socket.close();
    }
    await Promise.race([exit, delay(1700, undefined, { ref: false })]);
    if (child.exitCode === null && child.pid) child.kill();
    await exit;
    await rm(profile, { recursive: true, force: true, maxRetries: 5, retryDelay: 150 });
  }
}
