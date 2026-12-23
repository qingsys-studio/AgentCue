/**
 * AgentCue Browser Bridge —— Popup
 *
 * 只做四件事：
 *   1. 显示连接 / 授权状态
 *   2. 未授权时提供「一键连接 AgentCue」（触发 /api/pair，无需手抄 Token）
 *   3. 编辑可选的环境备注（比特浏览器多环境区分）
 *   4. 发送一张测试卡片
 */
(function () {
  'use strict';

  var dot = document.getElementById('dot');
  var statusText = document.getElementById('statusText');
  var statusPort = document.getElementById('statusPort');
  var pairBtn = document.getElementById('pairBtn');
  var envLabel = document.getElementById('envLabel');
  var testBtn = document.getElementById('testBtn');
  var hint = document.getElementById('hint');
  var capture = document.getElementById('capture');
  var feedbackLink = document.getElementById('feedbackLink');

  /**
   * 渲染「最近捕获」诊断行。
   * 用途：1 秒内定位断点——
   *   有捕获记录 + 状态码 202 → 全链路正常
   *   有捕获记录 + 401/0       → 推送端问题（未授权 / AgentCue 未运行）
   *   无捕获记录               → 捕获端没触发（检查页面是否真的在生成）
   */
  function renderCapture() {
    chrome.storage.local.get({ lastCapture: null }, function (stored) {
      var info = stored.lastCapture;
      if (!info || !info.at) {
        capture.textContent = '最近捕获：暂无页面捕获';
        return;
      }

      var time = new Date(info.at);
      var hh = String(time.getHours()).padStart(2, '0');
      var mm = String(time.getMinutes()).padStart(2, '0');
      var ss = String(time.getSeconds()).padStart(2, '0');

      var statusText = info.status === 'throttled'
        ? '已节流'
        : info.status === 'offline'
          ? '推送失败'
          : 'HTTP ' + info.status;

      capture.textContent = '最近捕获：'
        + (info.channel || '?')
        + ' · ' + (info.domain || '未知站点')
        + ' · ' + (info.kind || '?')
        + ' · ' + statusText
        + ' · ' + hh + ':' + mm + ':' + ss;
    });
  }

  /**
   * 三种状态：
   *   connected    已连接且已授权
   *   unauthorized 服务在跑，但没有有效令牌（需要一键连接）
   *   offline      AgentCue 未运行
   */
  function applyStatus(state, port) {
    statusPort.textContent = port ? '127.0.0.1:' + port : '';

    if (state === 'connected') {
      dot.className = 'dot ok';
      statusText.textContent = '已连接';
      pairBtn.classList.add('hidden');
      testBtn.disabled = false;
      return;
    }

    if (state === 'unauthorized') {
      dot.className = 'dot warn';
      statusText.textContent = '未授权';
      pairBtn.classList.remove('hidden');
      testBtn.disabled = true;
      return;
    }

    dot.className = 'dot warn';
    statusText.textContent = '未运行';
    pairBtn.classList.remove('hidden');
    testBtn.disabled = true;
  }

  function refreshStatus() {
    chrome.runtime.sendMessage({ type: 'agentcue:status' }, function (response) {
      if (chrome.runtime.lastError || !response) {
        applyStatus('offline', null);
        return;
      }

      if (!response.connected) {
        applyStatus('offline', response.port);
        return;
      }

      applyStatus(response.paired ? 'connected' : 'unauthorized', response.port);
    });
  }

  // ── 环境备注 ──────────────────────────────────────────────
  chrome.storage.local.get({ envLabel: '' }, function (stored) {
    envLabel.value = stored.envLabel || '';
  });

  var saveTimer = null;
  envLabel.addEventListener('input', function () {
    clearTimeout(saveTimer);
    saveTimer = setTimeout(function () {
      chrome.storage.local.set({ envLabel: envLabel.value.trim() });
    }, 300);
  });

  // ── 一键连接 ──────────────────────────────────────────────
  pairBtn.addEventListener('click', function () {
    pairBtn.disabled = true;
    hint.textContent = '请在弹出的 AgentCue 窗口里点「允许」…';

    chrome.runtime.sendMessage({ type: 'agentcue:pair' }, function (response) {
      pairBtn.disabled = false;

      if (chrome.runtime.lastError) {
        hint.textContent = '连接失败：扩展上下文已失效，请重新打开面板。';
        applyStatus('offline', null);
        return;
      }

      if (response && response.ok) {
        hint.textContent = '已连接，之后不会再询问。';
        refreshStatus();
        return;
      }

      var reason = response && response.reason;
      if (reason === 'denied') {
        hint.textContent = '你拒绝了接入请求。可再次点击一键连接重试。';
      } else if (reason === 'offline') {
        hint.textContent = '无法连接：请先启动 AgentCue。';
      } else {
        hint.textContent = '连接失败，请重试。';
      }

      refreshStatus();
    });
  });

  // ── 测试卡片 ──────────────────────────────────────────────
  testBtn.addEventListener('click', function () {
    testBtn.disabled = true;
    hint.textContent = '';

    chrome.runtime.sendMessage({ type: 'agentcue:test' }, function (response) {
      testBtn.disabled = false;

      if (chrome.runtime.lastError) {
        hint.textContent = '发送失败：扩展上下文已失效，请重新打开面板。';
        return;
      }

      if (response && response.ok) {
        hint.textContent = '已发送，请查看灵动岛。';
        return;
      }

      if (response && response.status === 'unauthorized') {
        hint.textContent = '令牌已失效（AgentCue 可能重启过），请重新一键连接。';
        applyStatus('unauthorized', null);
        return;
      }

      hint.textContent = '发送失败：AgentCue 未运行或端口不可达。';
      applyStatus('offline', null);
    });
  });

  function resolveFeedbackLang() {
    var raw = '';
    try {
      raw = (chrome.i18n && chrome.i18n.getUILanguage && chrome.i18n.getUILanguage())
        || navigator.language
        || '';
    } catch (e) {
      raw = navigator.language || '';
    }
    return String(raw).toLowerCase().indexOf('zh') === 0 ? 'zh' : 'en';
  }

  function buildFeedbackUrl() {
    var version = '0.0.0';
    try {
      version = chrome.runtime.getManifest().version || version;
    } catch (e) {
      // 极端环境下仍给出可打开的反馈页。
    }

    var lang = resolveFeedbackLang();
    return 'https://feedback.qingsys.com/?product=agentcue'
      + '&version=' + encodeURIComponent(version)
      + '&platform=browser-ext'
      + '&lang=' + encodeURIComponent(lang);
  }

  function bindFeedbackLink() {
    if (!feedbackLink) {
      return;
    }

    var lang = resolveFeedbackLang();
    var url = buildFeedbackUrl();
    feedbackLink.textContent = lang === 'zh' ? '问题反馈' : 'Feedback';
    feedbackLink.href = url;
    feedbackLink.addEventListener('click', function (event) {
      event.preventDefault();
      chrome.tabs.create({ url: url });
    });
  }

  bindFeedbackLink();
  refreshStatus();
  renderCapture();

  // 打开面板期间持续刷新：捕获记录是异步写入的，用户往往边操作边看。
  setInterval(renderCapture, 800);
})();
