using System.Text.Json;

namespace MuseLauncher.Core;

/// <summary>
/// 对接 muse.ai 的 Muse 状态机视频头像（MP4/WebM + WebP 静态兜底，WebView2 通过 window.chrome.webview.postMessage 回传）：
/// - 优先精准匹配 muse.ai 官方 Hatch 头像 DOM：
///   video[data-hatch-media-owner="avatar-layer"][data-hatch-avatar-slot="current"][data-hatch-avatar-layer="ready"]；
/// - 完整支持 blob:https://muse.ai/... 视频源（页内 fetch(blob) -> FileReader 转 Base64 回传原生）与 https:// 直链；
/// - 通过 MutationObserver 实时监听状态切换（idle / working / making_something），同步播放相位与 500ms 过渡时长。
/// </summary>
public static class MuseAvatarHelper
{
    public const int MaxAvatarBytes = 2 * 1024 * 1024;
    public const int MaxVideoBytes = 8 * 1024 * 1024;

    public sealed record AvatarPayload(
        string Signature,
        string VideoUrl,
        string VideoDataUrl,
        string VideoMime,
        int CurrentTimeMs,
        int TransitionMs,
        string DataUrl,
        string Url);

    public static string BuildEarlyBlobHookScript() => """
        (function(){
          try{
            if(window!==window.top)return;
            var h=(location&&location.hostname||'').toLowerCase();
            if(h!=='muse.ai'&&!h.endsWith('.muse.ai'))return;
          }catch(e){return;}
          if(window.__museBlobHookInstalled)return;
          window.__museBlobHookInstalled=true;
          window.__museBlobMap=new Map();
          if(typeof URL==='undefined'||typeof URL.createObjectURL!=='function')return;
          var origCreate=URL.createObjectURL.bind(URL);
          URL.createObjectURL=function(obj){
            var u=origCreate(obj);
            try{
              if(obj&&typeof obj.size==='number'&&obj.size>=256&&obj.size<=8*1024*1024){
                var t=(obj.type||'').toLowerCase();
                if(!t||t.indexOf('video')>=0||t.indexOf('mp4')>=0||t.indexOf('webm')>=0||t==='application/octet-stream'){
                  window.__museBlobMap.set(u,obj);
                  if(window.__museBlobMap.size>24){
                    var fk=window.__museBlobMap.keys().next().value;
                    window.__museBlobMap.delete(fk);
                  }
                }
              }
            }catch(e){}
            return u;
          };
        })();
        """;

    public static string BuildExtractScript() => BuildEarlyBlobHookScript() + "\n" + """
        (function(){
          if(!window.chrome||!window.chrome.webview||!window.chrome.webview.postMessage)return;
          var HATCH_ROOT_SEL='[data-hatch-avatar-interaction="true"], [data-hatch-status-sidebar-avatar="true"], .hatch-muse-charm-view, .hatch-muse-charm-media, [aria-label="Muse"], [aria-label="Muse avatar"]';
          function isVisible(el,r){
            if(!r||r.width<24||r.height<24)return false;
            var st=window.getComputedStyle(el);
            if(!st||st.display==='none'||st.visibility==='hidden'||parseFloat(st.opacity||'1')<0.05)return false;
            return true;
          }
          function isInsideChatMessage(el){
            if(!el||!el.closest)return false;
            if(el.closest(HATCH_ROOT_SEL))return false;
            return !!el.closest('[data-testid*="message" i], [data-message-id], [data-testid*="attachment" i], [data-testid*="media-card" i], [data-testid*="chat-image" i], article, [role="article"], [role="listitem"], figure, [class*="message-bubble" i], [class*="chat-message" i], [class*="prose" i]');
          }
          function isCircularEl(el,r){
            var minSide=Math.min(r.width||0,r.height||0);
            if(minSide<=0)return false;
            var p=el;
            for(var d=0;d<3&&p;d++){
              var st=window.getComputedStyle(p);
              if(st){
                var br=(st.borderTopLeftRadius||st.borderRadius||'').trim();
                if(br.indexOf('%')>=0&&parseFloat(br)>=40)return true;
                var px=parseFloat(br);
                if(!isNaN(px)&&px>=minSide*0.42)return true;
              }
              p=p.parentElement;
            }
            return false;
          }
          function videoSrcOf(el){
            return el.currentSrc||el.src||(el.querySelector('source')&&el.querySelector('source').src)||'';
          }
          function findHatchAvatarVideo(){
            var list=document.querySelectorAll('video[data-hatch-media-owner="avatar-layer"], [data-hatch-avatar-interaction="true"] video, [data-hatch-status-sidebar-avatar="true"] video, .hatch-muse-charm-media video, [aria-label="Muse"] video, [aria-label="Muse avatar"] video');
            var best=null,bestScore=-1;
            for(var i=0;i<list.length;i++){
              var el=list[i];
              try{
                var vsrc=videoSrcOf(el);
                if(!vsrc)continue;
                var r=el.getBoundingClientRect();
                if(!isVisible(el,r))continue;
                var st=window.getComputedStyle(el);
                var op=parseFloat(st.opacity||'1');
                var sc=50;
                if(el.getAttribute('data-hatch-avatar-slot')==='current')sc+=120;
                if(el.getAttribute('data-hatch-avatar-layer')==='ready')sc+=50;
                if(op>=0.5)sc+=40; else sc-=30;
                if(!el.paused&&el.readyState>=2)sc+=25;
                if(sc>bestScore){bestScore=sc;best=el;}
              }catch(e){}
            }
            return best;
          }
          function findHatchAvatarImg(){
            var list=document.querySelectorAll('img[data-hatch-media-owner="avatar-layer"], [data-hatch-avatar-interaction="true"] img, [data-hatch-status-sidebar-avatar="true"] img, .hatch-muse-charm-media img, .hatch-muse-charm-view img, [aria-label="Muse"] img, [aria-label="Muse avatar"] img');
            var best=null,bestScore=-1;
            for(var i=0;i<list.length;i++){
              var el=list[i];
              try{
                var isrc=el.currentSrc||el.src||'';
                if(!isrc||el.naturalWidth<28||el.naturalHeight<28)continue;
                var r=el.getBoundingClientRect();
                if(!isVisible(el,r)||r.width>180||r.height>180)continue;
                var sc=60;
                if(el.getAttribute('data-hatch-avatar-slot')==='current')sc+=80;
                if(el.getAttribute('data-hatch-avatar-layer')==='ready')sc+=40;
                if(sc>bestScore){bestScore=sc;best=el;}
              }catch(e){}
            }
            return best;
          }
          function hasMuseLabelNear(el){
            var p=el;
            for(var d=0;d<3&&p;d++){
              var al=(p.getAttribute&&p.getAttribute('aria-label')||'').trim();
              if(/^muse(\s+avatar)?$/i.test(al))return true;
              var t=(p.innerText||'').trim();
              if(t.length>0&&t.length<=16&&/^muse$/i.test(t))return true;
              p=p.parentElement;
            }
            return false;
          }
          function scoreTopMuse(el,r,tag){
            var vw=window.innerWidth||600;
            if(!isVisible(el,r))return -1;
            if(isInsideChatMessage(el))return -1;
            if(r.width>120||r.height>120)return -1;
            if(r.top<-10||r.top>160)return -1;
            var cx=(r.left+r.right)/2;
            if(Math.abs(cx-vw/2)>vw*0.25)return -1;
            var ratio=r.width/r.height;
            if(ratio<0.80||ratio>1.25)return -1;
            if(!isCircularEl(el,r))return -1;
            var nearMuse=hasMuseLabelNear(el);
            var meta=((el.getAttribute('alt')||'')+' '+(el.getAttribute('aria-label')||'')+' '+(el.src||el.currentSrc||'')).toLowerCase();
            var hasMuseMeta=/muse|hatch.*avatar|charm/.test(meta);
            if(!nearMuse&&!hasMuseMeta)return -1;
            if(/icon|menu|gift|badge|close/.test(meta))return -1;
            var s=30;
            if(nearMuse)s+=80;
            if(hasMuseMeta)s+=35;
            if(Math.abs(cx-vw/2)<vw*0.14)s+=30;
            if(r.top>=0&&r.top<=120)s+=20;
            if(tag==='VIDEO'){
              if(!videoSrcOf(el))return -1;
              s+=50;
              if(!el.paused)s+=20;
            }
            if(tag==='IMG'&&(el.naturalWidth<28||el.naturalHeight<28))return -1;
            return s;
          }
          function findSiblingStaticImg(el){
            var root=(el&&el.closest)?el.closest(HATCH_ROOT_SEL):null;
            if(root){
              var imgs=root.getElementsByTagName('IMG');
              for(var i=0;i<imgs.length;i++){
                var im=imgs[i];
                var s=im.currentSrc||im.src||'';
                if(s&&/^https?:\/\//i.test(s)&&im.naturalWidth>=28)return s;
              }
              return '';
            }
            var p=el?el.parentElement:null;
            if(!p)return '';
            var er=el.getBoundingClientRect();
            var kids=p.children||[];
            for(var j=0;j<kids.length;j++){
              var k=kids[j];
              if(k.tagName!=='IMG'||isInsideChatMessage(k))continue;
              var ks=k.currentSrc||k.src||'';
              if(!ks||!/^https?:\/\//i.test(ks)||k.naturalWidth<28)continue;
              var kr=k.getBoundingClientRect();
              if(kr.width<=140&&kr.height<=140&&Math.abs(kr.left-er.left)<40&&Math.abs(kr.top-er.top)<40)return ks;
            }
            return '';
          }
          function grabPosterDataUrl(el,tag){
            try{
              var sw=tag==='IMG'?el.naturalWidth:el.videoWidth;
              var sh=tag==='IMG'?el.naturalHeight:el.videoHeight;
              var side=Math.min(sw,sh);
              if(side<=0)return '';
              var sx=Math.floor((sw-side)/2),sy=Math.floor((sh-side)/2);
              var c=document.createElement('canvas');c.width=128;c.height=128;
              c.getContext('2d').drawImage(el,sx,sy,side,side,0,0,128,128);
              return c.toDataURL('image/png');
            }catch(e){return '';}
          }
          function emitPayload(sig,videoUrl,videoDataUrl,videoMime,curMs,transMs,staticUrl,dataUrl){
            window.__museAvatarLastSig=sig;
            window.__museAvatarPendingSig='';
            window.chrome.webview.postMessage(JSON.stringify({
              __museAvatar:true,sig:sig,videoUrl:videoUrl,videoDataUrl:videoDataUrl,
              videoMime:videoMime,currentTimeMs:curMs,transitionMs:transMs,url:staticUrl,dataUrl:dataUrl
            }));
          }
          function sendBlobToNative(blob,best,sig,transMs,staticUrl,dataUrl){
            if(!blob||blob.size<256||blob.size>8*1024*1024){
              window.__museAvatarPendingSig='';
              var fbPoster=dataUrl||grabPosterDataUrl(best,'VIDEO');
              if(staticUrl||fbPoster)emitPayload('STATIC_FALLBACK|'+sig,'','','',0,transMs,staticUrl,fbPoster);
              return;
            }
            var fr=new FileReader();
            fr.onloadend=function(){
              var vdata=typeof fr.result==='string'?fr.result:'';
              var liveCurMs=Math.round((best.currentTime||0)*1000);
              var livePoster=dataUrl||(staticUrl?'':grabPosterDataUrl(best,'VIDEO'));
              emitPayload(sig,'',vdata,blob.type||'video/mp4',liveCurMs,transMs,staticUrl,livePoster);
            };
            fr.onerror=function(){window.__museAvatarPendingSig='';};
            fr.readAsDataURL(blob);
          }
          function scanOnce(){
            if(document.hidden)return;
            var best=findHatchAvatarVideo();
            var bestTag=best?'VIDEO':'';
            if(!best){
              best=findHatchAvatarImg();
              if(best)bestTag='IMG';
            }
            if(!best){
              var bestScore=-1;
              ['VIDEO','IMG'].forEach(function(tag){
                var list=document.getElementsByTagName(tag);
                for(var i=0;i<list.length;i++){
                  var el=list[i];
                  try{
                    var r=el.getBoundingClientRect();
                    var sc=scoreTopMuse(el,r,tag);
                    if(sc>bestScore){bestScore=sc;best=el;bestTag=tag;}
                  }catch(e){}
                }
              });
              if(!best||bestScore<85)return;
            }
            var rawVideoSrc='';
            var staticUrl='';
            var curMs=0;
            var transMs=500;
            if(bestTag==='VIDEO'){
              rawVideoSrc=videoSrcOf(best);
              staticUrl=best.poster||findSiblingStaticImg(best);
              curMs=Math.round((best.currentTime||0)*1000);
              transMs=parseInt(best.getAttribute('data-hatch-avatar-transition-duration-ms')||'500',10)||500;
            }else{
              staticUrl=best.currentSrc||best.src||'';
            }
            if(!/^https?:\/\//i.test(staticUrl))staticUrl='';
            var sig=bestTag+'|'+rawVideoSrc+'|'+staticUrl;
            if(sig===window.__museAvatarLastSig||sig===window.__museAvatarPendingSig)return;
            var dataUrl=staticUrl?'':grabPosterDataUrl(best,bestTag);
            if(rawVideoSrc&&/^blob:/i.test(rawVideoSrc)){
              window.__museAvatarPendingSig=sig;
              var cachedBlob=window.__museBlobMap&&window.__museBlobMap.get(rawVideoSrc);
              if(cachedBlob){
                sendBlobToNative(cachedBlob,best,sig,transMs,staticUrl,dataUrl);
                return;
              }
              fetch(rawVideoSrc).then(function(resp){return resp.blob();}).then(function(blob){
                sendBlobToNative(blob,best,sig,transMs,staticUrl,dataUrl);
              }).catch(function(){
                window.__museAvatarPendingSig='';
                var fbSig='STATIC_FALLBACK|'+sig;
                if(fbSig===window.__museAvatarLastSig)return;
                var fbPoster=dataUrl||grabPosterDataUrl(best,'VIDEO');
                if(staticUrl||fbPoster)emitPayload(fbSig,'','','',curMs,transMs,staticUrl,fbPoster);
              });
              return;
            }
            var httpVideoUrl=/^https?:\/\//i.test(rawVideoSrc)?rawVideoSrc:'';
            if(!httpVideoUrl&&!staticUrl&&!dataUrl)return;
            emitPayload(sig,httpVideoUrl,'','',curMs,transMs,staticUrl,dataUrl);
          }
          var debounceTimer=null;
          function scheduleScan(){
            if(debounceTimer)clearTimeout(debounceTimer);
            debounceTimer=setTimeout(scanOnce,120);
          }
          scanOnce();
          if(!window.__museAvatarObserver&&typeof MutationObserver!=='undefined'&&document.body){
            try{
              window.__museAvatarObserver=new MutationObserver(function(muts){
                for(var i=0;i<muts.length;i++){
                  var t=muts[i].target;
                  if(t&&t.nodeType===1&&(
                    t.tagName==='VIDEO'||
                    t.hasAttribute('data-hatch-avatar-slot')||
                    t.hasAttribute('data-hatch-media-owner')||
                    (t.className&&typeof t.className==='string'&&t.className.indexOf('hatch-muse-charm')>=0)
                  )){scheduleScan();return;}
                }
              });
              window.__museAvatarObserver.observe(document.body,{
                subtree:true,childList:true,attributes:true,
                attributeFilter:['src','data-hatch-avatar-slot','data-hatch-avatar-layer','style']
              });
            }catch(e){}
          }
          if(!window.__museAvatarWatcherTimer){
            window.__museAvatarWatcherTimer=setInterval(scanOnce,1500);
          }
        })();
        """;

    public static AvatarPayload? ParsePayload(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var sig = ReadStr(root, "sig");
            var videoUrl = ReadStr(root, "videoUrl");
            var videoDataUrl = ReadStr(root, "videoDataUrl");
            var videoMime = ReadStr(root, "videoMime");
            var currentTimeMs = root.TryGetProperty("currentTimeMs", out var ct) && ct.TryGetInt32(out var ctVal)
                ? Math.Max(0, ctVal) : 0;
            var transitionMs = root.TryGetProperty("transitionMs", out var tr) && tr.TryGetInt32(out var trVal) && trVal > 0
                ? Math.Min(trVal, 1500) : 500;
            var dataUrl = ReadStr(root, "dataUrl");
            var url = ReadStr(root, "url");
            if (string.IsNullOrEmpty(videoUrl) && string.IsNullOrEmpty(videoDataUrl)
                && string.IsNullOrEmpty(dataUrl) && string.IsNullOrEmpty(url))
                return null;
            return new AvatarPayload(sig, videoUrl, videoDataUrl, videoMime, currentTimeMs, transitionMs, dataUrl, url);
        }
        catch
        {
            return null;
        }
    }

    public static byte[]? DecodeDataUrlPng(string? dataUrl)
    {
        if (string.IsNullOrWhiteSpace(dataUrl) || !dataUrl.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            return null;
        return DecodeBase64DataUrl(dataUrl, MaxAvatarBytes);
    }

    public static byte[]? DecodeDataUrlVideo(string? dataUrl)
    {
        if (string.IsNullOrWhiteSpace(dataUrl) || !dataUrl.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return null;
        var comma = dataUrl.IndexOf(',');
        if (comma < 0) return null;
        var meta = dataUrl[..comma].ToLowerInvariant();
        if (!meta.Contains(";base64", StringComparison.Ordinal)) return null;
        if (!meta.StartsWith("data:video/", StringComparison.Ordinal)
            && !meta.StartsWith("data:application/octet-stream", StringComparison.Ordinal))
            return null;
        return DecodeBase64DataUrl(dataUrl, MaxVideoBytes);
    }

    private static byte[]? DecodeBase64DataUrl(string dataUrl, int maxBytes)
    {
        var comma = dataUrl.IndexOf(',');
        if (comma < 0) return null;
        if (!dataUrl[..comma].Contains(";base64", StringComparison.OrdinalIgnoreCase)) return null;
        var b64 = dataUrl[(comma + 1)..].Trim();
        if (b64.Length == 0 || b64.Length > maxBytes * 2) return null;
        try
        {
            var bytes = Convert.FromBase64String(b64);
            return bytes.Length > 0 && bytes.Length <= maxBytes ? bytes : null;
        }
        catch
        {
            return null;
        }
    }

    private static string ReadStr(JsonElement root, string name) =>
        root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? (prop.GetString() ?? "").Trim()
            : "";
}
