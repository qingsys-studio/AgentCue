/**
 * AgentCue Browser Bridge —— MAIN world 注入脚本
 *
 * 由 manifest 的 content_scripts（world: "MAIN", run_at: "document_start"）直接加载，
 * 因此不受页面 CSP 限制，也不需要 DOM 动态插入 <script>。
 *
 * 监测三类通道：
 *   1. XMLHttpRequest —— Gemini 的 StreamGenerate 等 XHR 流式接口
 *   2. fetch          —— ChatGPT / Claude / DeepSeek / Grok / Kimi / Qwen / 豆包 的 SSE
 *   3. EventSource    —— 少数站点的原生 SSE 通道
 *
 * 另外保留两个补充通道：
 *   4. Notification / showNotification 钩子
 *   5. 页面内「停止生成」按钮的 DOM 存在性由 content.js 监测（不在本文件）
 *
 * 核心约束：严格透明透传。绝不读取/消费 response.body、绝不改写 responseText，
 * 只在「请求发出」与「流结束」两个时刻旁路观察。
 */
(function () {
  'use strict';

  var CHANNEL = '__agentcue_bridge__';
  var GUARD = '__agentcueInstalled__';

  // 幂等：document_start 下多个 frame 或重复注入时只装一次。
  if (window[GUARD]) {
    return;
  }
  window[GUARD] = true;

  // 请求发出后至少这么久才认为是一次"生成"，用于过滤普通短请求。
  var MIN_GENERATION_MS = 1200;
  // 流结束后的防抖：避免一次生成因多段流各报一次 completed。
  var COMPLETED_DEBOUNCE_MS = 800;

  /**
   * 真实 AI 生成接口特征（小写子串匹配）。
   *
   * 做减法原则：这里只列**明确是生成**的接口，绝不放宽泛词。
   * 反例（已移除，切勿加回）：
   *   · `batchexecute` —— Gemini 用它做侧边栏刷新/状态同步等几十种后台 RPC，
   *     300–600ms 就结束。曾因它把 running 发出去、又因 <1.2s 丢弃 completed，
   *     造成"只开不关"的幽灵执行中事件，把真正的完成卡顶回 Running。
   *   · `message` / `assistant` —— 过于宽泛，几乎每个聊天站点的任意接口都含这两个词。
   */
  var ENDPOINT_HINTS = [
    'streamgenerate',
    '/conversation',
    '/chat/completions',
    '/completions',
    '/generatecontent',
    'streamgeneratecontent',
    '/api/chat'
  ];

  /**
   * 明确排除的后台请求：遥测、保活、会话轮询、日志上报等。
   * 这些请求在页面刚加载（例如按 F5）时就会发出，若不排除，
   * 会在用户还没提问时就误报「网页生成中」。
   */
  var EXCLUDED_HINTS = [
    'batchexecute',
    'processsession',
    'rotatecookies',
    'log?format=json',
    '/log',
    'collect',
    'telemetry',
    'analytics',
    'beacon',
    'heartbeat',
    'keepalive',
    'ping',
    'batchlog',
    'gen_204',
    '/stats',
    'metrics',
    'pageview',
    'track',
    'sentry',
    'list_accounts',
    'getsession',
    'checksession',
    'getuser',
    'refresh_token',
    'rotatetoken',
    '/config',
    'preferences'
  ];

  function post(type, payload) {
    try {
      window.postMessage(
        {
          channel: CHANNEL,
          type: type,
          payload: payload || {}
        },
        '*'
      );
    } catch (e) {
      /* 静默：绝不影响页面 */
    }
  }

  /**
   * URL 是否像 AI 生成接口。
   * 先排除遥测/保活类后台请求，再匹配生成特征。
   * 顺序很关键：`RotateCookies` 之类既不含生成特征、又必须被明确挡掉，
   * 而 `StreamGenerate` 这类真正接口不能被误排除。
   */
  function looksLikeGeneration(rawUrl) {
    if (!rawUrl) {
      return false;
    }

    var url = String(rawUrl).toLowerCase();

    // ① 先排除后台请求（刷新页面时最先发出的就是这些）。
    for (var i = 0; i < EXCLUDED_HINTS.length; i++) {
      if (url.indexOf(EXCLUDED_HINTS[i]) >= 0) {
        return false;
      }
    }

    // ② 再匹配生成特征。
    for (var j = 0; j < ENDPOINT_HINTS.length; j++) {
      if (url.indexOf(ENDPOINT_HINTS[j]) >= 0) {
        return true;
      }
    }

    return false;
  }

  // ── 统一的生成生命周期管理（按请求实例独立跟踪） ──────────────────
  //
  // 核心不变量（铁律）：running 与 completed 必须严格成对，且并发请求互不干扰。
  //   1) 每次命中生成端点的请求分配独立 reqId，挂独立的 1.2s 定时器；
  //   2) 定时器到期且该请求仍在进行 → 记 emittedRunning = true，emittedCount++，
  //      仅当 emittedCount 从 0 变 1 时发一次 running；
  //   3) 请求在 1.2s 内结束 → 只清它自己的定时器，绝不影响其他并发长请求；
  //   4) 只有当所有发过 running 的请求都结束（emittedCount 归 0），才发一次 completed。

  var nextReqId = 1;
  var inFlight = new Map(); // reqId -> { channel, url, emittedRunning, timer }
  var emittedCount = 0;
  var completedTimer = null;

  /** 请求开始：分配独立 reqId 并挂 1.2s 定时器，不立即发事件。 */
  function beginGeneration(channel, url) {
    // 刚进入 completed 防抖窗又发起新生成：取消待发的 completed，视作仍在继续。
    if (completedTimer) {
      clearTimeout(completedTimer);
      completedTimer = null;
    }

    var reqId = nextReqId++;
    var entry = {
      channel: channel,
      url: String(url || ''),
      emittedRunning: false,
      timer: null
    };

    entry.timer = setTimeout(function () {
      var current = inFlight.get(reqId);
      if (current !== entry) {
        return;
      }
      entry.timer = null;
      entry.emittedRunning = true;
      emittedCount++;
      if (emittedCount === 1) {
        post('generation', {
          kind: 'running',
          channel: entry.channel,
          url: entry.url
        });
      }
    }, MIN_GENERATION_MS);

    inFlight.set(reqId, entry);
    return reqId;
  }

  /** 请求结束：只收尾对应的 reqId；所有已发 running 的请求都结束时才发 completed。 */
  function endGeneration(reqId, url) {
    var entry = inFlight.get(reqId);
    if (!entry) {
      return;
    }

    inFlight.delete(reqId);

    // 1.2s 内结束：只清自己的定时器，什么都不发。
    if (entry.timer) {
      clearTimeout(entry.timer);
      entry.timer = null;
    }

    if (!entry.emittedRunning) {
      return;
    }

    emittedCount = Math.max(0, emittedCount - 1);
    if (emittedCount > 0) {
      return;
    }

    var channelName = entry.channel;
    var targetUrl = String(url || entry.url || '');
    if (completedTimer) {
      clearTimeout(completedTimer);
    }
    completedTimer = setTimeout(function () {
      completedTimer = null;
      if (emittedCount > 0) {
        return;
      }
      post('generation', {
        kind: 'completed',
        channel: channelName,
        url: targetUrl
      });
    }, COMPLETED_DEBOUNCE_MS);
  }

  // ── 1) fetch 包装 ────────────────────────────────────────────
  var nativeFetch = window.fetch;

  if (typeof nativeFetch === 'function') {
    window.fetch = function (input, init) {
      var url = '';
      try {
        url = typeof input === 'string' ? input : (input && input.url) || '';
      } catch (e) {
        url = '';
      }

      var tracked = looksLikeGeneration(url);
      var reqId = tracked ? beginGeneration('fetch', url) : 0;

      var promise = nativeFetch.apply(this, arguments);
      if (!tracked) {
        return promise;
      }

      // 只要响应有可读流（不论 Content-Type 是 event-stream / application/json / text/html），
      // 一律克隆后读到流结束再收尾，避免 Gemini 等站点因非 SSE Content-Type 在响应头到达时
      // (<1.2s) 就被提前 endGeneration 误杀。
      promise.then(
        function (response) {
          try {
            if (response && response.body && typeof response.clone === 'function') {
              var clone = response.clone();
              if (clone && clone.body && typeof clone.body.getReader === 'function') {
                var reader = clone.body.getReader();
                var drain = function () {
                  reader.read().then(function (result) {
                    if (result.done) {
                      endGeneration(reqId, url);
                      return;
                    }
                    drain();
                  }, function () {
                    endGeneration(reqId, url);
                  });
                };
                drain();
                return;
              }
            }

            endGeneration(reqId, url);
          } catch (e) {
            endGeneration(reqId, url);
          }
        },
        function () {
          // 请求失败：同样结束，避免卡在 running。
          endGeneration(reqId, url);
        }
      );

      return promise;
    };
  }

  // ── 2) XMLHttpRequest 包装 ───────────────────────────────────
  var XhrProto = window.XMLHttpRequest && window.XMLHttpRequest.prototype;

  if (XhrProto) {
    var nativeOpen = XhrProto.open;
    var nativeSend = XhrProto.send;

    XhrProto.open = function (method, url) {
      try {
        this.__agentcueUrl = url;
        this.__agentcueMethod = method;
        this.__agentcueTracked = looksLikeGeneration(url)
          && String(method || '').toUpperCase() === 'POST';
      } catch (e) {
        /* 静默 */
      }

      return nativeOpen.apply(this, arguments);
    };

    XhrProto.send = function () {
      try {
        if (this.__agentcueTracked) {
          var xhr = this;
          var reqId = beginGeneration('xhr', xhr.__agentcueUrl);

          // loadend 在成功、失败、中止时都会触发，是最稳的收尾点。
          xhr.addEventListener('loadend', function () {
            endGeneration(reqId, xhr.__agentcueUrl);
          }, { once: true });
        }
      } catch (e) {
        /* 静默 */
      }

      return nativeSend.apply(this, arguments);
    };
  }

  // ── 3) EventSource 包装 ─────────────────────────────────────
  var NativeEventSource = window.EventSource;

  if (typeof NativeEventSource === 'function') {
    function PatchedEventSource(url, config) {
      var source = new NativeEventSource(url, config);
      try {
        if (looksLikeGeneration(url)) {
          var reqId = beginGeneration('eventsource', url);
          source.addEventListener('error', function () {
            endGeneration(reqId, url);
          }, { once: true });
        }
      } catch (e) {
        /* 静默 */
      }
      return source;
    }

    PatchedEventSource.prototype = NativeEventSource.prototype;
    PatchedEventSource.CONNECTING = NativeEventSource.CONNECTING;
    PatchedEventSource.OPEN = NativeEventSource.OPEN;
    PatchedEventSource.CLOSED = NativeEventSource.CLOSED;

    try {
      window.EventSource = PatchedEventSource;
    } catch (e) {
      /* 只读时放弃 */
    }
  }

  // ── 4) Notification 钩子（保留） ─────────────────────────────
  var NativeNotification = window.Notification;

  if (typeof NativeNotification === 'function' && !NativeNotification.__agentcuePatched) {
    function PatchedNotification(title, options) {
      try {
        post('notification', {
          title: typeof title === 'string' ? title : String(title == null ? '' : title),
          body: options && typeof options.body === 'string' ? options.body : '',
          tag: options && typeof options.tag === 'string' ? options.tag : ''
        });
      } catch (e) {
        /* 静默 */
      }

      return new NativeNotification(title, options);
    }

    PatchedNotification.prototype = NativeNotification.prototype;
    PatchedNotification.requestPermission = NativeNotification.requestPermission
      ? NativeNotification.requestPermission.bind(NativeNotification)
      : function () { return Promise.resolve('denied'); };
    try {
      Object.defineProperty(PatchedNotification, 'permission', {
        get: function () { return NativeNotification.permission; }
      });
    } catch (e) {
      /* 忽略 */
    }
    PatchedNotification.__agentcuePatched = true;

    try {
      window.Notification = PatchedNotification;
    } catch (e) {
      /* 只读时放弃 */
    }
  }

  // Service Worker 的 showNotification（部分站点走这条）
  try {
    if (window.ServiceWorkerRegistration && ServiceWorkerRegistration.prototype) {
      var proto = ServiceWorkerRegistration.prototype;
      var nativeShow = proto.showNotification;
      if (typeof nativeShow === 'function' && !nativeShow.__agentcuePatched) {
        var patchedShow = function (title, options) {
          try {
            post('notification', {
              title: typeof title === 'string' ? title : String(title == null ? '' : title),
              body: options && typeof options.body === 'string' ? options.body : '',
              tag: options && typeof options.tag === 'string' ? options.tag : ''
            });
          } catch (e) {
            /* 静默 */
          }

          return nativeShow.call(this, title, options);
        };
        patchedShow.__agentcuePatched = true;
        proto.showNotification = patchedShow;
      }
    }
  } catch (e) {
    /* 忽略 */
  }
})();
