using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using GitHubSwitcher.Services;

namespace GitHubSwitcher;

public partial class SwitchPage : UserControl, IRefreshable
{
    private readonly MainWindow _window;
    private readonly ObservableCollection<AccountRow> _rows = new();
    private CancellationTokenSource? _cts;

    /// <summary>正在切换或等待登录中：期间禁用所有切换按钮，防止误点。</summary>
    private bool _switching;

    public SwitchPage(MainWindow window)
    {
        InitializeComponent();
        _window = window;
        AccountList.ItemsSource = _rows;
    }

    public void Refresh()
    {
        _rows.Clear();
        foreach (var a in App.Store.Accounts)
        {
            _rows.Add(new AccountRow
            {
                Login = a.Login,
                Email = a.Email,
                IsActive = string.Equals(App.Store.Data.ActiveLogin, a.Login, StringComparison.OrdinalIgnoreCase),
                StatusText = SecureStore.HasToken(a.Login)
                    ? "浏览器窗口 + 命令行认证均可切换"
                    : "未保存 token（仅切换浏览器窗口）"
            });
        }

        var empty = _rows.Count == 0;
        EmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        AccountList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        if (!_switching)
            StatusLine.Text = empty
                ? "先在「添加账号」里登录一个 GitHub 账号。"
                : $"共 {_rows.Count} 个账号。";

        UpdateButtonState();
        UpdateRestoreCard();
    }

    /// <summary>统一切换按钮的可用状态：切换/等待期间全部禁用。</summary>
    private void UpdateButtonState()
    {
        if (AccountList.ItemsSource is not IEnumerable<AccountRow>) return;
        // 通过可视化树找按钮比较繁琐，直接在 Switch_Click 里过滤 + 这里设置一个全局开关即可。
        // 这里用 IsEnabled 绑定到容器：把 ListBox 整体禁用会更彻底。
        AccountList.IsEnabled = !_switching;
    }

    private void AccountList_SelectionChanged(object sender, SelectionChangedEventArgs e) { }

    private void GoAdd_Click(object sender, RoutedEventArgs e) => _window.GoToAdd();

    private async void Switch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string login) return;
        if (_switching) return;

        var account = App.Store.Data.Find(login);
        if (account == null) return;

        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        _switching = true;
        btn.IsEnabled = false;
        UpdateButtonState();
        StatusLine.Text = $"正在切换到 {login}…";

        try
        {
            // --- 1) 命令行认证：有 token 就用 gh 注册/切换 ---
            var token = SecureStore.GetToken(login);
            if (!string.IsNullOrWhiteSpace(token))
            {
                var (regOk, regMsg) = await GhCli.RegisterTokenAsync(token, ct).ConfigureAwait(true);
                if (!regOk)
                {
                    StatusLine.Text = $"命令行部分未完成：{regMsg}";
                }
                else
                {
                    var (swOk, swMsg) = await GhCli.SwitchAsync(login, ct).ConfigureAwait(true);
                    if (!swOk) StatusLine.Text = swMsg;
                }
            }

            // --- 2) 提交署名 ---
            var (gOk, gMsg) = await GitConfig.ApplyIdentityAsync(account, ct).ConfigureAwait(true);
            if (!gOk)
            {
                StatusLine.Text = $"切换取消：{gMsg}";
                return;
            }

            // --- 3) 会话有效性确认（过期则进入「等用户登录」流程） ---
            StatusLine.Text = $"正在确认 {login} 的登录状态…";
            var check = await ChromeSessionScanner.CheckAccountSessionAsync(
                account.ChromeUserDataDir, account.Login, ct).ConfigureAwait(true);

            if (check.Status == BrowserSessionStatus.Expired ||
                check.Status == BrowserSessionStatus.Missing)
            {
                var hint = check.Status == BrowserSessionStatus.Expired
                    ? "GitHub 已不再接受这个账号的浏览器登录（通常是长时间未用自动退出登录）。"
                    : "该账号目录里没有可用的 GitHub 登录会话。";

                var dr = MessageBox.Show(
                    $"{hint}\n\n需要重新登录一次 {login} 才能切换。\n\n" +
                    "要现在打开该账号的专属窗口去登录吗？\n" +
                    "登录完成后会自动继续切换，无需手动重试。",
                    "登录已过期", MessageBoxButton.YesNo, MessageBoxImage.Warning);

                if (dr != MessageBoxResult.Yes)
                {
                    StatusLine.Text = $"{login} 的登录已过期，未执行切换。";
                    return;
                }

                // 打开专属窗口并进入等待状态
                // 关键：带调试端口启动 —— Chrome 运行时 Cookies 文件被独占锁，
                // 只有通过 CDP 才能立刻读到刚登录的新 cookie。
                var cdpPort = ChromeLauncher.FindFreePort();
                try
                {
                    ChromeLauncher.Open(account.ChromeUserDataDir, "https://github.com/login", cdpPort);
                }
                catch (Exception ex)
                {
                    StatusLine.Text = $"无法打开登录窗口：{ex.Message}";
                    return;
                }

                ShowWait(
                    $"等待你在浏览器窗口里登录 {login}…",
                    "登录成功后会自动关闭登录窗口并完成切换，请不要手动关闭它；" +
                    "如果不想继续，关掉那个浏览器窗口或点下方「取消等待」。");

                var (waitResult, waitDetail) = await ChromeSessionScanner.WaitForLoginAsync(
                    account.ChromeUserDataDir, account.Login,
                    TimeSpan.FromMinutes(5),
                    onTick: n =>
                    {
                        // onTick 在后台线程触发，必须切回 UI 线程更新控件
                        if (ct.IsCancellationRequested) return;
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (WaitCard.Visibility == Visibility.Visible)
                                WaitDetail.Text = $"已等待 {n * 2} 秒… 登录成功后会自动完成切换。";
                        }));
                    },
                    cdpPort: cdpPort,
                    ct: ct).ConfigureAwait(true);

                HideWait();

                if (waitResult == ChromeSessionScanner.LoginWaitResult.BrowserClosed)
                {
                    StatusLine.Text = $"登录窗口已关闭，已取消等待。{login} 仍未登录，本次未切换。";
                    return;
                }
                if (waitResult == ChromeSessionScanner.LoginWaitResult.Timeout)
                {
                    StatusLine.Text = $"等待登录超时（5 分钟），已取消等待。{login} 的登录可能未完成，请重试。";
                    return;
                }
                if (waitResult == ChromeSessionScanner.LoginWaitResult.Cancelled)
                {
                    StatusLine.Text = "已取消等待。";
                    return;
                }

                // 登录成功：
                // 1) 自动关掉登录用的专属浏览器窗口（释放 Cookies 文件锁）
                // 2) 重新确认一次会话（现在能从文件里读到新令牌了）
                StatusLine.Text = $"登录成功，正在关闭登录窗口并确认 {login} 的会话…";
                ChromeLauncher.CloseProfileChrome(account.ChromeUserDataDir);

                check = await ChromeSessionScanner.CheckAccountSessionAsync(
                    account.ChromeUserDataDir, account.Login, ct).ConfigureAwait(true);
                if (check.Status != BrowserSessionStatus.Valid)
                {
                    StatusLine.Text =
                        $"登录窗口已关闭，但 {login} 的登录似乎没有完成（{check.Detail}）。本次未切换，请再试一次。";
                    return;
                }
            }
            else if (check.Status == BrowserSessionStatus.Mismatch)
            {
                StatusLine.Text = $"账号不匹配：{check.Detail} 未执行切换，请重新登录 {login} 后再试。";
                return;
            }
            else if (check.Status == BrowserSessionStatus.Unavailable)
            {
                var go = MessageBox.Show(
                    $"无法确认 {login} 的登录状态（{check.Detail}）。\n\n仍然继续切换吗？",
                    "无法确认登录状态", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (go != MessageBoxResult.Yes)
                {
                    StatusLine.Text = "已取消切换。";
                    return;
                }
            }

            // --- 4) 浏览器：按模式处理 ---
            if (string.Equals(account.BrowserMode, Models.BrowserModes.Inject, StringComparison.OrdinalIgnoreCase))
            {
                // 方案 B：把登录态注入到你日常的 Chrome
                var br = BrowserProfileService.ApplyToDefaultChrome(account.ChromeUserDataDir, "Default", "Default", ct);
                if (!br.Ok)
                {
                    if (br.NeedCloseChrome)
                    {
                        var dr = MessageBox.Show(
                            br.Message + "\n\n要我现在帮你关闭 Chrome 吗？（会先保存你的标签页）",
                            "需要先关闭 Chrome", MessageBoxButton.YesNo, MessageBoxImage.Question);
                        if (dr == MessageBoxResult.Yes)
                        {
                            CloseChrome(account.ChromeUserDataDir);
                            br = BrowserProfileService.ApplyToDefaultChrome(account.ChromeUserDataDir, "Default", "Default", ct);
                        }
                    }
                    if (!br.Ok)
                    {
                        StatusLine.Text = $"浏览器部分未完成：{br.Message}";
                        return;
                    }
                }

                // 注入完成，然后用你的日常 Chrome 打开 github
                ChromeLauncher.OpenDefaultProfile("https://github.com");
                App.Store.SetActive(login);
                StatusLine.Text = $"已切换到 {login}：你常用的 Chrome 已是该账号，提交署名 {account.Email}。";
                _window.NotifyChanged();
                return;
            }

            // 方案 A：打开该账号专属浏览器窗口
            ChromeLauncher.Open(account.ChromeUserDataDir, "https://github.com");

            // --- 5) 记录 ---
            App.Store.SetActive(login);
            StatusLine.Text = $"已切换到 {login}：独立浏览器窗口已打开，提交署名为 {account.Email}。";
            _window.NotifyChanged();
        }
        catch (OperationCanceledException)
        {
            HideWait();
            StatusLine.Text = "已取消。";
        }
        catch (Exception ex)
        {
            HideWait();
            StatusLine.Text = $"切换失败：{ex.Message}";
        }
        finally
        {
            _switching = false;
            btn.IsEnabled = true;
            UpdateButtonState();
        }
    }

    // ---------------------------------------------------------------- 等待 UI

    private void ShowWait(string title, string detail)
    {
        WaitTitle.Text = title;
        WaitDetail.Text = detail;
        WaitProgress.IsIndeterminate = true;
        WaitCard.Visibility = Visibility.Visible;
        CancelWaitBtn.IsEnabled = true;
    }

    private void HideWait()
    {
        WaitProgress.IsIndeterminate = false;
        WaitCard.Visibility = Visibility.Collapsed;
    }

    private void CancelWait_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        CancelWaitBtn.IsEnabled = false;
        WaitDetail.Text = "正在取消…";
    }

    // ---------------------------------------------------------------- 关闭/还原

    /// <summary>优雅关闭 Chrome：先正常关闭，再清理残留后台进程。</summary>
    private static void CloseChrome(string accountUserDataDir)
    {
        try
        {
            foreach (var p in System.Diagnostics.Process.GetProcessesByName("chrome"))
            {
                try { if (p.MainWindowHandle != IntPtr.Zero) p.CloseMainWindow(); } catch { }
            }

            for (int i = 0; i < 40; i++)
            {
                System.Threading.Thread.Sleep(150);
                if (System.Diagnostics.Process.GetProcessesByName("chrome").Length == 0) break;
            }

            foreach (var p in System.Diagnostics.Process.GetProcessesByName("chrome"))
            {
                try { p.Kill(); p.WaitForExit(3000); } catch { }
            }
            System.Threading.Thread.Sleep(400);
        }
        catch { }
    }

    /// <summary>把日常 Chrome 恢复成切换前的登录态。</summary>
    private void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (BrowserProfileService.IsChromeRunning())
        {
            var dr = MessageBox.Show(
                "Chrome 正在运行，无法安全还原。要我先关闭 Chrome 吗？\n（会先保存你的标签页）",
                "需要先关闭 Chrome", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (dr != MessageBoxResult.Yes) return;
            CloseChrome("");
        }

        var r = BrowserProfileService.Restore();
        StatusLine.Text = r.Ok ? $"{r.Message} 重开 Chrome 即可。" : $"还原失败：{r.Message}";
        if (r.Ok)
        {
            MessageBox.Show(
                "已还原。重开 Chrome 后，GitHub 会回到你切换前的那个账号。",
                "还原完成", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        UpdateRestoreCard();
    }

    private void UpdateRestoreCard()
    {
        var time = BrowserProfileService.BackupTime();
        RestoreCard.Visibility = time == null ? Visibility.Collapsed : Visibility.Visible;
        BackupInfo.Text = time == null ? "" : $"备份时间：{time:yyyy-MM-dd HH:mm}";
    }
}

public sealed class AccountRow
{
    public string Login { get; set; } = "";
    public string Email { get; set; } = "";
    public string StatusText { get; set; } = "";
    public bool IsActive { get; set; }
}
