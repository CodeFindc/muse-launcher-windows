using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>
/// Jarvis 系统文件管理窗口（Windows 端完整同步 Android FileManagerActivity）：
/// - Noise 原生第二通道优先 + HTTP 网关自动回退（列目录、上传、流式下载、重命名、删除全链路打通）；
/// - 严格遵循账号代理配置（Fail-Closed）；支持拖拽上传、中文重命名、chat.stream 帧导出与 100ms 进度节流。
/// </summary>
public partial class FileManagerWindow : Window
{
    private const long ProgressThrottleMs = 100;
    private readonly Account account;
    private readonly JarvisSessionStore jarvisStore;
    private readonly Func<string> getDownloadDirectory;
    private readonly Func<bool> isFingerprintIsolationEnabled;
    private readonly ThemePalette palette;
    private readonly CancellationTokenSource lifetime = new();
    private readonly List<JarvisFsClient.FsEntry> allEntries = new();
    private long listRequestSeq;
    private bool busyTransfer;

    public FileManagerWindow(
        Account account,
        JarvisSessionStore jarvisStore,
        Func<string> getDownloadDirectory,
        ThemePalette palette,
        Func<bool>? isFingerprintIsolationEnabled = null)
    {
        InitializeComponent();
        this.account = account;
        this.jarvisStore = jarvisStore;
        this.getDownloadDirectory = getDownloadDirectory;
        this.isFingerprintIsolationEnabled = isFingerprintIsolationEnabled ?? (() => false);
        this.palette = palette;

        Title = $"系统文件管理 · {account.Name}";
        TvTitle.Text = $"系统文件 · {account.Name}";
        ApplyTheme();

        var creds = jarvisStore.Load(account.Id);
        EtBaseUrl.Text = creds.BaseUrl;
        EtJwt.Text = creds.Jwt;
        EtPath.Text = string.IsNullOrWhiteSpace(creds.LastDir) ? JarvisFsClient.UploadPathPrefix.TrimEnd('/') : creds.LastDir;
        UpdateChannelBadge(creds);

        Closed += (_, _) =>
        {
            try { lifetime.Cancel(); } catch { }
            lifetime.Dispose();
        };

        Loaded += async (_, _) => await RefreshDirectoryAsync();
    }

    private void ApplyTheme()
    {
        Background = palette.DrawerBg;
        TvTitle.Foreground = palette.Foreground;
        ChannelBadge.Background = palette.RowActiveBg;
        TvChannelBadge.Foreground = palette.Accent;

        BtnRefresh.Background = palette.ButtonBg;
        BtnRefresh.Foreground = palette.Foreground;
        BtnCredToggle.Background = palette.ButtonBg;
        BtnCredToggle.Foreground = palette.Foreground;
        BtnUp.Background = palette.ButtonBg;
        BtnUp.Foreground = palette.Foreground;
        BtnGoPath.Background = palette.ButtonBg;
        BtnGoPath.Foreground = palette.Foreground;
        BtnViewTrace.Background = palette.ButtonBg;
        BtnViewTrace.Foreground = palette.Foreground;
        BtnClearCreds.Background = palette.ErrorBadgeBg;
        BtnClearCreds.Foreground = palette.ErrorBadgeFg;

        CredsPanel.Background = palette.CardBg;
        CredsPanel.BorderBrush = palette.BorderBrush;
        LblBaseUrl.Foreground = palette.SecondaryText;
        LblJwt.Foreground = palette.SecondaryText;
        TvVmMeta.Foreground = palette.MutedText;

        StyleInput(EtBaseUrl);
        StyleInput(EtJwt);
        StyleInput(EtPath);
        StyleInput(EtFilter);

        ListCard.Background = palette.SurfaceBg;
        ListCard.BorderBrush = palette.BorderBrush;
        TvEmpty.Foreground = palette.MutedText;
        TvStatus.Foreground = palette.SecondaryText;
        TvCount.Foreground = palette.MutedText;
        PbProgress.Foreground = palette.Accent;
        PbProgress.Background = palette.BorderBrush;
    }

    private void StyleInput(TextBox tb)
    {
        tb.Background = palette.InputBg;
        tb.Foreground = palette.Foreground;
        tb.CaretBrush = palette.Foreground;
        tb.BorderBrush = palette.BorderBrush;
    }

    private void UpdateChannelBadge(JarvisSessionStore.Credentials creds)
    {
        if (creds.HasNativeNoise)
        {
            TvChannelBadge.Text = "⚡ 原生 Noise 通道就绪";
            TvVmMeta.Text = $"VM: {creds.VmId}  ·  Notary: {(string.IsNullOrEmpty(creds.NotaryToken) ? "无" : "已捕获")}";
        }
        else if (creds.IsReady)
        {
            TvChannelBadge.Text = "HTTP 网关就绪";
            TvVmMeta.Text = "提示：在 muse.ai 打开任意对话可自动捕获 Noise VM 通道";
        }
        else
        {
            TvChannelBadge.Text = "待捕获凭据";
            TvVmMeta.Text = "请先在 muse.ai 打开一次对话/文件页自动捕获，或在此手动填写";
        }
    }

    private string ResolveRequestUserAgent()
        => isFingerprintIsolationEnabled()
            ? FingerprintProfile.Resolve(account.Id, account.FpSeed, null, account.FpTimezone, account.FpLanguage, true).UserAgent
            : JarvisFsClient.DefaultUserAgent;

    private string ResolveRequestAcceptLanguage()
        => FingerprintProfile.ResolveEffectiveAcceptLanguage(account.FpLanguage, Strings.CurrentPreference);

    private HatchNativeChannel? BuildNativeChannel()
    {
        var creds = jarvisStore.Load(account.Id);
        if (!creds.HasNativeNoise) return null;
        return new HatchNativeChannel(
            creds.HasValidBaseUrl ? creds.BaseUrl : "https://hatch.metaaivm.com/",
            creds.VmHost,
            creds.EffectiveNoiseJwt,
            ResolveRequestUserAgent(),
            creds.VmId,
            creds.NotaryToken,
            account.Proxy,
            ResolveRequestAcceptLanguage());
    }

    private JarvisFsClient? BuildHttpClient(string rawBase, string jwt)
    {
        if (!JarvisFsClient.IsValidFsBaseUrl(rawBase) || string.IsNullOrWhiteSpace(jwt))
            return null;
        try
        {
            return new JarvisFsClient(
                rawBase,
                jwt,
                cookie: null,
                rawProxy: account.Proxy,
                userAgent: ResolveRequestUserAgent(),
                acceptLanguage: ResolveRequestAcceptLanguage());
        }
        catch
        {
            return null;
        }
    }

    private async Task RefreshDirectoryAsync()
    {
        var rawBase = EtBaseUrl.Text.Trim();
        var jwt = EtJwt.Text.Trim();
        var path = EtPath.Text.Trim();
        if (string.IsNullOrEmpty(path)) path = JarvisFsClient.UploadPathPrefix.TrimEnd('/');
        jarvisStore.SaveLastDir(account.Id, path);
        RenderBreadcrumbs(path);

        var reqSeq = Interlocked.Increment(ref listRequestSeq);
        TvStatus.Text = "正在加载: " + path;

        var creds = jarvisStore.Load(account.Id);
        UpdateChannelBadge(creds);

        var ct = lifetime.Token;
        JarvisFsClient.ListResult? result = null;
        string channelUsed = "";

        try
        {
            await Task.Run(async () =>
            {
                var native = BuildNativeChannel();
                if (native != null)
                {
                    result = await native.ListDirectoryAsync(path, null, ct);
                    if (result.Ok) channelUsed = "⚡ Noise";
                }
                if (result == null || !result.Ok)
                {
                    var http = BuildHttpClient(rawBase, jwt);
                    if (http != null)
                    {
                        var httpRes = await http.ListDirectoryAsync(path, null, ct);
                        if (httpRes.Ok || result == null)
                        {
                            result = httpRes;
                            if (httpRes.Ok) channelUsed = "HTTP";
                        }
                    }
                }
            }, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (reqSeq != Volatile.Read(ref listRequestSeq) || !IsLoaded) return;

        if (result == null)
        {
            allEntries.Clear();
            RenderEntries();
            TvStatus.Text = "尚未捕获 VM 凭据，请先在 muse.ai 对话页触发一次自动捕获或展开「⚙ 凭据与诊断」配置";
            CredsPanel.Visibility = Visibility.Visible;
            return;
        }

        if (!result.Ok)
        {
            TvStatus.Text = "加载失败: " + (result.Message ?? "未知错误");
            return;
        }

        allEntries.Clear();
        allEntries.AddRange(result.Entries
            .OrderByDescending(e => e.IsDirectory)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase));
        RenderEntries();
        TvStatus.Text = $"加载完成（{channelUsed}）· {path}";
    }

    private void RenderBreadcrumbs(string path)
    {
        BreadcrumbsPanel.Children.Clear();
        var clean = path.Trim('/');
        if (string.IsNullOrEmpty(clean)) return;
        var parts = clean.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var acc = "";
        for (var i = 0; i < parts.Length; i++)
        {
            if (i > 0)
            {
                BreadcrumbsPanel.Children.Add(new TextBlock
                {
                    Text = " / ",
                    Foreground = palette.MutedText,
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            acc = string.IsNullOrEmpty(acc) ? parts[i] : acc + "/" + parts[i];
            var target = acc;
            var btn = new Button
            {
                Content = parts[i],
                Style = (Style)Resources["FmPillBtn"],
                Padding = new Thickness(8, 3, 8, 3),
                FontSize = 11.5,
                Background = i == parts.Length - 1 ? palette.RowActiveBg : palette.ButtonBg,
                Foreground = i == parts.Length - 1 ? palette.Accent : palette.SecondaryText,
            };
            btn.Click += async (_, _) =>
            {
                EtPath.Text = target;
                await RefreshDirectoryAsync();
            };
            BreadcrumbsPanel.Children.Add(btn);
        }
    }

    private void RenderEntries()
    {
        EntriesPanel.Children.Clear();
        var filter = EtFilter.Text.Trim();
        var shown = 0;
        foreach (var entry in allEntries)
        {
            if (!string.IsNullOrEmpty(filter)
                && !entry.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;
            shown++;
            EntriesPanel.Children.Add(BuildEntryRow(entry));
        }
        TvEmpty.Visibility = shown == 0 ? Visibility.Visible : Visibility.Collapsed;
        TvCount.Text = $"共 {shown} 项";
    }

    private Border BuildEntryRow(JarvisFsClient.FsEntry entry)
    {
        var row = new Border
        {
            Background = palette.RowBg,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 5),
            Cursor = Cursors.Hand,
        };

        var dock = new DockPanel { LastChildFill = true };
        row.Child = dock;

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(actions, Dock.Right);

        if (!entry.IsDirectory)
        {
            actions.Children.Add(MakeSmallAction("下载", primary: true, () => _ = DownloadEntryAsync(entry)));
            actions.Children.Add(MakeSmallAction("重命名", primary: false, () => _ = RenameEntryAsync(entry)));
            actions.Children.Add(MakeSmallAction("帧JSON", primary: false, () => ShowChatStreamFrame(entry)));
            actions.Children.Add(MakeSmallAction("删除", primary: false, onClick: () => _ = DeleteEntryAsync(entry), danger: true));
        }
        else
        {
            actions.Children.Add(MakeSmallAction("打开", primary: true, async () =>
            {
                EtPath.Text = entry.Path;
                await RefreshDirectoryAsync();
            }));
        }
        dock.Children.Add(actions);

        var icon = new TextBlock
        {
            Text = entry.IsDirectory ? "📁" : GuessIcon(entry.Name),
            FontSize = 16,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
        };
        DockPanel.SetDock(icon, Dock.Left);
        dock.Children.Add(icon);

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock
        {
            Text = entry.Name,
            Foreground = palette.Foreground,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        info.Children.Add(new TextBlock
        {
            Text = entry.IsDirectory ? "目录 · " + entry.Path : $"{FormatSize(entry.Size)} · {entry.Path}",
            Foreground = palette.MutedText,
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        dock.Children.Add(info);

        row.MouseLeftButtonDown += async (_, e) =>
        {
            if (e.ClickCount == 2)
            {
                if (entry.IsDirectory)
                {
                    EtPath.Text = entry.Path;
                    await RefreshDirectoryAsync();
                }
                else
                {
                    await DownloadEntryAsync(entry);
                }
            }
        };

        var ctxMenu = new ContextMenu();
        var copyPath = new MenuItem { Header = "复制远端路径" };
        copyPath.Click += (_, _) =>
        {
            Clipboard.SetText(entry.Path);
            TvStatus.Text = "已复制路径: " + entry.Path;
        };
        ctxMenu.Items.Add(copyPath);
        if (!entry.IsDirectory)
        {
            var dl = new MenuItem { Header = "下载到本地" };
            dl.Click += (_, _) => _ = DownloadEntryAsync(entry);
            ctxMenu.Items.Add(dl);
            var rn = new MenuItem { Header = "重命名" };
            rn.Click += (_, _) => _ = RenameEntryAsync(entry);
            ctxMenu.Items.Add(rn);
            var del = new MenuItem { Header = "删除文件" };
            del.Click += (_, _) => _ = DeleteEntryAsync(entry);
            ctxMenu.Items.Add(del);
        }
        row.ContextMenu = ctxMenu;
        return row;
    }

    private Button MakeSmallAction(string text, bool primary = false, Action? onClick = null, bool danger = false)
    {
        var btn = new Button
        {
            Content = text,
            Style = (Style)Resources["FmPillBtn"],
            Padding = new Thickness(9, 4, 9, 4),
            FontSize = 11,
            Margin = new Thickness(5, 0, 0, 0),
            Background = danger ? palette.ErrorBadgeBg : (primary ? palette.Accent : palette.ButtonBg),
            Foreground = danger ? palette.ErrorBadgeFg : (primary ? Brushes.White : palette.Foreground),
        };
        if (onClick != null) btn.Click += (_, e) => { e.Handled = true; onClick(); };
        return btn;
    }

    private async Task UploadFilesAsync(string[] filePaths)
    {
        if (busyTransfer || filePaths == null || filePaths.Length == 0) return;
        var rawBase = EtBaseUrl.Text.Trim();
        var jwt = EtJwt.Text.Trim();
        var dir = EtPath.Text.Trim();
        if (string.IsNullOrEmpty(dir)) dir = JarvisFsClient.UploadPathPrefix.TrimEnd('/');
        if (!dir.EndsWith('/')) dir += "/";

        busyTransfer = true;
        BtnUpload.IsEnabled = false;
        PbProgress.Visibility = Visibility.Visible;
        PbProgress.IsIndeterminate = false;
        PbProgress.Value = 0;

        var okCount = 0;
        var lastErr = "";
        var ct = lifetime.Token;

        try
        {
            for (var i = 0; i < filePaths.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var srcPath = filePaths[i];
                if (!File.Exists(srcPath)) continue;
                var fileName = Path.GetFileName(srcPath);
                var idxLabel = $"({i + 1}/{filePaths.Length})";
                TvStatus.Text = $"准备上传 {idxLabel}: {fileName}";

                string? stagedPath = null;
                try
                {
                    stagedPath = await AttachmentStagingHelper.StageFileAsync(
                        srcPath, AttachmentStagingHelper.DefaultStagingDirectory,
                        AttachmentStagingHelper.DefaultMaxFileBytes, ct);
                }
                catch (AttachmentStagingHelper.AttachmentTooLargeException)
                {
                    lastErr = $"{fileName} 超过 250MB 上限，已跳过";
                    continue;
                }
                catch (AttachmentStagingHelper.EmptyAttachmentException)
                {
                    lastErr = $"{fileName} 为空文件，已跳过";
                    continue;
                }

                try
                {
                    var targetPath = dir + JarvisFsClient.SanitizeFilename(fileName);
                    long lastUiAt = 0;
                    int lastPct = -1;
                    JarvisFsClient.ProgressCallback progress = (sent, total) =>
                    {
                        var now = Environment.TickCount64;
                        if (total > 0)
                        {
                            var pct = (int)((sent * 100L) / total);
                            if (pct != lastPct && (now - lastUiAt >= ProgressThrottleMs || pct == 100))
                            {
                                lastUiAt = now;
                                lastPct = pct;
                                Dispatcher.BeginInvoke(() =>
                                {
                                    PbProgress.IsIndeterminate = false;
                                    PbProgress.Value = pct;
                                    TvStatus.Text = $"上传中 {idxLabel} {fileName} ({pct}%)";
                                });
                            }
                        }
                    };

                    JarvisFsClient.WriteResult? wr = null;
                    await Task.Run(async () =>
                    {
                        var native = BuildNativeChannel();
                        if (native != null)
                        {
                            wr = await native.UploadFileAsync(stagedPath, targetPath, overwrite: true, optimisticForSend: true, progress, ct);
                        }
                        if (wr == null || !wr.Ok)
                        {
                            var http = BuildHttpClient(rawBase, jwt);
                            if (http != null)
                            {
                                wr = await http.UploadFileAsync(stagedPath, targetPath, overwrite: true, optimisticForSend: true, null, progress, ct);
                            }
                        }
                    }, ct);

                    if (wr is { Ok: true })
                        okCount++;
                    else
                        lastErr = wr?.Message ?? "无可用上传通道（请先捕获凭据）";
                }
                finally
                {
                    try { if (stagedPath != null && File.Exists(stagedPath)) File.Delete(stagedPath); } catch { }
                }
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            busyTransfer = false;
            BtnUpload.IsEnabled = true;
            PbProgress.Visibility = Visibility.Collapsed;
            PbProgress.IsIndeterminate = false;
        }

        TvStatus.Text = okCount > 0
            ? $"已上传 {okCount}/{filePaths.Length} 个文件" + (string.IsNullOrEmpty(lastErr) ? "" : $"（部分失败：{lastErr}）")
            : ("上传失败: " + lastErr);
        if (okCount > 0) await RefreshDirectoryAsync();
    }

    private async Task DownloadEntryAsync(JarvisFsClient.FsEntry entry)
    {
        if (busyTransfer) return;
        var safeName = JarvisFsClient.SanitizeRenameFilename(entry.Name);
        if (string.IsNullOrEmpty(safeName)) safeName = JarvisFsClient.SanitizeFilename(entry.Name);

        var initDir = getDownloadDirectory();
        if (string.IsNullOrWhiteSpace(initDir) || !Directory.Exists(initDir))
            initDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

        var sfd = new SaveFileDialog
        {
            Title = "保存远端文件",
            FileName = safeName,
            InitialDirectory = Directory.Exists(initDir) ? initDir : null,
        };
        if (sfd.ShowDialog(this) != true || string.IsNullOrWhiteSpace(sfd.FileName)) return;

        var destPath = sfd.FileName;
        var tmpPath = destPath + ".part";
        var rawBase = EtBaseUrl.Text.Trim();
        var jwt = EtJwt.Text.Trim();

        busyTransfer = true;
        PbProgress.Visibility = Visibility.Visible;
        PbProgress.IsIndeterminate = false;
        PbProgress.Value = 0;
        TvStatus.Text = "准备下载: " + safeName;

        var ct = lifetime.Token;
        long lastUiAt = 0;
        int lastPct = -1;
        JarvisFsClient.ProgressCallback progress = (recv, total) =>
        {
            var now = Environment.TickCount64;
            if (total > 0)
            {
                var pct = (int)Math.Min(100, (recv * 100L) / total);
                if (pct != lastPct && (now - lastUiAt >= ProgressThrottleMs || pct == 100))
                {
                    lastUiAt = now;
                    lastPct = pct;
                    Dispatcher.BeginInvoke(() =>
                    {
                        PbProgress.IsIndeterminate = false;
                        PbProgress.Value = pct;
                        TvStatus.Text = $"下载中: {safeName} ({pct}%)";
                    });
                }
            }
            else if (now - lastUiAt >= ProgressThrottleMs)
            {
                lastUiAt = now;
                Dispatcher.BeginInvoke(() =>
                {
                    PbProgress.IsIndeterminate = true;
                    TvStatus.Text = $"下载中: {safeName} ({FormatSize(recv)})";
                });
            }
        };

        try
        {
            var ok = false;
            await Task.Run(async () =>
            {
                var native = BuildNativeChannel();
                if (native != null)
                {
                    try
                    {
                        await using var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, JarvisFsClient.CopyBuffer, useAsync: true);
                        ok = await native.DownloadToStreamAsync(entry.Path, fs, entry.Size, progress, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        ok = false;
                    }
                }
                if (!ok)
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                    var http = BuildHttpClient(rawBase, jwt);
                    if (http != null)
                    {
                        lastPct = -1;
                        await using var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, JarvisFsClient.CopyBuffer, useAsync: true);
                        ok = await http.DownloadToStreamAsync(entry.Path, fs, progress, ct);
                    }
                }
            }, ct);

            if (ok && File.Exists(tmpPath))
            {
                File.Move(tmpPath, destPath, overwrite: true);
                TvStatus.Text = "已保存到: " + destPath;
            }
            else
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                TvStatus.Text = "下载失败（请检查代理与通道凭据）";
            }
        }
        catch (OperationCanceledException)
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            TvStatus.Text = "下载异常: " + ex.Message;
        }
        finally
        {
            busyTransfer = false;
            PbProgress.Visibility = Visibility.Collapsed;
            PbProgress.IsIndeterminate = false;
        }
    }

    private async Task RenameEntryAsync(JarvisFsClient.FsEntry entry)
    {
        var input = PromptTextDialog("重命名文件", "输入新文件名（支持中文，禁止 / \\ 与 ..）：", entry.Name);
        if (input == null) return;
        var clean = JarvisFsClient.SanitizeRenameFilename(input);
        if (string.IsNullOrEmpty(clean))
        {
            MessageBox.Show(this, "文件名无效，不能包含路径分隔符或 ..", "重命名", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var slash = entry.Path.LastIndexOf('/');
        var destPath = (slash >= 0 ? entry.Path[..(slash + 1)] : "") + clean;
        var rawBase = EtBaseUrl.Text.Trim();
        var jwt = EtJwt.Text.Trim();

        TvStatus.Text = "正在重命名...";
        JarvisFsClient.WriteResult? wr = null;
        await Task.Run(async () =>
        {
            var native = BuildNativeChannel();
            if (native != null) wr = await native.RenameAsync(entry.Path, destPath, false, lifetime.Token);
            if (wr == null || !wr.Ok)
            {
                var http = BuildHttpClient(rawBase, jwt);
                if (http != null) wr = await http.RenameAsync(entry.Path, destPath, false, lifetime.Token);
            }
        });
        TvStatus.Text = wr is { Ok: true } ? "重命名成功" : ("重命名失败: " + (wr?.Message ?? "无可用通道"));
        if (wr is { Ok: true }) await RefreshDirectoryAsync();
    }

    private async Task DeleteEntryAsync(JarvisFsClient.FsEntry entry)
    {
        if (MessageBox.Show(this, $"确认永久删除远端文件？\n{entry.Path}", "确认删除",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        var rawBase = EtBaseUrl.Text.Trim();
        var jwt = EtJwt.Text.Trim();
        TvStatus.Text = "正在删除...";
        JarvisFsClient.WriteResult? wr = null;
        await Task.Run(async () =>
        {
            var native = BuildNativeChannel();
            if (native != null) wr = await native.DeleteFileAsync(entry.Path, false, lifetime.Token);
            if (wr == null || !wr.Ok)
            {
                var http = BuildHttpClient(rawBase, jwt);
                if (http != null) wr = await http.DeleteFileAsync(entry.Path, false, lifetime.Token);
            }
        });
        TvStatus.Text = wr is { Ok: true } ? "已删除" : ("删除失败: " + (wr?.Message ?? "无可用通道"));
        if (wr is { Ok: true }) await RefreshDirectoryAsync();
    }

    private void ShowChatStreamFrame(JarvisFsClient.FsEntry entry)
    {
        var text = PromptTextDialog("生成 chat.stream 帧", "附带对话内容（可留空）：", "") ?? "";
        var acctLang = FingerprintProfile.NormalizeLanguage(account.FpLanguage);
        var lang = !string.IsNullOrEmpty(acctLang)
            ? acctLang
            : LanguageHelper.ToBrowserLocaleTag(Strings.CurrentPreference);
        var json = JarvisFsClient.BuildChatStreamFrame(
            text,
            [new JarvisFsClient.AttachmentResult(entry.Path, "application/octet-stream", entry.Name, entry.Size)],
            acceptLanguage: lang);
        ShowTextPreviewDialog("chat.stream 帧 JSON", json);
    }

    private string? PromptTextDialog(string title, string label, string initial)
    {
        var dlg = new Window
        {
            Title = title,
            Width = 440,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            Background = palette.DrawerBg,
        };
        var sp = new StackPanel { Margin = new Thickness(16) };
        sp.Children.Add(new TextBlock { Text = label, Foreground = palette.SecondaryText, FontSize = 12.5, Margin = new Thickness(0, 0, 0, 8) });
        var tb = new TextBox { Text = initial, Height = 32, Padding = new Thickness(8, 4, 8, 4), VerticalContentAlignment = VerticalAlignment.Center, BorderThickness = new Thickness(1) };
        StyleInput(tb);
        sp.Children.Add(tb);

        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var cancel = new Button { Content = "取消", Style = (Style)Resources["FmPillBtn"], Background = palette.ButtonBg, Foreground = palette.Foreground, Margin = new Thickness(0, 0, 8, 0) };
        var ok = new Button { Content = "确定", Style = (Style)Resources["FmPillBtn"], Background = palette.Accent, Foreground = Brushes.White };
        string? result = null;
        cancel.Click += (_, _) => dlg.DialogResult = false;
        ok.Click += (_, _) => { result = tb.Text; dlg.DialogResult = true; };
        row.Children.Add(cancel);
        row.Children.Add(ok);
        sp.Children.Add(row);
        dlg.Content = sp;
        tb.Loaded += (_, _) => { tb.Focus(); tb.SelectAll(); };
        return dlg.ShowDialog() == true ? result : null;
    }

    private void ShowTextPreviewDialog(string title, string body)
    {
        var dlg = new Window
        {
            Title = title,
            Width = 560,
            Height = 420,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Background = palette.DrawerBg,
        };
        var dp = new DockPanel { Margin = new Thickness(14) };
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        var copy = new Button { Content = "复制", Style = (Style)Resources["FmPillBtn"], Background = palette.Accent, Foreground = Brushes.White, Margin = new Thickness(0, 0, 8, 0) };
        var close = new Button { Content = "关闭", Style = (Style)Resources["FmPillBtn"], Background = palette.ButtonBg, Foreground = palette.Foreground };
        copy.Click += (_, _) => { Clipboard.SetText(body); TvStatus.Text = "已复制到剪贴板"; };
        close.Click += (_, _) => dlg.Close();
        footer.Children.Add(copy);
        footer.Children.Add(close);
        dp.Children.Add(footer);

        var tb = new TextBox
        {
            Text = body,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            Padding = new Thickness(10),
            BorderThickness = new Thickness(1),
        };
        StyleInput(tb);
        dp.Children.Add(tb);
        dlg.Content = dp;
        dlg.ShowDialog();
    }

    // ------------------- 事件处理 ------------------- //

    private async void OnUploadClick(object sender, RoutedEventArgs e)
    {
        var ofd = new OpenFileDialog { Title = "选择要上传到 Jarvis 的文件", Multiselect = true };
        if (ofd.ShowDialog(this) == true && ofd.FileNames.Length > 0)
            await UploadFilesAsync(ofd.FileNames);
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshDirectoryAsync();

    private void OnToggleCredsClick(object sender, RoutedEventArgs e)
    {
        CredsPanel.Visibility = CredsPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void OnSaveCredsClick(object sender, RoutedEventArgs e)
    {
        jarvisStore.SaveManual(account.Id, EtBaseUrl.Text.Trim(), EtJwt.Text.Trim(), EtPath.Text.Trim());
        UpdateChannelBadge(jarvisStore.Load(account.Id));
        CredsPanel.Visibility = Visibility.Collapsed;
        await RefreshDirectoryAsync();
    }

    private void OnClearCredsClick(object sender, RoutedEventArgs e)
    {
        jarvisStore.Clear(account.Id);
        EtBaseUrl.Text = "";
        EtJwt.Text = "";
        UpdateChannelBadge(jarvisStore.Load(account.Id));
        TvStatus.Text = "已重置当前账号 Jarvis 凭据";
    }

    private void OnViewTraceClick(object sender, RoutedEventArgs e)
    {
        ShowTextPreviewDialog($"Jarvis 捕获诊断日志 · {account.Name}", jarvisStore.GetTraceSummary(account.Id));
    }

    private async void OnUpClick(object sender, RoutedEventArgs e)
    {
        var p = EtPath.Text.Trim().TrimEnd('/');
        var slash = p.LastIndexOf('/');
        EtPath.Text = slash > 0 ? p[..slash] : "workspace";
        await RefreshDirectoryAsync();
    }

    private async void OnPathKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await RefreshDirectoryAsync();
        }
    }

    private void OnFilterChanged(object sender, TextChangedEventArgs e) => RenderEntries();

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnWindowDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            var onlyFiles = files.Where(File.Exists).ToArray();
            if (onlyFiles.Length > 0) await UploadFilesAsync(onlyFiles);
        }
    }

    private static string GuessIcon(string name)
    {
        var ext = Path.GetExtension(name).ToLowerInvariant();
        return ext switch
        {
            ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".svg" => "🖼",
            ".mp4" or ".mov" or ".webm" or ".mkv" => "🎬",
            ".mp3" or ".wav" or ".m4a" => "🎵",
            ".pdf" => "📕",
            ".zip" or ".tar" or ".gz" or ".7z" => "📦",
            ".cs" or ".java" or ".py" or ".js" or ".ts" or ".json" or ".xml" or ".md" => "📝",
            _ => "📄",
        };
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0):F2} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }
}
