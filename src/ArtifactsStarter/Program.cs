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
