using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MuseLauncher.Core;

/// <summary>凭据加解密抽象：Windows 生产端由 DPAPI (CurrentUser) 实现，单元测试使用可验证内存实现。</summary>
public interface ISecretProtector
{
    string? Protect(string plainText);
    string? Unprotect(string protectedText);
}

/// <summary>
/// 每账号 Jarvis 会话凭据与自动捕获存储（镜像 Android JarvisSessionStore.java）：
/// - VM_JWT、Noise auth_token、notary_token 全部经 ISecretProtector（Windows DPAPI CurrentUser）加密落盘；
/// - 严格主机白名单：自动捕获仅接受受信任域，VM 身份写入严格排除 *usercontent.com 预览沙箱域并校验 vm_id 正则；
/// - 注入脚本首行强验 muse.ai 顶层框架、排除 SSE 与超大响应体、经 chrome.webview.addEventListener('message') 接收回传状态。
/// </summary>
public sealed class JarvisSessionStore
{
    private const int MaxTraceEntries = 80;
    private static readonly Regex DevVmHostRegex = new(
        @"^(?:[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}|[0-9a-fA-F]{32})\.(?:test-only\.)?metaaivm\.com$",
        RegexOptions.Compiled);
    private static readonly Regex ValidVmIdRegex = new(@"^[0-9a-fA-F-]{8,64}$", RegexOptions.Compiled);
    private static readonly Regex QueryTokenRedactRegex = new(
        @"(?i)([?&](?:token|jwt|access_token|auth|vm_jwt|auth_token|vm_auth_token|notary_token|key)=)([^&#]+)",
        RegexOptions.Compiled);

    public sealed record Credentials(
        string BaseUrl,
        string Jwt,
        string LastDir,
        string VmHost = "",
        string VmId = "",
        string NoiseToken = "",
        string NotaryToken = "")
    {
        public bool HasBaseUrl => !string.IsNullOrEmpty(BaseUrl);
        public bool HasValidBaseUrl => JarvisFsClient.IsValidFsBaseUrl(BaseUrl);
        public bool IsReady => HasValidBaseUrl && !string.IsNullOrEmpty(Jwt);
        public bool HasNativeNoise => !string.IsNullOrEmpty(VmId) && (!string.IsNullOrEmpty(NoiseToken) || !string.IsNullOrEmpty(Jwt));
        public string EffectiveNoiseJwt => !string.IsNullOrEmpty(NoiseToken) ? NoiseToken : Jwt;
    }

    private sealed class PersistedAccountState
    {
        public string BaseUrl { get; set; } = "";
        public string LastDir { get; set; } = "workspace/user/files";
        public string VmHost { get; set; } = "";
        public string VmId { get; set; } = "";
        public string JwtEnc { get; set; } = "";
        public string NoiseTokenEnc { get; set; } = "";
        public string NotaryTokenEnc { get; set; } = "";
    }

    private readonly string storageDir;
    private readonly ISecretProtector protector;
    private readonly object ioLock = new();
    private readonly ConcurrentDictionary<long, Credentials> cache = new();
    private readonly ConcurrentDictionary<long, Queue<string>> traces = new();

    public JarvisSessionStore(string storageDirectory, ISecretProtector protector)
    {
        ArgumentNullException.ThrowIfNull(protector);
        storageDir = storageDirectory;
        this.protector = protector;
    }

    // ------------------- 主机白名单与解析工具（纯静态，便于单测） ------------------- //

    public static bool IsAllowedAutoCaptureHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var h = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (h.Length == 0) return false;
        return h == "muse.ai" || h.EndsWith(".muse.ai", StringComparison.Ordinal)
            || h == "meta.ai" || h.EndsWith(".meta.ai", StringComparison.Ordinal)
            || h == "metaaivm.com" || h.EndsWith(".metaaivm.com", StringComparison.Ordinal)
            || h == "metaaiusercontent.com" || h.EndsWith(".metaaiusercontent.com", StringComparison.Ordinal)
            || h == "ecto1usercontent.com" || h.EndsWith(".ecto1usercontent.com", StringComparison.Ordinal);
    }

    /// <summary>允许写入 VM 身份（vm_id / auth_token / notary_token）的主机白名单（严格排除 *usercontent.com 预览域）。</summary>
    public static bool IsAllowedVmIdentityHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var h = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (h.Length == 0) return false;
        return h == "muse.ai" || h.EndsWith(".muse.ai", StringComparison.Ordinal)
            || h == "meta.ai" || h.EndsWith(".meta.ai", StringComparison.Ordinal)
            || h == "metaaivm.com" || h.EndsWith(".metaaivm.com", StringComparison.Ordinal);
    }

    public static bool IsValidVmId(string? vmId)
        => !string.IsNullOrWhiteSpace(vmId) && ValidVmIdRegex.IsMatch(vmId.Trim());

    public static string? ExtractBaseUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var s = url.Trim();
        if (s.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
        {
            var derived = JarvisFsClient.JarvisHttpBaseUrl(s);
            return derived != null && JarvisFsClient.IsValidFsBaseUrl(derived) ? derived : null;
        }
        if (!s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return null;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var u) || string.IsNullOrWhiteSpace(u.Host))
            return null;
        if (JarvisFsClient.IsDisallowedFsBaseHost(u.Host))
            return null;

        var path = u.AbsolutePath ?? "";
        var fsIdx = path.IndexOf("/fs/", StringComparison.Ordinal);
        if (fsIdx >= 0)
        {
            var prefix = path[..(fsIdx + 1)];
            var authority = u.IsDefaultPort ? u.Host : $"{u.Host}:{u.Port}";
            return $"https://{authority}{prefix}";
        }
        if (u.Host.EndsWith(".metaaivm.com", StringComparison.OrdinalIgnoreCase)
            || u.Host.Equals("metaaivm.com", StringComparison.OrdinalIgnoreCase))
        {
            var authority = u.IsDefaultPort ? u.Host : $"{u.Host}:{u.Port}";
            return $"https://{authority}/";
        }
        return null;
    }

    public static string? ExtractAutoCaptureBaseUrl(string? url)
    {
        var candidate = ExtractBaseUrl(url);
        if (candidate == null) return null;
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var u)) return null;
        return IsAllowedAutoCaptureHost(u.Host) ? candidate : null;
    }

    public static string? ExtractBearerJwt(string? authHeader)
    {
        if (string.IsNullOrWhiteSpace(authHeader)) return null;
        var s = authHeader.Trim();
        if (s.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            s = s[7..].Trim();
        else if (s.Contains(' '))
            return null;
        return s.Length >= 16 && s.StartsWith("eyJ", StringComparison.Ordinal) ? s : null;
    }

    public static string? ExtractQueryToken(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var q = url.IndexOf('?');
        if (q < 0) return null;
        var query = url[(q + 1)..];
        var hash = query.IndexOf('#');
        if (hash >= 0) query = query[..hash];
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            var k = pair[..eq].ToLowerInvariant();
            if (k is "token" or "jwt" or "access_token" or "auth" or "vm_jwt" or "auth_token" or "vm_auth_token")
            {
                var v = Uri.UnescapeDataString(pair[(eq + 1)..]).Trim();
                if (v.Length >= 16 && v.StartsWith("eyJ", StringComparison.Ordinal))
                    return v;
            }
        }
        return null;
    }

    public static string RedactUrlQuery(string? url)
    {
        if (string.IsNullOrEmpty(url)) return "";
        return QueryTokenRedactRegex.Replace(url, "$1<redacted>");
    }

    // ------------------- 持久化读写 ------------------- //

    private string AccountFilePath(long accountId) => Path.Combine(storageDir, $"jarvis_acct_{accountId}.json");

    public Credentials Load(long accountId)
    {
        if (accountId <= 0) return new Credentials("", "", "workspace/user/files");
        if (cache.TryGetValue(accountId, out var hit)) return hit;

        lock (ioLock)
        {
            if (cache.TryGetValue(accountId, out hit)) return hit;
            var path = AccountFilePath(accountId);
            Credentials loaded;
            if (!File.Exists(path))
            {
                loaded = new Credentials("", "", "workspace/user/files");
            }
            else
            {
                try
                {
                    var raw = File.ReadAllText(path, Encoding.UTF8);
                    var st = JsonSerializer.Deserialize<PersistedAccountState>(raw) ?? new PersistedAccountState();
                    var jwt = string.IsNullOrEmpty(st.JwtEnc) ? "" : (protector.Unprotect(st.JwtEnc) ?? "");
                    var noiseTok = string.IsNullOrEmpty(st.NoiseTokenEnc) ? "" : (protector.Unprotect(st.NoiseTokenEnc) ?? "");
                    var notary = string.IsNullOrEmpty(st.NotaryTokenEnc) ? "" : (protector.Unprotect(st.NotaryTokenEnc) ?? "");
                    var dir = string.IsNullOrWhiteSpace(st.LastDir) ? "workspace/user/files" : st.LastDir.Trim();
                    loaded = new Credentials(st.BaseUrl ?? "", jwt, dir, st.VmHost ?? "", st.VmId ?? "", noiseTok, notary);
                }
                catch
                {
                    loaded = new Credentials("", "", "workspace/user/files");
                }
            }
            cache[accountId] = loaded;
            return loaded;
        }
    }

    public void SaveManual(long accountId, string? baseUrl, string? jwt, string? lastDir = null)
    {
        if (accountId <= 0) return;
        var cur = Load(accountId);
        var nextBase = string.IsNullOrWhiteSpace(baseUrl) ? cur.BaseUrl : (JarvisFsClient.NormalizeBaseUrl(baseUrl) ?? baseUrl.Trim());
        var nextJwt = jwt == null ? cur.Jwt : jwt.Trim();
        var nextDir = string.IsNullOrWhiteSpace(lastDir) ? cur.LastDir : lastDir.Trim();
        Persist(accountId, cur with { BaseUrl = nextBase, Jwt = nextJwt, LastDir = nextDir });
    }

    public void SaveLastDir(long accountId, string? dir)
    {
        if (accountId <= 0 || string.IsNullOrWhiteSpace(dir)) return;
        var cur = Load(accountId);
        if (string.Equals(cur.LastDir, dir.Trim(), StringComparison.Ordinal)) return;
        Persist(accountId, cur with { LastDir = dir.Trim() });
    }

    public void Clear(long accountId)
    {
        if (accountId <= 0) return;
        cache.TryRemove(accountId, out _);
        traces.TryRemove(accountId, out _);
        lock (ioLock)
        {
            var path = AccountFilePath(accountId);
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    public string BuildSavedStateJson(long accountId)
    {
        var c = Load(accountId);
        if (!c.HasValidBaseUrl && string.IsNullOrEmpty(c.Jwt))
            return "{}";
        return JsonSerializer.Serialize(new
        {
            baseUrl = c.HasValidBaseUrl ? c.BaseUrl : "",
            jwt = c.Jwt,
            lastDir = c.LastDir,
        });
    }

    public void CaptureFromNativeRequest(long accountId, string? url, IReadOnlyDictionary<string, string>? headers)
    {
        if (accountId <= 0 || string.IsNullOrWhiteSpace(url)) return;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || !IsAllowedAutoCaptureHost(u.Host))
            return;

        CaptureVmIdentity(accountId, url);
        var baseUrl = ExtractAutoCaptureBaseUrl(url);
        string? jwt = ExtractQueryToken(url);
        if (headers != null && jwt == null)
        {
            foreach (var kv in headers)
            {
                var k = kv.Key.ToLowerInvariant();
                if (k is "authorization" or "x-vm-jwt" or "x-jarvis-token" or "x-auth-token" or "x-access-token" or "x-token")
                {
                    jwt = ExtractBearerJwt(kv.Value);
                    if (jwt != null) break;
                }
            }
        }
        if (baseUrl != null || jwt != null)
        {
            UpdateCaptured(accountId, baseUrl, jwt, null, "NATIVE_REQ");
        }
    }

    public void CaptureFromJsHook(long accountId, string? url, string? auth, string? dir)
    {
        if (accountId <= 0) return;
        if (!string.IsNullOrWhiteSpace(url))
            CaptureVmIdentity(accountId, url);
        var baseUrl = ExtractAutoCaptureBaseUrl(url);
        var jwt = ExtractBearerJwt(auth) ?? ExtractQueryToken(url);
        var cleanDir = (!string.IsNullOrWhiteSpace(dir) && !dir.Contains("..", StringComparison.Ordinal))
            ? dir.Trim() : null;
        if (baseUrl != null || jwt != null || cleanDir != null)
        {
            UpdateCaptured(accountId, baseUrl, jwt, cleanDir, "JS_HOOK");
        }
    }

    internal void CaptureVmIdentity(long accountId, string? url)
    {
        if (accountId <= 0 || string.IsNullOrWhiteSpace(url)) return;
        string? vmHost = null;
        string? vmId = null;
        string? notary = null;
        string? noiseAuth = null;
        try
        {
            var clean = url.Trim();
            var qIdx = clean.IndexOf('?');
            var query = qIdx >= 0 ? clean[(qIdx + 1)..] : "";
            var hashIdx = query.IndexOf('#');
            if (hashIdx >= 0) query = query[..hashIdx];
            var basePart = qIdx >= 0 ? clean[..qIdx] : clean;
            if (basePart.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
                basePart = "https://" + basePart[6..];
            else if (basePart.StartsWith("ws://", StringComparison.OrdinalIgnoreCase))
                basePart = "http://" + basePart[5..];

            if (!Uri.TryCreate(basePart, UriKind.Absolute, out var u)) return;
            if (!IsAllowedVmIdentityHost(u.Host)) return;

            var host = u.Host.ToLowerInvariant();
            if (DevVmHostRegex.IsMatch(host))
            {
                vmHost = host;
                var dot = host.IndexOf('.');
                if (dot > 0)
                {
                    var cand = host[..dot];
                    if (IsValidVmId(cand)) vmId = cand;
                }
            }
            if (query.Length > 0)
            {
                foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = part.IndexOf('=');
                    if (eq <= 0) continue;
                    var k = part[..eq];
                    var v = Uri.UnescapeDataString(part[(eq + 1)..]).Trim();
                    if (k == "vm_id" && IsValidVmId(v)) vmId = v;
                    else if (k == "notary_token" && v.Length > 0) notary = v;
                    else if (k == "auth_token" && v.Length > 0) noiseAuth = v;
                }
            }
        }
        catch
        {
            return;
        }

        if (vmHost == null && vmId == null && notary == null && noiseAuth == null) return;
        var cur = Load(accountId);
        var nextVmId = vmId ?? cur.VmId;
        var nextVmHost = vmHost ?? (!string.IsNullOrEmpty(vmId) ? vmId.ToLowerInvariant() + ".metaaivm.com" : cur.VmHost);
        var nextNoise = noiseAuth ?? cur.NoiseToken;
        var nextNotary = notary ?? cur.NotaryToken;

        if (nextVmId == cur.VmId && nextVmHost == cur.VmHost
            && nextNoise == cur.NoiseToken && nextNotary == cur.NotaryToken)
        {
            return;
        }

        Persist(accountId, cur with
        {
            VmHost = nextVmHost,
            VmId = nextVmId,
            NoiseToken = nextNoise,
            NotaryToken = nextNotary,
        });
        RecordTrace(accountId, "VM_ID", $"vmHost={nextVmHost} vmId={nextVmId}");
    }

    private void UpdateCaptured(long accountId, string? baseUrl, string? jwt, string? dir, string sourceTag)
    {
        var cur = Load(accountId);
        var nextBase = !string.IsNullOrEmpty(baseUrl) ? baseUrl : cur.BaseUrl;
        var nextJwt = !string.IsNullOrEmpty(jwt) ? jwt : cur.Jwt;
        var nextDir = !string.IsNullOrEmpty(dir) ? dir : cur.LastDir;

        if (nextBase == cur.BaseUrl && nextJwt == cur.Jwt && nextDir == cur.LastDir)
            return;

        Persist(accountId, cur with { BaseUrl = nextBase, Jwt = nextJwt, LastDir = nextDir });
        RecordTrace(accountId, sourceTag,
            $"base={(string.IsNullOrEmpty(nextBase) ? "-" : RedactUrlQuery(nextBase))} jwt={(string.IsNullOrEmpty(nextJwt) ? "no" : "yes")}");
    }

    private void Persist(long accountId, Credentials c)
    {
        cache[accountId] = c;
        lock (ioLock)
        {
            try
            {
                Directory.CreateDirectory(storageDir);
                var st = new PersistedAccountState
                {
                    BaseUrl = c.BaseUrl,
                    LastDir = c.LastDir,
                    VmHost = c.VmHost,
                    VmId = c.VmId,
                    JwtEnc = string.IsNullOrEmpty(c.Jwt) ? "" : (protector.Protect(c.Jwt) ?? ""),
                    NoiseTokenEnc = string.IsNullOrEmpty(c.NoiseToken) ? "" : (protector.Protect(c.NoiseToken) ?? ""),
                    NotaryTokenEnc = string.IsNullOrEmpty(c.NotaryToken) ? "" : (protector.Protect(c.NotaryToken) ?? ""),
                };
                var json = JsonSerializer.Serialize(st, new JsonSerializerOptions { WriteIndented = true });
                var path = AccountFilePath(accountId);
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, json, new UTF8Encoding(false));
                File.Move(tmp, path, overwrite: true);
            }
            catch
            {
                // 内存缓存仍保持最新，磁盘异常不影响主流程
            }
        }
    }

    public void RecordTrace(long accountId, string? tag, string? detail)
    {
        if (accountId <= 0 || string.IsNullOrWhiteSpace(detail)) return;
        var cleanTag = string.IsNullOrWhiteSpace(tag) ? "INFO" : tag.Trim();
        var cleanDetail = detail.Replace('\n', ' ').Replace('\r', ' ').Trim();
        if (cleanDetail.Length > 260) cleanDetail = cleanDetail[..260] + "...";
        var line = $"{DateTime.Now:HH:mm:ss} [{cleanTag}] {cleanDetail}";
        var q = traces.GetOrAdd(accountId, _ => new Queue<string>());
        lock (q)
        {
            q.Enqueue(line);
            while (q.Count > MaxTraceEntries) q.Dequeue();
        }
    }

    public string GetTraceSummary(long accountId)
    {
        if (!traces.TryGetValue(accountId, out var q)) return "(暂无捕获轨迹)";
        lock (q)
        {
            return q.Count == 0 ? "(暂无捕获轨迹)" : string.Join(Environment.NewLine, q);
        }
    }

    // ------------------- WebView2 DocumentCreated 自动捕获与原生上传浮条脚本 ------------------- //

    public static string BuildAutoCaptureScript()
    {
        return """
            (function(){
              try{
                var h=(location.hostname||'').toLowerCase();
                if(h!=='muse.ai'&&!h.endsWith('.muse.ai'))return;
                if(window.self!==window.top)return;
              }catch(e){return;}
              if(window.__museJarvisHooked){if(window.__museJarvisRescan)window.__museJarvisRescan();return;}
              window.__museJarvisHooked=true;
              var state={base:'',jwt:'',jwtScore:0,dir:'workspace/user/files',barOpen:false,barOpenedAt:0,dismissedPendingCount:0,lastPath:(location.pathname||'')};
              var pendingChatAttachments=[];
              var vmProbeAt=0;
              var lastKey='';
              var seenTraces={};
              var cachedFabBottom='';

              function postNative(fn,extra){
                try{
                  if(!window.chrome||!window.chrome.webview||typeof window.chrome.webview.postMessage!=='function')return false;
                  var msg=extra||{};msg.__museJarvis=true;msg.fn=fn;
                  window.chrome.webview.postMessage(JSON.stringify(msg));
                  return true;
                }catch(e){return false;}
              }
              function isDisallowedBaseHost(u){
                try{
                  var p=new URL(String(u||''),location.href);
                  var hn=(p.hostname||'').toLowerCase();
                  return hn==='muse.ai'||hn.endsWith('.muse.ai')||hn==='meta.ai'||hn.endsWith('.meta.ai');
                }catch(e){return false;}
              }
              function isTrustedAuthUrl(u){
                try{
                  var p=new URL(String(u||''),location.href);
                  var hn=(p.hostname||'').toLowerCase();
                  return hn==='muse.ai'||hn.endsWith('.muse.ai')||hn==='meta.ai'||hn.endsWith('.meta.ai')||hn==='metaaivm.com'||hn.endsWith('.metaaivm.com');
                }catch(e){return false;}
              }
              function applySavedState(raw){
                try{
                  if(!raw||raw==='{}')return;
                  var o=(typeof raw==='string')?JSON.parse(raw):raw;
                  if(o&&o.baseUrl&&!state.base&&!isDisallowedBaseHost(o.baseUrl))state.base=o.baseUrl;
                  if(o&&o.jwt&&!state.jwt){state.jwt=o.jwt;state.jwtScore=Math.max(state.jwtScore,3);}
                  if(o&&o.lastDir&&(!state.dir||state.dir==='workspace/user/files'))state.dir=o.lastDir;
                }catch(e){}
              }
              try{
                if(window.chrome&&window.chrome.webview&&typeof window.chrome.webview.addEventListener==='function'){
                  window.chrome.webview.addEventListener('message',function(ev){
                    try{
                      var d=ev&&typeof ev.data==='string'?ev.data:'';
                      if(d.indexOf('jarvis_state:')===0)applySavedState(d.slice(13));
                    }catch(e){}
                  });
                }
              }catch(e){}
              function trace(tag,msg){
                try{
                  var s=String(msg||'').slice(0,240);var tk=tag+'|'+s;
                  if(seenTraces[tk])return;seenTraces[tk]=1;
                  postNative('trace',{tag:String(tag||'JS'),detail:s});
                }catch(e){}
              }
              function scoreJwt(tok){
                if(!tok||tok.length<20||tok.indexOf('eyJ')!==0)return 0;
                var parts=tok.split('.');
                if(parts.length!==3)return 1;
                try{
                  var b=parts[1].replace(/-/g,'+').replace(/_/g,'/');
                  while(b.length%4)b+='=';
                  var txt=atob(b).toLowerCase();
                  if(txt.indexOf('vm_id')>=0||txt.indexOf('jarvis')>=0||txt.indexOf('hatch')>=0||txt.indexOf('metaaivm')>=0||txt.indexOf('sandbox')>=0)return 6;
                  return 3;
                }catch(e){return 2;}
              }
              function emit(url,auth,dir,minScore){
                try{
                  var u=String(url||'');var a=String(auth||'');var d=String(dir||'');
                  if(a&&a.toLowerCase().indexOf('bearer ')===0)a=a.slice(7).trim();
                  if(a){
                    var sc=Math.max(minScore||0,scoreJwt(a));
                    if(sc>=state.jwtScore){state.jwt=a;state.jwtScore=sc;}
                  }
                  if(u&&!isDisallowedBaseHost(u)&&(u.indexOf('/fs/')>=0||u.indexOf('/v1/noise')>=0||u.indexOf('/gateway/')>=0||u.indexOf('metaaivm.com')>=0||u.indexOf('ecto1usercontent.com')>=0)){
                    state.base=u;
                  }
                  if(d)state.dir=d;
                  var key=u+'|'+a.slice(0,16)+'|'+d;
                  if(key===lastKey||(!u&&!a&&!d))return;
                  lastKey=key;
                  postNative('captured',{url:u,auth:a,dir:d});
                }catch(e){}
              }
              function scanText(txt,src){
                if(!txt||typeof txt!=='string'||txt.length>1048576)return;
                try{
                  if(txt.indexOf('vm_list')>=0)absorbVmList(txt);
                  var norm=(txt.indexOf('\\/')>=0||txt.indexOf('\\"')>=0)?txt.replace(/\\\//g,'/').replace(/\\"/g,'"'):txt;
                  var wm=norm.match(/wss:\/\/[a-zA-Z0-9._-]+\.(?:metaaivm\.com|ecto1usercontent\.com|metaaiusercontent\.com)\/[^\s"'<>\\]+/g);
                  if(wm){for(var i=0;i<wm.length&&i<4;i++)emit(wm[i],'', '',5);}
                  var named=norm.match(/"(?:vm_jwt|vmJwt|vm_auth_token|vmAuthToken|jarvis_jwt|gateway_jwt)"\s*:\s*"([A-Za-z0-9_\-.]{20,})"/);
                  if(named)emit('',named[1],'',6);
                  var jm=norm.match(/eyJ[A-Za-z0-9_-]{12,}\.[A-Za-z0-9_-]{12,}\.[A-Za-z0-9_-]{12,}/g);
                  if(jm){
                    for(var j=0;j<jm.length&&j<6;j++){
                      var sc=scoreJwt(jm[j]);
                      if(sc>=4)emit('',jm[j],'',sc);
                    }
                  }
                }catch(e){}
              }
              function absorbVmList(text){
                try{
                  var o=JSON.parse(text);
                  var arr=(o&&o.vm_list);
                  if(!Array.isArray(arr))return;
                  for(var i=0;i<arr.length;i++){
                    var vm=arr[i];
                    if(!vm||typeof vm.vm_ws_url!=='string'||!vm.vm_ws_url)continue;
                    var tok=(typeof vm.vm_auth_token==='string')?vm.vm_auth_token:'';
                    var wsUrl=vm.vm_ws_url;
                    var nt=(typeof vm.notary_token==='string'&&vm.notary_token)?vm.notary_token:((typeof vm.noise_notary_token==='string'&&vm.noise_notary_token)?vm.noise_notary_token:'');
                    if(nt&&wsUrl.indexOf('notary_token=')<0){wsUrl+=(wsUrl.indexOf('?')>=0?'&':'?')+'notary_token='+encodeURIComponent(nt);}
                    emit(wsUrl,tok?('Bearer '+tok):'','',8);
                  }
                }catch(e){}
              }
              function probeVmList(force){
                if(state.base&&!force)return;
                var now=Date.now();
                if(!force&&now-vmProbeAt<60000)return;
                vmProbeAt=now;
                try{
                  var fn=(typeof origFetch==='function'?origFetch:window.fetch);
                  if(typeof fn!=='function')return;
                  var urls=['/hatch/fetch_vms?notary_token=true','/hatch/fetch_vms'];
                  for(var i=0;i<urls.length;i++){
                    (function(u){
                      fn.call(window,u,{method:'GET',credentials:'include',headers:{'Accept':'application/json','X-API-Version':'1.0.0'}})
                        .then(function(r){return r&&r.ok?r.text():'';})
                        .then(function(t){if(t){absorbVmList(t);scanText(t,'PROBE_VM');}})
                        .catch(function(){});
                    })(urls[i]);
                  }
                }catch(e){}
              }
              window.__museJarvisProbeVm=function(){probeVmList(true);};
              var origFetch=window.fetch;
              try{
                if(typeof origFetch==='function'){
                  window.fetch=function(input,init){
                    var url=(typeof input==='string')?input:((input&&input.url)?input.url:'');
                    var rurl='';
                    try{rurl=url?new URL(url,location.href).href:'';}catch(e){rurl=url;}
                    try{
                      var hdrs=(init&&init.headers)||(input&&input.headers);
                      var auth='';
                      if(hdrs&&typeof hdrs.get==='function')auth=hdrs.get('Authorization')||hdrs.get('authorization')||hdrs.get('x-vm-jwt')||'';
                      else if(hdrs&&typeof hdrs==='object')auth=hdrs.Authorization||hdrs.authorization||hdrs['x-vm-jwt']||'';
                      if(rurl||auth)emit(rurl,auth,'',auth?5:3);
                    }catch(e){}
                    var prom=origFetch.apply(this,arguments);
                    if(prom&&typeof prom.then==='function'){
                      prom.then(function(resp){
                        try{
                          var eff=(resp&&resp.url)||rurl;
                          if(resp&&resp.url)emit(resp.url,'','',3);
                          if(!isTrustedAuthUrl(eff))return;
                          var ct=(resp&&resp.headers&&resp.headers.get)?(resp.headers.get('content-type')||'').toLowerCase():'';
                          if(ct.indexOf('event-stream')>=0)return;
                          var cl=parseInt((resp&&resp.headers&&resp.headers.get)?(resp.headers.get('content-length')||'0'):'0',10)||0;
                          if(cl>1048576)return;
                          if(resp&&resp.clone&&(ct.indexOf('json')>=0||ct.indexOf('text/')>=0||ct==='')){
                            resp.clone().text().then(function(t){scanText(t,'FETCH');}).catch(function(){});
                          }
                        }catch(e){}
                      }).catch(function(){});
                    }
                    return prom;
                  };
                }
              }catch(e){}
              try{
                var OrigWS=window.WebSocket;
                if(typeof OrigWS==='function'){
                  window.WebSocket=function(url,protocols){
                    var u=String(url||'');
                    emit(u,'','',5);
                    var ws=arguments.length>1?new OrigWS(url,protocols):new OrigWS(url);
                    try{
                      if(u.indexOf('/gateway/')>=0||u.indexOf('/ws')>=0)window.__museJarvisGatewayWS=ws;
                      var origSend=ws.send;
                      ws.send=function(data){
                        try{
                          if(typeof data==='string'&&pendingChatAttachments.length&&data.indexOf('chat.stream')>=0){
                            var obj=JSON.parse(data);
                            if(obj&&obj.method==='chat.stream'&&obj.params){
                              var items=Array.isArray(obj.params.items)?obj.params.items.slice():[];
                              for(var i=0;i<pendingChatAttachments.length;i++)items.unshift(pendingChatAttachments[i]);
                              obj.params.items=items;
                              pendingChatAttachments=[];
                              state.barOpen=false;
                              state.dismissedPendingCount=0;
                              ensureFloatingBar();
                              data=JSON.stringify(obj);
                            }
                          }
                        }catch(e){}
                        return origSend.call(this,data);
                      };
                    }catch(e){}
                    return ws;
                  };
                  window.WebSocket.prototype=OrigWS.prototype;
                  window.WebSocket.CONNECTING=OrigWS.CONNECTING;
                  window.WebSocket.OPEN=OrigWS.OPEN;
                  window.WebSocket.CLOSING=OrigWS.CLOSING;
                  window.WebSocket.CLOSED=OrigWS.CLOSED;
                }
              }catch(e){}
              window.__museJarvisAddPendingAttachments=function(raw){
                try{
                  var arr=(typeof raw==='string')?JSON.parse(raw):raw;
                  if(Array.isArray(arr)&&arr.length){
                    for(var i=0;i<arr.length;i++)pendingChatAttachments.push(arr[i]);
                    state.dismissedPendingCount=0;
                    ensureFloatingBar();
                  }
                }catch(e){}
              };
              function findWebFileInput(){
                try{
                  var inputs=document.querySelectorAll('input[type="file"]');
                  for(var i=0;i<inputs.length;i++){
                    var inp=inputs[i];
                    if(!inp||inp.disabled)continue;
                    var inDlg=false;
                    try{inDlg=!!(inp.closest&&inp.closest('[role="dialog"],[aria-modal="true"]'));}catch(e){}
                    if(!inDlg)return inp;
                  }
                }catch(e){}
                return null;
              }
              function isChatPage(){
                var p=(location.pathname||'').toLowerCase();
                return p==='/thread/new'||/^\/thread\/[a-z0-9_-]{6,}/.test(p)||/^\/chat(\/|$)/.test(p);
              }
              function isSystemFilesPage(){
                var p=(location.pathname||'').toLowerCase();
                return p.indexOf('/files')>=0||p.indexOf('/workspace')>=0;
              }
              function syncUploadBarPath(){
                try{
                  var cur=location.pathname||'';
                  if(cur!==state.lastPath){state.lastPath=cur;state.barOpen=false;}
                }catch(e){}
              }
              function isUploadBarVisible(){
                var b=document.getElementById('__muse_chat_upload_bar');
                return !!(b&&b.style.display&&b.style.display!=='none');
              }
              function closeUploadBar(dismissPending){
                state.barOpen=false;
                if(dismissPending)state.dismissedPendingCount=pendingChatAttachments.length;
                var b=document.getElementById('__muse_chat_upload_bar');
                if(b)b.style.display='none';
              }
              function updateChatBar(){
                var b=document.getElementById('__muse_chat_native_btn');
                if(b){
                  b.textContent=pendingChatAttachments.length?('⚡ 原生 ('+pendingChatAttachments.length+')'):'⚡ 原生上传';
                }
              }
              function applyGlassBarStyle(bar){
                var isDark=document.documentElement.classList.contains('dark')
                  ||document.documentElement.getAttribute('data-theme')==='dark';
                if(bar.__mjStyledDark===isDark)return;
                bar.__mjStyledDark=isDark;
                bar.style.background=isDark?'rgba(20,24,34,0.86)':'rgba(255,255,255,0.92)';
                bar.style.border='1px solid '+(isDark?'rgba(255,255,255,0.14)':'rgba(24,28,36,0.12)');
                bar.style.color=isDark?'#E9EBEE':'#181C24';
              }
              function ensureFloatingBar(){
                try{
                  if(!document.body)return;
                  syncUploadBarPath();
                  var canUploadPage=isChatPage()||isSystemFilesPage();
                  var canSurface=canUploadPage||!!findWebFileInput();
                  var hasActivePending=pendingChatAttachments.length>0&&pendingChatAttachments.length>state.dismissedPendingCount;
                  var show=canSurface&&(state.barOpen||hasActivePending);
                  var bar=document.getElementById('__muse_chat_upload_bar');
                  if(!show){if(bar)bar.style.display='none';return;}
                  if(!bar){
                    bar=document.createElement('div');
                    bar.id='__muse_chat_upload_bar';
                    bar.style.cssText='position:fixed;right:18px;bottom:86px;z-index:2147483000;display:flex;align-items:center;gap:6px;padding:6px 10px;border-radius:999px;backdrop-filter:blur(12px);box-shadow:0 6px 20px rgba(0,0,0,0.22);font-family:system-ui,-apple-system,sans-serif;font-size:12px;';
                    if(cachedFabBottom)bar.style.bottom=cachedFabBottom;
                    var btnNative=document.createElement('button');
                    btnNative.id='__muse_chat_native_btn';
                    btnNative.type='button';
                    btnNative.textContent='⚡ 原生上传';
                    btnNative.style.cssText='border:none;border-radius:999px;padding:5px 11px;background:#3D7FFF;color:#fff;font-weight:600;cursor:pointer;font-size:12px;';
                    btnNative.onclick=function(){closeUploadBar(false);postNative('openNativeUpload',{mode:isSystemFilesPage()?'files':'chat'});};
                    var btnFiles=document.createElement('button');
                    btnFiles.type='button';
                    btnFiles.textContent='📁 文件管理';
                    btnFiles.style.cssText='border:none;border-radius:999px;padding:5px 10px;background:rgba(125,135,155,0.22);color:inherit;font-weight:600;cursor:pointer;font-size:12px;';
                    btnFiles.onclick=function(){closeUploadBar(false);postNative('openSystemFilesManager',{});};
                    var btnHide=document.createElement('button');
                    btnHide.type='button';
                    btnHide.textContent='✕';
                    btnHide.title='收起上传浮条';
                    btnHide.style.cssText='border:none;background:transparent;color:inherit;opacity:0.65;cursor:pointer;padding:2px 4px;font-size:12px;';
                    btnHide.onclick=function(){closeUploadBar(true);};
                    bar.appendChild(btnNative);
                    bar.appendChild(btnFiles);
                    bar.appendChild(btnHide);
                    document.body.appendChild(bar);
                  }
                  bar.style.display='flex';
                  applyGlassBarStyle(bar);
                  updateChatBar();
                }catch(e){}
              }
              window.__museJarvisSetUploadBarOpen=function(open){
                try{
                  syncUploadBarPath();
                  if(!open){closeUploadBar(true);return 'hidden';}
                  var canShow=isChatPage()||isSystemFilesPage()||!!findWebFileInput();
                  if(!canShow)return 'not_upload_page';
                  state.barOpen=true;
                  state.barOpenedAt=Date.now();
                  state.dismissedPendingCount=0;
                  ensureFloatingBar();
                  return isUploadBarVisible()?'shown':'not_upload_page';
                }catch(e){return 'err';}
              };
              window.__museJarvisToggleUploadBar=function(){
                return window.__museJarvisSetUploadBarOpen(!isUploadBarVisible());
              };
              try{
                document.addEventListener('pointerdown',function(ev){
                  try{
                    if(!state.barOpen||pendingChatAttachments.length>0)return;
                    if(Date.now()-(state.barOpenedAt||0)<250)return;
                    var bar=document.getElementById('__muse_chat_upload_bar');
                    if(bar&&bar.contains(ev&&ev.target))return;
                    closeUploadBar(false);
                  }catch(e){}
                },true);
                document.addEventListener('keydown',function(ev){
                  try{if(ev&&ev.key==='Escape'&&state.barOpen&&pendingChatAttachments.length===0)closeUploadBar(false);}catch(e){}
                });
                window.addEventListener('dragenter',function(ev){
                  try{
                    if(state.barOpen)return;
                    var ts=ev&&ev.dataTransfer&&ev.dataTransfer.types;
                    if(ts&&Array.prototype.indexOf.call(ts,'Files')>=0){window.__museJarvisSetUploadBarOpen(true);}
                  }catch(e){}
                });
                window.addEventListener('drop',function(){
                  try{if(state.barOpen&&pendingChatAttachments.length===0)setTimeout(function(){if(state.barOpen&&pendingChatAttachments.length===0)closeUploadBar(false);},400);}catch(e){}
                },true);
                window.addEventListener('popstate',function(){ensureFloatingBar();});
              }catch(e){}
              window.__museJarvisRescan=function(){
                postNative('getSavedStateJson',{});
                probeVmList();
                ensureFloatingBar();
              };
              var tickTimer=null;
              function adaptiveTick(){
                if(!document.hidden)ensureFloatingBar();
                var nextMs=document.hidden?10000:3500;
                tickTimer=setTimeout(adaptiveTick,nextMs);
              }
              postNative('getSavedStateJson',{});
              setTimeout(probeVmList,1200);
              setTimeout(adaptiveTick,800);
            })();
            """;
    }
}
