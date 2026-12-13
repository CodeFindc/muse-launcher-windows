namespace MuseLauncher.Core;

public sealed class ProxySubscription
{
    public string Id { get; }
    public string Name { get; set; }
    public string Url { get; set; }
    public long UpdatedAtMs { get; set; }
    public int NodeCount { get; set; }
    public string Format { get; set; }
    public string TrafficInfo { get; set; }

    public ProxySubscription(
        string id,
        string name,
        string url,
        long updatedAtMs,
        int nodeCount,
        string format,
        string trafficInfo)
    {
        Id = id ?? "";
        Name = name ?? "";
        Url = url ?? "";
        UpdatedAtMs = updatedAtMs;
        NodeCount = Math.Max(0, nodeCount);
        Format = format ?? "";
        TrafficInfo = trafficInfo ?? "";
    }

    public bool IsRemote => !string.IsNullOrWhiteSpace(Url);
}
