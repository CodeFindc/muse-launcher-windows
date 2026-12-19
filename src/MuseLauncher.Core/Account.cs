namespace MuseLauncher.Core;

/// <summary>
/// 账号元数据。登录数据由每账号独立的 WebView2 用户数据目录负责持久化。
/// </summary>
public class Account
{
    public Account(long id, string name)
    {
        Id = id;
        Name = name;
    }

    public long Id { get; }
    public string Name { get; set; } = "";

    /// <summary>头像：1-2 个字符或 emoji，默认 "m"</summary>
    public string Avatar { get; set; } = "m";

    /// <summary>自定义图片头像（可为应用数据 avatars 目录文件名，或本地图片完整路径；空表示使用文字头像）</summary>
    public string AvatarImage { get; set; } = "";

    /// <summary>代理地址，空 = 跟随系统网络（支持 http/https/socks5 以及 vless/trojan/ss/hy2/vmess/tuic/singbox 协议）</summary>
    public string Proxy { get; set; } = "";

    /// <summary>若代理来自订阅节点，记录所属订阅 ID（刷新订阅时自动同步同名节点）</summary>
    public string ProxySubId { get; set; } = "";

    /// <summary>若代理来自订阅节点，记录节点备注名</summary>
    public string ProxyNodeName { get; set; } = "";

    /// <summary>取消浏览器的本机地址代理绕过；不是系统级防直连。</summary>
    public bool ForceProxy { get; set; }

    /// <summary>持久化设备指纹随机种子（12位十六进制，空则按账号 ID 派生）</summary>
    public string FpSeed { get; set; } = "";

    /// <summary>账号独立 IANA 时区（如 America/Los_Angeles；空 = 跟随系统）</summary>
    public string FpTimezone { get; set; } = "";

    /// <summary>账号独立 BCP-47 语言（如 en-US / ja-JP；空 = 跟随系统）</summary>
    public string FpLanguage { get; set; } = "";

    /// <summary>标签（侧栏可按标签搜索）</summary>
    public List<string> Tags { get; set; } = new();

    /// <summary>登录态：运行时从 Cookie 探测，不持久化</summary>
    public bool Logged { get; set; }

    public Account Clone() => new(Id, Name)
    {
        Avatar = Avatar,
        AvatarImage = AvatarImage,
        Proxy = Proxy,
        ProxySubId = ProxySubId,
        ProxyNodeName = ProxyNodeName,
        ForceProxy = ForceProxy,
        FpSeed = FpSeed,
        FpTimezone = FpTimezone,
        FpLanguage = FpLanguage,
        Tags = new List<string>(Tags),
        Logged = Logged,
    };
}
