/**
 * AgentCue Browser Bridge —— Content Script (ISOLATED world)
 *
 * 职责：
 * 1) 接收 MAIN world（injected.js）通过 postMessage 上报的网络层捕获
 *    （fetch / XHR / EventSource / Notification），转交后台。
 * 2) DOM 兜底：轮询「停止生成」按钮作为补充通道，覆盖网络层没识别到的站点。
 *
 * 注意：injected.js 已由 manifest 以 world:"MAIN" 直接注入，
 * 本文件不再做 DOM 动态插入（那会被页面 CSP 拦截）。
 *
 * 取消前台限制：无论标签页是否可见、是否在前台，都正常上报。
 */
(function () {
  'use strict';

  var CHANNEL = '__agentcue_bridge__';
  var CONTENT_GUARD = '__agentcueContentInstalled__';
  if (window[CONTENT_GUARD]) {
    // 扩展重载后会通过 scripting.executeScript 重新注入新版 content.js；
    // 先清理旧实例的定时器，再由新实例接管。
    try {
      if (typeof window.__agentcueContentCleanup__ === 'function') {
        window.__agentcueContentCleanup__();
      }
    } catch (e) {
      /* 静默 */
    }
  }
  window[CONTENT_GUARD] = true;

  // DOM 兜底通道的节流与防抖。
  var DOM_RUNNING_THROTTLE_MS = 5000;
  var DOM_COMPLETED_DEBOUNCE_MS = 1500;
  var POLL_INTERVAL_MS = 500;

  var SITES = [
    { host: 'chatgpt.com', source: 'chatgpt', running: '[data-testid="stop-button"], button[aria-label*="Stop"], button[aria-label*="停止"]' },
    { host: 'chat.openai.com', source: 'chatgpt', running: '[data-testid="stop-button"], button[aria-label*="Stop"], button[aria-label*="停止"]' },
    { host: 'gemini.google.com', source: 'gemini', running: 'button[aria-label*="Stop"], button[aria-label*="停止"], .stop-icon, mat-progress-bar' },
    { host: 'claude.ai', source: 'claude', running: 'button[aria-label="Stop response"], button[aria-label*="Stop"], button[aria-label*="停止"]' },
    { host: 'chat.deepseek.com', source: 'deepseek', running: 'div[class*="stop"], button[aria-label*="Stop"], button[aria-label*="停止"]' },
    { host: 'grok.com', source: 'grok', running: 'button[aria-label*="Stop"], button[aria-label*="停止"]' },
    { host: 'x.com', source: 'grok', running: 'button[aria-label*="Stop"], button[aria-label*="停止"]' },
    { host: 'kimi.moonshot.cn', source: 'kimi', running: 'div[class*="stop"], button[aria-label*="Stop"], button[aria-label*="停止"]' },
    { host: 'tongyi.aliyun.com', source: 'qwen', running: 'div[class*="stop"], button[aria-label*="Stop"], button[aria-label*="停止"]' },
    { host: 'www.doubao.com', source: 'doubao', running: 'div[class*="stop"], button[aria-label*="Stop"], button[aria-label*="停止"]' }
  ];

  var site = detectSite();

  // ── 通道 1：MAIN world 网络层捕获 ─────────────────────────────
  window.addEventListener('message', function (event) {
    if (event.source !== window) {
      return;
    }

    var data = event.data;
    if (!data || data.channel !== CHANNEL) {
      return;
    }

    try {
      if (data.type === 'generation') {
        var payload = data.payload || {};
        send({
          type: 'agentcue:generation',
          kind: payload.kind,
          channel: payload.channel || 'network',
          source: (site && site.source) || hostLabel(),
          title: document.title || '',
          url: payload.url || location.href,
          pageUrl: location.href
        });
        return;
      }

      if (data.type === 'notification') {
        var note = data.payload || {};
        send({
          type: 'agentcue:notification',
          channel: 'notification',
          title: note.title || '',
          body: note.body || '',
          tag: note.tag || '',
          pageUrl: location.href
        });
      }
    } catch (e) {
      /* 静默 */
    }
  });

  // ── 通道 2：DOM「停止生成」按钮兜底 ──────────────────────────
  if (site) {
    startDomWatch(site);
  }

  // ── 实现 ──────────────────────────────────────────────────────

  function detectSite() {
    var host = location.hostname.toLowerCase();
    for (var i = 0; i < SITES.length; i++) {
      if (host === SITES[i].host || host.endsWith('.' + SITES[i].host)) {
        return SITES[i];
      }
    }
    return null;
  }

  /** 未命中站点表时，用域名首段作为来源标识。 */
  function hostLabel() {
    var host = location.hostname.toLowerCase();
    var parts = host.split('.');
    return parts.length > 0 ? parts[0] : 'browser';
  }

  function send(message) {
    try {
      chrome.runtime.sendMessage(message, function () {
        // 读取 lastError 避免控制台出现 "Unchecked runtime.lastError"
        if (chrome.runtime.lastError) {
          /* 忽略 */
        }
      });
    } catch (e) {
      /* 扩展上下文失效时忽略 */
    }
  }

  function startDomWatch(cfg) {
    var lastRunningAt = 0;
    var wasGenerating = false;
    var generatingSince = 0;
    var idleSince = 0;
    // DOM 停止按钮至少连续存在 1s 才发 running，过滤刷新页面时一闪而过的进度条。
    var DOM_MIN_RUNNING_MS = 1000;

    var timerId = setInterval(function () {
      var generating = false;
      try {
        generating = !!document.querySelector(cfg.running);
      } catch (e) {
        return;
      }

      var now = Date.now();

      if (generating) {
        idleSince = 0;
        if (generatingSince === 0) {
          generatingSince = now;
        }
        if (!wasGenerating && now - generatingSince < DOM_MIN_RUNNING_MS) {
          return;
        }
        if (!wasGenerating || now - lastRunningAt >= DOM_RUNNING_THROTTLE_MS) {
          lastRunningAt = now;
          wasGenerating = true;
          send({
            type: 'agentcue:generation',
            kind: 'running',
            channel: 'dom',
            source: cfg.source,
            title: document.title || '',
            url: location.href,
            pageUrl: location.href
          });
        }
        return;
      }

      generatingSince = 0;
      if (wasGenerating) {
        if (idleSince === 0) {
          idleSince = now;
          return;
        }
        if (now - idleSince >= DOM_COMPLETED_DEBOUNCE_MS) {
          wasGenerating = false;
          idleSince = 0;
          send({
            type: 'agentcue:generation',
            kind: 'completed',
            channel: 'dom',
            source: cfg.source,
            title: document.title || '',
            url: location.href,
            pageUrl: location.href
          });
        }
      }
    }, POLL_INTERVAL_MS);

    window.__agentcueContentCleanup__ = function () {
      clearInterval(timerId);
    };
  }
})();
