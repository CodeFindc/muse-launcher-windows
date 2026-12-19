using System.Text.Json;

namespace MuseLauncher.Core;

public sealed class ParsedPoolEvent
{
    public string Type { get; init; } = "";
    public string Detail { get; init; } = "";
    public string Token { get; init; } = "";
    public string Title { get; init; } = "";
    public string ThreadId { get; init; } = "";
    public string Acct { get; init; } = "";
    public long AccountId { get; init; }
    public string Url { get; init; } = "";
    public string UserDraft { get; init; } = "";
    public bool VideoUsedKeyframesOnly { get; init; }
    public string Kind { get; init; } = "";
    public string FileName { get; init; } = "";
    public string MimeType { get; init; } = "";
    public string ChunkData { get; init; } = "";
    public bool ChunkOk { get; init; }
    public int StreamedCount { get; init; }
    public int WeeklyPercentUsed { get; init; } = -1;
    public string WeeklyQuotaStatus { get; init; } = "";
    public long WeeklyResetAtMs { get; init; }
    public long TopupBalance { get; init; } = -1;
    public long TopupTotal { get; init; } = -1;
    public string UsageLabel { get; init; } = "";
    public string TopupLabel { get; init; } = "";
    public List<(string Url, string Title)> HistoryItems { get; init; } = new();
    public List<HandoffTurn> Turns { get; init; } = new();
    public List<ExtractedMediaPayload> Media { get; init; } = new();
    public List<string> StitchPreviews { get; init; } = new();
}

/// <summary>
/// 合并虚拟账号池的网页原生深度融合脚本生成器（已按真机实测 muse.ai DOM 校准）：
/// 1. 拦截 Muse 原生「新旁聊」(hatch-chat-compose / 发起旁聊) 点击 → 路由到组内最空闲健康子号打开 /thread/new；
/// 2. 轻量捕获 HTTP 429/402 及页面额度上限提示 → 通知宿主弹出无缝换号浮条；
/// 3. 实时抓取 /thread/&lt;uuid&gt; 真实标题，并将跨号聚合旁聊列表直接注入 Muse 真实旁聊抽屉 (hatch-chat-search-toolbar)；
/// 4. 换号前按真实 [data-message-item="true"] 提取对话轮次与原图/原视频或视频关键帧；
/// 5. 在新子号 [role="log"] 顶部进行 Level 3A DOM 只读前序对话视觉缝合。
/// </summary>
public static class MergedPoolBridgeHelper
{
    public const string BridgeVersion = "1.8.1-sidechat";
    public const string NewThreadUrl = "https://muse.ai/thread/new";
    public const string DefaultSubscriptionActionId = "406cd44441421b58cea8309747129141947de9f499";

    public static string BuildEarlyNetworkSpyScript() => """
(function(){try{
  if(window!==window.top)return;
  var h=(location&&location.hostname||'').toLowerCase();
  if(h!=='muse.ai'&&!h.endsWith('.muse.ai'))return;
  if(window.__museEarlySpyInstalled)return;window.__museEarlySpyInstalled=true;
  var RE_WS_OOC=/"(?:out_of_credits|quota_exceeded|insufficient_credits|rate_limit_exceeded)"/i;
  var OrigWS=window.WebSocket;
  if(typeof OrigWS==='function'&&!OrigWS.__musePoolWrapped){
    var WrappedWS=function(url,protocols){
      var ws=(arguments.length>1)?new OrigWS(url,protocols):new OrigWS(url);
      try{ws.addEventListener('message',function(ev){
        try{var d=ev&&ev.data;if(typeof d==='string'&&d.length<16000&&RE_WS_OOC.test(d)){
          var m=d.match(RE_WS_OOC);var sig='ws:'+(m?m[0].replace(/"/g,''):'out_of_credits');
          if(window.__musePoolBridge&&typeof window.__musePoolBridge.onQuotaSignal==='function'){window.__musePoolBridge.onQuotaSignal(sig);}
          else{window.__musePendingQuotaSignal={sig:sig,at:Date.now()};}
        }}catch(x){}
      });}catch(x){}
      return ws;
    };
    WrappedWS.prototype=OrigWS.prototype;
    WrappedWS.CONNECTING=OrigWS.CONNECTING;WrappedWS.OPEN=OrigWS.OPEN;
    WrappedWS.CLOSING=OrigWS.CLOSING;WrappedWS.CLOSED=OrigWS.CLOSED;
    WrappedWS.__musePoolWrapped=true;
    window.WebSocket=WrappedWS;
  }
}catch(e){}})();
""";

    public static string BuildSetQuotaGuardScript(string? guardMode)
        => $"(function(){{try{{if(window.__musePoolBridge&&window.__musePoolBridge.setQuotaGuard){{window.__musePoolBridge.setQuotaGuard({JsonSerializer.Serialize(string.IsNullOrWhiteSpace(guardMode) ? "allow" : guardMode)});return '1';}}return '0';}}catch(e){{return '0';}}}})();";

    public static string BuildProbeQuotaScript(bool force)
        => $"(function(){{try{{if(window.__musePoolBridge&&window.__musePoolBridge.probeQuota){{window.__musePoolBridge.probeQuota({(force ? "true" : "false")});return '1';}}return '0';}}catch(e){{return '0';}}}})();";

    public static string BuildTriggerSendScript()
        => "(function(){try{if(window.__musePoolBridge&&window.__musePoolBridge.triggerSendNow){return window.__musePoolBridge.triggerSendNow()?'1':'0';}return '0';}catch(e){return '0';}})();";

    public static string BuildStopScript()
        => "(function(){try{if(window.__musePoolBridge&&window.__musePoolBridge.stop){window.__musePoolBridge.stop();}}catch(e){}})();";

    public static string BuildSetPausedScript(bool paused)
        => $"(function(){{try{{if(window.__musePoolBridge&&window.__musePoolBridge.setPaused){{window.__musePoolBridge.setPaused({(paused ? "true" : "false")});}}}}catch(e){{}}}})();";

    public static string BuildStartBridgeScript(string poolId, string poolName, long accountId)
    {
        var jsPoolId = JsonSerializer.Serialize(poolId ?? "");
        var jsPoolName = JsonSerializer.Serialize(poolName ?? "");
        return $$"""
(function(){
  'use strict';
  var VER = '{{BridgeVersion}}';
  var POOL_ID = {{jsPoolId}};
  var POOL_NAME = {{jsPoolName}};
  var ACCT_ID = {{accountId}};
  var prevItems = (window.__musePoolBridge && window.__musePoolBridge._mergedItems) || [];
  var prevHeader = (window.__musePoolBridge && window.__musePoolBridge._mergedHeader) || '';
  var prevGuard = (window.__musePoolBridge && window.__musePoolBridge._quotaGuard) || 'allow';

  if (window.__musePoolBridge && window.__musePoolBridge.stop) {
    try { window.__musePoolBridge.stop(); } catch (e) {}
  }

  var active = true;
  var paused = false;
  var lastQuotaAt = 0;
  var lastProbeAt = 0;
  var lastTurnProbeAt = 0;
  var probeInFlight = false;
  var lastTitleSig = '';
  var lastHistorySig = '';
  var lastMissingPath = '';
  var pollTimer = null;
  var quotaTimer = null;
  var domObserver = null;
  var origFetch = null;
  var closeDrawerOnResume = false;
  var autoOpenTimer = null;
  var mergedItems = prevItems;
  var mergedHeader = prevHeader;
  var quotaGuard = prevGuard;
  var bypassGuardOnce = false;
  var DEFAULT_SUB_ACT = '{{DefaultSubscriptionActionId}}';
  var RE_NEW_CHAT = /(新旁聊|发起旁聊|new\s*side\s*chat|new\s*chat|new\s*thread|新建对话|新对话)/i;
  var RE_QUOTA = /(已用完使用额度|使用额度已用完|你的使用额度已用完|out\s*of\s*usage|out_of_credits|quota\s*exceeded|rate\s*limit|limit\s*reached|out\s*of\s*credits|insufficient\s*credits|too\s*many\s*requests|usage\s*limit|额度不足|额度已用完|次数已用完|次数用完|点数不足|积分不足|今日已达上限|达到上限|请求过于频繁)/i;
  var RE_OOC_CHIP = /^(已用完使用额度|已用完。|Out of usage\.?)$/i;
  var RE_MISSING = /(找不到.*(对话|聊天|会话|页面)|对话不存在|会话不存在|无权访问|thread\s*not\s*found|chat\s*not\s*found|conversation\s*not\s*found)/i;

  function emit(obj) {
    if (!active || !obj || !obj.type) return;
    obj.__musePool = true;
    obj.poolId = POOL_ID;
    obj.accountId = obj.accountId || ACCT_ID;
    var raw = JSON.stringify(obj);
    try {
      if (window.chrome && window.chrome.webview && typeof window.chrome.webview.postMessage === 'function') {
        window.chrome.webview.postMessage(raw);
        return;
      }
    } catch (e) {}
    try {
      if (window.MusePool && typeof window.MusePool.onPoolEvent === 'function') {
        window.MusePool.onPoolEvent(raw);
      }
    } catch (e) {}
  }

  function emitQuota(detail) {
    var now = Date.now();
    if (now - lastQuotaAt < 10000) return;
    lastQuotaAt = now;
    emit({ type: 'QUOTA_DETECTED', detail: String(detail || '').slice(0, 180) });
    setTimeout(function(){ probeQuota(true); }, 350);
  }

  function readComposerDraft() {
    try {
      var boxes = document.querySelectorAll('textarea, [contenteditable="true"][role="textbox"], [contenteditable="true"]');
      for (var b = boxes.length - 1; b >= 0; b--) {
        var r = boxes[b].getBoundingClientRect();
        if (r && r.width > 10 && r.height > 10) {
          return ((boxes[b].tagName === 'TEXTAREA' ? boxes[b].value : boxes[b].textContent) || '').trim();
        }
      }
    } catch (e) {}
    return '';
  }

  function isSendBtn(b) {
    if (!b) return false;
    var aria = (b.getAttribute('aria-label') || '').trim();
    var sig = [aria, b.getAttribute('title'), b.getAttribute('data-testid'), b.innerText].join(' ').trim();
    if (/(语音|附加|返回|停止|voice|attach|back|upload|mic|stop)/i.test(sig)) return false;
    return /^(发送|提交|send|submit)$/i.test(aria) || /(发送消息|发送提示|\bsend\b)/i.test(sig);
  }

  function triggerSendNow() {
    try {
      var btns = Array.prototype.slice.call(document.querySelectorAll('button, [role="button"], input[type="submit"]'));
      for (var j = btns.length - 1; j >= 0; j--) {
        var b = btns[j];
        var r = b.getBoundingClientRect();
        if (!r || r.width < 10 || r.height < 10) continue;
        if (isSendBtn(b) && !b.disabled && b.getAttribute('aria-disabled') !== 'true') {
          bypassGuardOnce = true;
          b.click();
          setTimeout(function(){ bypassGuardOnce = false; }, 600);
          return true;
        }
      }
    } catch (e) {}
    return false;
  }

  function parseAndEmitSubscriptionText(txt) {
    if (!active || !txt || txt.indexOf('"subscription"') === -1) return false;
    try {
      var lines = txt.split('\n');
      var sub = null;
      for (var i = 0; i < lines.length; i++) {
        var ln = lines[i];
        var idx = ln.indexOf('{');
        if (idx < 0 || ln.indexOf('"subscription"') === -1) continue;
        try {
          var obj = JSON.parse(ln.slice(idx));
          if (obj && obj.subscription) { sub = obj.subscription; break; }
        } catch (e) {}
      }
      if (!sub) return false;
      var u = sub.usage || {};
      var state = String(u.state || '');
      var pct = state === 'UNLIMITED' ? 0 : (typeof u.percentUsed === 'number' ? Math.max(0, Math.min(100, Math.round(u.percentUsed))) : -1);
      var qs = String(u.quotaStatus || '');
      var resetRaw = typeof u.resetsAt === 'number' ? u.resetsAt : 0;
      var resetMs = resetRaw > 0 ? (resetRaw < 100000000000 ? Math.round(resetRaw * 1000) : Math.round(resetRaw)) : 0;
      var tb = typeof sub.topupBalance === 'number' ? Math.max(0, Math.round(sub.topupBalance)) : 0;
      var tt = typeof sub.topupTotal === 'number' ? Math.max(0, Math.round(sub.topupTotal)) : 0;
      emit({
        type: 'QUOTA_STATUS',
        weeklyPercentUsed: pct,
        weeklyQuotaStatus: qs,
        weeklyResetAtMs: resetMs,
        topupBalance: tb,
        topupTotal: tt,
        usageLabel: String(sub.usageRowValueLabel || ''),
        topupLabel: String(sub.topupRowValueLabel || '')
      });
      return true;
    } catch (e) { return false; }
  }

  async function discoverSubActionId() {
    if (window.__museSubActionId) return window.__museSubActionId;
    try {
      var res = performance.getEntriesByType('resource');
      var re = /createServerReference\(["']([0-9a-f]{32,64})["'][^)]{0,140}fetchSubscriptionAction/;
      for (var i = 0; i < res.length; i++) {
        var u = (res[i] && res[i].name) || '';
        if (u.indexOf('/_next/static/') === -1 || u.indexOf('.js') === -1) continue;
        try {
          var r = await fetch(u, { cache: 'force-cache' });
          if (!r.ok) continue;
          var t = await r.text();
          if (t.indexOf('fetchSubscriptionAction') === -1) continue;
          var m = t.match(re);
          if (m && m[1]) { window.__museSubActionId = m[1]; return m[1]; }
        } catch (e) {}
      }
    } catch (e) {}
    window.__museSubActionId = DEFAULT_SUB_ACT;
    return DEFAULT_SUB_ACT;
  }

  async function probeQuota(force) {
    if (!active || probeInFlight) return;
    var now = Date.now();
    if (!force && (paused || document.hidden || (now - lastProbeAt) < 20000)) return;
    probeInFlight = true;
    lastProbeAt = now;
    try {
      var actId = await discoverSubActionId();
      var f = origFetch || window.fetch;
      var resp = await f('/', {
        method: 'POST',
        credentials: 'include',
        headers: {
          'Accept': 'text/x-component',
          'Content-Type': 'text/plain;charset=UTF-8',
          'Next-Action': actId
        },
        body: '[{"includeAgreement":false}]'
      });
      if (resp && resp.ok) {
        var txt = await resp.text();
        parseAndEmitSubscriptionText(txt);
      }
    } catch (e) {}
    finally { probeInFlight = false; }
  }

  function onKeyDownCapture(e) {
    if (!active || bypassGuardOnce || quotaGuard === 'allow' || !e) return;
    if (e.isComposing || e.key !== 'Enter' || e.shiftKey || e.ctrlKey || e.metaKey || e.altKey) return;
    var t = e.target;
    if (!t || !(t.tagName === 'TEXTAREA' || t.isContentEditable || (t.closest && t.closest('[contenteditable="true"]')))) return;
    var draft = readComposerDraft();
    if (!draft) return;
    e.preventDefault();
    e.stopImmediatePropagation();
    emit({ type: 'PRE_SEND_GUARD', detail: quotaGuard, userDraft: draft, url: location.href });
  }

  function closeNativeDrawerIfOpen() {
    try {
      var openDlg = document.querySelector('[role="dialog"][data-state="open"]');
      if (openDlg) {
        closeDrawerOnResume = true;
        document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', code: 'Escape', keyCode: 27, which: 27, bubbles: true, cancelable: true }));
        var trig = document.querySelector('[data-testid="hatch-chat-switcher-trigger"][data-state="open"]');
        if (trig) setTimeout(function(){ if (document.querySelector('[role="dialog"][data-state="open"]')) try { trig.click(); } catch (e) {} }, 60);
      }
    } catch (e) {}
  }

  function consumePendingAutoOpenDrawer() {
    try {
      var raw = sessionStorage.getItem('__muse_open_drawer_at') || '';
      var ts = parseInt(raw, 10) || 0;
      if (!ts || (Date.now() - ts) > 4000) {
        if (raw) sessionStorage.removeItem('__muse_open_drawer_at');
        return false;
      }
      if (document.querySelector('[role="dialog"][data-state="open"]')) {
        sessionStorage.removeItem('__muse_open_drawer_at');
        return true;
      }
      var trig = document.querySelector('[data-testid="hatch-chat-switcher-trigger"]');
      var tr = trig && trig.getBoundingClientRect ? trig.getBoundingClientRect() : null;
      if (trig && tr && tr.width >= 20 && tr.height >= 20) {
        sessionStorage.removeItem('__muse_open_drawer_at');
        trig.click();
        setTimeout(renderMergedHistoryInsideDrawer, 140);
        setTimeout(renderMergedHistoryInsideDrawer, 420);
        return true;
      }
    } catch (e) {}
    return false;
  }

  function scheduleAutoOpenDrawer() {
    if (autoOpenTimer) { clearInterval(autoOpenTimer); autoOpenTimer = null; }
    var tries = 0;
    autoOpenTimer = setInterval(function(){
      if (!active || ++tries > 35 || consumePendingAutoOpenDrawer()) {
        clearInterval(autoOpenTimer);
        autoOpenTimer = null;
      }
    }, 60);
  }

  function ensureSideChatSwitcher() {
    if (!active) return;
    try {
      if (!document.getElementById('__muse_sidechat_fix_style__')) {
        var st = document.createElement('style');
        st.id = '__muse_sidechat_fix_style__';
        st.textContent = '[data-testid="hatch-chat-leading-controls"]{z-index:30 !important;}[data-testid="hatch-chat-switcher-trigger"]{position:relative;z-index:31;}#__muse_draft_switcher__{position:relative;z-index:31;}';
        (document.head || document.documentElement).appendChild(st);
      }
      consumePendingAutoOpenDrawer();
      var lc = document.querySelector('[data-testid="hatch-chat-leading-controls"]');
      var hasNativeTrig = !!document.querySelector('[data-testid="hatch-chat-switcher-trigger"]');
      var existingBtn = document.getElementById('__muse_draft_switcher__');
      var isDraft = /^\/thread\/new\/?$/i.test(location.pathname || '');
      if (!isDraft || hasNativeTrig || !lc) {
        if (existingBtn && existingBtn.parentNode) existingBtn.parentNode.removeChild(existingBtn);
        if (lc) {
          var hid = lc.querySelectorAll('[data-muse-hidden-draft="1"]');
          for (var h = 0; h < hid.length; h++) { hid[h].style.display = ''; hid[h].removeAttribute('data-muse-hidden-draft'); }
        }
        return;
      }
      lc.style.maxWidth = 'none';
      var kids = lc.children;
      for (var i = 0; i < kids.length; i++) {
        var c = kids[i];
        if (c.id === '__muse_draft_switcher__') continue;
        if (c.tagName === 'DIV' && !c.querySelector('button')) {
          c.style.display = 'none';
          c.setAttribute('data-muse-hidden-draft', '1');
        }
      }
      if (!existingBtn) {
        var btn = document.createElement('button');
        btn.id = '__muse_draft_switcher__';
        btn.type = 'button';
        btn.setAttribute('aria-label', '打开聊天和旁聊');
        btn.className = 'bg-fill-blur-thick shadow-blur-elevation-01 text-body-medium text-text-primary flex size-9 shrink-0 cursor-pointer items-center justify-center rounded-full p-0';
        btn.innerHTML = '<svg viewBox="0 0 20 20" width="20" height="20" fill="none" aria-hidden="true"><path d="M3.5 6h13M3.5 10h13M3.5 14h13" stroke="currentColor" stroke-width="1.7" stroke-linecap="round"/></svg>';
        btn.addEventListener('click', function(ev) {
          ev.preventDefault();
          ev.stopPropagation();
          if (window.innerWidth >= 768) {
            window.dispatchEvent(new Event('hatch-toggle-side-chats'));
            setTimeout(renderMergedHistoryInsideDrawer, 140);
            return;
          }
          try { sessionStorage.setItem('__muse_open_drawer_at', String(Date.now())); } catch (e) {}
          var back = document.querySelector('[data-pel-click="chat_thread_back_click"]');
          if (back) back.click();
          else { try { history.back(); } catch (e) { location.href = '/'; } }
          scheduleAutoOpenDrawer();
        });
        lc.appendChild(btn);
      }
    } catch (e) {}
  }

  function onClickCapture(e) {
    if (!active || !e || !e.target) return;
    if (e.target.closest && e.target.closest('#__muse_merged_history__, #__muse_stitched_history__, #__muse_draft_switcher__, nav[aria-label="主导航"]')) return;
    var el = e.target.closest ? e.target.closest('button, a, [role="button"]') : null;
    if (!el) return;
    if (!bypassGuardOnce && quotaGuard !== 'allow' && isSendBtn(el)) {
      var draft = readComposerDraft();
      var hasAttach = !!document.querySelector('button[aria-label*="移除"], button[aria-label*="Remove"]');
      if (draft || hasAttach) {
        e.preventDefault();
        e.stopImmediatePropagation();
        emit({ type: 'PRE_SEND_GUARD', detail: quotaGuard, userDraft: draft, url: location.href });
        return;
      }
    }
    var tid = el.getAttribute('data-testid') || '';
    var aria = el.getAttribute('aria-label') || '';
    var txt = (el.textContent || '').replace(/\s+/g, ' ').trim();
    if (tid === 'hatch-chat-switcher-trigger') {
      setTimeout(renderMergedHistoryInsideDrawer, 120);
      setTimeout(renderMergedHistoryInsideDrawer, 380);
      return;
    }
    var isHatchCompose = (tid === 'hatch-chat-compose');
    var isNewText = (txt.length > 0 && txt.length < 24 && RE_NEW_CHAT.test(txt) && !!el.closest('[role="dialog"], [data-testid="hatch-side-chats-panel-shell"], aside'));
    var isNewAria = (aria.length > 0 && aria.length < 24 && RE_NEW_CHAT.test(aria));
    if (isHatchCompose || isNewText || isNewAria) {
      e.preventDefault();
      e.stopImmediatePropagation();
      emit({ type: 'NEW_CHAT_REQUEST', url: location.href });
    }
  }

  function isVisibleEl(el) {
    if (!el || !el.getBoundingClientRect) return false;
    var r = el.getBoundingClientRect();
    return r.width > 40 && r.height > 20;
  }

  function findVisibleDrawerHost() {
    var rows = document.querySelectorAll('[data-testid="hatch-thread-row"]');
    for (var r = rows.length - 1; r >= 0; r--) {
      if (isVisibleEl(rows[r]) && rows[r].parentNode) return { host: rows[r].parentNode, toolbar: null, isNativeList: true };
    }
    var tbs = document.querySelectorAll('[data-testid="hatch-chat-search-toolbar"]');
    for (var i = 0; i < tbs.length; i++) {
      if (isVisibleEl(tbs[i]) && tbs[i].parentNode) return { host: tbs[i].parentNode, toolbar: tbs[i], isNativeList: false };
    }
    var panels = document.querySelectorAll('[data-testid="hatch-side-chats-panel-shell"], aside');
    for (var j = 0; j < panels.length; j++) {
      if (isVisibleEl(panels[j])) return { host: panels[j], toolbar: null, isNativeList: false };
    }
    return null;
  }

  function renderMergedHistoryInsideDrawer() {
    if (!active) return false;
    var avail = [], unavail = [];
    if (mergedItems && mergedItems.length > 0) {
      for (var c = 0; c < mergedItems.length; c++) {
        var m = mergedItems[c];
        if (!m) continue;
        if (m.unavailable) unavail.push(m);
        else if (m.accountId !== ACCT_ID) avail.push(m);
      }
    }
    var existing = document.getElementById('__muse_merged_history__');
    if (avail.length === 0 && unavail.length === 0) {
      if (existing && existing.parentNode) existing.parentNode.removeChild(existing);
      return false;
    }
    var found = findVisibleDrawerHost();
    if (!found || !found.host) return false;
    var host = found.host;
    var toolbar = found.toolbar;
    if (!document.getElementById('__muse_merged_drawer_style__')) {
      var ds = document.createElement('style');
      ds.id = '__muse_merged_drawer_style__';
      ds.textContent =
        '#__muse_merged_history__{display:flex;flex-direction:column;gap:1px;margin-top:1px;flex-shrink:0;}'
        + '.muse-mh-row{display:flex;align-items:center;justify-content:space-between;gap:8px;width:100%;height:36px;padding:0 8px;border:none;border-radius:12px;background:transparent;color:inherit;cursor:pointer;font-size:15px;font-family:inherit;text-align:left;box-sizing:border-box;transition:background 0.12s;}'
        + '.muse-mh-row:hover{background:rgba(128,128,128,0.14);}'
        + '.muse-mh-row.muse-mh-active{background:rgba(128,128,128,0.18);font-weight:500;}'
        + '.muse-mh-row.muse-mh-unavail{opacity:0.68;}'
        + '.muse-mh-row.muse-mh-unavail:hover{background:rgba(239,68,68,0.10);}'
        + '.muse-mh-title{flex:1;min-width:0;padding-left:4px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;}'
        + '.muse-mh-row.muse-mh-unavail .muse-mh-title{text-decoration:line-through;opacity:0.78;}'
        + '.muse-mh-age{font-size:12px;opacity:0.45;flex-shrink:0;white-space:nowrap;}'
        + '.muse-mh-badge{font-size:10.5px;line-height:1.2;padding:2px 6px;border-radius:999px;background:rgba(239,68,68,0.16);color:#F87171;border:1px solid rgba(239,68,68,0.32);flex-shrink:0;white-space:nowrap;}'
        + '.muse-mh-sep{height:1px;margin:6px 8px 4px 8px;background:rgba(128,128,128,0.14);}';
      (document.head || document.documentElement).appendChild(ds);
    }
    var box = existing;
    if (!box) {
      box = document.createElement('div');
      box.id = '__muse_merged_history__';
    }
    if (box.parentNode !== host) {
      if (found.isNativeList) host.appendChild(box);
      else if (toolbar && toolbar.nextSibling) host.insertBefore(box, toolbar.nextSibling);
      else host.appendChild(box);
    }
    box.innerHTML = '';
    function makeRow(it) {
      var btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'muse-mh-row' + (it.unavailable ? ' muse-mh-unavail' : (it.active ? ' muse-mh-active' : ''));
      btn.title = it.title + (it.acct ? (' · ' + it.acct) : '') + (it.unavailable && it.unavailableTag ? (' (' + it.unavailableTag + ')') : '');
      var spT = document.createElement('span');
      spT.className = 'muse-mh-title';
      spT.textContent = it.title;
      btn.appendChild(spT);
      if (it.unavailable) {
        var spB = document.createElement('span');
        spB.className = 'muse-mh-badge';
        spB.textContent = it.unavailableTag || '不可用';
        btn.appendChild(spB);
        btn.addEventListener('click', function(ev){
          ev.preventDefault();
          ev.stopPropagation();
          closeNativeDrawerIfOpen();
          emit({ type: 'OPEN_UNAVAILABLE_THREAD', threadId: it.id || '', accountId: it.accountId, url: it.url, title: it.title, detail: it.unavailableReason || '', acct: it.acct || '' });
        });
      } else {
        if (it.age) {
          var spA = document.createElement('span');
          spA.className = 'muse-mh-age';
          spA.textContent = it.age;
          btn.appendChild(spA);
        }
        btn.addEventListener('click', function(ev){
          ev.preventDefault();
          ev.stopPropagation();
          if (it.accountId !== ACCT_ID) closeNativeDrawerIfOpen();
          emit({ type: 'OPEN_THREAD', accountId: it.accountId, url: it.url });
        });
      }
      return btn;
    }
    for (var i = 0; i < avail.length; i++) box.appendChild(makeRow(avail[i]));
    if (unavail.length > 0) {
      if (avail.length > 0) {
        var sep = document.createElement('div');
        sep.className = 'muse-mh-sep';
        box.appendChild(sep);
      }
      for (var u = 0; u < unavail.length; u++) box.appendChild(makeRow(unavail[u]));
    }
    return true;
  }

  function syncCurrentThreadTitle() {
    if (!active) return;
    var p = location.pathname || '';
    if (!/^\/thread\/[0-9a-f-]{8,}/i.test(p)) return;
    var trig = document.querySelector('[data-testid="hatch-chat-switcher-trigger"]');
    var raw = '';
    if (trig) {
      raw = (trig.innerText || trig.textContent || '').replace(/打开聊天和旁聊|努力工作中/g, '').replace(/\s+/g, ' ').trim();
    }
    if (!raw || raw === '聊天' || raw === 'Muse') {
      var u0 = document.querySelector('[data-message-item="true"][data-message-role="user"]');
      if (u0) raw = (u0.innerText || '').replace(/^(你|You)\s*[:：]\s*/, '').replace(/\s+/g, ' ').trim();
    }
    if (!raw || raw.length < 2) return;
    raw = raw.slice(0, 48);
    var sig = p + '|' + raw;
    if (sig !== lastTitleSig) {
      lastTitleSig = sig;
      emit({ type: 'THREAD_TITLE', url: location.origin + p, title: raw });
    }
  }

  function scrapeHistory() {
    if (!active || paused || document.hidden) return;
    ensureSideChatSwitcher();
    syncCurrentThreadTitle();
    renderMergedHistoryInsideDrawer();
    try {
      var links = document.querySelectorAll('a[href*="/thread/"], a[href*="/chat/"], a[href*="/space"]');
      var items = [];
      var seen = {};
      for (var i = 0; i < links.length && items.length < 25; i++) {
        var a = links[i];
        if (a.closest && a.closest('#__muse_merged_history__, nav[aria-label="主导航"]')) continue;
        var href = a.href || '';
        if (!href || seen[href]) continue;
        var u;
        try { u = new URL(href); } catch (e) { continue; }
        if (u.pathname === '/' || u.pathname === '/thread/new') continue;
        var title = (a.textContent || a.getAttribute('title') || '').replace(/\s+/g, ' ').trim();
        if (!title) continue;
        seen[href] = true;
        items.push({ url: u.origin + u.pathname, title: title.slice(0, 70) });
      }
      var sig = JSON.stringify(items);
      if (items.length > 0 && sig !== lastHistorySig) {
        lastHistorySig = sig;
        emit({ type: 'HISTORY_SYNC', items: items });
      }
    } catch (e) {}
  }

  function checkNodeForQuota(node) {
    if (!node || node.nodeType !== 1) return;
    if (node.closest && node.closest('#__muse_stitched_history__, #__muse_merged_history__')) return;
    var inMsg = !!(node.closest && node.closest('[data-message-item="true"]'));
    var text = (node.textContent || '').replace(/\s+/g, ' ').trim();
    if (text.length >= 3 && text.length <= 280) {
      var role = (node.getAttribute('role') || '').toLowerCase();
      var cls = (node.className && typeof node.className === 'string') ? node.className.toLowerCase() : '';
      var isDestructive = (cls.indexOf('destructive') !== -1 || cls.indexOf('status') !== -1);
      var isNotice = (role === 'alert' || role === 'status' || cls.indexOf('toast') !== -1 || cls.indexOf('error') !== -1 || cls.indexOf('banner') !== -1 || cls.indexOf('modal') !== -1 || cls.indexOf('dialog') !== -1 || cls.indexOf('limit') !== -1 || isDestructive);
      if (!inMsg && (RE_OOC_CHIP.test(text) || (isNotice && RE_QUOTA.test(text)))) {
        emitQuota(text);
        return;
      } else if (!inMsg && isNotice && RE_MISSING.test(text) && /^\/thread\/[0-9a-f-]{8,}/i.test(location.pathname || '') && location.pathname !== lastMissingPath) {
        lastMissingPath = location.pathname;
        emit({ type: 'THREAD_UNAVAILABLE', url: location.origin + location.pathname, detail: 'thread_missing' });
        return;
      }
    }
    try {
      var oocLinks = node.querySelectorAll ? node.querySelectorAll('a[href*="subscriptions.topup"], a[href*="subscriptions.upgrade"], .text-text-destructive') : [];
      for (var k = 0; k < oocLinks.length; k++) {
        var el = oocLinks[k];
        if (el.closest && el.closest('#__muse_stitched_history__, #__muse_merged_history__')) continue;
        var et = (el.textContent || '').replace(/\s+/g, ' ').trim();
        if (el.tagName === 'A' || RE_OOC_CHIP.test(et) || RE_QUOTA.test(et)) {
          emitQuota(et || 'out_of_credits');
          return;
        }
      }
    } catch (e) {}
  }

  function onVis() {
    if (active && !paused && !document.hidden) {
      setTimeout(scrapeHistory, 150);
      setTimeout(function(){ probeQuota(false); }, 400);
    }
  }
  document.addEventListener('click', onClickCapture, true);
  document.addEventListener('keydown', onKeyDownCapture, true);
  document.addEventListener('visibilitychange', onVis);

  try {
    if (typeof window.fetch === 'function' && !window.fetch.__musePoolWrapped) {
      origFetch = window.fetch;
      var wrapped = function () {
        return origFetch.apply(this, arguments).then(function (resp) {
          try {
            if (active && resp) {
              if (resp.status === 429 || resp.status === 402) {
                emitQuota('HTTP ' + resp.status);
              } else if (resp.ok) {
                var ct = (resp.headers && resp.headers.get && resp.headers.get('content-type')) || '';
                if (ct.indexOf('text/x-component') !== -1) {
                  resp.clone().text().then(function(tx){
                    if (tx && tx.indexOf('"subscription"') !== -1) parseAndEmitSubscriptionText(tx);
                  }).catch(function(){});
                }
              }
            }
          } catch (e) {}
          return resp;
        });
      };
      wrapped.__musePoolWrapped = true;
      window.fetch = wrapped;
    }
  } catch (e) {}

  try {
    domObserver = new MutationObserver(function (muts) {
      if (!active || paused || document.hidden) return;
      var needDrawer = false;
      var needHeader = false;
      var sawAsst = false;
      for (var i = 0; i < muts.length; i++) {
        var added = muts[i].addedNodes;
        for (var j = 0; j < added.length; j++) {
          var n = added[j];
          checkNodeForQuota(n);
          if (n && n.nodeType === 1) {
            if ((n.getAttribute && n.getAttribute('data-testid') === 'hatch-chat-search-toolbar') || (n.querySelector && n.querySelector('[data-testid="hatch-chat-search-toolbar"]'))) {
              needDrawer = true;
            }
            if ((n.getAttribute && (n.getAttribute('data-testid') === 'hatch-chat-leading-controls' || n.getAttribute('data-testid') === 'hatch-chat-switcher-trigger')) || (n.querySelector && n.querySelector('[data-testid="hatch-chat-leading-controls"], [data-testid="hatch-chat-switcher-trigger"]'))) {
              needHeader = true;
            }
            if ((n.getAttribute && n.getAttribute('data-message-role') === 'assistant') || (n.querySelector && n.querySelector('[data-message-role="assistant"]'))) {
              sawAsst = true;
            }
          }
        }
      }
      if (needHeader) setTimeout(ensureSideChatSwitcher, 40);
      if (needDrawer) setTimeout(renderMergedHistoryInsideDrawer, 60);
      if (sawAsst && Date.now() - lastTurnProbeAt > 12000) {
        lastTurnProbeAt = Date.now();
        setTimeout(function(){ probeQuota(true); }, 2600);
      }
    });
    if (document.body) domObserver.observe(document.body, { childList: true, subtree: true });
  } catch (e) {}

  pollTimer = setInterval(scrapeHistory, 6000);
  quotaTimer = setInterval(function(){ probeQuota(false); }, 90000);
  setTimeout(ensureSideChatSwitcher, 180);
  setTimeout(scrapeHistory, 900);
  setTimeout(function(){ probeQuota(true); }, 1200);

  window.__musePoolBridge = {
    version: VER,
    poolId: POOL_ID,
    poolName: POOL_NAME,
    accountId: ACCT_ID,
    _mergedItems: mergedItems,
    _mergedHeader: mergedHeader,
    _quotaGuard: quotaGuard,
    emit: emit,
    scrapeHistory: scrapeHistory,
    probeQuota: probeQuota,
    triggerSendNow: triggerSendNow,
    onQuotaSignal: function (sig) {
      if (active) emitQuota(sig || 'ws:out_of_credits');
    },
    setQuotaGuard: function (mode) {
      quotaGuard = (mode && typeof mode === 'string') ? mode : 'allow';
      this._quotaGuard = quotaGuard;
    },
    setPaused: function (p) {
      paused = !!p;
      if (paused) {
        closeNativeDrawerIfOpen();
      } else if (!document.hidden) {
        if (closeDrawerOnResume) { closeDrawerOnResume = false; closeNativeDrawerIfOpen(); }
        setTimeout(ensureSideChatSwitcher, 80);
        setTimeout(scrapeHistory, 120);
        setTimeout(function(){ probeQuota(false); }, 350);
      }
    },
    setMergedThreads: function (items, header) {
      mergedItems = items || [];
      mergedHeader = header || '';
      this._mergedItems = mergedItems;
      this._mergedHeader = mergedHeader;
      renderMergedHistoryInsideDrawer();
    },
    stop: function () {
      active = false;
      document.removeEventListener('click', onClickCapture, true);
      document.removeEventListener('keydown', onKeyDownCapture, true);
      document.removeEventListener('visibilitychange', onVis);
      if (pollTimer) { clearInterval(pollTimer); pollTimer = null; }
      if (quotaTimer) { clearInterval(quotaTimer); quotaTimer = null; }
      if (autoOpenTimer) { clearInterval(autoOpenTimer); autoOpenTimer = null; }
      if (domObserver) { try { domObserver.disconnect(); } catch (e) {} domObserver = null; }
      try {
        var mh = document.getElementById('__muse_merged_history__');
        if (mh && mh.parentNode) mh.parentNode.removeChild(mh);
        var db = document.getElementById('__muse_draft_switcher__');
        if (db && db.parentNode) db.parentNode.removeChild(db);
      } catch (e) {}
    }
  };
  if (window.__musePendingQuotaSignal && (Date.now() - window.__musePendingQuotaSignal.at) < 15000) {
    var ps = window.__musePendingQuotaSignal.sig;
    window.__musePendingQuotaSignal = null;
    emitQuota(ps);
  }
})();
""";
    }

    public static string BuildInjectMergedHistoryScript(
        string poolName,
        IReadOnlyList<MergedPoolThread> threads,
        string? activeChatUrl,
        bool chinese,
        IReadOnlyDictionary<long, string>? accountNames = null,
        IReadOnlySet<long>? activeMemberIds = null,
        IReadOnlyDictionary<long, bool>? memberLoggedMap = null)
    {
        var hasReal = threads.Any(t => !t.ChatUrl.EndsWith("/thread/new", StringComparison.OrdinalIgnoreCase));
        var filtered = hasReal
            ? threads.Where(t => !t.ChatUrl.EndsWith("/thread/new", StringComparison.OrdinalIgnoreCase))
            : threads;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var items = filtered.Take(30).Select(t =>
        {
            var effReason = ResolveEffectiveUnavailableReason(t, activeMemberIds, memberLoggedMap);
            var unavail = effReason.Length > 0;
            var acct = accountNames != null && accountNames.TryGetValue(t.AccountId, out var name) && !string.IsNullOrEmpty(name)
                ? name
                : (t.AccountNameSnapshot ?? "");
            return new
            {
                id = t.Id,
                title = t.Title,
                url = t.ChatUrl,
                accountId = t.AccountId,
                acct,
                age = FormatRelativeAge(t.UpdatedAtMs, nowMs),
                active = !unavail && !string.IsNullOrWhiteSpace(activeChatUrl)
                    && string.Equals(t.ChatUrl, activeChatUrl, StringComparison.OrdinalIgnoreCase),
                unavailable = unavail,
                unavailableReason = effReason,
                unavailableTag = UnavailableBadgeLabel(effReason, chinese),
            };
        }).ToList();
        var itemsJson = JsonSerializer.Serialize(items);
        var headerText = JsonSerializer.Serialize(poolName ?? "");
        return $$"""
(function(){
  try {
    if (window.__musePoolBridge && window.__musePoolBridge.setMergedThreads) {
      window.__musePoolBridge.setMergedThreads({{itemsJson}}, {{headerText}});
      return '1';
    }
    return '0';
  } catch (e) { return '0'; }
})();
""";
    }

    public static string ResolveEffectiveUnavailableReason(
        MergedPoolThread t,
        IReadOnlySet<long>? activeMemberIds,
        IReadOnlyDictionary<long, bool>? memberLoggedMap)
    {
        if (t.IsUnavailable) return t.UnavailableReason;
        if (activeMemberIds != null && !activeMemberIds.Contains(t.AccountId))
            return MergedPoolStore.ReasonMemberRemoved;
        if (memberLoggedMap != null && memberLoggedMap.TryGetValue(t.AccountId, out var logged) && !logged)
            return MergedPoolStore.ReasonAccountLoggedOut;
        return "";
    }

    public static string UnavailableBadgeLabel(string? reason, bool chinese) => reason switch
    {
        MergedPoolStore.ReasonAccountDeleted => chinese ? "已删除·不可用" : "Deleted",
        MergedPoolStore.ReasonMemberRemoved => chinese ? "已移出·不可用" : "Removed",
        MergedPoolStore.ReasonAccountLoggedOut => chinese ? "未登录·不可用" : "Signed out",
        MergedPoolStore.ReasonAccountChanged => chinese ? "账号变更·不可用" : "Changed",
        "" or null => "",
        _ => chinese ? "已失效·不可用" : "Unavailable",
    };

    public static string FormatRelativeAge(long updatedAtMs, long nowMs)
    {
        if (updatedAtMs <= 0 || nowMs <= updatedAtMs) return "1m";
        var mins = Math.Max(1L, (nowMs - updatedAtMs) / 60_000L);
        if (mins < 60) return $"{mins}m";
        var hours = mins / 60;
        if (hours < 24) return $"{hours}h";
        var days = hours / 24;
        if (days < 30) return $"{days}d";
        return $"{days / 30}mo";
    }

    public static string BuildExtractHandoffSnapshotScript(string token, long maxVideoBytes, long maxImageBytes)
    {
        var jsToken = JsonSerializer.Serialize(token);
        return $$"""
(function(){
  var TOKEN = {{jsToken}};
  var MAX_VIDEO = {{maxVideoBytes}};
  var MAX_IMAGE = {{maxImageBytes}};

  function postRaw(obj) {
    obj.__musePool = true;
    obj.token = TOKEN;
    var raw = JSON.stringify(obj);
    try {
      if (window.chrome && window.chrome.webview && typeof window.chrome.webview.postMessage === 'function') {
        window.chrome.webview.postMessage(raw);
        return true;
      }
    } catch (e) {}
    try {
      if (window.MusePool && typeof window.MusePool.onPoolEvent === 'function') {
        window.MusePool.onPoolEvent(raw);
        return true;
      }
    } catch (e) {}
    return false;
  }

  function send(payload) {
    payload.type = 'HANDOFF_SNAPSHOT';
    postRaw(payload);
  }

  function u8ToB64(u8) {
    var parts = [];
    for (var i = 0; i < u8.length; i += 8192) {
      parts.push(String.fromCharCode.apply(null, u8.subarray(i, Math.min(i + 8192, u8.length))));
    }
    return btoa(parts.join(''));
  }

  var CAN_WIN_STREAM = !!(window.chrome && window.chrome.webview && typeof window.chrome.webview.postMessage === 'function');

  async function streamBlobToWindows(kind, fileName, mimeType, blob) {
    var CHUNK = 524288;
    try {
      postRaw({ type: 'MEDIA_BEGIN', kind: kind, fileName: fileName, mimeType: mimeType });
      for (var off = 0; off < blob.size; off += CHUNK) {
        var ab = await blob.slice(off, Math.min(off + CHUNK, blob.size)).arrayBuffer();
        postRaw({ type: 'MEDIA_CHUNK', data: u8ToB64(new Uint8Array(ab)) });
      }
      postRaw({ type: 'MEDIA_END', ok: true });
      return true;
    } catch (e) {
      try { postRaw({ type: 'MEDIA_END', ok: false }); } catch (x) {}
      return false;
    }
  }

  function blobToBase64(blob) {
    return new Promise(function(resolve, reject){
      var r = new FileReader();
      r.onloadend = function(){ resolve(String(r.result || '')); };
      r.onerror = reject;
      r.readAsDataURL(blob);
    });
  }

  function isCanvasNearlyBlack(c) {
    try {
      var d = c.getContext('2d').getImageData(0, 0, c.width, c.height).data;
      var sum = 0, cnt = 0;
      var step = Math.max(4, Math.floor(d.length / 400)) * 4;
      for (var i = 0; i < d.length; i += step) { sum += (d[i] + d[i+1] + d[i+2]) / 3; cnt++; }
      return cnt > 0 && (sum / cnt) < 10;
    } catch (e) { return false; }
  }

  function captureThumb(el, maxSide) {
    try {
      var w = el.videoWidth || el.naturalWidth || el.clientWidth || 0;
      var h = el.videoHeight || el.naturalHeight || el.clientHeight || 0;
      if (w < 48 || h < 48) return null;
      var sc = Math.min(1, (maxSide || 320) / Math.max(w, h));
      var c = document.createElement('canvas');
      c.width = Math.max(48, Math.round(w * sc));
      c.height = Math.max(48, Math.round(h * sc));
      c.getContext('2d').drawImage(el, 0, 0, c.width, c.height);
      return { url: c.toDataURL('image/jpeg', 0.72), dark: isCanvasNearlyBlack(c) };
    } catch (e) { return null; }
  }

  function captureVideoThumbSmart(vid, vSrc) {
    return new Promise(function(resolve) {
      var r0 = captureThumb(vid, 320);
      if (r0 && !r0.dark) { resolve(r0.url); return; }
      try {
        var box = vid.closest && vid.closest('[data-message-item="true"]');
        if (box) {
          var sibImgs = box.querySelectorAll('img');
          for (var i = 0; i < sibImgs.length; i++) {
            if ((sibImgs[i].naturalWidth || 0) >= 120) {
              var rs = captureThumb(sibImgs[i], 320);
              if (rs && !rs.dark) { resolve(rs.url); return; }
            }
          }
        }
      } catch (e) {}
      if (!vSrc) { resolve(r0 ? r0.url : ''); return; }
      var done = false;
      function fin(u) {
        if (done) return;
        done = true;
        try { pv.removeAttribute('src'); pv.load(); } catch (e) {}
        resolve(u || (r0 ? r0.url : ''));
      }
      var pv = document.createElement('video');
      pv.muted = true; pv.playsInline = true; pv.preload = 'auto';
      var tm = setTimeout(function(){ fin(''); }, 750);
      pv.onloadeddata = function(){
        try {
          var d = isFinite(pv.duration) && pv.duration > 0.5 ? pv.duration : 2;
          pv.currentTime = Math.min(1.0, d * 0.25);
        } catch (e) { clearTimeout(tm); fin(''); }
      };
      pv.onseeked = function(){ clearTimeout(tm); var rs = captureThumb(pv, 320); fin(rs ? rs.url : ''); };
      pv.onerror = function(){ clearTimeout(tm); fin(''); };
      try { pv.src = vSrc; } catch (e) { clearTimeout(tm); fin(''); }
    });
  }

  function captureVideoFrame(video) {
    try {
      var w = video.videoWidth || video.clientWidth || 0;
      var h = video.videoHeight || video.clientHeight || 0;
      if (w < 64 || h < 64) return '';
      var scale = Math.min(1, 1280 / Math.max(w, h));
      var c = document.createElement('canvas');
      c.width = Math.max(64, Math.round(w * scale));
      c.height = Math.max(64, Math.round(h * scale));
      var ctx = c.getContext('2d');
      ctx.drawImage(video, 0, 0, c.width, c.height);
      return c.toDataURL('image/png');
    } catch (e) { return ''; }
  }

  function captureImgCanvas(img) {
    try {
      var w = img.naturalWidth || img.width || 0;
      var h = img.naturalHeight || img.height || 0;
      if (w < 64 || h < 64) return '';
      var c = document.createElement('canvas');
      c.width = w;
      c.height = h;
      var ctx = c.getContext('2d');
      ctx.drawImage(img, 0, 0, w, h);
      return c.toDataURL('image/png');
    } catch (e) { return ''; }
  }

  (async function(){
    var turns = [];
    var media = [];
    var stitchPreviews = [];
    var streamedCount = 0;
    var videoKeyframesOnly = false;
    var userDraft = '';
    var hasVideo = false;
    try {
      var boxes = document.querySelectorAll('textarea, [contenteditable="true"][role="textbox"], [contenteditable="true"]');
      for (var b = boxes.length - 1; b >= 0; b--) {
        var r = boxes[b].getBoundingClientRect();
        if (r && r.width > 10 && r.height > 10) {
          userDraft = (boxes[b].tagName === 'TEXTAREA' ? boxes[b].value : boxes[b].textContent) || '';
          userDraft = userDraft.trim();
          break;
        }
      }

      var stitchedNodes = document.querySelectorAll('#__muse_stitched_history__ .muse-stitch-turn');
      for (var s = 0; s < stitchedNodes.length; s++) {
        var isU = stitchedNodes[s].classList.contains('muse-stitch-user');
        var tb = stitchedNodes[s].querySelector('.muse-stitch-body');
        var st = tb ? (tb.textContent || '').trim() : '';
        if (st) turns.push({ role: isU ? 'user' : 'assistant', text: st });
      }

      var logRoot = document.querySelector('[role="log"]') || document.querySelector('.hatch-chat-scrollbar') || document.querySelector('main, [role="main"]') || document.body;
      var hatchMsgs = logRoot ? logRoot.querySelectorAll('[data-message-item="true"]') : [];
      if (hatchMsgs && hatchMsgs.length > 0) {
        for (var hi = 0; hi < hatchMsgs.length; hi++) {
          var hel = hatchMsgs[hi];
          if (hel.getAttribute('data-testid') === 'hatch-chat-typing-indicator') continue;
          var hrole = (hel.getAttribute('data-message-role') || hel.getAttribute('data-message-side') || 'assistant').toLowerCase();
          var htxt = (hel.innerText || hel.textContent || '').trim();
          if (hrole === 'user') htxt = htxt.replace(/^(你|You)\s*[:：]\s*/, '').trim();
          if (htxt.length >= 1) turns.push({ role: hrole === 'user' ? 'user' : 'assistant', text: htxt.slice(0, 2400) });
        }
      } else {
        var msgEls = logRoot ? logRoot.querySelectorAll('[data-message-author-role], article, [class*="message"]') : [];
        var seenText = {};
        for (var i = 0; i < msgEls.length; i++) {
          var el = msgEls[i];
          if (el.closest && el.closest('#__muse_stitched_history__, #__muse_merged_history__, aside, nav, header, footer')) continue;
          var text = (el.innerText || el.textContent || '').trim();
          if (text.length < 2 || seenText[text]) continue;
          seenText[text] = true;
          var attrRole = (el.getAttribute('data-message-author-role') || '').toLowerCase();
          var cls = (el.className && typeof el.className === 'string') ? el.className.toLowerCase() : '';
          var role = (attrRole === 'user' || cls.indexOf('user') !== -1) ? 'user' : 'assistant';
          turns.push({ role: role, text: text.slice(0, 2400) });
        }
      }
      if (turns.length > 10) turns = turns.slice(turns.length - 10);
      while (turns.length > 0 && turns[turns.length - 1].role === 'assistant' && /^(已用完使用额度|已用完。|Out of usage\.?)$/i.test(turns[turns.length - 1].text)) {
        turns.pop();
      }
      if (!userDraft && turns.length > 0 && turns[turns.length - 1].role === 'user') {
        userDraft = turns.pop().text.replace(/仍在发送中|发送失败/g, '').trim();
      }

      var videos = logRoot ? Array.prototype.slice.call(logRoot.querySelectorAll('video')) : [];
      for (var v = videos.length - 1; v >= 0 && !hasVideo; v--) {
        var vid = videos[v];
        if (vid.closest && vid.closest('#__muse_stitched_history__')) continue;
        var vSrc = vid.currentSrc || vid.src || (vid.querySelector('source') ? vid.querySelector('source').src : '');
        var vThumb = await captureVideoThumbSmart(vid, vSrc);
        if (vThumb) stitchPreviews.push(vThumb);
        var fetchedVideo = false;
        if (vSrc && (vSrc.indexOf('http') === 0 || vSrc.indexOf('blob:') === 0)) {
          try {
            var vr = await fetch(vSrc, { credentials: 'include' });
            if (vr.ok) {
              var vb = await vr.blob();
              if (vb.size > 0 && vb.size <= MAX_VIDEO) {
                var vm = vb.type || 'video/mp4';
                if (CAN_WIN_STREAM) {
                  if (await streamBlobToWindows('video', 'prior_video.mp4', vm, vb)) {
                    streamedCount++;
                    fetchedVideo = true;
                  }
                } else {
                  var v64 = await blobToBase64(vb);
                  media.push({ kind: 'video', fileName: 'prior_video.mp4', mimeType: vm, base64Data: v64 });
                  fetchedVideo = true;
                }
              }
            }
          } catch (e) {}
        }
        if (!fetchedVideo) {
          var kf = captureVideoFrame(vid);
          if (kf) {
            videoKeyframesOnly = true;
            media.push({ kind: 'video_keyframe', fileName: 'prior_video_frame.png', mimeType: 'image/png', base64Data: kf });
            fetchedVideo = true;
          }
        }
        if (fetchedVideo) hasVideo = true;
      }

      if (!hasVideo) {
        var imgs = logRoot ? Array.prototype.slice.call(logRoot.querySelectorAll('img')) : [];
        var imgCount = 0;
        for (var k = imgs.length - 1; k >= 0 && imgCount < 2; k--) {
          var im = imgs[k];
          if (im.closest && im.closest('#__muse_stitched_history__, aside, nav, header')) continue;
          var nw = im.naturalWidth || im.width || 0;
          var nh = im.naturalHeight || im.height || 0;
          if (nw < 128 || nh < 128) continue;
          var iSrc = im.currentSrc || im.src || '';
          if (!iSrc || iSrc.indexOf('/images/hatch/') !== -1) continue;
          var iThumb = captureThumb(im, 320);
          if (iThumb && iThumb.url && stitchPreviews.length < 2) stitchPreviews.push(iThumb.url);
          var got = false;
          try {
            if (iSrc.indexOf('data:image/') === 0) {
              media.push({ kind: 'image', fileName: 'prior_image_' + (imgCount + 1) + '.png', mimeType: 'image/png', base64Data: iSrc });
              got = true;
            } else {
              var ir = await fetch(iSrc, { credentials: 'include' });
              if (ir.ok) {
                var ib = await ir.blob();
                if (ib.size > 0 && ib.size <= MAX_IMAGE) {
                  var imMime = ib.type || 'image/png';
                  if (CAN_WIN_STREAM) {
                    if (await streamBlobToWindows('image', 'prior_image_' + (imgCount + 1) + '.png', imMime, ib)) {
                      streamedCount++;
                      got = true;
                    }
                  } else {
                    var i64 = await blobToBase64(ib);
                    media.push({ kind: 'image', fileName: 'prior_image_' + (imgCount + 1) + '.png', mimeType: imMime, base64Data: i64 });
                    got = true;
                  }
                }
              }
            }
          } catch (e) {}
          if (!got) {
            var fb = captureImgCanvas(im);
            if (fb) {
              media.push({ kind: 'image', fileName: 'prior_image_' + (imgCount + 1) + '.png', mimeType: 'image/png', base64Data: fb });
              got = true;
            }
          }
          if (got) imgCount++;
        }
      }
    } catch (e) {}

    send({
      url: location.href,
      userDraft: userDraft,
      videoUsedKeyframesOnly: videoKeyframesOnly,
      streamedCount: streamedCount,
      turns: turns,
      media: media,
      stitchPreviews: stitchPreviews
    });
  })();
})();
""";
    }

    public static string BuildStitchHistoryScript(string stitchedInnerHtml, bool isDark)
    {
        var jsHtml = JsonSerializer.Serialize(stitchedInnerHtml ?? "");
        var asstBg = isDark ? "rgb(31, 31, 32)" : "rgb(242, 243, 245)";
        var asstColor = isDark ? "rgb(255, 255, 255)" : "rgb(24, 24, 27)";
        var mutedColor = isDark ? "rgba(255, 255, 255, 0.45)" : "rgba(0, 0, 0, 0.45)";
        var lineColor = isDark ? "rgba(255, 255, 255, 0.12)" : "rgba(0, 0, 0, 0.10)";

        return $$"""
(function(){
  try {
    var INNER = {{jsHtml}};
    if (!INNER) return '0';
    var styleId = '__muse_stitch_style__';
    if (!document.getElementById(styleId)) {
      var st = document.createElement('style');
      st.id = styleId;
      st.textContent =
        '#__muse_stitched_history__{margin:68px auto 12px auto;width:100%;max-width:740px;padding:0 16px;display:flex;flex-direction:column;gap:10px;box-sizing:border-box;font-family:inherit;}'
        + '[role="log"] #__muse_stitched_history__{padding:0;}'
        + '@media(max-width:767px){#__muse_stitched_history__{margin-top:114px;} }'
        + '.muse-stitch-turn{font-size:16px;line-height:1.5;word-break:break-word;box-sizing:border-box;}'
        + '.muse-stitch-user{align-self:flex-end;max-width:78%;padding:11px 15px;border-radius:22px 6px 22px 22px;background:rgb(0,116,232);color:#FFFFFF;}'
        + '.muse-stitch-assistant{align-self:flex-start;max-width:86%;padding:11px 15px;border-radius:22px 22px 22px 6px;background:{{asstBg}};color:{{asstColor}};}'
        + '.muse-stitch-body{word-break:break-word;white-space:normal;}'
        + '.muse-stitch-media{align-self:flex-start;display:flex;gap:8px;flex-wrap:wrap;margin:2px 0;}'
        + '.muse-stitch-thumb{max-height:160px;max-width:240px;border-radius:16px;object-fit:cover;display:block;}'
        + '.muse-stitch-divider{display:flex;align-items:center;gap:10px;margin:8px 0 4px 0;font-size:11.5px;color:{{mutedColor}};}'
        + '.muse-stitch-divider::before,.muse-stitch-divider::after{content:"";flex:1;height:1px;background:{{lineColor}};}';
      (document.head || document.documentElement).appendChild(st);
    }

    function mount() {
      var target = document.querySelector('[role="log"]');
      if (!target) {
        var sc = document.querySelector('.hatch-chat-scrollbar');
        target = sc ? (sc.firstElementChild || sc) : null;
      }
      if (!target) target = document.querySelector('main, [role="main"]') || document.body;
      if (!target) return false;
      var box = document.getElementById('__muse_stitched_history__');
      if (!box) {
        box = document.createElement('div');
        box.id = '__muse_stitched_history__';
      }
      box.innerHTML = INNER;
      if (box.parentNode !== target) {
        target.insertBefore(box, target.firstChild);
      }
      return true;
    }

    mount();
    var obs = new MutationObserver(function(){
      if (!document.getElementById('__muse_stitched_history__')) mount();
    });
    if (document.body) obs.observe(document.body, { childList: true, subtree: true });
    setTimeout(function(){ try { obs.disconnect(); } catch (e) {} }, 20000);
    return '1';
  } catch (e) { return '0'; }
})();
""";
    }

    public static ParsedPoolEvent? ParsePoolEvent(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson) || !rawJson.Contains("__musePool", StringComparison.Ordinal))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("__musePool", out var flag) || flag.ValueKind != JsonValueKind.True)
                return null;
            var type = root.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String
                ? tEl.GetString() ?? "" : "";
            if (type.Length == 0) return null;

            var ev = new ParsedPoolEvent
            {
                Type = type,
                Detail = ReadStr(root, "detail"),
                Token = ReadStr(root, "token"),
                Title = ReadStr(root, "title"),
                ThreadId = ReadStr(root, "threadId"),
                Acct = ReadStr(root, "acct"),
                AccountId = root.TryGetProperty("accountId", out var aEl) && aEl.TryGetInt64(out var aid) ? aid : 0,
                Url = ReadStr(root, "url"),
                UserDraft = ReadStr(root, "userDraft"),
                VideoUsedKeyframesOnly = root.TryGetProperty("videoUsedKeyframesOnly", out var vkEl) && vkEl.ValueKind == JsonValueKind.True,
                Kind = ReadStr(root, "kind"),
                FileName = ReadStr(root, "fileName"),
                MimeType = ReadStr(root, "mimeType"),
                ChunkData = ReadStr(root, "data"),
                ChunkOk = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True,
                StreamedCount = root.TryGetProperty("streamedCount", out var scEl) && scEl.TryGetInt32(out var scVal) ? scVal : 0,
                WeeklyPercentUsed = root.TryGetProperty("weeklyPercentUsed", out var wpEl) && wpEl.TryGetInt32(out var wpVal) ? wpVal : -1,
                WeeklyQuotaStatus = ReadStr(root, "weeklyQuotaStatus"),
                WeeklyResetAtMs = root.TryGetProperty("weeklyResetAtMs", out var wrEl) && wrEl.TryGetInt64(out var wrVal) ? wrVal : 0,
                TopupBalance = root.TryGetProperty("topupBalance", out var tbEl) && tbEl.TryGetInt64(out var tbVal) ? tbVal : -1,
                TopupTotal = root.TryGetProperty("topupTotal", out var ttEl) && ttEl.TryGetInt64(out var ttVal) ? ttVal : -1,
                UsageLabel = ReadStr(root, "usageLabel"),
                TopupLabel = ReadStr(root, "topupLabel"),
            };

            if (root.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in itemsEl.EnumerateArray())
                {
                    var u = ReadStr(it, "url");
                    var title = ReadStr(it, "title");
                    if (u.Length > 0 && title.Length > 0) ev.HistoryItems.Add((u, title));
                }
            }
            if (root.TryGetProperty("turns", out var turnsEl) && turnsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in turnsEl.EnumerateArray())
                {
                    var role = ReadStr(it, "role");
                    var text = ReadStr(it, "text");
                    if (text.Length > 0) ev.Turns.Add(new HandoffTurn(role.Length > 0 ? role : "assistant", text));
                }
            }
            if (root.TryGetProperty("media", out var mediaEl) && mediaEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in mediaEl.EnumerateArray())
                {
                    var b64 = ReadStr(it, "base64Data");
                    if (b64.Length == 0) continue;
                    ev.Media.Add(new ExtractedMediaPayload(
                        ReadStr(it, "kind"),
                        ReadStr(it, "fileName"),
                        ReadStr(it, "mimeType"),
                        b64));
                }
            }
            if (root.TryGetProperty("stitchPreviews", out var prevEl) && prevEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in prevEl.EnumerateArray())
                {
                    if (it.ValueKind == JsonValueKind.String)
                    {
                        var s = it.GetString() ?? "";
                        if (s.Length > 0 && ev.StitchPreviews.Count < 3) ev.StitchPreviews.Add(s);
                    }
                }
            }
            return ev;
        }
        catch
        {
            return null;
        }
    }

    private static string ReadStr(JsonElement obj, string prop)
        => obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : "";
}
