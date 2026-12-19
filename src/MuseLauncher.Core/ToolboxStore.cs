using System.Text;
using System.Text.Json;

namespace MuseLauncher.Core;

/// <summary>
/// 全账号共用工具箱持久化与安全工具（纯 Core，100% 可单元测试）：
/// - 加密记事本：经 ISecretProtector（Windows DPAPI CurrentUser）加密并原子落盘，解密失败绝不覆盖原密文；
/// - 提示词库与共享 JS 脚本库：内置常用模板，支持分类筛选与原子保存；
/// - cURL 导出：严格 POSIX 单引号安全转义（' -> '\''），覆盖 URL、Method 与全部 Header。
/// </summary>
public sealed class ToolboxStore
{
    public static readonly string[] PromptCategories = ["全部", "总结", "代码", "翻译", "写作", "通用"];

    public sealed class NoteItem
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string Title { get; set; } = "";
        public string Content { get; set; } = "";
        public long UpdatedAt { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    public sealed class PromptItem
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string Title { get; set; } = "";
        public string Category { get; set; } = "通用";
        public string Content { get; set; } = "";
    }

    public sealed class ScriptItem
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string Name { get; set; } = "";
        public string Code { get; set; } = "";
    }

    public sealed record NotesLoadResult(List<NoteItem> Notes, bool DecryptFailed);

    private readonly string storageDir;
    private readonly ISecretProtector protector;
    private readonly object ioLock = new();

    public ToolboxStore(string storageDirectory, ISecretProtector protector)
    {
        ArgumentNullException.ThrowIfNull(protector);
        storageDir = storageDirectory;
        this.protector = protector;
    }

    private string NotesPath => Path.Combine(storageDir, "shared_notes.enc");
    private string PromptsPath => Path.Combine(storageDir, "shared_prompts.json");
    private string ScriptsPath => Path.Combine(storageDir, "shared_scripts.json");

    // ------------------- POSIX cURL 安全转义 ------------------- //

    public static string ShellSingleQuote(string? s)
    {
        if (s == null) return "''";
        return "'" + s.Replace("'", "'\\''") + "'";
    }

    public static string BuildCurlCommand(string? method, string? url, IReadOnlyDictionary<string, string>? headers)
    {
        var m = string.IsNullOrWhiteSpace(method) ? "GET" : method.Trim();
        var isAlphaMethod = m.All(c => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'));
        var sb = new StringBuilder("curl -X ")
            .Append(isAlphaMethod ? m : ShellSingleQuote(m))
            .Append(' ')
            .Append(ShellSingleQuote(url ?? ""));
        if (headers != null)
        {
            foreach (var kv in headers)
            {
                sb.Append(" -H ").Append(ShellSingleQuote($"{kv.Key}: {kv.Value}"));
            }
        }
        return sb.ToString();
    }

    // ------------------- 加密记事本 ------------------- //

    public NotesLoadResult LoadNotes()
    {
        lock (ioLock)
        {
            if (!File.Exists(NotesPath))
                return new NotesLoadResult(new List<NoteItem>(), false);
            try
            {
                var enc = File.ReadAllText(NotesPath, Encoding.UTF8).Trim();
                if (enc.Length == 0) return new NotesLoadResult(new List<NoteItem>(), false);
                var plain = protector.Unprotect(enc);
                if (plain == null)
                    return new NotesLoadResult(new List<NoteItem>(), true);
                var list = JsonSerializer.Deserialize<List<NoteItem>>(plain) ?? new List<NoteItem>();
                return new NotesLoadResult(list, false);
            }
            catch
            {
                return new NotesLoadResult(new List<NoteItem>(), true);
            }
        }
    }

    /// <summary>加密并原子落盘；若加密或写入失败返回 false，绝不破坏已有密文。</summary>
    public bool TrySaveNotes(IReadOnlyList<NoteItem> notes)
    {
        lock (ioLock)
        {
            try
            {
                var json = JsonSerializer.Serialize(notes);
                var enc = protector.Protect(json);
                if (string.IsNullOrEmpty(enc)) return false;
                WriteAtomic(NotesPath, enc);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    // ------------------- 提示词库 ------------------- //

    public List<PromptItem> LoadPrompts()
    {
        lock (ioLock)
        {
            if (File.Exists(PromptsPath))
            {
                try
                {
                    var list = JsonSerializer.Deserialize<List<PromptItem>>(File.ReadAllText(PromptsPath, Encoding.UTF8));
                    if (list is { Count: > 0 }) return list;
                }
                catch { }
            }
            return DefaultPrompts();
        }
    }

    public void SavePrompts(IReadOnlyList<PromptItem> prompts)
    {
        lock (ioLock)
        {
            WriteAtomic(PromptsPath, JsonSerializer.Serialize(prompts, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    public static List<PromptItem> DefaultPrompts() =>
    [
        new PromptItem
        {
            Title = "结构化分点总结",
            Category = "总结",
            Content = "请用中文分点总结以上内容的核心结论、关键数据，并给出可执行的下一步清单。",
        },
        new PromptItem
        {
            Title = "深度代码审查",
            Category = "代码",
            Content = "请逐行检查这段代码中的潜在 Bug、并发安全、边界条件与性能瓶颈，并直接给出修复补丁。",
        },
        new PromptItem
        {
            Title = "专业中英互译",
            Category = "翻译",
            Content = "请将以下内容翻译为自然、地道的英文，保留原有技术术语与排版结构。",
        },
        new PromptItem
        {
            Title = "润色与精简表达",
            Category = "写作",
            Content = "请在不改变原意的前提下，润色以下文字，使其逻辑更清晰、措辞更简洁专业。",
        },
    ];

    // ------------------- 共享 JS 脚本库 ------------------- //

    public List<ScriptItem> LoadScripts()
    {
        lock (ioLock)
        {
            if (File.Exists(ScriptsPath))
            {
                try
                {
                    var list = JsonSerializer.Deserialize<List<ScriptItem>>(File.ReadAllText(ScriptsPath, Encoding.UTF8));
                    if (list is { Count: > 0 }) return list;
                }
                catch { }
            }
            return DefaultScripts();
        }
    }

    public void SaveScripts(IReadOnlyList<ScriptItem> scripts)
    {
        lock (ioLock)
        {
            WriteAtomic(ScriptsPath, JsonSerializer.Serialize(scripts, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    public static List<ScriptItem> DefaultScripts() =>
    [
        new ScriptItem
        {
            Name = "查看页面基础信息",
            Code = "(function(){return JSON.stringify({title:document.title,url:location.href,ua:navigator.userAgent},null,2);})();",
        },
        new ScriptItem
        {
            Name = "提取页面所有链接",
            Code = "(function(){return Array.from(document.querySelectorAll('a[href]')).map(a=>a.href).slice(0,50).join('\\n');})();",
        },
        new ScriptItem
        {
            Name = "滚动到页面底部",
            Code = "(function(){window.scrollTo(0,document.body.scrollHeight);return 'scrolled';})();",
        },
    ];

    private void WriteAtomic(string path, string content)
    {
        Directory.CreateDirectory(storageDir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }
}
