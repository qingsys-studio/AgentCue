/**
 * AgentCue Browser Bridge —— Background Service Worker
 *
 * 职责：把 content script 上报的网页事件，按 AgentCue 既有的 HTTP 契约
 * POST 到本地回环地址。
 *
 * 契约（与 AgentCue.Collectors.Http.HttpHookCollector 严格一致）：
 *   POST http://127.0.0.1:{port}/api/events
 *   Header: X-AgentCue-Token: {authToken}
 *   Body:   { SourceId, ContextKey, Title, Subtitle, State, Kind, Timestamp, RouteType, RoutePayload }
 *
 * 一键配对（无需用户复制 Token）：
 *   POST http://127.0.0.1:{port}/api/pair
 *   → AgentCue 弹出一次确认框；用户点「允许」后返回 { status:"paired", token:"..." }
 *   扩展把 token 存进 chrome.storage.local，之后直接用。
 *
 * 401 处理：服务端重启换了 Token 时，清除本地失效 Token，
 * Popup 会显示「未授权」并提供一键连接按钮。
 */

const DEFAULT_PORT = 18923;

// 浏览器扩展可能运行在 Chrome / Edge / 比特浏览器等任意 Chromium 内核中，
// 不应硬编码为 'chrome'，否则标题失配时会误导路由层强制降级到普通 Chrome。
const APP_HINT = 'browser';

// 同标签页 running 心跳的最小推送间隔，与 content script 的节流配合，
// 双保险避免生成期间刷出重复卡片。
const RUNNING_MIN_INTERVAL_MS = 3000;

const lastRunningAt = new Map();

/**
 * 记录「最近捕获」诊断信息，供 Popup 直观展示。
 * 用于 1 秒内定位断点：有捕获记录说明捕获端正常，再看推送状态码判断推送端。
 */
async function recordCapture(entry) {
  try {
    await chrome.storage.local.set({
      lastCapture: {
        channel: entry.channel || 'unknown',
        domain: entry.domain || '',
        kind: entry.kind || '',
        status: entry.status || '',
        at: Date.now()
      }
    });
  } catch (e) {
    /* 静默 */
  }
}

// ── 配置读写 ────────────────────────────────────────────────────

async function loadConfig() {
  return chrome.storage.local.get({ port: DEFAULT_PORT, token: '', envLabel: '' });
}

async function saveToken(token) {
  await chrome.storage.local.set({ token: token || '' });
}

async function clearToken() {
  await chrome.storage.local.set({ token: '' });
}

// ── 事件归一化 ──────────────────────────────────────────────────

/** 从 URL 取域名，失败返回空串。 */
function domainOf(url) {
  try {
    return new URL(url).hostname;
  } catch (e) {
    return '';
  }
}

/**
 * 构造标签页身份键：同一标签页的连续事件必须落到同一张卡上。
 * 用 tabId 最稳；拿不到时退化为域名 + 标题。
 */
function contextKeyOf(tabId, domain, title) {
  if (typeof tabId === 'number' && tabId >= 0) {
    return 'browser-tab:' + tabId;
  }
  return 'browser-tab:' + domain + '|' + (title || '');
}

function defaultWebTitle() {
  try {
    const lang = chrome.i18n && typeof chrome.i18n.getUILanguage === 'function'
      ? chrome.i18n.getUILanguage()
      : '';
    return String(lang).toLowerCase().startsWith('zh') ? 'AI 对话' : 'AI Chat';
  } catch (e) {
    return 'AI Chat';
  }
}

function buildPayload(opts) {
  const domain = domainOf(opts.url);
  const contextKey = contextKeyOf(opts.tabId, domain, opts.pageTitle);
  const isRunning = opts.kind === 'running';

  return {
    SourceId: opts.source || 'browser',
    ContextKey: contextKey,
    Title: opts.title || opts.pageTitle || defaultWebTitle(),
    // 副标题留空，由 AgentCue 桌面端按当前界面语言实时本地化（如「正在回复中 / Replying…」），
    // 避免扩展端写死中文造成歧义或中英文切换不同步。
    Subtitle: opts.subtitle || '',
    State: isRunning ? 'Running' : 'Completed',
    Kind: isRunning ? 'running' : 'completed',
    Timestamp: new Date().toISOString(),
    RouteType: 'workspace',
    // 捕获通道：dom / fetch / xhr / eventsource / notification / test。
    // 后端会把它落进 [http] 日志，便于一眼看出事件从哪条通道来。
    Channel: opts.channel || 'unknown',
    RoutePayload: {
      // 浏览器事件没有工程目录，留空即可；Routers 会按 windowHint 走浏览器标题路由。
      workspacePath: '',
      // windowHint 用网页标题，供 Routers 做"标签页标题包含匹配"精确置顶。
      windowHint: opts.pageTitle || '',
      sourceId: opts.source || 'browser',
      tabTitle: opts.pageTitle || '',
      tabDomain: domain,
      appHint: APP_HINT,
      ...(opts.envLabel ? { envLabel: opts.envLabel } : {}),
      // 通道同时写进 RoutePayload，路由层与日志都能读到。
      channel: opts.channel || 'unknown'
    }
  };
}

// ── 推送 ────────────────────────────────────────────────────────

/**
 * 推送到本地 AgentCue。
 * @returns {Promise<{status:'ok'|'unauthorized'|'offline', code:number}>}
 *   ok           已接收（code 为实际 HTTP 状态码）
 *   unauthorized 令牌无效（服务端可能重启换了 Token），调用方应清除本地 Token
 *   offline      AgentCue 未运行 —— 静默忽略，不报错、不弹窗
 */
async function pushToAgentCue(payload) {
  const config = await loadConfig();
  const port = Number(config.port) || DEFAULT_PORT;

  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 1500);

  try {
    const response = await fetch(`http://127.0.0.1:${port}/api/events`, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json; charset=utf-8',
        'X-AgentCue-Token': config.token || ''
      },
      body: JSON.stringify(payload),
      signal: controller.signal
    });

    if (response.status === 401) {
      // 令牌失效：清掉本地 Token，让 Popup 提示重新一键连接。
      await clearToken();
      return { status: 'unauthorized', code: 401 };
    }

    return { status: response.ok ? 'ok' : 'offline', code: response.status };
  } catch (e) {
    // AgentCue 未运行、端口未监听、请求超时 —— 全部静默忽略。
    return { status: 'offline', code: 0 };
  } finally {
    clearTimeout(timer);
  }
}

/**
 * 一键配对：向 /api/pair 请求令牌。
 * AgentCue 会弹一次确认框；用户允许后返回 token。
 * @returns {Promise<{ok:boolean, reason?:string}>}
 */
async function pairWithAgentCue() {
  const config = await loadConfig();
  const port = Number(config.port) || DEFAULT_PORT;

  const controller = new AbortController();
  // 用户在 AgentCue 上点确认需要时间，这里给 35 秒（服务端 30 秒超时）。
  const timer = setTimeout(() => controller.abort(), 35000);

  try {
    const response = await fetch(`http://127.0.0.1:${port}/api/pair`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json; charset=utf-8' },
      body: '{}',
      signal: controller.signal
    });

    if (response.status === 403) {
      return { ok: false, reason: 'denied' };
    }

    if (!response.ok) {
      return { ok: false, reason: 'failed' };
    }

    const data = await response.json();
    if (!data || typeof data.token !== 'string' || data.token.length === 0) {
      return { ok: false, reason: 'failed' };
    }

    await saveToken(data.token);
    return { ok: true };
  } catch (e) {
    return { ok: false, reason: 'offline' };
  } finally {
    clearTimeout(timer);
  }
}

/** 健康检查：判断本地 AgentCue 是否在运行。 */
async function checkHealth() {
  const config = await loadConfig();
  const port = Number(config.port) || DEFAULT_PORT;
  try {
    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), 1200);
    const res = await fetch(`http://127.0.0.1:${port}/health`, { signal: controller.signal });
    clearTimeout(timer);
    return { connected: res.ok, port, paired: !!(config.token && config.token.length > 0) };
  } catch (e) {
    return { connected: false, port, paired: !!(config.token && config.token.length > 0) };
  }
}

// ── 消息路由 ────────────────────────────────────────────────────

chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
  if (!message || typeof message.type !== 'string') {
    return false;
  }

  if (message.type === 'agentcue:generation') {
    (async () => {
      await handleGeneration(message, sender);
      sendResponse({ ok: true });
    })();
    return true;
  }

  if (message.type === 'agentcue:notification') {
    (async () => {
      await handleNotification(message, sender);
      sendResponse({ ok: true });
    })();
    return true;
  }

  if (message.type === 'agentcue:pair') {
    (async () => {
      const result = await pairWithAgentCue();
      sendResponse(result);
    })();
    return true; // 异步响应
  }

  if (message.type === 'agentcue:test') {
    (async () => {
      const result = await pushToAgentCue(
        buildPayload({
          source: 'browser',
          kind: 'completed',
          title: 'AgentCue 浏览器扩展测试',
          pageTitle: 'AgentCue 浏览器扩展测试',
          url: '',
          tabId: -1,
          channel: 'test'
        })
      );
      sendResponse({ ok: result.status === 'ok', status: result.status, code: result.code });
    })();
    return true;
  }

  if (message.type === 'agentcue:status') {
    (async () => {
      sendResponse(await checkHealth());
    })();
    return true;
  }

  return false;
});

/** 生成状态事件：running 做节流，completed 必推。 */
async function handleGeneration(message, sender) {
  const tabId = sender && sender.tab ? sender.tab.id : -1;
  const isRunning = message.kind === 'running';
  const domain = domainOf(message.url || (sender.tab ? sender.tab.url : ''));
  const channel = message.channel || 'network';

  if (isRunning) {
    const now = Date.now();
    const last = lastRunningAt.get(tabId) || 0;
    if (now - last < RUNNING_MIN_INTERVAL_MS) {
      // 节流掉的也记一笔，便于确认"捕获到了但被节流"。
      await recordCapture({ channel, domain, kind: 'running', status: 'throttled' });
      return;
    }
    lastRunningAt.set(tabId, now);
  } else {
    lastRunningAt.delete(tabId);
  }

  const config = await loadConfig();
  const pageTitle = message.title || '';
  // 标题带环境备注，便于比特浏览器多环境区分（备注为空时只用网页标题）。
  const title = config.envLabel
    ? `${config.envLabel} · ${pageTitle}`
    : pageTitle;

  const result = await pushToAgentCue(
    buildPayload({
      source: message.source || 'browser',
      kind: message.kind,
      title,
      pageTitle,
      envLabel: config.envLabel || '',
      url: message.url || (sender.tab ? sender.tab.url : ''),
      tabId,
      channel
    })
  );

  await recordCapture({
    channel,
    domain,
    kind: message.kind,
    status: result.code > 0 ? String(result.code) : result.status
  });
}

/** 网页通知钩子事件：统一按 completed 推送（通知意味着"这件事结束了"）。 */
async function handleNotification(message, sender) {
  const tabId = sender && sender.tab ? sender.tab.id : -1;
  const config = await loadConfig();

  const pageTitle = message.title || (sender.tab ? sender.tab.title : '') || '';
  const title = config.envLabel
    ? `${config.envLabel} · ${pageTitle}`
    : pageTitle;

  const result = await pushToAgentCue(
    buildPayload({
      source: 'web',
      kind: 'completed',
      title,
      pageTitle,
      envLabel: config.envLabel || '',
      url: sender.tab ? sender.tab.url : '',
      tabId,
      channel: message.channel || 'notification'
    })
  );

  await recordCapture({
    channel: message.channel || 'notification',
    domain: domainOf(sender.tab ? sender.tab.url : ''),
    kind: 'completed',
    status: result.code > 0 ? String(result.code) : result.status
  });
}
