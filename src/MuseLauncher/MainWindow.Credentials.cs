using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media.Imaging;
using MuseLauncher.Core;

namespace MuseLauncher;

public partial class MainWindow
{
    private bool credentialTransferBusy;
    private readonly HashSet<AccountWebHost> credentialTransferFailures = new();

    private void OnCredentialsClick(object sender, RoutedEventArgs e)
    {
        if (closing || credentialTransferBusy || changingAccounts.Count > 0) return;
        var dialog = new CredentialsWindow(ExportCredentialsAsync, ImportCredentialsAsync, store.All().Count > 0)
        {
            Owner = this,
        };
        dialog.ShowDialog();
    }

    private HashSet<long> BeginCredentialTransfer()
    {
        if (closing || credentialTransferBusy || changingAccounts.Count > 0)
            throw new InvalidOperationException(Strings.CredOpBusy);
        credentialTransferBusy = true;
        transition?.Cancel();
        editId = confirmDelId = -1;
        RenderAccounts();
        WebContainer.IsEnabled = false;
        var snapshot = sessions.Snapshot();
        foreach (var host in snapshot.Values) host.SetVisible(false);
        return snapshot.Keys.ToHashSet();
    }

    private async Task EndCredentialTransferAsync(IReadOnlySet<long> activeAccounts)
    {
        var current = store.GetCurrentId();
        var rebuildCurrent = false;
        var cleanupFailed = false;
        try
        {
            while (credentialTransferFailures.Count > 0)
            {
                var failed = credentialTransferFailures.ToArray();
                credentialTransferFailures.Clear();
                foreach (var host in failed)
                {
                    if (!sessions.IsRegistered(host.AccountId, host)) continue;
                    rebuildCurrent |= host.AccountId == current;
                    try { await sessions.InvalidateAsync(host.AccountId, host); }
                    catch (Exception) { cleanupFailed = true; }
                }
            }
        }
        finally
        {
            credentialTransferBusy = false;
            WebContainer.IsEnabled = true;
            RenderAccounts();
            localFilesNodeWindow?.SyncActiveAccountHeader();
        }
        if (closing) return;
        _ = RestartOrStopFilesNodeForProxyOrAccountChangeAsync(affectedAccountId: null);
        if (cleanupFailed)
        {
            if (current > 0) viewState.SetError(current, viewState.Version, Strings.CredBrowserReleaseFailed);
            RefreshVisibleState();
            return;
        }
        if (current > 0 && activeAccounts.Contains(current)
            && (rebuildCurrent || !viewState.HasHost))
        {
            await SwitchTo(current, animate: false);
            return;
        }
        transition?.Dispose();
        transition = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        if (sessions.Current is { } active && sessions.IsCurrent(current, active)
            && viewState.AccountId == current && viewState.HasHost)
        {
            viewState.SetError(current, viewState.Version, active.Errored ? active.ErrorMessage : null);
            if (active.LoadStartAt != null)
                _ = HideSplashAfterDelayAsync(current, viewState.Version, SplashTimeoutMs);
            else if (active.Loaded || active.Errored)
                viewState.HideSplash(current, viewState.Version);
        }
        RefreshVisibleState();
    }

    internal async Task<string> ExportCredentialsAsync(string path, string passphrase, IProgress<string> progress)
    {
        var activeAccounts = BeginCredentialTransfer();
        var paused = new List<AccountWebHost>();
        try
        {
            foreach (var host in sessions.Snapshot().Values)
            {
                if (!await host.Core.TrySuspendAsync())
                    throw new InvalidDataException(Strings.CredPagePauseFailed);
                paused.Add(host);
            }
            var accounts = store.All();
            if (accounts.Count == 0) throw new InvalidDataException(Strings.CredNoAccounts);
            if (accounts.Count > CredentialArchive.MaximumAccounts) throw new InvalidDataException(Strings.CredTooManyAccounts);
            var bundle = new CredentialBundle();
            var unavailable = new HashSet<string>(StringComparer.Ordinal);
            long avatarBytes = 0;
            for (var index = 0; index < accounts.Count; index++)
            {
                var account = accounts[index];
                progress.Report(Strings.F(nameof(Strings.CredCollectingAccountFmt), index + 1, accounts.Count));
                var item = new CredentialAccount
                {
                    Name = account.Name, Avatar = account.Avatar, Proxy = account.Proxy,
                    ForceProxy = account.ForceProxy,
                    FpSeed = account.FpSeed, FpTimezone = account.FpTimezone, FpLanguage = account.FpLanguage,
                    Tags = new(account.Tags),
                };
                if (account.AvatarImage.Length > 0)
                {
                    var file = new FileInfo(account.AvatarImage);
                    if (!file.Exists || file.Length > 5 * 1024 * 1024)
                        throw new InvalidDataException(Strings.CredAvatarBad);
                    avatarBytes += file.Length;
                    if (avatarBytes > 24 * 1024 * 1024)
                        throw new InvalidDataException(Strings.CredAvatarTotalTooLarge);
                    item.AvatarExtension = file.Extension.ToLowerInvariant();
                    item.AvatarImage = await File.ReadAllBytesAsync(file.FullName);
                    ValidateAvatar(item.AvatarImage);
                }

                var profile = ProfilePath(account.Id);
                var active = sessions.Snapshot().TryGetValue(account.Id, out var host) && !host.IsDisposed;
                if (active)
                {
                    try
                    {
                        item.Cookies = await host!.ExportMuseCookiesAsync();
                        item.CookiesCaptured = true;
                    }
                    catch (Exception)
                    {
                        item.Cookies.Clear();
                        item.CookiesCaptured = false;
                        unavailable.Add(account.Name);
                    }
                    if (item.CookiesCaptured && !item.Cookies.Any(cookie => cookie.Name == AccountWebHost.AuthCookieName))
                        unavailable.Add(account.Name);
                }
                else if (PendingCredentials.Exists(profile))
                {
                    try
                    {
                        item.Cookies = PendingCredentials.Read(profile).Cookies;
                        item.CookiesCaptured = true;
                        if (!item.Cookies.Any(cookie => cookie.Name == AccountWebHost.AuthCookieName))
                            unavailable.Add(account.Name);
                    }
                    catch (Exception)
                    {
                        item.CookiesCaptured = false;
                        unavailable.Add(account.Name);
                    }
                }
                else if (Directory.Exists(profile))
                {
                    AccountWebHost? temporary = null;
                    try
                    {
                        temporary = await AccountWebHost.CreateAsync(account.Id,
                            new BrowserSessionConfiguration(account.Proxy, account.ForceProxy, profile),
                            control => WebContainer.Children.Add(control));
                        item.Cookies = await temporary.ExportMuseCookiesAsync();
                        item.CookiesCaptured = true;
                        if (!item.Cookies.Any(cookie => cookie.Name == AccountWebHost.AuthCookieName))
                            unavailable.Add(account.Name);
                    }
                    catch (Exception)
                    {
                        item.Cookies.Clear();
                        item.CookiesCaptured = false;
                        unavailable.Add(account.Name);
                    }
                    finally
                    {
                        if (temporary != null)
                        {
                            // A profile that cannot be released is unsafe to archive; abort.
                            await temporary.DisposeAsync();
                        }
                    }
                }
                else item.CookiesCaptured = true;
                bundle.Accounts.Add(item);
            }
            progress.Report(Strings.CredEncrypting);
            await Task.Run(() =>
            {
                var encrypted = CredentialArchive.Encrypt(bundle, passphrase);
                try { WriteCredentialFile(path, encrypted); }
                finally { CryptographicOperations.ZeroMemory(encrypted); }
            });
            var sep = Strings.IsChinese ? "、" : ", ";
            return Strings.F(nameof(Strings.CredExportDoneFmt), bundle.Accounts.Count) + (unavailable.Count == 0 ? ""
                : Strings.CredExportMissingCookies + string.Join(sep, unavailable));
        }
        finally
        {
            var resumeFailed = false;
            foreach (var host in paused)
            {
                try { if (!host.IsDisposed) host.Core.Resume(); }
                catch (Exception) { resumeFailed = true; }
            }
            await EndCredentialTransferAsync(activeAccounts);
            if (resumeFailed)
                throw new InvalidDataException(Strings.CredExportRestoreFailed);
        }
    }

    internal async Task<string> ImportCredentialsAsync(string path, string passphrase, IProgress<string> progress)
    {
        var activeAccounts = BeginCredentialTransfer();
        try
        {
            var bundle = await Task.Run(() =>
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (file.Length > CredentialArchive.MaximumFileBytes)
                    throw new InvalidDataException(Strings.CredFileTooLarge);
                var encrypted = new byte[checked((int)file.Length)];
                try { file.ReadExactly(encrypted); return CredentialArchive.Decrypt(encrypted, passphrase); }
                finally { CryptographicOperations.ZeroMemory(encrypted); }
            });
            foreach (var item in bundle.Accounts)
                if (item.AvatarImage is { Length: > 0 }) ValidateAvatar(item.AvatarImage);
            progress.Report(Strings.CredAppending);
            var drafts = bundle.Accounts.Select(item => new Account(1, item.Name)
            {
                Avatar = item.Avatar, Proxy = item.Proxy, ForceProxy = item.ForceProxy,
                FpSeed = item.FpSeed, FpTimezone = item.FpTimezone, FpLanguage = item.FpLanguage,
                Tags = new(item.Tags),
            }).ToArray();
            progress.Report(Strings.CredPreparing);
            var createdProfiles = new List<string>();
            var createdAvatars = new List<string>();
            IReadOnlyList<Account> imported;
            try
            {
                imported = store.AppendImported(drafts, added =>
                {
                    for (var index = 0; index < added.Count; index++)
                    {
                        var account = added[index];
                        var item = bundle.Accounts[index];
                        var profile = ProfilePath(account.Id);
                        // ID 分配会跳过已有目录；任何碰撞都停止，不覆盖。
                        if (Directory.Exists(profile) || File.Exists(profile)) throw new IOException(Strings.CredDirOccupied);
                        Directory.CreateDirectory(profile);
                        createdProfiles.Add(profile);
                        if (item.CookiesCaptured && item.Cookies.Count > 0)
                        {
                            PendingCredentials.Write(profile, new CredentialAccount
                            {
                                Name = account.Name, CookiesCaptured = true, Cookies = item.Cookies,
                            });
                        }
                        if (item.AvatarImage is { Length: > 0 })
                        {
                            Directory.CreateDirectory(avatarDirectory);
                            var target = Path.Combine(avatarDirectory, account.Id + "-"
                                + Convert.ToHexString(SHA256.HashData(item.AvatarImage)) + item.AvatarExtension);
                            using (var avatar = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            {
                                createdAvatars.Add(target);
                                avatar.Write(item.AvatarImage);
                                avatar.Flush(flushToDisk: true);
                            }
                            account.AvatarImage = target;
                        }
                    }
                });
            }
            catch
            {
                foreach (var file in createdAvatars)
                {
                    try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                foreach (var directory in createdProfiles)
                {
                    try { Directory.Delete(directory, recursive: true); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                throw;
            }
            var needsLogin = new List<string>();
            for (var index = 0; index < imported.Count; index++)
            {
                progress.Report(Strings.F(nameof(Strings.CredRestoringCookiesFmt), index + 1, imported.Count));
                var account = imported[index];
                var item = bundle.Accounts[index];
                if (!item.CookiesCaptured || item.Cookies.Count == 0)
                {
                    needsLogin.Add(account.Name);
                    continue;
                }
                AccountWebHost? temporary = null;
                try
                {
                    temporary = await AccountWebHost.CreateAsync(account.Id,
                        new BrowserSessionConfiguration("", false, ProfilePath(account.Id)),
                        control => WebContainer.Children.Add(control));
                    if (!await temporary.RestoreMuseCookiesAsync(item.Cookies)) needsLogin.Add(account.Name);
                    // 保留 DPAPI 待恢复文件，首次正常打开时再恢复 session Cookie 后删除。
                }
                catch (Exception) { needsLogin.Add(account.Name); }
                finally
                {
                    if (temporary != null)
                    {
                        try { await temporary.DisposeAsync(); }
                        catch (Exception) { if (!needsLogin.Contains(account.Name)) needsLogin.Add(account.Name); }
                    }
                }
            }
            var sep = Strings.IsChinese ? "、" : ", ";
            return Strings.F(nameof(Strings.CredImportDoneFmt), imported.Count)
                + (needsLogin.Count == 0 ? Strings.CredImportCookiesWritten
                    : Strings.CredImportNeedRelogin + string.Join(sep, needsLogin)
                        + Strings.CredImportVerifyOthers);
        }
        finally
        {
            await EndCredentialTransferAsync(activeAccounts);
        }
    }

    private static void ValidateAvatar(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 128;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
        }
        catch (Exception) { throw new InvalidDataException(Strings.CredAvatarInvalidInArchive); }
    }

    private static void WriteCredentialFile(string path, byte[] encrypted)
    {
        var target = Path.GetFullPath(path);
        var temporary = target + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(encrypted);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, target, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
