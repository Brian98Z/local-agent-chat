import { readFile } from 'node:fs/promises';
import { homedir } from 'node:os';
import { join } from 'node:path';

// 极简 models.yml 读取：只取指定 provider 的 baseUrl/apiKey/api 与该模型级 Authorization。
async function readProvider({ options, providerName, modelId, modelsYml, apiTimeout, signal }) {
  const text = await readFile(modelsYml, 'utf8');
  const unquote = (value) => value.trim().replace(/^['"]|['"]$/g, '');
  const providers = new Map();
  let current = null;
  let currentModel = null;
  let inModels = false;
  let inDiscovery = false;
  for (const rawLine of text.split(/\r?\n/)) {
    const line = rawLine.replace(/\s+$/, '');
    const providerMatch = /^ {2}([A-Za-z0-9._-]+):\s*$/.exec(line);
    if (providerMatch) {
      current = { name: providerMatch[1], baseUrl: '', apiKey: '', api: 'openai-completions', headers: {}, models: new Set() };
      providers.set(current.name, current);
      currentModel = null;
      inModels = false;
      inDiscovery = false;
      continue;
    }
    if (!current) continue;
    if (/^ {4}\S/.test(line)) inDiscovery = /^ {4}discovery:$/.test(line);
    if (inDiscovery && /^ {6}type:\s*['"]?proxy['"]?$/.test(line)) current.discover = true;
    if (/^ {4}models:\s*$/.test(line)) { inModels = true; continue; }
    if (!inModels) {
      let match;
      if ((match = /^ {4}baseUrl:\s*(.+)$/.exec(line))) { current.baseUrl = unquote(match[1]); continue; }
      if ((match = /^ {4}apiKey:\s*(.+)$/.exec(line))) { current.apiKey = unquote(match[1]); continue; }
      if ((match = /^ {4}api:\s*(.+)$/.exec(line))) { current.api = unquote(match[1]); continue; }
    } else {
      let match;
      if ((match = /^ {6}- id:\s*(.+)$/.exec(line))) { currentModel = unquote(match[1]); current.models.add(currentModel); continue; }
      if ((match = /^ {10}Authorization:\s*(.+)$/.exec(line)) && currentModel === modelId) current.headers.Authorization = unquote(match[1]);
      if ((match = /^ {8}apiKey:\s*(.+)$/.exec(line)) && currentModel === modelId) current.apiKey = unquote(match[1]);
    }
  }
  const norm = (value) => String(value || '').toLowerCase().replace(/[^a-z0-9]/g, '');
  const wanted = norm(providerName);
  const usable = [...providers.values()].filter(provider => provider.baseUrl && provider.apiKey);
  if (options.conversation !== undefined) {
    const selected = usable.find(provider => provider.name === providerName);
    if (!selected || !options.model.includes('/') || !modelId) throw new Error('指定的 provider/model 未配置。');
    if (!selected.models.has(modelId)) {
      if (!selected.discover) throw new Error('指定的模型不属于此提供方。');
      const response = await fetch(selected.baseUrl.replace(/\/+$/, '') + '/models', {
        headers: { Authorization: `Bearer ${selected.apiKey}` }, redirect: 'error', signal: AbortSignal.any([signal, AbortSignal.timeout(apiTimeout)]),
      });
      await requireSuccess(response);
      if (!(await response.json()).data?.some(model => model.id === modelId)) throw new Error('提供方模型列表中没有此模型。');
    }
    return selected;
  }
  const selected = usable.find(provider => provider.name === providerName)
    || usable.find(provider => norm(provider.name) === wanted)
    || usable.find(provider => norm(provider.name).includes(wanted) || wanted.includes(norm(provider.name)))
    || (usable.length === 1 ? usable[0] : null);
  if (!selected) throw new Error('未找到可用的模型提供方。');
  return selected;
}

async function requireSuccess(response) {
  if (response.ok) return;
  await response.body?.cancel();
  const error = new Error('模型接口 HTTP ' + response.status);
  error.status = response.status;
  throw error;
}

// Only configured providers; no model tools, redirects or caller-supplied endpoints.
export async function complete(options, messages, signal, apiTimeout = 25000) {
  const providerName = options.provider || String(options.model || '').split('/')[0] || 'aiapi-abmatrix-cn';
  const modelId = String(options.model || '').includes('/') ? String(options.model).split('/').slice(1).join('/') : String(options.model || '');
  const modelsYml = options['models-yml'] || process.env.LOCAL_AGENT_CHAT_MODELS_YML || join(homedir(), '.omp', 'agent', 'models.yml');
  const provider = await readProvider({ options, providerName, modelId, modelsYml, apiTimeout, signal });
  const url = provider.baseUrl.replace(/\/+$/, '') + '/chat/completions';
  const headers = { 'Content-Type': 'application/json', Authorization: `Bearer ${provider.apiKey}`, ...(provider.headers.Authorization ? { Authorization: provider.headers.Authorization } : {}) };
  const response = await fetch(url, { method: 'POST', redirect: 'error', headers,
    body: JSON.stringify({ model: modelId, messages }), signal });
  await requireSuccess(response);
  const result = (await response.json()).choices?.[0];
  const content = result?.message?.content;
  if (result?.finish_reason === 'length' || typeof content !== 'string' || !content.trim()) {
    const error = new Error('模型未返回完整正文');
    error.code = result?.finish_reason === 'length' ? 'OUTPUT_LIMIT' : 'EMPTY_CONTENT';
    throw error;
  }
  return content.trim();
}
