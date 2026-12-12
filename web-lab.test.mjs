import test from 'node:test';
import assert from 'node:assert/strict';
import { existsSync } from 'node:fs';
import { runPreview } from './web-lab.mjs';

const skip = !['C:/Program Files/Google/Chrome/Application/chrome.exe', 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe'].some(path => existsSync(path));
test('isolated preview runs inline interaction, isolates storage and blocks remote fetch', { skip }, async () => {
  const report = await runPreview('<button onclick="this.textContent=42">run</button>', `
    document.querySelector('button').click();
    if (document.body.innerText !== '42') throw Error('button');
    if (window.origin !== 'null' || typeof process !== 'undefined') throw Error('scope');
    try { localStorage.getItem('x'); return 'access'; } catch {}
    try { await fetch('https://test.invalid/'); return 'network'; } catch {}
    return 'PASS: isolated';`, new AbortController().signal);
  assert.equal(report.pass, true, JSON.stringify(report));
});
test('a page exception prevents approval even if the test would claim success', { skip }, async () => {
  const report = await runPreview('<script>throw Error("broken click")</script>', `return 'PASS: wrong'`, new AbortController().signal);
  assert.equal(report.pass, false);
  assert.match(report.errors.join(' '), /broken click/);
});
test('responsive checks catch overflow only exposed after a click', { skip }, async () => {
  const report = await runPreview(`<button onclick="this.style.width='700px'">expand</button>`,
    `document.querySelector('button').click();return 'PASS: expanded'`, new AbortController().signal);
  assert.equal(report.phone.overflow, 0);
  assert.equal(report.pass, false);
  assert.match(report.errors.join(' '), /交互后 390×844 横向溢出/);
});
