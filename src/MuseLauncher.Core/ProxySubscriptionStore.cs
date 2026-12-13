using System.Text.Encodings.Web;
using System.Text.Json;

namespace MuseLauncher.Core;

/// <summary>
/// 代理订阅与节点库持久化存储（纯 .NET，复用 IKeyValueStore；支持多关键词匹配与订阅刷新同步已绑定账号）。
/// </summary>
public sealed class ProxySubscriptionStore
{
    private const string KeySubs = "proxy_subscriptions_v1";
    private const string KeyNodes = "proxy_nodes_v1";
    private static readonly JsonSerializerOptions WriteOpts = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly IKeyValueStore store;
    private readonly Func<string, string>? encrypt;
    private readonly Func<string, string>? decrypt;
    private readonly object gate = new();
    private readonly List<ProxySubscription> subscriptions = new();
    private readonly List<ProxyNode> nodes = new();

    public ProxySubscriptionStore(
        IKeyValueStore store,
        Func<string, string>? encrypt = null,
        Func<string, string>? decrypt = null)
    {
        this.store = store;
        this.encrypt = encrypt;
        this.decrypt = decrypt;
        Load();
    }

    public static string DefaultStorePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MuseLauncher", "subscriptions.json");

    public void Reload()
    {
        lock (gate) Load();
    }

    private void Load()
    {
        subscriptions.Clear();
        nodes.Clear();
        try
        {
            var rawSubs = Unprotect(store.GetString(KeySubs, "[]") ?? "[]");
            if (string.IsNullOrEmpty(rawSubs)) rawSubs = "[]";
            using var doc = JsonDocument.Parse(rawSubs);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var o in doc.RootElement.EnumerateArray())
                {
                    var id = GetStr(o, "id");
                    if (string.IsNullOrEmpty(id)) continue;
                    subscriptions.Add(new ProxySubscription(
                        id,
                        GetStr(o, "name"),
                        Unprotect(GetStr(o, "url")),
                        o.TryGetProperty("updatedAtMs", out var u) && u.TryGetInt64(out var uv) ? uv : 0L,
                        o.TryGetProperty("nodeCount", out var c) && c.TryGetInt32(out var cv) ? cv : 0,
                        GetStr(o, "format"),
                        GetStr(o, "trafficInfo")));
                }
            }
        }
        catch { }

        try
        {
            var rawNodes = Unprotect(store.GetString(KeyNodes, "[]") ?? "[]");
            if (string.IsNullOrEmpty(rawNodes)) rawNodes = "[]";
            using var doc = JsonDocument.Parse(rawNodes);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var o in doc.RootElement.EnumerateArray())
                {
                    var rawUri = Unprotect(GetStr(o, "rawUri"));
                    if (string.IsNullOrEmpty(rawUri)) continue;
                    nodes.Add(new ProxyNode(
                        GetStr(o, "id"),
                        GetStr(o, "subscriptionId"),
                        GetStr(o, "name"),
                        GetStr(o, "protocol"),
                        GetStr(o, "server"),
                        o.TryGetProperty("port", out var p) && p.TryGetInt32(out var pv) ? pv : 0,
                        rawUri));
                }
            }
        }
        catch { }
    }

    private void Persist()
    {
        var subList = subscriptions.Select(s => new Dictionary<string, object?>
        {
            ["id"] = s.Id,
            ["name"] = s.Name,
            ["url"] = s.Url,
            ["updatedAtMs"] = s.UpdatedAtMs,
            ["nodeCount"] = s.NodeCount,
            ["format"] = s.Format,
            ["trafficInfo"] = s.TrafficInfo,
        }).ToList();

        var nodeList = nodes.Select(n => new Dictionary<string, object?>
        {
            ["id"] = n.Id,
            ["subscriptionId"] = n.SubscriptionId,
            ["name"] = n.Name,
            ["protocol"] = n.Protocol,
            ["server"] = n.Server,
            ["port"] = n.Port,
            ["rawUri"] = n.RawUri,
        }).ToList();

        store.PutAll(new Dictionary<string, object?>
        {
            [KeySubs] = Protect(JsonSerializer.Serialize(subList, WriteOpts)),
            [KeyNodes] = Protect(JsonSerializer.Serialize(nodeList, WriteOpts)),
        });
    }

    private string Protect(string plain)
    {
        if (string.IsNullOrEmpty(plain) || encrypt == null) return plain;
        try { return encrypt(plain); } catch { return plain; }
    }

    private string Unprotect(string stored)
    {
        if (string.IsNullOrEmpty(stored) || decrypt == null) return stored;
        try { return decrypt(stored); } catch { return stored; }
    }

    public static string NewSubscriptionId() => Guid.NewGuid().ToString("N")[..12];

    public List<ProxySubscription> AllSubscriptions()
    {
        lock (gate) return new List<ProxySubscription>(subscriptions);
    }

    public int TotalNodeCount
    {
        get { lock (gate) return nodes.Count; }
    }

    public List<ProxyNode> SearchNodes(string? query, string? subIdFilter = null)
    {
        lock (gate)
        {
            var subNames = subscriptions.ToDictionary(s => s.Id, s => s.Name, StringComparer.Ordinal);
            var result = new List<ProxyNode>();
            foreach (var n in nodes)
            {
                if (!string.IsNullOrEmpty(subIdFilter) && !string.Equals(subIdFilter, n.SubscriptionId, StringComparison.Ordinal))
                    continue;
                subNames.TryGetValue(n.SubscriptionId, out var subName);
                if (n.MatchesQuery(query, subName))
                    result.Add(n);
            }
            return result;
        }
    }

    public ProxyNode? FindNodeByRawUri(string? rawUri)
    {
        if (string.IsNullOrWhiteSpace(rawUri)) return null;
        var target = rawUri.Trim();
        lock (gate) return nodes.FirstOrDefault(n => string.Equals(n.RawUri, target, StringComparison.Ordinal));
    }

    public void UpsertSubscription(ProxySubscription sub, IReadOnlyList<ProxyNode> parsedNodes)
    {
        lock (gate)
        {
            var normalized = parsedNodes
                .Where(n => n != null && !string.IsNullOrEmpty(n.RawUri))
                .Select(n => n.WithSubscriptionId(sub.Id))
                .ToList();
            sub.NodeCount = normalized.Count;

            var idx = subscriptions.FindIndex(s => string.Equals(s.Id, sub.Id, StringComparison.Ordinal));
            if (idx >= 0) subscriptions[idx] = sub;
            else subscriptions.Add(sub);

            nodes.RemoveAll(n => string.Equals(n.SubscriptionId, sub.Id, StringComparison.Ordinal));
            nodes.AddRange(normalized);
            Persist();
        }
    }

    public bool RemoveSubscription(string subId)
    {
        lock (gate)
        {
            var removed = subscriptions.RemoveAll(s => string.Equals(s.Id, subId, StringComparison.Ordinal)) > 0;
            nodes.RemoveAll(n => string.Equals(n.SubscriptionId, subId, StringComparison.Ordinal));
            if (removed) Persist();
            return removed;
        }
    }

    /// <summary>订阅刷新后，按 (ProxySubId + ProxyNodeName) 自动同步更新已绑定账号的节点 URI。</summary>
    public int SyncBoundAccounts(AccountsStore accountsStore, string subId)
    {
        if (accountsStore == null || string.IsNullOrEmpty(subId)) return 0;
        Dictionary<string, ProxyNode> byName;
        lock (gate)
        {
            byName = new Dictionary<string, ProxyNode>(StringComparer.Ordinal);
            foreach (var n in nodes)
            {
                if (string.Equals(n.SubscriptionId, subId, StringComparison.Ordinal))
                    byName.TryAdd(n.DisplayName, n);
            }
        }
        if (byName.Count == 0) return 0;

        var updated = 0;
        foreach (var a in accountsStore.All())
        {
            if (!string.Equals(a.ProxySubId, subId, StringComparison.Ordinal)) continue;
            if (string.IsNullOrEmpty(a.ProxyNodeName)) continue;
            if (byName.TryGetValue(a.ProxyNodeName, out var fresh) && !string.Equals(fresh.RawUri, a.Proxy, StringComparison.Ordinal))
            {
                var draft = a.Clone();
                draft.Proxy = fresh.RawUri;
                accountsStore.Update(draft);
                updated++;
            }
        }
        return updated;
    }

    private static string GetStr(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "") : "";
}
