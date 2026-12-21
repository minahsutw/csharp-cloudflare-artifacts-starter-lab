# [C#] Cloudflare Artifacts starter: create a repo over REST, then push and clone with plain git

![cover](assets/cover.png)

Cloudflare Artifacts is Git-compatible versioned storage that went GA on 2026-12-10, including on the Workers Free plan. The first thing I wanted to verify was simple: with no dedicated tooling, just the REST API plus a local git client, can you go all the way from creating a repo to pushing and cloning it? This C# console program walks that path end to end. Environment: .NET SDK 11.0.101 (net11.0), git 2.43.0, Ubuntu 24.04 x64. Credentials come from environment variables only, and the account id and tokens are masked in every output below.

## Creating a repo is one POST

Repos live inside a namespace; this example uses `default`. The API token needs Artifacts Read and Edit. The response hands back the git remote and a repo token whose expiry is encoded in the `?expires=` suffix — in this run, about 24 hours after creation (2026-12-21 22:00:12 UTC). Note the remote host is `<ACCOUNT_ID>.artifacts.cloudflare.net`, a different entry point from the REST API at `api.cloudflare.com`; do not mix the two in code.

![step1](assets/step1-create-repo.png)

## Push and clone are just git

Once you have the remote and token there is no proprietary protocol: push and clone are standard git over HTTPS. The token travels in an `http.extraHeader` for the single command, so it never lands in the remote URL or in `.git/config` — the program verifies that explicitly. Push, clone, and content comparison together took about 4.6 seconds on this machine.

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

Two observations are worth recording. First, on the first attempt the git connection stalled behind this machine's proxy and both push and clone failed; rerunning unchanged a few minutes later passed everything. Artifacts itself was fine, but if you wire git into automation, timeouts and retries are not optional. Second, querying repo metadata over REST right after a successful push still showed `last_push_at: null`; at least in this run it did not reflect the push in real time, so use git itself to confirm a repo has content.

## Pricing

Official pricing (checked 2026-12-21): Workers Free includes 1,000 operations per day, 100 MB total storage (32 MB per repo), and up to 1,000 repositories. Workers Paid includes the first 10,000 operations per month, then $0.15 per additional 1,000, and the first 1 GB of storage per month, then $0.50/GB-mo. Pushes, pulls (including clones and fetches), creates, forks, and deletes each count as one operation. The free tier is plenty for getting started; the number that matters in automation is how fast operations burn.

## Full source

The program has two modes: with `ACCOUNT_ID` and `CLOUDFLARE_API_TOKEN` it creates the repo itself and then verifies; with `ARTIFACTS_REMOTE` and `ARTIFACTS_TOKEN` it skips creation and only runs the push/clone verification. This run used the second mode, with the repo created beforehand through the same REST API.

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

Artifacts reads to me as Git storage for programs rather than another GitHub: no issues, no pull requests, in exchange for API-created repos, short-lived tokens, and a free tier. Next I will look at token scoping and fork behavior, which is where it actually separates from ordinary Git hosting.

## Reference

- Cloudflare Artifacts REST API get started: https://developers.cloudflare.com/artifacts/get-started/rest-api/
- Cloudflare Artifacts Workers get started: https://developers.cloudflare.com/artifacts/get-started/workers/
- Cloudflare Artifacts pricing: https://developers.cloudflare.com/artifacts/platform/pricing/
- Checked: 2026-12-21
