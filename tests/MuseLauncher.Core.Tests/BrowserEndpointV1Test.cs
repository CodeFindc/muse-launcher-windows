using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

public class BrowserEndpointV1Test
{
    private sealed class FakeEndpointHost : IBrowserEndpointHost
    {
        public long ConnectedAccountId { get; set; } = 101;
        public string AccountName { get; set; } = "TestAcct";
        public string BrowserVersion { get; set; } = "Chrome/138.0.0.0";
        public bool IsPausedByUser { get; set; }
        public bool ApproveAll { get; set; } = true;
        public string CurrentUrl { get; set; } = "https://www.google.com/";
        public string CurrentTitle { get; set; } = "Google";
        public List<CdpTabTarget> LiveTabs { get; } = new()
        {
            new CdpTabTarget("cdp-shared-1", "page", "Google", "https://www.google.com/", "ws://127.0.0.1:9222/devtools/page/cdp-shared-1"),
        };
        public List<string> SharedTabIds { get; } = new() { "cdp-shared-1" };
        public List<string> ClosedTabIds { get; } = new();
        public List<string> DispatchedChords { get; } = new();
        public List<string> ApprovalLog { get; } = new();
        public string LastAttachedTabId { get; private set; } = "";
        private int nextCreatedTab = 1;

        public Task<IReadOnlyList<CdpTabTarget>> ListLiveTabsAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<CdpTabTarget>>(LiveTabs.ToArray());

        public IReadOnlyList<string> GetSharedTabIds() => SharedTabIds.ToArray();
        public string? GetPreferredSharedTabId() => SharedTabIds.FirstOrDefault();

        public Task<CdpTabTarget?> CreateBlankTabAsync(bool background, CancellationToken ct)
        {
            var id = $"cdp-new-{nextCreatedTab++}";
            var t = new CdpTabTarget(id, "page", "about:blank", "about:blank", $"ws://127.0.0.1:9222/devtools/page/{id}");
            LiveTabs.Add(t);
            return Task.FromResult<CdpTabTarget?>(t);
        }

        public Task<bool> CloseTabAsync(string cdpTabId, CancellationToken ct)
        {
            ClosedTabIds.Add(cdpTabId);
            LiveTabs.RemoveAll(t => t.Id == cdpTabId);
            return Task.FromResult(true);
        }

        public Task EnsureTabAttachedAsync(string cdpTabId, bool autoAuthorize, CancellationToken ct)
        {
            LastAttachedTabId = cdpTabId;
            var tab = LiveTabs.FirstOrDefault(t => t.Id == cdpTabId);
            if (tab != null)
            {
                CurrentUrl = tab.Url;
                CurrentTitle = tab.Title;
            }
            return Task.CompletedTask;
        }

        public Task<bool> RequestApprovalIfNeededAsync(string commandName, string description, string argsJson, bool isWriteAction, CancellationToken ct)
        {
            ApprovalLog.Add($"{commandName}:{(isWriteAction ? "W" : "R")}");
            return Task.FromResult(ApproveAll);
        }

        public Task<string> EvaluateJsonAsync(string expression, CancellationToken ct)
        {
            if (expression.Contains("contentType", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonSerializer.Serialize(new
                {
                    url = CurrentUrl,
                    title = CurrentTitle,
                    contentType = "text/html",
                    readyState = "complete",
                    width = 1280,
                    height = 800,
                    deviceScaleFactor = 1.0,
                    scrollX = 0,
                    scrollY = 0,
                    scrollMaxY = 640,
                }));
            }
            if (expression.Contains("untrusted_web_content", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonSerializer.Serialize(new
                {
                    url = CurrentUrl,
                    title = CurrentTitle,
                    untrusted_web_content = true,
                    viewport = new { width = 1280, height = 800 },
                    scroll = new { x = 0, y = 0 },
                    text = "Google Search Welcome",
                    elements = new object[]
                    {
                        new { ref_ = "@e1", tag = "input", role = "searchbox", type = "search", label = "Search", value = "", x = 500, y = 300 },
                        new { ref_ = "@e2", tag = "input", role = "textbox", type = "password", label = "[REDACTED_PASSWORD]", value = "[REDACTED_PASSWORD]", x = 500, y = 360 },
                    },
                }).Replace("\"ref_\":", "\"ref\":"));
            }
            if (expression.Contains("getBoundingClientRect", StringComparison.Ordinal) && expression.Contains("Element not visible", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonSerializer.Serialize(new { x = 500.0, y = 300.0, w = 200.0, h = 40.0 }));
            }
            if (expression.Contains("read:m,value:out", StringComparison.Ordinal))
            {
                if (expression.Contains("\"checked\"", StringComparison.Ordinal))
                    return Task.FromResult("{\"ref\":\"@e1\",\"read\":\"checked\",\"value\":true}");
                return Task.FromResult("{\"ref\":\"@e1\",\"read\":\"text\",\"value\":\"Hello Element\"}");
            }
            if (expression.Contains("kind==='html'", StringComparison.Ordinal))
            {
                return Task.FromResult("{\"text\":\"Google Search Page Body\"}");
            }
            if (expression.Contains("bodyTxt.indexOf", StringComparison.Ordinal))
            {
                return Task.FromResult("true");
            }
            return Task.FromResult("{\"ok\":true}");
        }

        public Task<JsonElement> SendCdpAsync(string method, object? parameters, CancellationToken ct)
        {
            if (method == "Page.navigate")
            {
                var json = JsonSerializer.Serialize(parameters);
                using var d = JsonDocument.Parse(json);
                var nextUrl = d.RootElement.GetProperty("url").GetString() ?? "";
                CurrentUrl = nextUrl;
                CurrentTitle = "Navigated Page";
                var tab = LiveTabs.FirstOrDefault(t => t.Id == LastAttachedTabId);
                if (tab != null)
                {
                    var idx = LiveTabs.IndexOf(tab);
                    LiveTabs[idx] = tab with { Url = nextUrl, Title = CurrentTitle };
                }
            }
            else if (method == "Page.captureScreenshot")
            {
                using var shotDoc = JsonDocument.Parse("{\"data\":\"/9j/4AAQSkZJRgABAQEASABIAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/wAALCAABAAEBAREA/8QAFAABAAAAAAAAAAAAAAAAAAAACf/EABQQAQAAAAAAAAAAAAAAAAAAAAD/2gAIAQEAAD8AVN//2Q==\"}");
                return Task.FromResult(shotDoc.RootElement.Clone());
            }
            else if (method == "Page.getNavigationHistory")
            {
                using var histDoc = JsonDocument.Parse("{\"currentIndex\":1,\"entries\":[{\"id\":1,\"url\":\"https://example.com/\"},{\"id\":2,\"url\":\"https://www.google.com/\"}]}");
                return Task.FromResult(histDoc.RootElement.Clone());
            }
            using var empty = JsonDocument.Parse("{}");
            return Task.FromResult(empty.RootElement.Clone());
        }

        public Task DispatchKeyChordAsync(string chord, CancellationToken ct)
        {
            DispatchedChords.Add(chord);
            return Task.CompletedTask;
        }

        public Task WaitForDocumentReadyAsync(CancellationToken ct, int timeoutMs = 6000) => Task.CompletedTask;

        public Task<string> EnsureCurrentPageUrlSafeAsync(bool allowAboutBlank, CancellationToken ct)
        {
            if (allowAboutBlank && CurrentUrl == "about:blank") return Task.FromResult("about:blank");
            if (LocalBrowserAgentProtocol.ValidateNavigationUrl(CurrentUrl) == null)
                throw new UnauthorizedAccessException("blocked");
            return Task.FromResult(CurrentUrl);
        }

        public void SetControlPaused(bool paused, string? reason) => IsPausedByUser = paused;
        public void LogActivity(string command, string target, bool ok, string detail) { }
    }

    private static string WrapEnvelope(string nodeId, string runtimeId, int gen, string reqId, string method, JsonObject methodParams)
        => new JsonObject
        {
            ["request_id"] = reqId,
            ["remaining_budget_ms"] = 30000,
            ["deadline_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 30000,
            ["endpoint"] = new JsonObject
            {
                ["node_id"] = nodeId,
                ["runtime_incarnation"] = runtimeId,
                ["connection_generation"] = gen,
                ["protocol_revision"] = 2,
                ["harness"] = new JsonObject { ["kind"] = "core_sdk", ["version"] = 2 },
            },
            ["method"] = method,
            ["params"] = methodParams,
        }.ToJsonString();

    [Fact]
    public void BuildRegisterCapabilitiesPayload_MatchesOfficialChromeExtensionSchema()
    {
        var host = new FakeEndpointHost();
        var engine = new BrowserEndpointV1Engine(host, runtimeIncarnation: "inst-test-1");
        engine.UpdateConnectionGeneration(3);

        var payload = engine.BuildRegisterCapabilitiesPayload("chrome-ext.11111111-2222-3333-4444-555555555555", "Edg/138.0");
        Assert.Equal("chrome-ext.11111111-2222-3333-4444-555555555555", payload["client_id"]?.GetValue<string>());
        Assert.Equal("chrome_extension", payload["platform"]?.GetValue<string>());
        Assert.Equal("Edge on Windows", payload["display_name"]?.GetValue<string>());
        Assert.Equal(BrowserEndpointV1Engine.OfficialExtensionVersion, payload["version"]?.GetValue<string>());

        var dm = payload["device_metadata"] as JsonObject;
        Assert.NotNull(dm);
        Assert.Equal("chrome", dm!["device_family"]?.GetValue<string>());
        Assert.Equal("chrome_extension", dm["delivery_app"]?.GetValue<string>());

        var meta = dm["metadata"] as JsonObject;
        Assert.NotNull(meta);
        Assert.Equal("2", meta!["browser_endpoint_protocol_revision"]?.GetValue<string>());
        Assert.Equal("core_sdk", meta["browser_harness_kind"]?.GetValue<string>());
        Assert.Equal("2", meta["browser_harness_version"]?.GetValue<string>());
        Assert.Equal("inst-test-1", meta["browser_endpoint_runtime_incarnation"]?.GetValue<string>());
        Assert.Equal("3", meta["browser_endpoint_connection_generation"]?.GetValue<string>());
        Assert.Equal("true", meta["browser_endpoint_client_enabled"]?.GetValue<string>());
        Assert.Equal("true", meta["browser_endpoint_client_default"]?.GetValue<string>());
        Assert.Equal("true", meta["action_boundary_consent_supported"]?.GetValue<string>());

        var devCmds = payload["capabilities"]?["device_commands"] as JsonObject;
        Assert.NotNull(devCmds);
        Assert.Single(devCmds!);
        Assert.NotNull(devCmds["browser.endpoint.v1"]);
        Assert.Equal(120000, devCmds["browser.endpoint.v1"]?["timeout_ms"]?.GetValue<int>());
        Assert.True(devCmds["browser.endpoint.v1"]?["supports_background_execution"]?.GetValue<bool>());
    }

    [Fact]
    public async Task FullEndpointLifecycle_Register_AdoptSharedTab_Prepare_Observe_Perform_Control_Close_Retire()
    {
        var host = new FakeEndpointHost();
        var engine = new BrowserEndpointV1Engine(host, runtimeIncarnation: "inst-life");
        engine.UpdateConnectionGeneration(1);
        const string nodeId = "chrome-ext.test-node";

        async Task<JsonObject> CallAsync(string reqId, string method, JsonObject p)
        {
            var reply = await engine.ExecuteInvokeAsync(WrapEnvelope(nodeId, "inst-life", 1, reqId, method, p), nodeId, 1, CancellationToken.None);
            Assert.True(reply.TransportOk);
            return (JsonObject)JsonNode.Parse(reply.PayloadJson)!;
        }

        // 1. Inventory
        var inv = await CallAsync("r-inv", "browser.task.inventory", new JsonObject { ["expected_websocket_generation"] = 1 });
        Assert.Equal("inst-life", inv["result"]?["browser_instance_id"]?.GetValue<string>());
        Assert.Equal(3, inv["result"]?["capability_version"]?.GetValue<int>());
        Assert.True(inv["result"]?["task_target_listing_supported"]?.GetValue<bool>());

        // 2. Register task + idempotency
        var regParams = new JsonObject
        {
            ["expected_websocket_generation"] = 1,
            ["expected_browser_instance_id"] = "inst-life",
            ["operation_id"] = "op-reg-1",
            ["operation_sequence"] = 1,
            ["browser_task_id"] = "bt-1",
            ["storage_mode"] = "shared",
            ["navigation_consent_mode"] = "enforced",
        };
        var reg1 = await CallAsync("r-reg-1", "browser.task.register", (JsonObject)regParams.DeepClone());
        var bindingId = reg1["result"]?["binding_id"]?.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(bindingId));
        var regReplay = await CallAsync("r-reg-2", "browser.task.register", regParams);
        Assert.Equal(bindingId, regReplay["result"]?["binding_id"]?.GetValue<string>());

        // 3. Create target WITHOUT tab claim code -> auto-adopts user's shared Google tab!
        var ct1 = await CallAsync("r-ct-1", "browser.task.create_target", new JsonObject
        {
            ["expected_websocket_generation"] = 1,
            ["expected_browser_instance_id"] = "inst-life",
            ["operation_id"] = "op-ct-1",
            ["operation_sequence"] = 2,
            ["binding_id"] = bindingId,
            ["url"] = "about:blank",
        });
        var targetId = ct1["result"]?["target_id"]?.GetValue<string>();
        Assert.Equal("tab:1", targetId);
        Assert.Equal("cdp-shared-1", host.LastAttachedTabId);

        // 4. list_targets returns live Google tab
        var lt = await CallAsync("r-lt", "browser.task.list_targets", new JsonObject
        {
            ["expected_websocket_generation"] = 1,
            ["expected_browser_instance_id"] = "inst-life",
            ["browser_task_id"] = "bt-1",
            ["binding_id"] = bindingId,
        });
        var targetsArr = lt["result"]?["targets"] as JsonArray;
        Assert.NotNull(targetsArr);
        Assert.Single(targetsArr!);
        Assert.Equal("https://www.google.com/", targetsArr[0]?["url"]?.GetValue<string>());

        // 5. page.prepare -> returns apiVersion=2, page="page_...", report.outcome.kind="finished"
        var prep = await CallAsync("r-prep", "page.prepare", new JsonObject
        {
            ["apiVersion"] = 2,
            ["request"] = new JsonObject
            {
                ["operationId"] = "op-prep-1",
                ["scope"] = new JsonObject
                {
                    ["task"] = new JsonObject { ["browserTaskId"] = "bt-1", ["bindingId"] = bindingId },
                    ["nativePage"] = new JsonObject { ["kind"] = "cdpTarget", ["browserInstanceId"] = "inst-life", ["targetId"] = "tab:1" },
                    ["generation"] = 1,
                    ["storageMode"] = "shared",
                    ["browserContextId"] = null,
                },
                ["budget"] = new JsonObject { ["remainingMs"] = 10000, ["expiresAtUnixMs"] = null },
            },
        });
        var pageRef = prep["result"]?["page"]?.GetValue<string>();
        Assert.StartsWith("page_", pageRef);
        Assert.Equal("finished", prep["result"]?["report"]?["report"]?["outcome"]?["kind"]?.GetValue<string>());
        Assert.Equal("https://www.google.com/", prep["result"]?["report"]?["report"]?["receipt"]?["receipt"]?["metadata"]?["url"]?.GetValue<string>());

        // 6. page.observe -> redacts password + emits signal + controlFacts
        var obs = await CallAsync("r-obs", "page.observe", new JsonObject
        {
            ["apiVersion"] = 2,
            ["request"] = new JsonObject
            {
                ["operationId"] = "op-obs-1",
                ["page"] = pageRef,
                ["task"] = new JsonObject { ["browserTaskId"] = "bt-1", ["bindingId"] = bindingId },
                ["command"] = new JsonObject { ["kind"] = "observe" },
                ["budget"] = new JsonObject { ["remainingMs"] = 10000, ["expiresAtUnixMs"] = null },
            },
        });
        var obsRep = obs["result"]?["report"]?["report"] as JsonObject;
        Assert.Equal("finished", obsRep?["outcome"]?["kind"]?.GetValue<string>());
        var obsText = obsRep?["observation"]?["observation"]?["text"]?.GetValue<string>() ?? "";
        Assert.Contains("[e1] searchbox \"Search\"", obsText);
        Assert.Contains("[REDACTED_PASSWORD]", obsText);
        var sigs = obsRep?["observation"]?["observation"]?["signals"] as JsonArray;
        Assert.Contains(sigs!, s => s?["signal"]?.GetValue<string>() == "passwordInputPresent");
        var reds = obsRep?["observation"]?["observation"]?["redactions"] as JsonArray;
        Assert.Single(reds!);
        Assert.Equal("password", reds![0]?["kind"]?.GetValue<string>());
        Assert.Equal(1, reds[0]?["items"]?.GetValue<int>());
        var cfs = obsRep?["observation"]?["observation"]?["controlFacts"] as JsonArray;
        Assert.Equal(2, cfs!.Count);
        Assert.Equal("", cfs[0]?["credentialFillUrl"]?.GetValue<string>());

        // 7. page.perform: fill with submit + observeAfter
        var fill = await CallAsync("r-fill", "page.perform", new JsonObject
        {
            ["apiVersion"] = 2,
            ["request"] = new JsonObject
            {
                ["operationId"] = "op-fill-1",
                ["page"] = pageRef,
                ["task"] = new JsonObject { ["browserTaskId"] = "bt-1", ["bindingId"] = bindingId },
                ["command"] = new JsonObject
                {
                    ["kind"] = "fill",
                    ["element"] = new JsonObject { ["ref"] = "e1", ["scope"] = "scope_1" },
                    ["text"] = "muse ai",
                    ["mode"] = "replace",
                    ["submit"] = new JsonObject(),
                },
                ["observeAfter"] = new JsonObject(),
                ["budget"] = new JsonObject { ["remainingMs"] = 10000, ["expiresAtUnixMs"] = null },
            },
        });
        Assert.Equal("finished", fill["result"]?["report"]?["report"]?["outcome"]?["kind"]?.GetValue<string>());
        Assert.Equal("acknowledged", fill["result"]?["report"]?["report"]?["receipt"]?["receipt"]?["submit"]?.GetValue<string>());
        Assert.Equal("available", fill["result"]?["report"]?["report"]?["observation"]?["kind"]?.GetValue<string>());
        Assert.Contains("Enter", host.DispatchedChords);

        // 8. page.perform: SSRF navigate blocked
        var ssrf = await CallAsync("r-ssrf", "page.perform", new JsonObject
        {
            ["apiVersion"] = 2,
            ["request"] = new JsonObject
            {
                ["operationId"] = "op-ssrf",
                ["page"] = pageRef,
                ["task"] = new JsonObject { ["browserTaskId"] = "bt-1", ["bindingId"] = bindingId },
                ["command"] = new JsonObject { ["kind"] = "navigate", ["url"] = "http://127.0.0.1:9222/json/list" },
                ["budget"] = new JsonObject { ["remainingMs"] = 10000, ["expiresAtUnixMs"] = null },
            },
        });
        Assert.Equal("rejected", ssrf["result"]?["report"]?["report"]?["outcome"]?["kind"]?.GetValue<string>());
        Assert.Equal("navigationBlocked", ssrf["result"]?["report"]?["report"]?["outcome"]?["failure"]?["code"]?.GetValue<string>());

        // 9. page.perform: capture returns valid JPEG ProtectedImage + non-null region
        var cap = await CallAsync("r-cap", "page.perform", new JsonObject
        {
            ["apiVersion"] = 2,
            ["request"] = new JsonObject
            {
                ["operationId"] = "op-cap-1",
                ["page"] = pageRef,
                ["task"] = new JsonObject { ["browserTaskId"] = "bt-1", ["bindingId"] = bindingId },
                ["command"] = new JsonObject { ["kind"] = "capture", ["options"] = new JsonObject() },
                ["budget"] = new JsonObject { ["remainingMs"] = 10000, ["expiresAtUnixMs"] = null },
            },
        });
        var capRep = cap["result"]?["report"]?["report"] as JsonObject;
        Assert.Equal("finished", capRep?["outcome"]?["kind"]?.GetValue<string>());
        Assert.Equal("image/jpeg", capRep?["capture"]?["capture"]?["image"]?["encoded"]?["mimeType"]?.GetValue<string>());
        Assert.NotNull(capRep?["capture"]?["capture"]?["region"]);

        // 10. browser.task.control -> human takeover rejects subsequent observe with controlUnavailable
        var ctrl = await CallAsync("r-ctrl-1", "browser.task.control", new JsonObject
        {
            ["expected_websocket_generation"] = 1,
            ["expected_browser_instance_id"] = "inst-life",
            ["operation_id"] = "op-ctrl-1",
            ["operation_sequence"] = 3,
            ["binding_id"] = bindingId,
            ["expected_control_epoch"] = 1,
            ["control_mode"] = "human",
            ["reason"] = "takeover",
        });
        Assert.Equal(2, ctrl["result"]?["control_epoch"]?.GetValue<int>());
        Assert.True(host.IsPausedByUser);

        var obsWhileHuman = await CallAsync("r-obs-h", "page.observe", new JsonObject
        {
            ["apiVersion"] = 2,
            ["request"] = new JsonObject
            {
                ["operationId"] = "op-obs-h",
                ["page"] = pageRef,
                ["task"] = new JsonObject { ["browserTaskId"] = "bt-1", ["bindingId"] = bindingId },
                ["command"] = new JsonObject { ["kind"] = "observe" },
                ["budget"] = new JsonObject { ["remainingMs"] = 10000, ["expiresAtUnixMs"] = null },
            },
        });
        Assert.Equal("stopped", obsWhileHuman["result"]?["report"]?["report"]?["outcome"]?["failure"]?["code"]?.GetValue<string>());
        Assert.Equal("controlUnavailable", obsWhileHuman["result"]?["report"]?["report"]?["outcome"]?["failure"]?["detail"]?.GetValue<string>());

        // 10b. Resume agent control before creating a new tab
        var ctrlBack = await CallAsync("r-ctrl-2", "browser.task.control", new JsonObject
        {
            ["expected_websocket_generation"] = 1,
            ["expected_browser_instance_id"] = "inst-life",
            ["operation_id"] = "op-ctrl-2",
            ["operation_sequence"] = 4,
            ["binding_id"] = bindingId,
            ["expected_control_epoch"] = 2,
            ["control_mode"] = "agent",
            ["reason"] = "explicit",
        });
        Assert.Equal(3, ctrlBack["result"]?["control_epoch"]?.GetValue<int>());
        Assert.False(host.IsPausedByUser);

        // 11. While tab:1 (user-shared) is still owned by bt-1, a 2nd create_target creates a fresh blank tab (tab:2)
        var ct2 = await CallAsync("r-ct-2", "browser.task.create_target", new JsonObject
        {
            ["expected_websocket_generation"] = 1,
            ["expected_browser_instance_id"] = "inst-life",
            ["operation_id"] = "op-ct-2",
            ["operation_sequence"] = 5,
            ["binding_id"] = bindingId,
            ["url"] = "about:blank",
        });
        Assert.Equal("tab:2", ct2["result"]?["target_id"]?.GetValue<string>());

        // 12. page.close on user-shared tab:1 returns "released" and does NOT destroy user's tab!
        var closeRes = await CallAsync("r-close", "page.close", new JsonObject
        {
            ["apiVersion"] = 2,
            ["request"] = new JsonObject
            {
                ["operationId"] = "op-close-1",
                ["page"] = pageRef,
                ["task"] = new JsonObject { ["browserTaskId"] = "bt-1", ["bindingId"] = bindingId },
                ["budget"] = new JsonObject { ["remainingMs"] = 5000, ["expiresAtUnixMs"] = null },
            },
        });
        Assert.Equal("released", closeRes["result"]?["receipt"]?["outcome"]?["kind"]?.GetValue<string>());
        Assert.Empty(host.ClosedTabIds);

        // 13. browser.task.retire closes Muse-created tab:2 (cdp-new-1) while preserving user-shared tab:1!
        var ret = await CallAsync("r-ret", "browser.task.retire", new JsonObject
        {
            ["expected_websocket_generation"] = 1,
            ["expected_browser_instance_id"] = "inst-life",
            ["operation_id"] = "op-ret-1",
            ["operation_sequence"] = 6,
            ["binding_id"] = bindingId,
        });
        Assert.Equal("retired", ret["result"]?["state"]?.GetValue<string>());
        Assert.Single(host.ClosedTabIds);
        Assert.Equal("cdp-new-1", host.ClosedTabIds[0]);
    }

    [Fact]
    public async Task TabGrantCode_IsOneTime_AndBlockedPolicy_AndUserDecline_AreEnforced()
    {
        var host = new FakeEndpointHost();
        var engine = new BrowserEndpointV1Engine(host, runtimeIncarnation: "inst-sec");
        engine.UpdateConnectionGeneration(1);
        const string nodeId = "chrome-ext.sec-node";

        async Task<JsonObject> CallAsync(string reqId, string method, JsonObject p)
        {
            var reply = await engine.ExecuteInvokeAsync(WrapEnvelope(nodeId, "inst-sec", 1, reqId, method, p), nodeId, 1, CancellationToken.None);
            return (JsonObject)JsonNode.Parse(reply.PayloadJson)!;
        }

        var code = engine.MintTabGrant("cdp-shared-1");
        Assert.StartsWith("tab_", code);

        var reg = await CallAsync("r1", "browser.task.register", new JsonObject
        {
            ["expected_websocket_generation"] = 1,
            ["expected_browser_instance_id"] = "inst-sec",
            ["operation_id"] = "op-1",
            ["operation_sequence"] = 1,
            ["browser_task_id"] = "bt-sec",
            ["storage_mode"] = "shared",
            ["navigation_consent_mode"] = "enforced",
        });
        var bindingId = reg["result"]!["binding_id"]!.GetValue<string>();

        // First redeem succeeds
        var ct1 = await CallAsync("r2", "browser.task.create_target", new JsonObject
        {
            ["expected_websocket_generation"] = 1,
            ["expected_browser_instance_id"] = "inst-sec",
            ["operation_id"] = "op-2",
            ["operation_sequence"] = 2,
            ["binding_id"] = bindingId,
            ["url"] = "about:blank",
            ["tab"] = code,
        });
        Assert.Equal("tab:1", ct1["result"]?["target_id"]?.GetValue<string>());

        // Second redeem of same code fails with tab_unavailable
        var ct2 = await CallAsync("r3", "browser.task.create_target", new JsonObject
        {
            ["expected_websocket_generation"] = 1,
            ["expected_browser_instance_id"] = "inst-sec",
            ["operation_id"] = "op-3",
            ["operation_sequence"] = 3,
            ["binding_id"] = bindingId,
            ["url"] = "about:blank",
            ["tab"] = code,
        });
        Assert.Equal("tab_unavailable", ct2["error"]?["code"]?.GetValue<string>());

        // Install blocked_policy for evil.example
        var bp = await CallAsync("r4", "browser.task.blocked_policy", new JsonObject
        {
            ["expected_websocket_generation"] = 1,
            ["expected_browser_instance_id"] = "inst-sec",
            ["operation_id"] = "op-4",
            ["operation_sequence"] = 4,
            ["revision"] = 5,
            ["sites"] = new JsonArray { new JsonObject { ["host"] = "evil.example" } },
        });
        Assert.Equal(5, bp["result"]?["revision"]?.GetValue<long>());

        var prep = await CallAsync("r5", "page.prepare", new JsonObject
        {
            ["apiVersion"] = 2,
            ["request"] = new JsonObject
            {
                ["operationId"] = "op-p",
                ["scope"] = new JsonObject
                {
                    ["task"] = new JsonObject { ["browserTaskId"] = "bt-sec", ["bindingId"] = bindingId },
                    ["nativePage"] = new JsonObject { ["kind"] = "cdpTarget", ["browserInstanceId"] = "inst-sec", ["targetId"] = "tab:1" },
                    ["generation"] = 1,
                    ["storageMode"] = "shared",
                },
                ["budget"] = new JsonObject { ["remainingMs"] = 10000 },
            },
        });
        var pageRef = prep["result"]!["page"]!.GetValue<string>();

        // Navigate to blocked_policy subdomain -> navigationBlocked
        var navBlocked = await CallAsync("r6", "page.perform", new JsonObject
        {
            ["apiVersion"] = 2,
            ["request"] = new JsonObject
            {
                ["operationId"] = "op-nav-b",
                ["page"] = pageRef,
                ["task"] = new JsonObject { ["browserTaskId"] = "bt-sec", ["bindingId"] = bindingId },
                ["command"] = new JsonObject { ["kind"] = "navigate", ["url"] = "https://sub.evil.example/login" },
                ["budget"] = new JsonObject { ["remainingMs"] = 10000 },
            },
        });
        Assert.Equal("navigationBlocked", navBlocked["result"]?["report"]?["report"]?["outcome"]?["failure"]?["code"]?.GetValue<string>());

        // User declines approval -> policyDenied
        host.ApproveAll = false;
        var navDenied = await CallAsync("r7", "page.perform", new JsonObject
        {
            ["apiVersion"] = 2,
            ["request"] = new JsonObject
            {
                ["operationId"] = "op-nav-d",
                ["page"] = pageRef,
                ["task"] = new JsonObject { ["browserTaskId"] = "bt-sec", ["bindingId"] = bindingId },
                ["command"] = new JsonObject { ["kind"] = "navigate", ["url"] = "https://github.com/" },
                ["budget"] = new JsonObject { ["remainingMs"] = 10000 },
            },
        });
        Assert.Equal("unauthorized", navDenied["result"]?["report"]?["report"]?["outcome"]?["failure"]?["code"]?.GetValue<string>());
        Assert.Equal("policyDenied", navDenied["result"]?["report"]?["report"]?["outcome"]?["failure"]?["detail"]?.GetValue<string>());

        // Unsupported command -> unsupported / unsupportedCommand
        host.ApproveAll = true;
        var unsup = await CallAsync("r8", "page.perform", new JsonObject
        {
            ["apiVersion"] = 2,
            ["request"] = new JsonObject
            {
                ["operationId"] = "op-unsup",
                ["page"] = pageRef,
                ["task"] = new JsonObject { ["browserTaskId"] = "bt-sec", ["bindingId"] = bindingId },
                ["command"] = new JsonObject { ["kind"] = "nonExistentCmd" },
                ["budget"] = new JsonObject { ["remainingMs"] = 10000 },
            },
        });
        Assert.Equal("unsupported", unsup["result"]?["report"]?["report"]?["outcome"]?["failure"]?["code"]?.GetValue<string>());
        Assert.Equal("unsupportedCommand", unsup["result"]?["report"]?["report"]?["outcome"]?["failure"]?["detail"]?.GetValue<string>());

        // Unknown pageRef -> stalePageReference / unknownPageReference
        var unkPage = await CallAsync("r9", "page.observe", new JsonObject
        {
            ["apiVersion"] = 2,
            ["request"] = new JsonObject
            {
                ["operationId"] = "op-unk",
                ["page"] = "page_does_not_exist",
                ["task"] = new JsonObject { ["browserTaskId"] = "bt-sec", ["bindingId"] = bindingId },
                ["command"] = new JsonObject { ["kind"] = "observe" },
                ["budget"] = new JsonObject { ["remainingMs"] = 10000 },
            },
        });
        Assert.Equal("stalePageReference", unkPage["result"]?["report"]?["report"]?["outcome"]?["failure"]?["code"]?.GetValue<string>());
        Assert.Equal("unknownPageReference", unkPage["result"]?["report"]?["report"]?["outcome"]?["failure"]?["detail"]?.GetValue<string>());

        // Invalid argument (history delta=0) -> unavailable / invalidArgument
        var badArg = await CallAsync("r10", "page.perform", new JsonObject
        {
            ["apiVersion"] = 2,
            ["request"] = new JsonObject
            {
                ["operationId"] = "op-bad-arg",
                ["page"] = pageRef,
                ["task"] = new JsonObject { ["browserTaskId"] = "bt-sec", ["bindingId"] = bindingId },
                ["command"] = new JsonObject { ["kind"] = "history", ["delta"] = 0 },
                ["budget"] = new JsonObject { ["remainingMs"] = 10000 },
            },
        });
        Assert.Equal("unavailable", badArg["result"]?["report"]?["report"]?["outcome"]?["failure"]?["code"]?.GetValue<string>());
        Assert.Equal("invalidArgument", badArg["result"]?["report"]?["report"]?["outcome"]?["failure"]?["detail"]?.GetValue<string>());
    }

    [Fact]
    public void ExtensionClientId_PersistsDeterministicallyPerAccountInIsolatedConfig()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "muse_ext_id_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            var cfgPath = Path.Combine(tmpDir, "local_browser_config.json");
            var id1a = LocalBrowserConfigStore.GetOrCreateExtensionClientId(101, cfgPath);
            var id1b = LocalBrowserConfigStore.GetOrCreateExtensionClientId(101, cfgPath);
            var id2 = LocalBrowserConfigStore.GetOrCreateExtensionClientId(202, cfgPath);

            Assert.StartsWith("chrome-ext.", id1a);
            Assert.Equal(id1a, id1b);
            Assert.NotEqual(id1a, id2);

            // Saving general UI config must preserve persisted extension client IDs
            var cfg = LocalBrowserConfigStore.Load(cfgPath);
            cfg.DebugPort = 9225;
            LocalBrowserConfigStore.Save(cfg, cfgPath);
            Assert.Equal(id1a, LocalBrowserConfigStore.GetOrCreateExtensionClientId(101, cfgPath));
            Assert.Equal(id2, LocalBrowserConfigStore.GetOrCreateExtensionClientId(202, cfgPath));
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task BlockedPolicy_SupportsVmDomainsAndExemptDomainsSchema()
    {
        var host = new FakeEndpointHost();
        var engine = new BrowserEndpointV1Engine(host, runtimeIncarnation: "inst-bp");
        engine.UpdateConnectionGeneration(1);
        const string nodeId = "chrome-ext.bp";

        async Task<JsonObject> CallAsync(string reqId, string method, JsonObject p)
        {
            var reply = await engine.ExecuteInvokeAsync(WrapEnvelope(nodeId, "inst-bp", 1, reqId, method, p), nodeId, 1, CancellationToken.None);
            return (JsonObject)JsonNode.Parse(reply.PayloadJson)!;
        }

        var reg = await CallAsync("r1", "browser.task.register", new JsonObject
        {
            ["expected_websocket_generation"] = 1,
            ["expected_browser_instance_id"] = "inst-bp",
            ["operation_id"] = "op-1",
            ["operation_sequence"] = 1,
            ["browser_task_id"] = "bt-bp",
            ["storage_mode"] = "shared",
            ["navigation_consent_mode"] = "enforced",
        });
        var bid = reg["result"]!["binding_id"]!.GetValue<string>();
        await CallAsync("r2", "browser.task.create_target", new JsonObject
        {
            ["expected_websocket_generation"] = 1,
            ["expected_browser_instance_id"] = "inst-bp",
            ["operation_id"] = "op-2",
            ["operation_sequence"] = 2,
            ["binding_id"] = bid,
            ["url"] = "about:blank",
        });
        await CallAsync("r3", "browser.task.blocked_policy", new JsonObject
        {
            ["expected_websocket_generation"] = 1,
            ["expected_browser_instance_id"] = "inst-bp",
            ["operation_id"] = "op-3",
            ["operation_sequence"] = 3,
            ["revision"] = 1,
            ["sites"] = new JsonArray
            {
                new JsonObject
                {
                    ["id"] = "muse_products",
                    ["name"] = "Muse product sites",
                    ["domains"] = new JsonArray { "meta.ai", "ecto1.ai" },
                    ["exempt_domains"] = new JsonArray { "dev.meta.ai" },
                },
            },
        });
        var prep = await CallAsync("r4", "page.prepare", new JsonObject
        {
            ["apiVersion"] = 2,
            ["request"] = new JsonObject
            {
                ["operationId"] = "op-prep",
                ["scope"] = new JsonObject
                {
                    ["task"] = new JsonObject { ["browserTaskId"] = "bt-bp", ["bindingId"] = bid },
                    ["nativePage"] = new JsonObject { ["kind"] = "cdpTarget", ["browserInstanceId"] = "inst-bp", ["targetId"] = "tab:1" },
                    ["generation"] = 1,
                    ["storageMode"] = "shared",
                },
                ["budget"] = new JsonObject { ["remainingMs"] = 10000 },
            },
        });
        var pageRef = prep["result"]!["page"]!.GetValue<string>();

        // meta.ai & sub.meta.ai blocked
        var blk = await CallAsync("r5", "page.perform", new JsonObject
        {
            ["apiVersion"] = 2,
            ["request"] = new JsonObject
            {
                ["operationId"] = "op-blk",
                ["page"] = pageRef,
                ["task"] = new JsonObject { ["browserTaskId"] = "bt-bp", ["bindingId"] = bid },
                ["command"] = new JsonObject { ["kind"] = "navigate", ["url"] = "https://www.meta.ai/chat" },
                ["budget"] = new JsonObject { ["remainingMs"] = 10000 },
            },
        });
        Assert.Equal("navigationBlocked", blk["result"]?["report"]?["report"]?["outcome"]?["failure"]?["code"]?.GetValue<string>());

        // dev.meta.ai is in exempt_domains -> allowed!
        var exempt = await CallAsync("r6", "page.perform", new JsonObject
        {
            ["apiVersion"] = 2,
            ["request"] = new JsonObject
            {
                ["operationId"] = "op-ex",
                ["page"] = pageRef,
                ["task"] = new JsonObject { ["browserTaskId"] = "bt-bp", ["bindingId"] = bid },
                ["command"] = new JsonObject { ["kind"] = "navigate", ["url"] = "https://dev.meta.ai/" },
                ["budget"] = new JsonObject { ["remainingMs"] = 10000 },
            },
        });
        Assert.Equal("finished", exempt["result"]?["report"]?["report"]?["outcome"]?["kind"]?.GetValue<string>());
    }

    [Fact]
    public async Task EndToEnd_NewBlankTab_NavigateFromAboutBlank_FullControl_AndEscTakeover()
    {
        using var tcp = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        tcp.Start();
        var port = ((System.Net.IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();

        using var listener = new System.Net.HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var createdTabs = new List<(string Id, string Url)>();
        var lastRawNewQuery = "";
        var currentHref = "about:blank";
        var navEvaluationsAfterNavigate = 0;
        var navigatedToUrl = "";

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                System.Net.HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { break; }

                if (ctx.Request.IsWebSocketRequest)
                {
                    var wsCtx = await ctx.AcceptWebSocketAsync(null);
                    _ = Task.Run(async () =>
                    {
                        var ws = wsCtx.WebSocket;
                        var buf = new byte[64 * 1024];
                        while (ws.State == System.Net.WebSockets.WebSocketState.Open && !cts.IsCancellationRequested)
                        {
                            var res = await ws.ReceiveAsync(buf, cts.Token);
                            if (res.MessageType == System.Net.WebSockets.WebSocketMessageType.Close) break;
                            using var doc = JsonDocument.Parse(System.Text.Encoding.UTF8.GetString(buf, 0, res.Count));
                            var id = doc.RootElement.GetProperty("id").GetInt32();
                            var method = doc.RootElement.GetProperty("method").GetString() ?? "";

                            object resultObj;
                            if (method == "Page.navigate")
                            {
                                navigatedToUrl = doc.RootElement.GetProperty("params").GetProperty("url").GetString() ?? "";
                                // 模拟真实浏览器：Page.navigate 立即返回，前 1 次轮询仍在 about:blank，第 2 次才提交新页面
                                navEvaluationsAfterNavigate = 0;
                                resultObj = new { frameId = "F1" };
                            }
                            else if (method == "Runtime.evaluate")
                            {
                                var expr = doc.RootElement.GetProperty("params").GetProperty("expression").GetString() ?? "";
                                if (expr.Contains("state:String(document.readyState", StringComparison.Ordinal))
                                {
                                    navEvaluationsAfterNavigate++;
                                    if (navEvaluationsAfterNavigate >= 2 && !string.IsNullOrEmpty(navigatedToUrl))
                                        currentHref = navigatedToUrl;
                                    var stJson = JsonSerializer.Serialize(new { href = currentHref, state = "complete" });
                                    resultObj = new { result = new { value = stJson } };
                                }
                                else if (string.Equals(expr.Trim(), "location.href || ''", StringComparison.Ordinal))
                                {
                                    resultObj = new { result = new { value = currentHref } };
                                }
                                else if (expr.Contains("contentType", StringComparison.Ordinal))
                                {
                                    var info = JsonSerializer.Serialize(new
                                    {
                                        url = currentHref,
                                        title = currentHref == "about:blank" ? "" : "IP Info",
                                        contentType = "text/html",
                                        readyState = "complete",
                                        width = 1280,
                                        height = 800,
                                        deviceScaleFactor = 1.0,
                                        scrollX = 0,
                                        scrollY = 0,
                                        scrollMaxY = 200,
                                    });
                                    resultObj = new { result = new { value = info } };
                                }
                                else
                                {
                                    resultObj = new { result = new { value = "{}" } };
                                }
                            }
                            else
                            {
                                resultObj = new { };
                            }

                            var reply = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { id, result = resultObj }));
                            await ws.SendAsync(reply, System.Net.WebSockets.WebSocketMessageType.Text, true, cts.Token);
                        }
                    }, cts.Token);
                    continue;
                }

                var rawUrl = ctx.Request.RawUrl ?? "";
                var path = ctx.Request.Url?.AbsolutePath ?? "";
                if (path == "/json/new")
                {
                    var qIdx = rawUrl.IndexOf('?');
                    lastRawNewQuery = qIdx >= 0 ? rawUrl[(qIdx + 1)..] : "";
                    var newId = "TAB-NEW-" + (createdTabs.Count + 1);
                    var tabUrl = string.IsNullOrEmpty(lastRawNewQuery) ? "about:blank" : lastRawNewQuery;
                    createdTabs.Add((newId, tabUrl));
                    var json = JsonSerializer.Serialize(new
                    {
                        id = newId,
                        type = "page",
                        title = "",
                        url = tabUrl,
                        webSocketDebuggerUrl = $"ws://127.0.0.1:{port}/devtools/page/{newId}",
                    });
                    var bytes = System.Text.Encoding.UTF8.GetBytes(json);
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.OutputStream.WriteAsync(bytes, cts.Token);
                    ctx.Response.Close();
                }
                else if (path == "/json/list" || path == "/json")
                {
                    var arr = createdTabs.Select(t => new
                    {
                        id = t.Id,
                        type = "page",
                        title = "",
                        url = t.Url == "about:blank" ? currentHref : t.Url,
                        webSocketDebuggerUrl = $"ws://127.0.0.1:{port}/devtools/page/{t.Id}",
                    }).ToArray();
                    var bytes = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(arr));
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.OutputStream.WriteAsync(bytes, cts.Token);
                    ctx.Response.Close();
                }
                else
                {
                    ctx.Response.StatusCode = 200;
                    ctx.Response.Close();
                }
            }
        }, cts.Token);

        try
        {
            // 非法协议 file:// 仍必须被 CreateTabAsync 拒绝
            await Assert.ThrowsAsync<ArgumentException>(() => LocalBrowserCatalog.CreateTabAsync(port, "file:///C:/Windows/win.ini", cts.Token));

            await using var companion = new LocalBrowserCompanionService { EndpointFullControl = true };
            var approvalInvoked = 0;
            companion.ApprovalHandler = (_, _) =>
            {
                Interlocked.Increment(ref approvalInvoked);
                return Task.FromResult(BrowserBridgeApprovalDecision.Deny);
            };
            var ep = new CdpBrowserEndpoint(port, "Chrome/159.0", "Mozilla/5.0", $"ws://127.0.0.1:{port}/devtools/browser/1");
            await companion.ConnectEndpointAsync(1, ep, autoAttachFirstTab: false, autoAuthorizeFirstTab: false, cts.Token);

            var engine = companion.EndpointEngine;
            engine.UpdateConnectionGeneration(1);
            const string nodeId = "chrome-ext.e2e";

            async Task<JsonObject> CallAsync(string reqId, string method, JsonObject p)
            {
                var reply = await engine.ExecuteInvokeAsync(
                    WrapEnvelope(nodeId, engine.RuntimeIncarnation, 1, reqId, method, p), nodeId, 1, cts.Token);
                Assert.True(reply.TransportOk);
                return (JsonObject)JsonNode.Parse(reply.PayloadJson)!;
            }

            // 1. Register + create_target (0 shared tabs -> must open a brand-new about:blank tab without throwing or prompting!)
            var reg = await CallAsync("r1", "browser.task.register", new JsonObject
            {
                ["expected_websocket_generation"] = 1,
                ["expected_browser_instance_id"] = engine.RuntimeIncarnation,
                ["operation_id"] = "op-1",
                ["operation_sequence"] = 1,
                ["browser_task_id"] = "bt-new",
                ["storage_mode"] = "shared",
                ["navigation_consent_mode"] = "enforced",
            });
            var bid = reg["result"]!["binding_id"]!.GetValue<string>();

            var ctRes = await CallAsync("r2", "browser.task.create_target", new JsonObject
            {
                ["expected_websocket_generation"] = 1,
                ["expected_browser_instance_id"] = engine.RuntimeIncarnation,
                ["operation_id"] = "op-2",
                ["operation_sequence"] = 2,
                ["binding_id"] = bid,
                ["url"] = "about:blank",
            });
            Assert.Equal("tab:1", ctRes["result"]?["target_id"]?.GetValue<string>());
            Assert.Equal("about:blank", lastRawNewQuery); // 必须未做 %3A 转义！
            Assert.Equal(0, approvalInvoked);

            // 2. page.prepare on about:blank succeeds
            var prep = await CallAsync("r3", "page.prepare", new JsonObject
            {
                ["apiVersion"] = 2,
                ["request"] = new JsonObject
                {
                    ["operationId"] = "op-prep",
                    ["scope"] = new JsonObject
                    {
                        ["task"] = new JsonObject { ["browserTaskId"] = "bt-new", ["bindingId"] = bid },
                        ["nativePage"] = new JsonObject { ["kind"] = "cdpTarget", ["browserInstanceId"] = engine.RuntimeIncarnation, ["targetId"] = "tab:1" },
                        ["generation"] = 1,
                        ["storageMode"] = "shared",
                    },
                    ["budget"] = new JsonObject { ["remainingMs"] = 15000 },
                },
            });
            var pageRef = prep["result"]!["page"]!.GetValue<string>();
            Assert.Equal("finished", prep["result"]?["report"]?["report"]?["outcome"]?["kind"]?.GetValue<string>());

            // 3. page.perform(navigate) from about:blank -> https://example.com/ip waits for commit & succeeds autonomously!
            var nav = await CallAsync("r4", "page.perform", new JsonObject
            {
                ["apiVersion"] = 2,
                ["request"] = new JsonObject
                {
                    ["operationId"] = "op-nav",
                    ["page"] = pageRef,
                    ["task"] = new JsonObject { ["browserTaskId"] = "bt-new", ["bindingId"] = bid },
                    ["command"] = new JsonObject { ["kind"] = "navigate", ["url"] = "https://example.com/ip" },
                    ["budget"] = new JsonObject { ["remainingMs"] = 15000 },
                },
            });
            Assert.Equal("finished", nav["result"]?["report"]?["report"]?["outcome"]?["kind"]?.GetValue<string>());
            Assert.Equal("https://example.com/ip", nav["result"]?["report"]?["report"]?["pageMetadata"]?["metadata"]?["url"]?.GetValue<string>());
            Assert.Equal(0, approvalInvoked);

            // 4. Esc takeover still blocks immediately!
            companion.PauseForUserTakeover();
            var blocked = await CallAsync("r5", "page.perform", new JsonObject
            {
                ["apiVersion"] = 2,
                ["request"] = new JsonObject
                {
                    ["operationId"] = "op-esc",
                    ["page"] = pageRef,
                    ["task"] = new JsonObject { ["browserTaskId"] = "bt-new", ["bindingId"] = bid },
                    ["command"] = new JsonObject { ["kind"] = "reload" },
                    ["budget"] = new JsonObject { ["remainingMs"] = 10000 },
                },
            });
            Assert.Equal("stopped", blocked["result"]?["report"]?["report"]?["outcome"]?["failure"]?["code"]?.GetValue<string>());
            Assert.Equal("controlUnavailable", blocked["result"]?["report"]?["report"]?["outcome"]?["failure"]?["detail"]?.GetValue<string>());
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { await serverTask; } catch { }
        }
    }
}
