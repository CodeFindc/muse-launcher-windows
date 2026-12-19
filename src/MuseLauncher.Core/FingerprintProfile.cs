using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MuseLauncher.Core;

/// <summary>
/// Windows 桌面端每账号自洽浏览器/设备指纹、时区与语言隔离引擎（纯 .NET Core，100% 可 xUnit 单元测试）：
/// - 遵循 Chrome 110+ Desktop UA-Reduction（Windows NT 10.0; Win64; x64 + MAJOR.0.0.0），剔除 WebView2 的 Edg/ 标识；
/// - 采用真实 Chromium user_agent_utils.cc 的 11 字符表 + 3 版本表 + 6 排列顺序生成 GREASE Brand，HTTP Sec-CH-UA*（CDP）与 JS NavigatorUAData 原型严格一致；
/// - 按持久化 FpSeed 确定性分配 Windows 10/11 平台版本、逻辑核数（4/8/12/16）、设备内存（4/8GB，符合 Chromium 8GB 上限规范）；
/// - Canvas 2D + OffscreenCanvas 固定 24 候选点边缘微扰（纯色 0 改动、全图/裁剪 100% 比特一致、512px 上限防掉帧）；
/// - WebAudio 按 AudioBuffer 实例+通道号隔离加噪 + AnalyserNode 同步；BatteryManager 保留真实实例；
/// - 时区与语言支持 WebView2 CDP 原生覆盖 + JS 全链条（Date / Intl / Navigator / SpeechSynthesis）自洽兜底；
/// - WebRTC 防真实 IP 泄露（配合浏览器进程 --force-webrtc-ip-handling-policy=disable_non_proxied_udp）；
/// - 同步覆盖同源动态 about:blank/srcdoc iframe 与 Blob Worker/SharedWorker，零 window 属性与 Symbol 泄露。
/// </summary>
public sealed class FingerprintProfile
{
    public sealed record OptionEntry(string Value, string LabelZh, string LabelEn)
    {
        public string Label(bool isChinese) => isChinese ? LabelZh : LabelEn;
    }

    public sealed record BrandEntry(string Brand, string MajorVersion, string FullVersion);

    public sealed record DesktopOsSpec(string Label, string PlatformVersion);

    private static readonly Regex ChromeVerRegex = new(@"Chrome/(\d+)(?:\.(\d+\.\d+\.\d+))?", RegexOptions.Compiled);
    private static readonly Regex ValidTzRegex = new(@"^[A-Za-z_]+(?:/[A-Za-z0-9_+\-]+){1,2}$", RegexOptions.Compiled);
    private static readonly Regex ValidLangRegex = new(@"^[A-Za-z]{2,3}(?:-[A-Za-z0-9]{2,8})*$", RegexOptions.Compiled);

    /// <summary>与 Android 端严格对齐的常用 IANA 时区预设。</summary>
    public static readonly IReadOnlyList<OptionEntry> TimezoneOptions = new OptionEntry[]
    {
        new("", "跟随系统", "Follow system"),
        new("America/Los_Angeles", "美国西部 (Los Angeles)", "US Pacific (Los Angeles)"),
        new("America/New_York", "美国东部 (New York)", "US Eastern (New York)"),
        new("America/Chicago", "美国中部 (Chicago)", "US Central (Chicago)"),
        new("Asia/Tokyo", "日本 (Tokyo)", "Japan (Tokyo)"),
        new("Asia/Singapore", "新加坡 (Singapore)", "Singapore"),
        new("Asia/Hong_Kong", "中国香港 (Hong Kong)", "Hong Kong"),
        new("Asia/Shanghai", "中国标准时间 (Shanghai)", "China Standard (Shanghai)"),
        new("Europe/London", "英国 (London)", "United Kingdom (London)"),
        new("Europe/Berlin", "德国 (Berlin)", "Germany (Berlin)"),
        new("Australia/Sydney", "澳大利亚 (Sydney)", "Australia (Sydney)"),
    };

    /// <summary>与 Android 端严格对齐的常用 BCP-47 语言预设。</summary>
    public static readonly IReadOnlyList<OptionEntry> LanguageOptions = new OptionEntry[]
    {
        new("", "跟随系统", "Follow system"),
        new("en-US", "English (United States)", "English (United States)"),
        new("en-GB", "English (United Kingdom)", "English (United Kingdom)"),
        new("ja-JP", "日本語 (Japan)", "日本語 (Japan)"),
        new("zh-CN", "简体中文 (China)", "简体中文 (China)"),
        new("zh-TW", "繁體中文 (Taiwan)", "繁體中文 (Taiwan)"),
        new("ko-KR", "한국어 (Korea)", "한국어 (Korea)"),
        new("de-DE", "Deutsch (Germany)", "Deutsch (Germany)"),
        new("fr-FR", "Français (France)", "Français (France)"),
    };

    private static readonly DesktopOsSpec[] DesktopOsPool =
    {
        new("Windows 11", "15.0.0"),
        new("Windows 11", "14.0.0"),
        new("Windows 11", "13.0.0"),
        new("Windows 10", "10.0.0"),
    };

    private static readonly int[] CorePool = { 4, 8, 12, 16 };
    private static readonly int[] MemoryPool = { 4, 8 };

    /// <summary>Chromium 官方 user_agent_utils.cc GREASE 11 字符表、3 版本表、6 排列顺序表。</summary>
    private static readonly string[] GreaseChars = { " ", "(", ":", "-", ".", "/", ")", ";", "=", "?", "_" };
    private static readonly string[] GreaseVersions = { "8", "99", "24" };
    private static readonly int[][] GreaseOrders =
    {
        new[] { 0, 1, 2 }, new[] { 0, 2, 1 }, new[] { 1, 0, 2 },
        new[] { 1, 2, 0 }, new[] { 2, 0, 1 }, new[] { 2, 1, 0 },
    };

    public string Seed { get; }
    public string OsLabel { get; }
    public string PlatformVersion { get; }
    public string ChromeMajor { get; }
    public string ChromeFull { get; }
    public string GreaseBrand { get; }
    public string GreaseVersion { get; }
    public IReadOnlyList<BrandEntry> OrderedBrands { get; }
    public string UserAgent { get; }
    public string AppVersion { get; }
    public int HardwareConcurrency { get; }
    public int DeviceMemory { get; }
    public int CanvasNoiseSeed { get; }
    public double AudioNoiseBias { get; }
    public double BatteryLevel { get; }
    public bool BatteryCharging { get; }
    public int BatteryDurationSec { get; }
    public string Timezone { get; }
    public string Language { get; }
    public bool SpoofDevice { get; }

    private FingerprintProfile(
        string seed,
        DesktopOsSpec osSpec,
        string chromeMajor,
        string chromeFull,
        string greaseBrand,
        string greaseVersion,
        IReadOnlyList<BrandEntry> orderedBrands,
        int hardwareConcurrency,
        int deviceMemory,
        int canvasNoiseSeed,
        double audioNoiseBias,
        double batteryLevel,
        bool batteryCharging,
        int batteryDurationSec,
        string timezone,
        string language,
        bool spoofDevice)
    {
        Seed = seed;
        OsLabel = osSpec.Label;
        PlatformVersion = osSpec.PlatformVersion;
        ChromeMajor = chromeMajor;
        ChromeFull = chromeFull;
        GreaseBrand = greaseBrand;
        GreaseVersion = greaseVersion;
        OrderedBrands = orderedBrands;
        UserAgent = $"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/{chromeMajor}.0.0.0 Safari/537.36";
        AppVersion = UserAgent.StartsWith("Mozilla/", StringComparison.Ordinal) ? UserAgent["Mozilla/".Length..] : UserAgent;
        HardwareConcurrency = hardwareConcurrency;
        DeviceMemory = deviceMemory;
        CanvasNoiseSeed = canvasNoiseSeed;
        AudioNoiseBias = audioNoiseBias;
        BatteryLevel = batteryLevel;
        BatteryCharging = batteryCharging;
        BatteryDurationSec = batteryDurationSec;
        Timezone = NormalizeTimezone(timezone);
        Language = NormalizeLanguage(language);
        SpoofDevice = spoofDevice;
    }

    /// <summary>生成新的 12 位小写十六进制设备指纹种子。</summary>
    public static string GenerateSeed()
    {
        var bytes = RandomNumberGenerator.GetBytes(6);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public static bool IsValidTimezone(string? tz)
    {
        if (string.IsNullOrWhiteSpace(tz)) return false;
        var s = tz.Trim();
        return s.Length <= 64 && ValidTzRegex.IsMatch(s);
    }

    public static string NormalizeTimezone(string? tz)
    {
        if (string.IsNullOrWhiteSpace(tz)) return "";
        var s = tz.Trim();
        return IsValidTimezone(s) ? s : "";
    }

    public static bool IsValidLanguage(string? lang)
    {
        if (string.IsNullOrWhiteSpace(lang)) return false;
        var s = lang.Trim().Replace('_', '-');
        return s.Length <= 32 && ValidLangRegex.IsMatch(s);
    }

    public static string NormalizeLanguage(string? lang)
    {
        if (string.IsNullOrWhiteSpace(lang)) return "";
        var s = lang.Trim().Replace('_', '-');
        if (!IsValidLanguage(s)) return "";
        // 统一规范常见子标签大小写：zh-CN / en-US
        var parts = s.Split('-');
        if (parts.Length == 1) return parts[0].ToLowerInvariant();
        var sb = new StringBuilder(parts[0].ToLowerInvariant());
        for (var i = 1; i < parts.Length; i++)
        {
            sb.Append('-');
            var p = parts[i];
            if (p.Length == 2) sb.Append(p.ToUpperInvariant());
            else if (p.Length == 4) sb.Append(char.ToUpperInvariant(p[0])).Append(p[1..].ToLowerInvariant());
            else sb.Append(p.ToLowerInvariant());
        }
        return sb.ToString();
    }

    public static string ExtractChromeMajor(string? realUa)
    {
        if (!string.IsNullOrWhiteSpace(realUa))
        {
            var m = ChromeVerRegex.Match(realUa);
            if (m.Success) return m.Groups[1].Value;
        }
        return "131";
    }

    public static string ExtractChromeFull(string? realUa)
    {
        if (!string.IsNullOrWhiteSpace(realUa))
        {
            var m = ChromeVerRegex.Match(realUa);
            if (m.Success)
            {
                var maj = m.Groups[1].Value;
                var rest = m.Groups[2].Success ? m.Groups[2].Value : null;
                return rest != null ? (maj + "." + rest) : (maj + ".0.0.0");
            }
        }
        return "131.0.6778.200";
    }

    /// <summary>按 Chromium user_agent_utils.cc 算法生成 GREASE Brand 与 3 项排列顺序。</summary>
    public static IReadOnlyList<BrandEntry> BuildChromiumBrands(string chromeMajor, string chromeFull)
    {
        var seed = 131;
        if (int.TryParse(chromeMajor, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            seed = Math.Abs(parsed);

        var gBrand = "Not" + GreaseChars[seed % GreaseChars.Length]
            + "A" + GreaseChars[(seed + 1) % GreaseChars.Length] + "Brand";
        var gVer = GreaseVersions[seed % GreaseVersions.Length];

        var baseArr = new[]
        {
            new BrandEntry(gBrand, gVer, gVer + ".0.0.0"),
            new BrandEntry("Chromium", chromeMajor, chromeFull),
            new BrandEntry("Google Chrome", chromeMajor, chromeFull),
        };
        var order = GreaseOrders[seed % GreaseOrders.Length];
        return new[] { baseArr[order[0]], baseArr[order[1]], baseArr[order[2]] };
    }

    /// <summary>按账号 ID + 持久化种子生成自洽 Windows 桌面指纹画像。</summary>
    public static FingerprintProfile Resolve(
        long accountId,
        string? fpSeed,
        string? realBrowserUa,
        string? timezone,
        string? language,
        bool spoofDevice)
    {
        var effectiveSeed = !string.IsNullOrWhiteSpace(fpSeed)
            ? fpSeed.Trim()
            : ("acct_" + accountId);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("muse-win-fp-v1|" + effectiveSeed));

        var osSpec = DesktopOsPool[hash[0] % DesktopOsPool.Length];
        var canvasSeed = (hash[1] << 16) | (hash[2] << 8) | hash[3];
        var audioStep = 1 + (hash[4] % 9); // 1..9
        var audioBias = ((hash[5] & 1) == 0 ? 1.0 : -1.0) * audioStep * 1e-6;
        var charging = (hash[7] & 3) != 0; // ~75% 接通电源（桌面/笔记本常态）
        var rawBattery = (48 + (hash[6] % 51)) / 100.0; // 0.48..0.98
        var battery = charging && rawBattery >= 0.94 ? 1.0 : rawBattery;
        var durationSec = charging
            ? (battery >= 1.0 ? 0 : 600 + hash[8] * 18)
            : (5400 + hash[8] * 73);
        var cores = CorePool[hash[9] % CorePool.Length];
        // 高核数桌面机固定 8GB（符合 Chromium 8GB deviceMemory 规范），避免 16 核配 4GB 的硬件矛盾
        var memory = cores >= 12 ? 8 : MemoryPool[hash[10] % MemoryPool.Length];

        var major = ExtractChromeMajor(realBrowserUa);
        var full = ExtractChromeFull(realBrowserUa);
        var brands = BuildChromiumBrands(major, full);
        var gBrand = brands[0].Brand;
        var gVer = brands[0].MajorVersion;
        foreach (var be in brands)
        {
            if (be.Brand != "Chromium" && be.Brand != "Google Chrome")
            {
                gBrand = be.Brand;
                gVer = be.MajorVersion;
                break;
            }
        }

        return new FingerprintProfile(
            effectiveSeed,
            osSpec,
            major,
            full,
            gBrand,
            gVer,
            brands,
            cores,
            memory,
            canvasSeed,
            audioBias,
            battery,
            charging,
            durationSec,
            timezone ?? "",
            language ?? "",
            spoofDevice);
    }

    public string SummaryText(bool isChinese = true)
    {
        var shortSeed = Seed.Length > 8 ? Seed[..8] : Seed;
        return isChinese
            ? $"{OsLabel} x64 · {HardwareConcurrency}核/{DeviceMemory}GB · #{shortSeed}"
            : $"{OsLabel} x64 · {HardwareConcurrency}c/{DeviceMemory}GB · #{shortSeed}";
    }

    public static string LabelForTimezone(string? tz, bool isChinese = true)
    {
        if (string.IsNullOrWhiteSpace(tz)) return isChinese ? "跟随系统" : "Follow system";
        var s = tz.Trim();
        foreach (var opt in TimezoneOptions)
            if (string.Equals(opt.Value, s, StringComparison.Ordinal))
                return opt.Label(isChinese);
        return s;
    }

    public static string LabelForLanguage(string? lang, bool isChinese = true)
    {
        if (string.IsNullOrWhiteSpace(lang)) return isChinese ? "跟随系统" : "Follow system";
        var s = NormalizeLanguage(lang);
        foreach (var opt in LanguageOptions)
            if (string.Equals(opt.Value, s, StringComparison.OrdinalIgnoreCase))
                return opt.Label(isChinese);
        return string.IsNullOrEmpty(s) ? lang.Trim() : s;
    }

    public static string FormatAcceptLanguage(string? lang)
    {
        var normalized = NormalizeLanguage(lang);
        if (string.IsNullOrEmpty(normalized)) return "";
        var dash = normalized.IndexOf('-');
        return dash > 0
            ? $"{normalized},{normalized[..dash]};q=0.9"
            : normalized;
    }

    public string AcceptLanguageHeader() => FormatAcceptLanguage(Language);

    /// <summary>返回用于 HTTP/Noise 客户端的有效 Accept-Language（优先账号独立语言，其次回退全局偏好）。</summary>
    public static string ResolveEffectiveAcceptLanguage(string? accountFpLanguage, string? globalLanguagePref)
    {
        var acctHeader = FormatAcceptLanguage(accountFpLanguage);
        if (!string.IsNullOrEmpty(acctHeader)) return acctHeader;
        return FormatAcceptLanguage(LanguageHelper.ToBrowserLocaleTag(globalLanguagePref));
    }

    /// <summary>根据代理出口国家码（ISO-3166-1 alpha-2）推荐匹配的默认时区与语言。</summary>
    public static (string Timezone, string Language) GuessRegionFromCountryCode(string? countryCode)
    {
        if (string.IsNullOrWhiteSpace(countryCode)) return ("", "");
        return countryCode.Trim().ToUpperInvariant() switch
        {
            "US" => ("America/Los_Angeles", "en-US"),
            "CA" => ("America/New_York", "en-US"),
            "GB" or "UK" => ("Europe/London", "en-GB"),
            "IE" => ("Europe/London", "en-GB"),
            "JP" => ("Asia/Tokyo", "ja-JP"),
            "SG" => ("Asia/Singapore", "en-US"),
            "HK" => ("Asia/Hong_Kong", "zh-TW"),
            "TW" => ("Asia/Shanghai", "zh-TW"),
            "CN" => ("Asia/Shanghai", "zh-CN"),
            "KR" => ("Asia/Tokyo", "ko-KR"),
            "DE" or "AT" or "CH" => ("Europe/Berlin", "de-DE"),
            "FR" or "BE" => ("Europe/Berlin", "fr-FR"),
            "NL" => ("Europe/Berlin", "en-GB"),
            "AU" or "NZ" => ("Australia/Sydney", "en-GB"),
            _ => ("", "en-US"),
        };
    }

    /// <summary>
    /// 构造 CDP Emulation.setUserAgentOverride 参数 JSON：
    /// - 当 SpoofDevice 为 true 时，输出完整 Windows Chrome UA + Sec-CH-UA* userAgentMetadata（含 GREASE 排序）；
    /// - 当 SpoofDevice 为 false 且仅设置 Language 时，保留真实 WebView2 UA 仅覆盖 acceptLanguage，不篡改设备身份。
    /// </summary>
    public string? BuildCdpUserAgentOverrideParamsJson(string? realBrowserUa = null)
    {
        var acceptLang = AcceptLanguageHeader();
        if (!SpoofDevice && string.IsNullOrEmpty(acceptLang)) return null;

        var payload = new Dictionary<string, object?>
        {
            ["userAgent"] = SpoofDevice
                ? UserAgent
                : (!string.IsNullOrWhiteSpace(realBrowserUa) ? realBrowserUa : UserAgent),
        };
        if (!string.IsNullOrEmpty(acceptLang))
            payload["acceptLanguage"] = acceptLang;

        if (SpoofDevice)
        {
            payload["platform"] = "Win32";
            payload["userAgentMetadata"] = new Dictionary<string, object?>
            {
                ["brands"] = OrderedBrands.Select(b => new Dictionary<string, string>
                {
                    ["brand"] = b.Brand,
                    ["version"] = b.MajorVersion,
                }).ToArray(),
                ["fullVersionList"] = OrderedBrands.Select(b => new Dictionary<string, string>
                {
                    ["brand"] = b.Brand,
                    ["version"] = b.FullVersion,
                }).ToArray(),
                ["platform"] = "Windows",
                ["platformVersion"] = PlatformVersion,
                ["architecture"] = "x86",
                ["model"] = "",
                ["mobile"] = false,
                ["bitness"] = "64",
                ["wow64"] = false,
            };
        }

        return JsonSerializer.Serialize(payload);
    }

    /// <summary>
    /// 生成 WebView2 AddScriptToExecuteOnDocumentCreatedAsync 早期注入脚本。
    /// 当 nativeCdpTzApplied 为 true（已通过 CDP Emulation.setTimezoneOverride 在 V8/ICU 原生生效）时，
    /// 跳过 JS Date Proxy 包装以保持 100% 原生 Date 性能与零 Proxy 痕迹；CDP 失败或未应用时自动启用完整 JS Date/Intl 兜底链。
    /// </summary>
    public static string BuildDocumentStartScript(
        FingerprintProfile? p,
        bool blockWebRtcLeak,
        bool hasPlainHttpProxy = false,
        bool nativeCdpTzApplied = false)
    {
        if (p == null) return "";
        var needJsTz = !nativeCdpTzApplied && !string.IsNullOrEmpty(p.Timezone);
        if (!p.SpoofDevice && !needJsTz && string.IsNullOrEmpty(p.Language)
            && !blockWebRtcLeak && !hasPlainHttpProxy)
        {
            return "";
        }

        var brandsJson = BuildBrandsArrayJs(p.OrderedBrands, full: false);
        var fullBrandsJson = BuildBrandsArrayJs(p.OrderedBrands, full: true);

        var js = new StringBuilder(12288);
        js.Append("(function(){'use strict';")
          .Append("var PATCHED_WINS=new WeakSet();")
          .Append("var NATIVE_MAP=new WeakMap();")
          .Append("var CFG={")
          .Append("spoof:").Append(p.SpoofDevice ? "true" : "false").Append(',')
          .Append("brands:").Append(brandsJson).Append(',')
          .Append("fullList:").Append(fullBrandsJson).Append(',')
          .Append("ua:").Append(JsStr(p.UserAgent)).Append(',')
          .Append("appVer:").Append(JsStr(p.AppVersion)).Append(',')
          .Append("pv:").Append(JsStr(p.PlatformVersion)).Append(',')
          .Append("uaFull:").Append(JsStr(p.ChromeFull)).Append(',')
          .Append("cores:").Append(p.HardwareConcurrency.ToString(CultureInfo.InvariantCulture)).Append(',')
          .Append("mem:").Append(p.DeviceMemory.ToString(CultureInfo.InvariantCulture)).Append(',')
          .Append("cSeed:").Append(p.CanvasNoiseSeed.ToString(CultureInfo.InvariantCulture)).Append(',')
          .Append("aBias:").Append(p.AudioNoiseBias.ToString("R", CultureInfo.InvariantCulture)).Append(',')
          .Append("batL:").Append(p.BatteryLevel.ToString("0.00", CultureInfo.InvariantCulture)).Append(',')
          .Append("batC:").Append(p.BatteryCharging ? "true" : "false").Append(',')
          .Append("batD:").Append(p.BatteryDurationSec.ToString(CultureInfo.InvariantCulture)).Append(',')
          .Append("tz:").Append(JsStr(needJsTz ? p.Timezone : "")).Append(',')
          .Append("lang:").Append(JsStr(p.Language)).Append(',')
          .Append("rtc:").Append(blockWebRtcLeak ? "true" : "false").Append(',')
          .Append("httpProxy:").Append(hasPlainHttpProxy ? "true" : "false")
          .Append("};")
          .Append("function applyToScope(G,isWorker){")
          .Append("if(!G||PATCHED_WINS.has(G))return;PATCHED_WINS.add(G);")
          .Append("function markNative(fn,name,len){try{")
          .Append("if(typeof name==='string')Object.defineProperty(fn,'name',{value:name,configurable:true});")
          .Append("if(typeof len==='number')Object.defineProperty(fn,'length',{value:len,configurable:true});")
          .Append("NATIVE_MAP.set(fn,'function '+(name||'')+'() { [native code] }');")
          .Append("}catch(e){}return fn;}")
          .Append("function makeMethod(name,len,impl){var o={[name](...a){return impl.apply(this,a);}};return markNative(o[name],name,len);}")
          .Append("function patchFuncProto(FP){try{if(!FP||PATCHED_WINS.has(FP))return;PATCHED_WINS.add(FP);var oTS=FP.toString;FP.toString=makeMethod('toString',0,function(){return NATIVE_MAP.has(this)?NATIVE_MAP.get(this):oTS.call(this);});}catch(e){}}")
          .Append("patchFuncProto(G.Function&&G.Function.prototype);")
          .Append("patchFuncProto(Object.getPrototypeOf(markNative));")
          .Append("function defProtoGetter(proto,prop,impl){try{if(!proto)return;var g=makeMethod('get '+prop,0,impl);Object.defineProperty(proto,prop,{get:g,set:undefined,configurable:true,enumerable:true});}catch(e){}}")
          .Append("var navCtor=G.Navigator||G.WorkerNavigator;")
          .Append("var navProto=(navCtor&&navCtor.prototype)||(G.navigator&&Object.getPrototypeOf(G.navigator));")
          .Append("function checkNav(self){if(navCtor&&!(self instanceof navCtor))throw new G.TypeError('Illegal invocation');}")

          // 1. Windows Desktop Navigator & NavigatorUAData 原型自洽（零自有属性）
          .Append("if(CFG.spoof){")
          .Append("try{")
          .Append("defProtoGetter(navProto,'hardwareConcurrency',function(){checkNav(this);return CFG.cores;});")
          .Append("defProtoGetter(navProto,'deviceMemory',function(){checkNav(this);return CFG.mem;});")
          .Append("defProtoGetter(navProto,'platform',function(){checkNav(this);return 'Win32';});")
          .Append("defProtoGetter(navProto,'userAgent',function(){checkNav(this);return CFG.ua;});")
          .Append("defProtoGetter(navProto,'appVersion',function(){checkNav(this);return CFG.appVer;});")
          .Append("}catch(e){}")
          .Append("try{")
          .Append("var frozenBrands=Object.freeze(CFG.brands.map(function(b){return Object.freeze({brand:b.brand,version:b.version});}));")
          .Append("var frozenFull=Object.freeze(CFG.fullList.map(function(b){return Object.freeze({brand:b.brand,version:b.version});}));")
          .Append("var highAll={architecture:'x86',bitness:'64',model:'',platformVersion:CFG.pv,uaFullVersion:CFG.uaFull,fullVersionList:frozenFull,wow64:false,formFactors:['Desktop']};")
          .Append("var uadCtor=G.NavigatorUAData;")
          .Append("var uadProto=uadCtor&&uadCtor.prototype;")
          .Append("if(uadProto){")
          .Append("function checkUad(self){if(uadCtor&&!(self instanceof uadCtor))throw new G.TypeError('Illegal invocation');}")
          .Append("defProtoGetter(uadProto,'brands',function(){checkUad(this);return frozenBrands;});")
          .Append("defProtoGetter(uadProto,'mobile',function(){checkUad(this);return false;});")
          .Append("defProtoGetter(uadProto,'platform',function(){checkUad(this);return 'Windows';});")
          .Append("Object.defineProperty(uadProto,'getHighEntropyValues',{value:makeMethod('getHighEntropyValues',1,function(hints){checkUad(this);var out={brands:frozenBrands,mobile:false,platform:'Windows'};if(Array.isArray(hints)){for(var i=0;i<hints.length;i++){var k=hints[i];if(Object.prototype.hasOwnProperty.call(highAll,k))out[k]=highAll[k];}}return G.Promise.resolve(out);}),configurable:true,enumerable:true,writable:true});")
          .Append("Object.defineProperty(uadProto,'toJSON',{value:makeMethod('toJSON',0,function(){checkUad(this);return {brands:frozenBrands,mobile:false,platform:'Windows'};}),configurable:true,enumerable:true,writable:true});")
          .Append("}}catch(e){}")

          // 2. Canvas 2D + OffscreenCanvas 固定 24 点边缘非破坏微扰
          .Append("var cSeed=CFG.cSeed;")
          .Append("function applyEdgeNoise(img,ox,oy,fullW,fullH){")
          .Append("if(!img||!img.data||fullW<16||fullH<16||fullW>512||fullH>512)return;")
          .Append("var d=img.data,w=img.width,h=img.height,ch=cSeed%3,seen=Object.create(null),mods=[];")
          .Append("for(var k=0;k<24;k++){")
          .Append("var gx=(((cSeed+k*7919)>>>0)%Math.max(1,fullW-2))+1;")
          .Append("var gy=(((cSeed*31+k*6271)>>>0)%Math.max(1,fullH-2))+1;")
          .Append("var key=gx+','+gy;if(seen[key])continue;seen[key]=1;")
          .Append("var lx=gx-ox,ly=gy-oy;")
          .Append("if(lx<1||lx>=w||ly<0||ly>=h)continue;")
          .Append("var idx=(ly*w+lx)*4,a=d[idx+3];")
          .Append("if(a<=16)continue;")
          .Append("var nIdx=(ly*w+lx-1)*4;")
          .Append("var isEdge=(a<248)||(d[idx]!==d[nIdx]||d[idx+1]!==d[nIdx+1]||d[idx+2]!==d[nIdx+2]||d[idx+3]!==d[nIdx+3]);")
          .Append("if(isEdge)mods.push(idx+ch);}")
          .Append("for(var m=0;m<mods.length;m++)d[mods[m]]=d[mods[m]]^1;}")
          .Append("try{")
          .Append("var off2d=new WeakSet();")
          .Append("var origOffCtx=G.OffscreenCanvas&&G.OffscreenCanvas.prototype.getContext;")
          .Append("var origOffImg=G.OffscreenCanvasRenderingContext2D&&G.OffscreenCanvasRenderingContext2D.prototype.getImageData;")
          .Append("if(origOffCtx&&origOffImg){")
          .Append("G.OffscreenCanvas.prototype.getContext=makeMethod('getContext',1,function(type){var ctx=origOffCtx.apply(this,arguments);if(ctx&&type==='2d')off2d.add(this);return ctx;});")
          .Append("G.OffscreenCanvasRenderingContext2D.prototype.getImageData=makeMethod('getImageData',4,function(sx,sy,sw,sh){")
          .Append("var img=origOffImg.apply(this,arguments);")
          .Append("try{var cv=this&&this.canvas;if(cv&&off2d.has(cv)&&cv.width<=512&&cv.height<=512){applyEdgeNoise(img,Math.floor(sx||0),Math.floor(sy||0),cv.width,cv.height);}}catch(e){}")
          .Append("return img;});")
          .Append("var origCTB=G.OffscreenCanvas.prototype.convertToBlob;")
          .Append("if(origCTB){G.OffscreenCanvas.prototype.convertToBlob=makeMethod('convertToBlob',0,function(){try{if(off2d.has(this)&&this.width>=16&&this.height>=16&&this.width<=512&&this.height<=512){var sctx=origOffCtx.call(this,'2d');if(sctx){var img=origOffImg.call(sctx,0,0,this.width,this.height);applyEdgeNoise(img,0,0,this.width,this.height);var tmp=new G.OffscreenCanvas(this.width,this.height);var tctx=origOffCtx.call(tmp,'2d');if(tctx){tctx.putImageData(img,0,0);return origCTB.apply(tmp,arguments);}}}}catch(e){}return origCTB.apply(this,arguments);});}")
          .Append("}}catch(e){}")

          // Window 专属：HTMLCanvasElement / WebAudio / BatteryManager
          .Append("if(!isWorker){")
          .Append("try{")
          .Append("var canvases2d=new WeakSet(),scratchCv=null,scratchCtx=null;")
          .Append("var origGetCtx=G.HTMLCanvasElement&&G.HTMLCanvasElement.prototype.getContext;")
          .Append("var origGetImgData=G.CanvasRenderingContext2D&&G.CanvasRenderingContext2D.prototype.getImageData;")
          .Append("if(origGetCtx&&origGetImgData){")
          .Append("G.HTMLCanvasElement.prototype.getContext=makeMethod('getContext',1,function(type){var ctx=origGetCtx.apply(this,arguments);if(ctx&&type==='2d')canvases2d.add(this);return ctx;});")
          .Append("function cloneAndNudge(src){try{")
          .Append("if(!src||!canvases2d.has(src)||src.width<16||src.height<16||src.width>512||src.height>512)return null;")
          .Append("var sctx=origGetCtx.call(src,'2d');if(!sctx)return null;")
          .Append("var img=origGetImgData.call(sctx,0,0,src.width,src.height);")
          .Append("applyEdgeNoise(img,0,0,src.width,src.height);")
          .Append("if(!scratchCv){scratchCv=G.document.createElement('canvas');scratchCtx=origGetCtx.call(scratchCv,'2d');}")
          .Append("if(!scratchCtx)return null;")
          .Append("if(scratchCv.width!==src.width)scratchCv.width=src.width;")
          .Append("if(scratchCv.height!==src.height)scratchCv.height=src.height;")
          .Append("scratchCtx.putImageData(img,0,0);return scratchCv;}catch(e){return null;}}")
          .Append("var origToDataURL=G.HTMLCanvasElement.prototype.toDataURL;")
          .Append("G.HTMLCanvasElement.prototype.toDataURL=makeMethod('toDataURL',0,function(){var cl=cloneAndNudge(this);return origToDataURL.apply(cl||this,arguments);});")
          .Append("var origToBlob=G.HTMLCanvasElement.prototype.toBlob;")
          .Append("if(origToBlob){G.HTMLCanvasElement.prototype.toBlob=makeMethod('toBlob',1,function(){var cl=cloneAndNudge(this);return origToBlob.apply(cl||this,arguments);});}")
          .Append("G.CanvasRenderingContext2D.prototype.getImageData=makeMethod('getImageData',4,function(sx,sy,sw,sh){")
          .Append("var img=origGetImgData.apply(this,arguments);")
          .Append("try{var cv=this&&this.canvas;if(cv&&canvases2d.has(cv)&&cv.width<=512&&cv.height<=512){applyEdgeNoise(img,Math.floor(sx||0),Math.floor(sy||0),cv.width,cv.height);}}catch(e){}")
          .Append("return img;});}}catch(e){}")

          // 3. WebAudio + AnalyserNode
          .Append("try{")
          .Append("var aBias=CFG.aBias,nudgedChannels=new WeakMap();")
          .Append("function isChNudged(buf,ch){var s=nudgedChannels.get(buf);return !!(s&&s.has(ch));}")
          .Append("function markChNudged(buf,ch){var s=nudgedChannels.get(buf);if(!s){s=new Set();nudgedChannels.set(buf,s);}s.add(ch);}")
          .Append("if(G.AudioBuffer&&G.AudioBuffer.prototype.getChannelData){")
          .Append("var origGCD=G.AudioBuffer.prototype.getChannelData;")
          .Append("G.AudioBuffer.prototype.getChannelData=makeMethod('getChannelData',1,function(ch){")
          .Append("var arr=origGCD.apply(this,arguments);")
          .Append("try{var c=ch|0;if(arr&&!isChNudged(this,c)){var len=arr.length,bs=len>4600?4500:0,be=Math.min(len,bs+500),mod=false;")
          .Append("for(var g=bs;g<be;g+=17){if(Math.abs(arr[g])>1e-6){arr[g]+=aBias;mod=true;}}")
          .Append("if(mod)markChNudged(this,c);}}catch(e){}")
          .Append("return arr;});")
          .Append("var origCFC=G.AudioBuffer.prototype.copyFromChannel;")
          .Append("if(origCFC){G.AudioBuffer.prototype.copyFromChannel=makeMethod('copyFromChannel',2,function(dest,ch,startIn){")
          .Append("origCFC.apply(this,arguments);")
          .Append("try{var c=ch|0;if(dest&&!isChNudged(this,c)){var bufLen=this.length||dest.length,off=startIn?(startIn>>>0):0,bs=bufLen>4600?4500:0,be=Math.min(bufLen,bs+500);")
          .Append("for(var g=bs;g<be;g+=17){var li=g-off;if(li>=0&&li<dest.length&&Math.abs(dest[li])>1e-6)dest[li]+=aBias;}}}catch(e){}});}}")
          .Append("if(G.AnalyserNode&&G.AnalyserNode.prototype){")
          .Append("['getFloatFrequencyData','getFloatTimeDomainData'].forEach(function(fn){")
          .Append("var orig=G.AnalyserNode.prototype[fn];if(typeof orig!=='function')return;")
          .Append("G.AnalyserNode.prototype[fn]=makeMethod(fn,1,function(arr){orig.apply(this,arguments);try{if(arr&&arr.length>16){for(var i=3;i<arr.length;i+=29){if(Number.isFinite(arr[i])&&Math.abs(arr[i])>1e-5)arr[i]+=aBias;}}}catch(e){}});});}")
          .Append("}catch(e){}")

          // 4. BatteryManager
          .Append("try{")
          .Append("var batCtor=G.BatteryManager;")
          .Append("var batProto=batCtor&&batCtor.prototype;")
          .Append("if(batProto){")
          .Append("var bootMs=Date.now();")
          .Append("function checkBat(self){if(batCtor&&!(self instanceof batCtor))throw new G.TypeError('Illegal invocation');}")
          .Append("function curBatLevel(){var elapsedMin=(Date.now()-bootMs)/60000;var delta=CFG.batC?(elapsedMin*0.004):(-elapsedMin*0.002);return Math.round(Math.max(0.15,Math.min(1.0,CFG.batL+delta))*100)/100;}")
          .Append("defProtoGetter(batProto,'charging',function(){checkBat(this);return CFG.batC;});")
          .Append("defProtoGetter(batProto,'level',function(){checkBat(this);return curBatLevel();});")
          .Append("defProtoGetter(batProto,'chargingTime',function(){checkBat(this);if(!CFG.batC)return Infinity;if(curBatLevel()>=1.0)return 0;return Math.max(60,CFG.batD-Math.floor((Date.now()-bootMs)/1000));});")
          .Append("defProtoGetter(batProto,'dischargingTime',function(){checkBat(this);return CFG.batC?Infinity:Math.max(300,CFG.batD-Math.floor((Date.now()-bootMs)/1000));});")
          .Append("}}catch(e){}")
          .Append("}") // end if(!isWorker)
          .Append("}") // end if(CFG.spoof)

          // 5. 语言全链条自洽（Navigator + Intl + Number/String + SpeechSynthesis TTS 过滤）
          .Append("if(CFG.lang){")
          .Append("try{")
          .Append("var targetLang=CFG.lang,dash=targetLang.indexOf('-'),baseLang=dash>0?targetLang.slice(0,dash):'';")
          .Append("var targetLangs=Object.freeze(baseLang?[targetLang,baseLang]:[targetLang]);")
          .Append("function normLoc(loc){return (loc===undefined||(Array.isArray(loc)&&loc.length===0))?targetLang:loc;}")
          .Append("defProtoGetter(navProto,'language',function(){checkNav(this);return targetLang;});")
          .Append("defProtoGetter(navProto,'languages',function(){checkNav(this);return targetLangs;});")
          .Append("['NumberFormat','Collator','PluralRules','RelativeTimeFormat','ListFormat','DisplayNames','Segmenter'].forEach(function(cn){")
          .Append("var OrigC=G.Intl&&G.Intl[cn];if(typeof OrigC!=='function')return;")
          .Append("var Wrapped=markNative(function(loc,opt){return new OrigC(normLoc(loc),opt);},cn,0);")
          .Append("Wrapped.prototype=OrigC.prototype;if(OrigC.supportedLocalesOf)Wrapped.supportedLocalesOf=OrigC.supportedLocalesOf;")
          .Append("try{Object.defineProperty(Wrapped.prototype,'constructor',{value:Wrapped,configurable:true,writable:true});}catch(e){}")
          .Append("G.Intl[cn]=Wrapped;});")
          .Append("var origNumLoc=G.Number.prototype.toLocaleString;")
          .Append("if(origNumLoc){G.Number.prototype.toLocaleString=makeMethod('toLocaleString',0,function(loc,opt){return origNumLoc.call(this,normLoc(loc),opt);});}")
          .Append("var origStrCmp=G.String.prototype.localeCompare;")
          .Append("if(origStrCmp){G.String.prototype.localeCompare=makeMethod('localeCompare',1,function(that,loc,opt){return origStrCmp.call(this,that,normLoc(loc),opt);});}")
          .Append("try{var ssProto=(G.SpeechSynthesis&&G.SpeechSynthesis.prototype)||(G.speechSynthesis&&Object.getPrototypeOf(G.speechSynthesis));")
          .Append("if(ssProto&&typeof ssProto.getVoices==='function'){var origGV=ssProto.getVoices;var matchPrefix=(baseLang||targetLang).toLowerCase();")
          .Append("ssProto.getVoices=makeMethod('getVoices',0,function(){var list=origGV.apply(this,arguments);if(!Array.isArray(list))return list;return list.filter(function(v){var vl=String(v&&v.lang||'').toLowerCase();return vl===matchPrefix||vl.indexOf(matchPrefix+'-')===0||vl.indexOf(matchPrefix+'_')===0;});});}}catch(e){}")
          .Append("}catch(e){}}")

          // 6. 时区 + 默认语言全链条自洽（CDP 原生时区生效时仅保留语言链路；未生效时启用完整 Date/Intl 兜底）
          .Append("if(CFG.tz||CFG.lang){")
          .Append("try{")
          .Append("var targetTz=CFG.tz,targetLoc=CFG.lang;")
          .Append("function normDateLoc(loc){return (targetLoc&&(loc===undefined||(Array.isArray(loc)&&loc.length===0)))?targetLoc:loc;}")
          .Append("var OrigDTF=G.Intl.DateTimeFormat,explicitTzSet=new WeakSet();")
          .Append("var origResolved=OrigDTF.prototype.resolvedOptions;")
          .Append("OrigDTF.prototype.resolvedOptions=makeMethod('resolvedOptions',0,function(){var o=origResolved.apply(this,arguments);try{if(o&&targetTz&&!explicitTzSet.has(this))o.timeZone=targetTz;}catch(e){}return o;});")
          .Append("var WrappedDTF=markNative(function(locales,options){var loc=normDateLoc(locales);var opts=options?Object.assign({},options):{};var hadTz=!!opts.timeZone;if(targetTz&&!hadTz)opts.timeZone=targetTz;var inst=new OrigDTF(loc,opts);if(hadTz)explicitTzSet.add(inst);return inst;},'DateTimeFormat',0);")
          .Append("WrappedDTF.prototype=OrigDTF.prototype;WrappedDTF.supportedLocalesOf=OrigDTF.supportedLocalesOf;")
          .Append("try{Object.defineProperty(WrappedDTF.prototype,'constructor',{value:WrappedDTF,configurable:true,writable:true});}catch(e){}")
          .Append("G.Intl.DateTimeFormat=WrappedDTF;")
          .Append("if(targetTz){")
          .Append("var OrigDate=G.Date;")
          .Append("var origDateParse=OrigDate.parse;")
          .Append("var MON_MAP={Jan:0,Feb:1,Mar:2,Apr:3,May:4,Jun:5,Jul:6,Aug:7,Sep:8,Oct:9,Nov:10,Dec:11};")
          .Append("var DAY_MAP={Sun:0,Mon:1,Tue:2,Wed:3,Thu:4,Fri:5,Sat:6};")
          .Append("var LOCAL_ISO_RE=/^(\\d{4})-(\\d{2})-(\\d{2})[T ](\\d{2}):(\\d{2})(?::(\\d{2})(?:\\.(\\d{1,3}))?)?$/;")
          .Append("var tzFmt=new OrigDTF('en-US',{timeZone:targetTz,hour12:false,weekday:'short',month:'short',day:'2-digit',year:'numeric',hour:'2-digit',minute:'2-digit',second:'2-digit',timeZoneName:'long'});")
          .Append("var lastTzSec=NaN,lastTzParts=null;")
          .Append("function utcFromParts(yr,mo,da,h,mi,s,ms){var tmp=new OrigDate(0);tmp.setUTCFullYear(yr,mo,da);tmp.setUTCHours(h,mi,s,ms||0);return tmp.getTime();}")
          .Append("function tzParts(d){var t=d.getTime();var sec=Math.floor(t/1000);if(sec===lastTzSec&&lastTzParts)return lastTzParts;var parts=tzFmt.formatToParts(d);var m={};for(var i=0;i<parts.length;i++)m[parts[i].type]=parts[i].value;lastTzSec=sec;lastTzParts=m;return m;}")
          .Append("function tzOffsetMin(d){var t=d.getTime();if(isNaN(t))return NaN;var m=tzParts(d);var h=m.hour==='24'?0:+m.hour;var asUtc=utcFromParts(+m.year,MON_MAP[m.month]||0,+m.day,h,+m.minute,+m.second,d.getUTCMilliseconds());return Math.round((t-asUtc)/60000);}")
          .Append("function wallToUtcMs(y,mo,da,h,mi,s,ms,mapTwoDigit){var yr=(mapTwoDigit&&y>=0&&y<=99)?(1900+y):y;var guess=utcFromParts(yr,mo,da,h,mi,s,ms);if(isNaN(guess))return NaN;var o1=tzOffsetMin(new OrigDate(guess));if(isNaN(o1))return NaN;var u1=guess+o1*60000;var o2=tzOffsetMin(new OrigDate(u1));return isNaN(o2)?u1:(guess+o2*60000);}")
          .Append("function wallNums(d){var m=tzParts(d);return [+m.year,MON_MAP[m.month]||0,+m.day,m.hour==='24'?0:+m.hour,+m.minute,+m.second,d.getUTCMilliseconds()];}")
          .Append("function pad2(n){return n<10?'0'+n:''+n;}")
          .Append("function padYear(y){var a=Math.abs(y),s=String(a);while(s.length<4)s='0'+s;return y<0?'-'+s:s;}")
          .Append("function fmtGmt(offMin){var sign=offMin<=0?'+':'-';var a=Math.abs(offMin);return 'GMT'+sign+pad2(Math.floor(a/60))+pad2(a%60);}")
          .Append("var dp=OrigDate.prototype;")
          .Append("dp.getTimezoneOffset=makeMethod('getTimezoneOffset',0,function(){return tzOffsetMin(this);});")
          .Append("dp.getFullYear=makeMethod('getFullYear',0,function(){return isNaN(this.getTime())?NaN:+tzParts(this).year;});")
          .Append("dp.getYear=makeMethod('getYear',0,function(){return isNaN(this.getTime())?NaN:(+tzParts(this).year-1900);});")
          .Append("dp.getMonth=makeMethod('getMonth',0,function(){return isNaN(this.getTime())?NaN:(MON_MAP[tzParts(this).month]||0);});")
          .Append("dp.getDate=makeMethod('getDate',0,function(){return isNaN(this.getTime())?NaN:+tzParts(this).day;});")
          .Append("dp.getDay=makeMethod('getDay',0,function(){return isNaN(this.getTime())?NaN:(DAY_MAP[tzParts(this).weekday]||0);});")
          .Append("dp.getHours=makeMethod('getHours',0,function(){if(isNaN(this.getTime()))return NaN;var h=tzParts(this).hour;return h==='24'?0:+h;});")
          .Append("dp.getMinutes=makeMethod('getMinutes',0,function(){return isNaN(this.getTime())?NaN:+tzParts(this).minute;});")
          .Append("dp.getSeconds=makeMethod('getSeconds',0,function(){return isNaN(this.getTime())?NaN:+tzParts(this).second;});")
          .Append("function applySet(d,fn){if(isNaN(d.getTime()))return NaN;var w=wallNums(d);fn(w);var u=wallToUtcMs(w[0],w[1],w[2],w[3],w[4],w[5],w[6],false);return d.setTime(u);}")
          .Append("dp.setFullYear=makeMethod('setFullYear',3,function(y,m,da){var al=arguments.length;if(isNaN(this.getTime())){return this.setTime(wallToUtcMs(+y,al>=2?+m:0,al>=3?+da:1,0,0,0,0,false));}return applySet(this,function(w){w[0]=+y;if(al>=2)w[1]=+m;if(al>=3)w[2]=+da;});});")
          .Append("dp.setYear=makeMethod('setYear',1,function(y){var ny=+y;if(isNaN(ny))return this.setTime(NaN);var fy=(ny>=0&&ny<=99)?(1900+ny):ny;return dp.setFullYear.call(this,fy);});")
          .Append("dp.setMonth=makeMethod('setMonth',2,function(m,da){var al=arguments.length;return applySet(this,function(w){w[1]=+m;if(al>=2)w[2]=+da;});});")
          .Append("dp.setDate=makeMethod('setDate',1,function(da){return applySet(this,function(w){w[2]=+da;});});")
          .Append("dp.setHours=makeMethod('setHours',4,function(h,mi,s,ms){var al=arguments.length;return applySet(this,function(w){w[3]=+h;if(al>=2)w[4]=+mi;if(al>=3)w[5]=+s;if(al>=4)w[6]=+ms;});});")
          .Append("dp.setMinutes=makeMethod('setMinutes',3,function(mi,s,ms){var al=arguments.length;return applySet(this,function(w){w[4]=+mi;if(al>=2)w[5]=+s;if(al>=3)w[6]=+ms;});});")
          .Append("dp.setSeconds=makeMethod('setSeconds',2,function(s,ms){var al=arguments.length;return applySet(this,function(w){w[5]=+s;if(al>=2)w[6]=+ms;});});")
          .Append("dp.setMilliseconds=makeMethod('setMilliseconds',1,function(ms){return applySet(this,function(w){w[6]=+ms;});});")
          .Append("var origDateStr=dp.toDateString,origTimeStr=dp.toTimeString,origFullStr=dp.toString;")
          .Append("dp.toDateString=makeMethod('toDateString',0,function(){if(isNaN(this.getTime()))return origDateStr.call(this);var m=tzParts(this);return m.weekday+' '+m.month+' '+m.day+' '+padYear(+m.year);});")
          .Append("dp.toTimeString=makeMethod('toTimeString',0,function(){if(isNaN(this.getTime()))return origTimeStr.call(this);var m=tzParts(this);var h=m.hour==='24'?'00':m.hour;return h+':'+m.minute+':'+m.second+' '+fmtGmt(tzOffsetMin(this))+' ('+(m.timeZoneName||targetTz)+')';});")
          .Append("dp.toString=makeMethod('toString',0,function(){if(isNaN(this.getTime()))return origFullStr.call(this);return this.toDateString()+' '+this.toTimeString();});")
          .Append("function parseInTz(str){if(typeof str==='string'){var mt=LOCAL_ISO_RE.exec(str.trim());if(mt){var msStr=(mt[7]||'0').padEnd(3,'0');return wallToUtcMs(+mt[1],+mt[2]-1,+mt[3],+mt[4],+mt[5],+(mt[6]||0),+msStr,false);}}return origDateParse.call(OrigDate,str);}")
          .Append("Object.defineProperty(OrigDate,'parse',{value:makeMethod('parse',1,parseInTz),writable:true,enumerable:false,configurable:true});")
          .Append("var PatchedDate=new Proxy(OrigDate,{")
          .Append("apply:function(t,thisArg,args){return new OrigDate().toString();},")
          .Append("construct:function(t,args,newTarget){")
          .Append("if(args.length>=2){var u=wallToUtcMs(+args[0],+args[1],args.length>=3?+args[2]:1,args.length>=4?+args[3]:0,args.length>=5?+args[4]:0,args.length>=6?+args[5]:0,args.length>=7?+args[6]:0,true);return Reflect.construct(OrigDate,[u],newTarget===PatchedDate?OrigDate:newTarget);}")
          .Append("if(args.length===1&&typeof args[0]==='string'){var mt=LOCAL_ISO_RE.exec(args[0].trim());if(mt){return Reflect.construct(OrigDate,[parseInTz(args[0])],newTarget===PatchedDate?OrigDate:newTarget);}}")
          .Append("return Reflect.construct(OrigDate,args,newTarget===PatchedDate?OrigDate:newTarget);}});")
          .Append("NATIVE_MAP.set(PatchedDate,'function Date() { [native code] }');")
          .Append("try{Object.defineProperty(dp,'constructor',{value:PatchedDate,configurable:true,writable:true});}catch(e){}")
          .Append("G.Date=PatchedDate;")
          .Append("}") // end if(targetTz)
          .Append("['toLocaleString','toLocaleDateString','toLocaleTimeString'].forEach(function(fn){")
          .Append("var orig=G.Date.prototype[fn];if(!orig)return;")
          .Append("G.Date.prototype[fn]=makeMethod(fn,0,function(loc,opt){var l=normDateLoc(loc);var o=opt?Object.assign({},opt):{};if(targetTz&&!o.timeZone)o.timeZone=targetTz;return orig.call(this,l,o);});});")
          .Append("}catch(e){}}")

          // 7. WebRTC 防泄露（配合浏览器层 disable_non_proxied_udp）：
          // - 第三方域：有代理或开启指纹隔离时锁 relay + 清空 iceServers=[]，彻底封堵 STUN/UDP 探测；
          // - muse.ai / meta.ai：纯 HTTP/HTTPS 代理下锁 relay 并剔除 stun:/transport=udp（保留代理可穿透的 turns:/tcp）。
          .Append("if(!isWorker&&(CFG.rtc||CFG.httpProxy)){")
          .Append("try{")
          .Append("var rtcHost=(G.location&&G.location.hostname||'').toLowerCase();")
          .Append("var isMuseCallHost=(rtcHost==='muse.ai'||rtcHost.endsWith('.muse.ai')||rtcHost==='meta.ai'||rtcHost.endsWith('.meta.ai'));")
          .Append("var useThirdPartyBlock=!isMuseCallHost&&CFG.rtc;")
          .Append("var useMuseProxyFilter=isMuseCallHost&&CFG.httpProxy;")
          .Append("var OrigPC=(useThirdPartyBlock||useMuseProxyFilter)&&(G.RTCPeerConnection||G.webkitRTCPeerConnection);")
          .Append("if(OrigPC){")
          .Append("var origRtcCfgMap=new WeakMap();")
          .Append("function saveOrigCfg(pc,cfg){try{var arr=Array.isArray(cfg&&cfg.iceServers)?cfg.iceServers.slice():[];origRtcCfgMap.set(pc,{iceServers:arr,iceTransportPolicy:(cfg&&cfg.iceTransportPolicy)||'all'});}catch(e){}}")
          .Append("function filterTcpTurnServers(servers){if(!Array.isArray(servers))return [];var out=[];for(var i=0;i<servers.length;i++){var s=servers[i];if(!s||!s.urls)continue;var us=Array.isArray(s.urls)?s.urls:[s.urls];var kept=us.filter(function(u){return typeof u==='string'&&/^turns?:/i.test(u)&&!/transport=udp/i.test(u);});if(kept.length>0){var cp=Object.assign({},s);cp.urls=Array.isArray(s.urls)?kept:kept[0];out.push(cp);}}return out;}")
          .Append("function patchRtcCfg(cfg){var c=cfg?Object.assign({},cfg):{};c.iceServers=useMuseProxyFilter?filterTcpTurnServers(c.iceServers):[];c.iceTransportPolicy='relay';return c;}")
          .Append("var origSetCfg=OrigPC.prototype.setConfiguration;")
          .Append("if(origSetCfg){OrigPC.prototype.setConfiguration=makeMethod('setConfiguration',1,function(cfg){saveOrigCfg(this,cfg);return origSetCfg.call(this,patchRtcCfg(cfg));});}")
          .Append("var origGetCfg=OrigPC.prototype.getConfiguration;")
          .Append("if(origGetCfg){OrigPC.prototype.getConfiguration=makeMethod('getConfiguration',0,function(){var res=origGetCfg.apply(this,arguments);var saved=origRtcCfgMap.get(this);if(res&&saved){try{res.iceServers=saved.iceServers.slice();res.iceTransportPolicy=saved.iceTransportPolicy;}catch(e){}}return res;});}")
          .Append("var PatchedPC=markNative(function(cfg,constraints){var inst=new OrigPC(patchRtcCfg(cfg),constraints);saveOrigCfg(inst,cfg);return inst;},'RTCPeerConnection',0);")
          .Append("PatchedPC.prototype=OrigPC.prototype;")
          .Append("try{Object.defineProperty(PatchedPC.prototype,'constructor',{value:PatchedPC,configurable:true,writable:true});}catch(e){}")
          .Append("if(OrigPC.generateCertificate)PatchedPC.generateCertificate=OrigPC.generateCertificate;")
          .Append("G.RTCPeerConnection=PatchedPC;if(G.webkitRTCPeerConnection)G.webkitRTCPeerConnection=PatchedPC;")
          .Append("}}catch(e){}}")

          // 8. 动态同源 iframe 与 Blob Worker/SharedWorker 同步补丁
          .Append("if(!isWorker){")
          .Append("try{")
          .Append("var iframeProto=G.HTMLIFrameElement&&G.HTMLIFrameElement.prototype;")
          .Append("var origCwGet=null;")
          .Append("if(iframeProto){")
          .Append("var cwDesc=Object.getOwnPropertyDescriptor(iframeProto,'contentWindow');")
          .Append("origCwGet=cwDesc&&cwDesc.get;")
          .Append("if(origCwGet){Object.defineProperty(iframeProto,'contentWindow',{get:makeMethod('get contentWindow',0,function(){var cw=origCwGet.call(this);try{if(cw&&cw.Object)applyToScope(cw,false);}catch(e){}return cw;}),configurable:true,enumerable:true});}")
          .Append("var cdDesc=Object.getOwnPropertyDescriptor(iframeProto,'contentDocument');")
          .Append("if(cdDesc&&cdDesc.get){Object.defineProperty(iframeProto,'contentDocument',{get:makeMethod('get contentDocument',0,function(){var cd=cdDesc.get.call(this);try{if(cd&&cd.defaultView)applyToScope(cd.defaultView,false);}catch(e){}return cd;}),configurable:true,enumerable:true});}")
          .Append("}")
          .Append("function patchIframeEl(fr){try{var cw=origCwGet?origCwGet.call(fr):fr.contentWindow;if(cw&&cw.Object)applyToScope(cw,false);}catch(e){}}")
          .Append("function patchIframeNode(el){try{")
          .Append("if(!el||el.nodeType!==1)return;")
          .Append("if(el.tagName==='IFRAME'){patchIframeEl(el);return;}")
          .Append("if(!el.firstElementChild)return;")
          .Append("var ifs=el.getElementsByTagName('iframe');for(var i=0;i<ifs.length;i++)patchIframeEl(ifs[i]);")
          .Append("}catch(e){}}")
          .Append("function collectFragIframes(frag){if(!frag||frag.nodeType!==11||!frag.firstElementChild)return null;try{var q=frag.querySelectorAll('iframe');return (q&&q.length)?Array.prototype.slice.call(q):null;}catch(e){return null;}}")
          .Append("var nodeProto=G.Node&&G.Node.prototype;")
          .Append("if(nodeProto){")
          .Append("['appendChild','insertBefore','replaceChild'].forEach(function(fn){")
          .Append("var orig=nodeProto[fn];if(typeof orig!=='function')return;")
          .Append("nodeProto[fn]=makeMethod(fn,orig.length,function(){var node=arguments[0],fragIfs=collectFragIframes(node);var r=orig.apply(this,arguments);if(fragIfs){for(var i=0;i<fragIfs.length;i++)patchIframeEl(fragIfs[i]);}else if(node&&node.nodeType===1){patchIframeNode(node);}return r;});});")
          .Append("}")
          .Append("var elProto=G.Element&&G.Element.prototype;")
          .Append("if(elProto){")
          .Append("['append','prepend','before','after'].forEach(function(fn){")
          .Append("var orig=elProto[fn];if(typeof orig!=='function')return;")
          .Append("elProto[fn]=makeMethod(fn,orig.length,function(){var frags=null;for(var j=0;j<arguments.length;j++){var fi=collectFragIframes(arguments[j]);if(fi){if(!frags)frags=fi;else frags=frags.concat(fi);}}var r=orig.apply(this,arguments);if(frags){for(var k=0;k<frags.length;k++)patchIframeEl(frags[k]);}for(var i=0;i<arguments.length;i++){var a=arguments[i];if(a&&a.nodeType===1)patchIframeNode(a);}return r;});});")
          .Append("if(typeof elProto.insertAdjacentElement==='function'){var origIAE=elProto.insertAdjacentElement;elProto.insertAdjacentElement=makeMethod('insertAdjacentElement',2,function(pos,el){var r=origIAE.apply(this,arguments);patchIframeNode(r||el);return r;});}")
          .Append("if(typeof elProto.insertAdjacentHTML==='function'){var origIAH=elProto.insertAdjacentHTML;elProto.insertAdjacentHTML=makeMethod('insertAdjacentHTML',2,function(pos,html){var r=origIAH.apply(this,arguments);if(typeof html==='string'&&/<iframe\\b/i.test(html))patchIframeNode(this.parentNode||this);return r;});}")
          .Append("var ihDesc=Object.getOwnPropertyDescriptor(elProto,'innerHTML');")
          .Append("if(ihDesc&&ihDesc.set){Object.defineProperty(elProto,'innerHTML',{get:ihDesc.get,set:makeMethod('set innerHTML',1,function(v){ihDesc.set.call(this,v);if(typeof v==='string'&&/<iframe\\b/i.test(v))patchIframeNode(this);}),configurable:true,enumerable:true});}")
          .Append("}}catch(e){}")

          .Append("try{")
          .Append("var OrigWorker=G.Worker,OrigSharedWorker=G.SharedWorker;")
          .Append("if((typeof OrigWorker==='function'||typeof OrigSharedWorker==='function')&&G.URL&&G.Blob){")
          .Append("var blobCache=new Map(),pinnedRevokes=new Set(),cachedWorkerBootstrap=null;")
          .Append("var origCreateUrl=G.URL.createObjectURL,origRevokeUrl=G.URL.revokeObjectURL;")
          .Append("if(typeof origCreateUrl==='function'){")
          .Append("G.URL.createObjectURL=makeMethod('createObjectURL',1,function(obj){var u=origCreateUrl.apply(this,arguments);try{if(obj instanceof G.Blob&&obj.size<=512*1024){var t=(obj.type||'').toLowerCase();if(!t||t.indexOf('javascript')>=0||t.indexOf('ecmascript')>=0||t==='text/plain'){blobCache.set(u,obj);if(blobCache.size>8){blobCache.delete(blobCache.keys().next().value);}G.setTimeout(function(){blobCache.delete(u);},15000);}}}catch(e){}return u;});")
          .Append("}")
          .Append("if(typeof origRevokeUrl==='function'){")
          .Append("G.URL.revokeObjectURL=makeMethod('revokeObjectURL',1,function(u){var us=typeof u==='string'?u:(u&&typeof u.href==='string'?u.href:'');if(us&&pinnedRevokes.has(us)){G.setTimeout(function(){pinnedRevokes.delete(us);try{origRevokeUrl.call(G.URL,us);}catch(e){}},4000);return;}if(us)blobCache.delete(us);return origRevokeUrl.apply(this,arguments);});")
          .Append("}")
          .Append("function getWorkerBootstrap(){if(!cachedWorkerBootstrap){cachedWorkerBootstrap='(function(){\\'use strict\\';var PATCHED_WINS=new WeakSet();var NATIVE_MAP=new WeakMap();var CFG='+JSON.stringify(CFG)+';('+applyToScope.toString()+')(self,true);})();\\n';}return cachedWorkerBootstrap;}")
          .Append("function wrapWorkerUrl(scriptUrl,opts){try{")
          .Append("var urlStr=typeof scriptUrl==='string'?scriptUrl:(scriptUrl&&typeof scriptUrl.href==='string'?scriptUrl.href:'');")
          .Append("if(!urlStr||!/^blob:/i.test(urlStr))return null;")
          .Append("var wbStr=getWorkerBootstrap(),origBlob=blobCache.get(urlStr),wrapBlob=null;")
          .Append("if(origBlob){wrapBlob=new G.Blob([wbStr,origBlob],{type:'application/javascript'});}")
          .Append("else if(!opts||opts.type!=='module'){pinnedRevokes.add(urlStr);G.setTimeout(function(){pinnedRevokes.delete(urlStr);},4500);wrapBlob=new G.Blob([wbStr+'importScripts('+JSON.stringify(urlStr)+');'],{type:'application/javascript'});}")
          .Append("if(!wrapBlob)return null;")
          .Append("var wUrl=origCreateUrl.call(G.URL,wrapBlob);")
          .Append("G.setTimeout(function(){try{origRevokeUrl.call(G.URL,wUrl);}catch(e){}},10000);")
          .Append("return wUrl;}catch(e){return null;}}")
          .Append("if(typeof OrigWorker==='function'){")
          .Append("var PatchedWorker=markNative(function(scriptUrl,opts){var wUrl=wrapWorkerUrl(scriptUrl,opts);return new OrigWorker(wUrl||scriptUrl,opts);},'Worker',1);")
          .Append("PatchedWorker.prototype=OrigWorker.prototype;")
          .Append("try{Object.defineProperty(PatchedWorker.prototype,'constructor',{value:PatchedWorker,configurable:true,writable:true});}catch(e){}")
          .Append("G.Worker=PatchedWorker;}")
          .Append("if(typeof OrigSharedWorker==='function'){")
          .Append("var PatchedSW=markNative(function(scriptUrl,opts){var wUrl=wrapWorkerUrl(scriptUrl,typeof opts==='object'?opts:null);return new OrigSharedWorker(wUrl||scriptUrl,opts);},'SharedWorker',1);")
          .Append("PatchedSW.prototype=OrigSharedWorker.prototype;")
          .Append("try{Object.defineProperty(PatchedSW.prototype,'constructor',{value:PatchedSW,configurable:true,writable:true});}catch(e){}")
          .Append("G.SharedWorker=PatchedSW;}")
          .Append("}}catch(e){}")
          .Append("}") // end if(!isWorker)
          .Append("}") // end applyToScope
          .Append("applyToScope(window,false);")
          .Append("})();");
        return js.ToString();
    }

    private static string BuildBrandsArrayJs(IReadOnlyList<BrandEntry> brands, bool full)
    {
        var sb = new StringBuilder("[");
        for (var i = 0; i < brands.Count; i++)
        {
            if (i > 0) sb.Append(',');
            var b = brands[i];
            sb.Append("{brand:").Append(JsStr(b.Brand))
              .Append(",version:").Append(JsStr(full ? b.FullVersion : b.MajorVersion)).Append('}');
        }
        sb.Append(']');
        return sb.ToString();
    }

    private static string JsStr(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "''";
        var sb = new StringBuilder(s.Length + 4);
        sb.Append('\'');
        foreach (var c in s)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '\'': sb.Append("\\'"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\u2028': sb.Append("\\u2028"); break;
                case '\u2029': sb.Append("\\u2029"); break;
                default: sb.Append(c); break;
            }
        }
        sb.Append('\'');
        return sb.ToString();
    }
}
