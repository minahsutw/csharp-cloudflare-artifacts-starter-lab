# [C#] Cloudflare Artifacts 入門: 用 REST API 建 repo，再用一般 git push 與 clone

![cover](assets/cover.png)

Cloudflare Artifacts 是 2026-12-10 GA 的 Git 相容版本化儲存，Workers Free 也能用。我想確認的第一件事很單純: 不裝任何專用工具，只靠 REST API 加上本機的 git，能不能完整走完建 repo、push、clone。這篇用一個 C# Console 程式把這條路走了一遍，環境是 .NET SDK 11.0.101（net11.0）、git 2.43.0、Ubuntu 24.04 x64，帳號與 token 只從環境變數讀取，輸出裡的 account id 與 token 都已遮罩。

## 建 repo 只要一個 POST

repo 建在 namespace 底下，範例用 `default`。API token 需要 Artifacts Read 與 Edit 權限。回應直接給了 git remote 與一把 repo token，token 的到期時間就編在 `?expires=` 後面，這次實測是建立後約 24 小時（2026-12-21 22:00:12 UTC）。remote 的 host 是 `<ACCOUNT_ID>.artifacts.cloudflare.net`，和 REST API 的 `api.cloudflare.com` 是不同入口，寫程式時不要混用。

![step1](assets/step1-create-repo.png)

## push 與 clone 就是一般 git

拿到 remote 與 token 之後沒有任何專用協定，push 和 clone 都是標準 git over HTTPS。token 用 `http.extraHeader` 帶在單次指令上，不進 remote URL，也不寫進 `.git/config`，程式裡有特別驗證這一點。整個 push 加 clone 加內容比對在這台機器上約 4.6 秒完成。

![step2](assets/step2-push-clone.png)

```text
PASS  remote + token supplied via environment  https://<ACCOUNT_ID>.artifacts.cloudflare.net/git/default/csharp-artifacts-starter-20261221.git
PASS  repo token expiry is in the future  2026-12-21 22:00:12 UTC
PASS  local commit  Initial commit from C# Artifacts starter
PASS  git push to Artifacts  main -> main
PASS  token not stored in .git/config  extraHeader only
PASS  git clone from Artifacts  clone/ created
PASS  cloned HEAD matches pushed commit  a87c33d Initial commit from C# Artifacts starter
PASS  cloned README content round-trips  79 chars
--- 8/8 PASS
```

有兩個實際觀察值得記。第一，第一次執行時 git 連線在 proxy 環境下卡住，push 與 clone 都失敗，幾分鐘後原封不動重跑就全過；Artifacts 本身沒問題，但把 git 串進自動化流程時，逾時與重試不能省。第二，push 成功後立刻用 REST API 查 repo metadata，`last_push_at` 仍然是 null，至少在這次實測裡它沒有即時反映 push 狀態，要判斷 repo 是否已有內容，用 git 本身確認比較可靠。

## 價格

官方定價（2026-12-21 查證）: Workers Free 每天 1,000 operations、總儲存 100 MB（單一 repo 上限 32 MB）、repo 數量上限 1,000；Workers Paid 每月前 10,000 operations 包含在內，之後每 1,000 operations $0.15，儲存每月前 1 GB 包含在內，之後 $0.50/GB-mo。push、pull（含 clone 與 fetch）、create、fork、delete 各算 1 operation。入門實驗用免費額度綽綽有餘，真正要算的是自動化情境下 operations 的消耗速度。

## 完整程式碼

程式有兩種模式: 給 `ACCOUNT_ID` 與 `CLOUDFLARE_API_TOKEN` 時自己建 repo 再驗證；給 `ARTIFACTS_REMOTE` 與 `ARTIFACTS_TOKEN` 時跳過建立，只做 push 與 clone 驗證。這次實測走的是後者，repo 先以同一支 REST API 建立。

```csharp
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

// Cloudflare Artifacts starter: create a repo over the REST API, then push and
// clone it with a plain git client. Credentials come from environment
// variables only; nothing secret is printed (account id and tokens are masked).
//
//   ACCOUNT_ID            Cloudflare account id
//   CLOUDFLARE_API_TOKEN  API token with Artifacts Read + Edit
//   ARTIFACTS_NAMESPACE   optional, default "default"
//   ARTIFACTS_REPO        optional, default a timestamped unique name
//
// If ARTIFACTS_REMOTE and ARTIFACTS_TOKEN are already set (for example you
// created the repo in the dashboard or with Wrangler), the create step is
// skipped and only the git push / clone verification runs.

var checks = new List<(string Name, bool Ok, string Detail)>();
void Check(string name, bool ok, string detail)
{
    checks.Add((name, ok, detail));
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}  {detail}");
}

static string MaskRemote(string remote)
{
    // https://<account>.artifacts.cloudflare.net/... -> hide the account label.
    var uri = new Uri(remote);
    var host = uri.Host;
    var firstDot = host.IndexOf('.');
    var maskedHost = firstDot > 0 ? "<ACCOUNT_ID>" + host[firstDot..] : host;
    return $"{uri.Scheme}://{maskedHost}{uri.AbsolutePath}";
}

var remote = Environment.GetEnvironmentVariable("ARTIFACTS_REMOTE");
var repoToken = Environment.GetEnvironmentVariable("ARTIFACTS_TOKEN");
var repoName = Environment.GetEnvironmentVariable("ARTIFACTS_REPO")
    ?? $"csharp-artifacts-starter-{DateTime.UtcNow:yyyyMMddHHmmss}";

if (string.IsNullOrWhiteSpace(remote) || string.IsNullOrWhiteSpace(repoToken))
{
    var accountId = Environment.GetEnvironmentVariable("ACCOUNT_ID");
    var apiToken = Environment.GetEnvironmentVariable("CLOUDFLARE_API_TOKEN");
    var ns = Environment.GetEnvironmentVariable("ARTIFACTS_NAMESPACE") ?? "default";
    if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(apiToken))
    {
        Console.WriteLine("Set ACCOUNT_ID and CLOUDFLARE_API_TOKEN, or ARTIFACTS_REMOTE and ARTIFACTS_TOKEN.");
        return 2;
    }

    using var http = new HttpClient();
    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiToken);
    var url = $"https://api.cloudflare.com/client/v4/accounts/{accountId}/artifacts/namespaces/{ns}/repos";
    var payload = JsonSerializer.Serialize(new { name = repoName });
    using var content = new StringContent(payload, Encoding.UTF8, "application/json");
    using var response = await http.PostAsync(url, content);
    var body = await response.Content.ReadAsStringAsync();
    Check("create repo (REST)", response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}");
    if (!response.IsSuccessStatusCode)
    {
        Console.WriteLine(body);
        return 1;
    }

    using var doc = JsonDocument.Parse(body);
    var result = doc.RootElement.GetProperty("result");
    remote = result.GetProperty("remote").GetString();
    repoToken = result.GetProperty("token").GetString();
    Check("response has remote + token",
        !string.IsNullOrWhiteSpace(remote) && !string.IsNullOrWhiteSpace(repoToken),
        MaskRemote(remote!));
}
else
{
    Check("remote + token supplied via environment", true, MaskRemote(remote));
}

// The repo token carries its expiry as ?expires=<unix seconds>.
var expiresPart = repoToken!.Split("?expires=").ElementAtOrDefault(1);
if (long.TryParse(expiresPart, out var expiresUnix))
{
    var expiresAt = DateTimeOffset.FromUnixTimeSeconds(expiresUnix);
    Check("repo token expiry is in the future", expiresAt > DateTimeOffset.UtcNow,
        expiresAt.ToString("yyyy-MM-dd HH:mm:ss 'UTC'"));
}

var workRoot = Path.Combine(Path.GetTempPath(), $"artifacts-starter-{Guid.NewGuid():N}");
var seedDir = Path.Combine(workRoot, "seed");
var cloneDir = Path.Combine(workRoot, "clone");
Directory.CreateDirectory(seedDir);

static (int Exit, string Out) Git(string workDir, params string[] args)
{
    var psi = new ProcessStartInfo("git")
    {
        WorkingDirectory = workDir,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    };
    foreach (var a in args) psi.ArgumentList.Add(a);
    using var p = Process.Start(psi)!;
    var stdout = p.StandardOutput.ReadToEnd();
    var stderr = p.StandardError.ReadToEnd();
    p.WaitForExit();
    return (p.ExitCode, (stdout + stderr).Trim());
}

// Token goes in an http.extraHeader for the single command, so it never lands
// in .git/config or in the remote URL.
var authHeader = $"http.extraHeader=Authorization: Bearer {repoToken}";
const string commitSubject = "Initial commit from C# Artifacts starter";

Git(seedDir, "init", "-b", "main");
Git(seedDir, "config", "user.name", "Artifacts Starter");
Git(seedDir, "config", "user.email", "starter@example.com");
await File.WriteAllTextAsync(Path.Combine(seedDir, "README.md"),
    "# Artifacts starter\n\nPushed from a C# console program with a plain git client.\n");
Git(seedDir, "add", "README.md");
var commit = Git(seedDir, "commit", "-m", commitSubject);
Check("local commit", commit.Exit == 0, commitSubject);

Git(seedDir, "remote", "add", "origin", remote!);
var push = Git(seedDir, "-c", authHeader, "push", "-u", "origin", "main");
Check("git push to Artifacts", push.Exit == 0,
    push.Exit == 0 ? "main -> main" : push.Out.Split('\n').LastOrDefault() ?? "");

var configText = await File.ReadAllTextAsync(Path.Combine(seedDir, ".git", "config"));
Check("token not stored in .git/config", !configText.Contains(repoToken), "extraHeader only");

Directory.CreateDirectory(workRoot);
var clone = Git(workRoot, "-c", authHeader, "clone", remote!, "clone");
Check("git clone from Artifacts", clone.Exit == 0,
    clone.Exit == 0 ? "clone/ created" : clone.Out.Split('\n').LastOrDefault() ?? "");

if (clone.Exit == 0)
{
    var log = Git(cloneDir, "log", "--oneline", "-1");
    Check("cloned HEAD matches pushed commit", log.Out.Contains(commitSubject), log.Out);
    var readme = await File.ReadAllTextAsync(Path.Combine(cloneDir, "README.md"));
    Check("cloned README content round-trips", readme.Contains("plain git client"),
        $"{readme.Length} chars");
}

var passed = checks.Count(c => c.Ok);
Console.WriteLine($"--- {passed}/{checks.Count} PASS");
return passed == checks.Count ? 0 : 1;
```

Artifacts 對我來說比較像「給程式用的 Git 儲存」而不是另一個 GitHub: 沒有 issue、沒有 PR，換來的是 API 建 repo、短效 token 與免費額度。下一篇我會看 token 權限切分與 fork 的實際行為，那才是它和一般 Git hosting 拉開差距的地方。

## Reference

- Cloudflare Artifacts REST API 入門: https://developers.cloudflare.com/artifacts/get-started/rest-api/
- Cloudflare Artifacts Workers 入門: https://developers.cloudflare.com/artifacts/get-started/workers/
- Cloudflare Artifacts 定價: https://developers.cloudflare.com/artifacts/platform/pricing/
- 查證日期: 2026-12-21
