using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using GitHubSwitcher.Models;

namespace GitHubSwitcher.Services;

/// <summary>accounts.json 的读写。</summary>
public sealed class AccountStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public AccountStoreData Data { get; private set; } = new();

    public IReadOnlyList<Account> Accounts => Data.Accounts;

    public Account? Active => Data.Find(Data.ActiveLogin);

    public void Load()
    {
        AppPaths.EnsureRoot();
        var changed = false;
        try
        {
            if (File.Exists(AppPaths.AccountsFile))
            {
                var json = File.ReadAllText(AppPaths.AccountsFile);
                Data = JsonSerializer.Deserialize<AccountStoreData>(json, Options) ?? new();
            }
        }
        catch
        {
            Data = new();
        }
        // 兜底：老数据可能缺字段
        if (string.IsNullOrWhiteSpace(Data.OAuthClientId))
            Data.OAuthClientId = AccountStoreData.DefaultClientId;
        foreach (var a in Data.Accounts)
        {
            if (string.IsNullOrWhiteSpace(a.Label)) a.Label = a.Login;
            if (string.IsNullOrWhiteSpace(a.Email))
                a.Email = $"{a.GitHubId}+{a.Login}@users.noreply.github.com";

            // 账号目录是后台登录态仓库，最终路径必须稳定地跟随 login。
            // 旧版本在目录改名失败时会把 _pending_* 路径写入账号记录，启动时补齐。
            var canonicalDir = AppPaths.ChromeDirFor(a.Login);
            if (string.IsNullOrWhiteSpace(a.ChromeUserDataDir))
            {
                a.ChromeUserDataDir = canonicalDir;
                changed = true;
            }
            else if (!PathsEqual(a.ChromeUserDataDir, canonicalDir))
            {
                if (!Directory.Exists(canonicalDir) && Directory.Exists(a.ChromeUserDataDir))
                {
                    try
                    {
                        Directory.Move(a.ChromeUserDataDir, canonicalDir);
                        a.ChromeUserDataDir = canonicalDir;
                        changed = true;
                    }
                    catch
                    {
                        // Chrome 正在占用旧目录时保留原路径，下次启动继续尝试。
                    }
                }
                else if (Directory.Exists(canonicalDir))
                {
                    a.ChromeUserDataDir = canonicalDir;
                    changed = true;
                }
            }
        }
        if (changed) Save();
    }

    public void Save()
    {
        AppPaths.EnsureRoot();
        var json = JsonSerializer.Serialize(Data, Options);
        var tmp = AppPaths.AccountsFile + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, AppPaths.AccountsFile, true);
    }

    public Account AddOrUpdate(Account account)
    {
        var existing = Data.Find(account.Login);
        if (existing != null)
        {
            existing.Label = account.Label;
            existing.Email = account.Email;
            existing.GitHubId = account.GitHubId;
            if (!string.IsNullOrWhiteSpace(account.ChromeUserDataDir))
                existing.ChromeUserDataDir = account.ChromeUserDataDir;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(account.Label)) account.Label = account.Login;
            if (string.IsNullOrWhiteSpace(account.ChromeUserDataDir))
                account.ChromeUserDataDir = AppPaths.ChromeDirFor(account.Login);
            Data.Accounts.Add(account);
            existing = account;
        }
        Save();
        return existing;
    }

    public void Remove(string login)
    {
        var a = Data.Find(login);
        if (a != null)
        {
            Data.Accounts.Remove(a);
            if (string.Equals(Data.ActiveLogin, login, StringComparison.OrdinalIgnoreCase))
                Data.ActiveLogin = null;
            Save();
        }
        SecureStore.RemoveToken(login);
    }

    public void SetActive(string? login)
    {
        Data.ActiveLogin = login;
        Save();
    }

    /// <summary>返回账号登录态仓库路径，并在可能时修复旧的临时路径。</summary>
    public string EnsureChromeUserDataDir(Account account)
    {
        var canonicalDir = AppPaths.ChromeDirFor(account.Login);
        if (PathsEqual(account.ChromeUserDataDir, canonicalDir))
            return account.ChromeUserDataDir;

        if (Directory.Exists(canonicalDir))
        {
            account.ChromeUserDataDir = canonicalDir;
            Save();
            return canonicalDir;
        }

        if (!string.IsNullOrWhiteSpace(account.ChromeUserDataDir) &&
            Directory.Exists(account.ChromeUserDataDir))
        {
            try
            {
                Directory.Move(account.ChromeUserDataDir, canonicalDir);
                account.ChromeUserDataDir = canonicalDir;
                Save();
                return canonicalDir;
            }
            catch
            {
                // 目录仍被占用时，继续使用现有仓库，不阻断本次切换。
            }
        }

        return account.ChromeUserDataDir;
    }

    private static bool PathsEqual(string left, string right) =>
        string.Equals(
            Path.GetFullPath(left),
            Path.GetFullPath(right),
            StringComparison.OrdinalIgnoreCase);
}
