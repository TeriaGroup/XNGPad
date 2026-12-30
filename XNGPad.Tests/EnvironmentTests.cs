using System.Text.Json.Nodes;
using XNGPad.Core.Models;
using XNGPad.Core.Services;

namespace XNGPad.Tests;

public class EnvironmentTests : IDisposable
{
    private readonly string _dir;
    private readonly OpenCodeService _svc = new();

    public EnvironmentTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "xngpad-env-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch
        {
        }
    }

    [Theory]
    [InlineData("127.0.0.1:7890", "http://127.0.0.1:7890")]
    [InlineData("http://proxy.local:8080/", "http://proxy.local:8080")]
    [InlineData("socks5://127.0.0.1:1080", "socks5://127.0.0.1:1080")]
    [InlineData("socks5h://user:pass@proxy:1080", "socks5h://user:pass@proxy:1080")]
    public void TryNormalize_AcceptsSchemes(string raw, string expected)
    {
        Assert.True(ProxyConfig.TryNormalize(raw, out var normalized));
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ftp://host:21")]
    [InlineData("http://")]
    public void TryNormalize_RejectsBadValues(string raw)
    {
        Assert.False(ProxyConfig.TryNormalize(raw, out _));
    }

    [Fact]
    public void EnvironmentVariables_IncludeCredentialsAndLocalBypass()
    {
        var settings = new AppSettings
        {
            ProxyEnabled = true,
            ProxyUrl = "socks5://127.0.0.1:1080",
            ProxyUsername = "user name",
            ProxyPassword = "p@ss",
            ProxyBypass = "*.local, 10.0.0.0/8"
        };
        var env = ProxyConfig.EnvironmentVariables(settings);
        Assert.Equal("socks5://user%20name:p%40ss@127.0.0.1:1080", env["HTTPS_PROXY"]);
        Assert.Equal(env["HTTPS_PROXY"], env["ALL_PROXY"]);
        Assert.Contains("127.0.0.1", env["NO_PROXY"]);
        Assert.Contains("localhost", env["NO_PROXY"]);
        Assert.Contains("*.local", env["NO_PROXY"]);
        Assert.Equal("1", env["NODE_USE_ENV_PROXY"]);
    }

    [Fact]
    public void ApplyToNode_AddsAndRemovesProxy()
    {
        var node = new JsonObject
        {
            ["type"] = "local",
            ["command"] = new JsonArray("node", "server.js"),
            ["environment"] = new JsonObject { ["KEEP"] = "1" }
        };
        var on = new AppSettings { ProxyEnabled = true, ProxyUrl = "http://127.0.0.1:7890" };
        Assert.True(ProxyConfig.ApplyToNode(node, on));
        Assert.Equal("1", node["environment"]!["KEEP"]!.GetValue<string>());
        Assert.Equal("http://127.0.0.1:7890", node["environment"]!["HTTP_PROXY"]!.GetValue<string>());

        var off = new AppSettings { ProxyEnabled = false };
        Assert.True(ProxyConfig.ApplyToNode(node, off));
        Assert.Null(node["environment"]!["HTTP_PROXY"]);
        Assert.Equal("1", node["environment"]!["KEEP"]!.GetValue<string>());
    }

    [Fact]
    public void CreateNode_AppliesProxyEnv()
    {
        var settings = new AppSettings { ProxyEnabled = true, ProxyUrl = "socks5://127.0.0.1:1080" };
        var node = McpCatalog.CreateNode("memory", settings);
        Assert.Equal("socks5://127.0.0.1:1080", node["environment"]!["ALL_PROXY"]!.GetValue<string>());
        var plain = McpCatalog.CreateNode("memory", new AppSettings());
        Assert.Null(plain["environment"]?["ALL_PROXY"]);
    }

    [Fact]
    public void DeepSeekProvider_ConnectDisconnect()
    {
        var path = Path.Combine(_dir, "opencode.json");
        File.WriteAllText(path, """{ "model": "xai/grok-4.6", "providers": { "other": { "name": "Keep" } } }""");

        var backup = _svc.ConnectDeepSeekProvider(path, 8010, "secret-key");
        Assert.True(File.Exists(backup));
        Assert.True(_svc.HasDeepSeekProvider(path));
        var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.Equal("xai/grok-4.6", root["model"]!.GetValue<string>());
        Assert.NotNull(root["providers"]!["other"]);
        var provider = root["providers"]![OpenCodeService.DeepSeekProviderId]!.AsObject();
        Assert.Equal("@opencode/ai/providers/openai-compatible", provider["package"]!.GetValue<string>());
        Assert.Equal("http://127.0.0.1:8010/v1", provider["settings"]!["baseURL"]!.GetValue<string>());
        Assert.Equal("secret-key", provider["settings"]!["apiKey"]!.GetValue<string>());
        Assert.NotNull(provider["models"]!["deepseek-think-search"]);
        Assert.True(provider["models"]!["deepseek-think"]!["capabilities"]!["reasoning"]!["supported"]!.GetValue<bool>());
        Assert.Equal("", _svc.ConnectDeepSeekProvider(path, 8010, "secret-key"));

        _svc.DisconnectDeepSeekProvider(path);
        Assert.False(_svc.HasDeepSeekProvider(path));
        root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.NotNull(root["providers"]!["other"]);
    }

    [Fact]
    public void ApplyProxyEnvironment_UpdatesCommandsOnly()
    {
        var path = Path.Combine(_dir, "opencode.json");
        File.WriteAllText(path, """
            {
              "mcp": {
                "memory": { "type": "local", "command": ["npx", "memory"], "environment": { "KEEP": "1" } },
                "remote": { "type": "remote", "url": "https://example.com/mcp" }
              }
            }
            """);
        var on = new AppSettings { ProxyEnabled = true, ProxyUrl = "http://127.0.0.1:7890" };
        Assert.True(_svc.ApplyProxyEnvironment(path, on));
        var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var env = root["mcp"]!["memory"]!["environment"]!.AsObject();
        Assert.Equal("http://127.0.0.1:7890", env["HTTPS_PROXY"]!.GetValue<string>());
        Assert.Equal("1", env["KEEP"]!.GetValue<string>());
        Assert.Null(root["mcp"]!["remote"]!["environment"]);

        Assert.True(_svc.ApplyProxyEnvironment(path, new AppSettings()));
        root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.Null(root["mcp"]!["memory"]!["environment"]!["HTTPS_PROXY"]);
        Assert.Equal("1", root["mcp"]!["memory"]!["environment"]!["KEEP"]!.GetValue<string>());
    }

    [Fact]
    public void Secrets_IncludeProxyHeadersAndProviders()
    {
        var path = Path.Combine(_dir, "opencode.json");
        File.WriteAllText(path, """
            {
              "providers": { "deepseek-free": { "settings": { "baseURL": "http://127.0.0.1:8000/v1", "apiKey": "sk-local" } } },
              "mcp": {
                "exa": {
                  "type": "local",
                  "command": ["node", "schema-proxy.mjs"],
                  "environment": {
                    "MCP_REMOTE_HEADERS": "{\"x-api-key\":\"exa-secret\"}"
                  }
                }
              }
            }
            """);
        var secrets = _svc.ListSecrets(path);
        Assert.Contains(secrets, s => s.Id == "exa" && s.Key == "x-api-key" && s.Place == "proxy-headers" && s.Value == "exa-secret");
        Assert.Contains(secrets, s => s.Id == "deepseek-free" && s.Key == "apiKey" && s.Place == "provider" && s.Value == "sk-local");

        _svc.SetSecret(path, "exa", "x-api-key", "proxy-headers", "new-exa");
        _svc.SetSecret(path, "deepseek-free", "apiKey", "provider", "sk-new");
        var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var headers = JsonNode.Parse(root["mcp"]!["exa"]!["environment"]!["MCP_REMOTE_HEADERS"]!.GetValue<string>())!.AsObject();
        Assert.Equal("new-exa", headers["x-api-key"]!.GetValue<string>());
        Assert.Equal("sk-new", root["providers"]!["deepseek-free"]!["settings"]!["apiKey"]!.GetValue<string>());
    }

    [Fact]
    public void RepairMcp_KeepsGitAndMarkitdown_AndFixesDoubledPaths()
    {
        var path = Path.Combine(_dir, "opencode.json");
        File.WriteAllText(path, """
            {
              "mcp": {
                "git": { "type": "local", "command": ["npx", "-y", "mcp-server-git"], "enabled": true },
                "markitdown": { "type": "local", "command": ["markitdown-mcp"], "enabled": true },
                "excel": { "type": "local", "command": ["C:\\\\Program Files\\\\Python\\\\python.exe", "-m", "excelmcp.server"] }
              }
            }
            """);
        Assert.True(_svc.RepairMcp(path));
        var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.NotNull(root["mcp"]!["git"]);
        Assert.NotNull(root["mcp"]!["markitdown"]);
        Assert.Equal(@"C:\Program Files\Python\python.exe", root["mcp"]!["excel"]!["command"]![0]!.GetValue<string>());
        Assert.Equal(@"\\server\share\file", OpenCodeService.NormalizePath(@"\\server\share\file"));
    }

    [Fact]
    public void Settings_RoundTripProxyAndOwnApi()
    {
        var service = new SettingsService(Path.Combine(_dir, "settings.json"));
        var settings = new AppSettings
        {
            ProxyEnabled = true,
            ProxyUrl = "http://127.0.0.1:7890",
            ProxyUsername = "u",
            ProxyPassword = "p",
            ProxyBypass = "*.local",
            OwnApiPort = 8123,
            OwnApiDir = @"C:\ownapi"
        };
        service.Save(settings);
        var loaded = service.Load();
        Assert.True(loaded.ProxyEnabled);
        Assert.Equal("http://127.0.0.1:7890", loaded.ProxyUrl);
        Assert.Equal("u", loaded.ProxyUsername);
        Assert.Equal("p", loaded.ProxyPassword);
        Assert.Equal("*.local", loaded.ProxyBypass);
        Assert.Equal(8123, loaded.OwnApiPort);
        Assert.Equal(@"C:\ownapi", loaded.OwnApiDir);
        Assert.Equal(8123, loaded.ResolvedOwnApiPort());
    }

    [Fact]
    public void AutoStart_ValidatesTaskAndBuildsScheduledTaskArgs()
    {
        Assert.True(AutoStartService.IsAllowed("deepseek"));
        Assert.False(AutoStartService.IsAllowed("unknown"));
        var args = AutoStartService.BuildAddArgs("deepseek", @"C:\Apps\XNGPad.exe", @"HOME-PC\NiLle");
        Assert.Equal("/create", args[0]);
        Assert.Equal("XNGPad.deepseek", args[2]);
        Assert.Equal("\"C:\\Apps\\XNGPad.exe\" --task deepseek", args[4]);
        Assert.Equal("onlogon", args[6]);
        Assert.Equal(@"HOME-PC\NiLle", args[8]);
        Assert.Contains("/it", args);
        Assert.Contains("limited", args);
        var del = AutoStartService.BuildDeleteArgs("opencode");
        Assert.Equal("/delete", del[0]);
        Assert.Equal("XNGPad.opencode", del[2]);
        var query = AutoStartService.BuildQueryArgs("searxng");
        Assert.Equal("/query", query[0]);
        Assert.Equal("XNGPad.searxng", query[2]);
    }

    [Fact]
    public void DeepSeek_EmbeddedOwnApiSourceExtractsCleanly()
    {
        Assert.True(DeepSeekBridgeService.HasEmbeddedSource());
        var dir = Path.Combine(Path.GetTempPath(), "xngpad-ownapi-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var count = DeepSeekBridgeService.ExtractEmbeddedSource(dir);
            Assert.True(count >= 12);
            Assert.True(File.Exists(Path.Combine(dir, "app", "main.py")));
            Assert.True(File.Exists(Path.Combine(dir, "app", "browser_session.py")));
            Assert.True(File.Exists(Path.Combine(dir, "login.py")));
            Assert.True(File.Exists(Path.Combine(dir, "requirements.txt")));
            Assert.True(File.Exists(Path.Combine(dir, ".env.example")));
            Assert.True(File.Exists(Path.Combine(dir, "frontend", "index.html")));
            Assert.False(File.Exists(Path.Combine(dir, ".env")));
            Assert.False(File.Exists(Path.Combine(dir, "cookies.txt")));
            Assert.True(DeepSeekBridgeService.HasSource(dir));
        }
        finally
        {
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task ProcessCleanup_FindsListenerOwnedByCurrentProcess()
    {
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        try
        {
            var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
            var pids = ProcessCleanup.FindListeners(port);
            Assert.Contains(Environment.ProcessId, pids);
            Assert.Contains(port, TcpPort.IsInUse(port) ? new[] { port } : Array.Empty<int>());
        }
        finally
        {
            probe.Stop();
        }

        await Task.CompletedTask;
    }
}
