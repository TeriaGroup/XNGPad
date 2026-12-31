using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using XNGPad.Core.Models;

namespace XNGPad.Core.Services;

public sealed record McpSecret(string Id, string Key, string Value, string Place);

public sealed record McpHealthItem(string Id, string State, string Detail);

public sealed class OpenCodeService
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string DefaultConfigPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".config",
            "opencode",
            "opencode.json");

    public string ResolvePath(string? overridePath)
    {
        return string.IsNullOrWhiteSpace(overridePath) ? DefaultConfigPath : overridePath.Trim();
    }

    public OpenCodeKind ReadStatus(string path)
    {
        if (!File.Exists(path))
            return OpenCodeKind.ConfigMissing;

        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            if (JsonNode.Parse(text) is not JsonObject root)
                return OpenCodeKind.InvalidJson;
            return HasSearxng(root) ? OpenCodeKind.Connected : OpenCodeKind.McpMissing;
        }
        catch (JsonException)
        {
            return OpenCodeKind.InvalidJson;
        }
        catch (IOException)
        {
            return OpenCodeKind.ConfigMissing;
        }
    }

    public string Connect(string path, string searxngUrl)
    {
        var url = searxngUrl.Trim().TrimEnd('/');
        return UpsertMcp(path, Constants.McpName, CreateSearxngNode(url));
    }

    public string Disconnect(string path) => RemoveMcp(path, Constants.McpName);

    public bool HasMcp(string path, string id)
    {
        if (!File.Exists(path))
            return false;
        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            return JsonNode.Parse(text) is JsonObject root
                   && root["mcp"] is JsonObject mcp
                   && mcp[id] != null;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    public string UpsertMcp(string path, string id, JsonObject node)
    {
        if (!File.Exists(path))
        {
            var created = new JsonObject
            {
                ["$schema"] = Constants.SchemaUrl,
                ["mcp"] = new JsonObject { [id] = node }
            };
            AtomicWrite(path, created.ToJsonString(WriteOptions) + Environment.NewLine);
            return "";
        }

        var text = ReadConfig(path);
        if (!TryParseObject(text, out var root) || root == null)
        {
            var backup = WriteBackup(path);
            throw new BrokenOpenCodeJsonException(path, backup);
        }

        var backupPath = WriteBackup(path);
        root["$schema"] = Constants.SchemaUrl;
        var mcp = root["mcp"] as JsonObject;
        if (mcp == null)
        {
            mcp = new JsonObject();
            root["mcp"] = mcp;
        }

        mcp[id] = node;
        AtomicWrite(path, root.ToJsonString(WriteOptions) + Environment.NewLine);
        return backupPath;
    }

    public IReadOnlyList<string> ListMcpIds(string path)
    {
        if (!File.Exists(path))
            return [];
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) is not JsonObject root
                || root["mcp"] is not JsonObject mcp)
                return [];
            return mcp.Select(x => x.Key).Where(x => x.Length > 0).ToList();
        }
        catch
        {
            return [];
        }
    }

    public IReadOnlyList<string> ListEnabledMcpIds(string path)
    {
        if (!File.Exists(path))
            return [];
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) is not JsonObject root
                || root["mcp"] is not JsonObject mcp)
                return [];
            var list = new List<string>();
            foreach (var entry in mcp)
            {
                if (entry.Value is not JsonObject node || entry.Key.Length == 0)
                    continue;
                if (node["enabled"] is JsonValue en && en.TryGetValue<bool>(out var on) && !on)
                    continue;
                list.Add(entry.Key);
            }

            return list;
        }
        catch
        {
            return [];
        }
    }

    public bool RepairMcp(string path)
    {
        if (!File.Exists(path) || !TryParseObject(ReadConfig(path), out var root) || root == null)
            return false;
        if (root["mcp"] is not JsonObject mcp)
            return false;
        var changed = false;
        changed |= RepairTelegramNode(mcp);
        changed |= RepairFetchNode(mcp);
        changed |= RepairHuggingFaceNode(mcp);
        changed |= DisableDeadRemote(mcp, "agentic-news");
        changed |= EnsureLocalTimeout(mcp);
        changed |= RemoveMcpId(mcp, "agentic-news");
        changed |= RepairRemoteNodes(mcp);
        changed |= RepairUfpNode(mcp);
        changed |= RepairKompasNode(mcp);
        changed |= RepairElasticsearchNode(mcp);
        changed |= RepairMermaidNode(mcp);
        changed |= NormalizeCommandPaths(mcp);
        if (!changed)
            return false;
        WriteBackup(path);
        AtomicWrite(path, root.ToJsonString(WriteOptions) + Environment.NewLine);
        return true;
    }

    public IReadOnlyList<string> DisableUnresponsive(string path, int timeoutMs = 8000)
    {
        if (!File.Exists(path) || !TryParseObject(ReadConfig(path), out var root) || root == null)
            return [];
        if (root["mcp"] is not JsonObject mcp)
            return [];
        var targets = new List<(string Id, JsonObject Node)>();
        foreach (var entry in mcp)
        {
            if (entry.Value is not JsonObject node || entry.Key.Length == 0)
                continue;
            if (node["enabled"] is JsonValue en && en.TryGetValue<bool>(out var on) && !on)
                continue;
            if (node["command"] is not JsonArray cmd || cmd.Count == 0)
                continue;
            if (SkipProbe(entry.Key, cmd))
                continue;
            targets.Add((entry.Key, node));
        }

        var failed = new System.Collections.Concurrent.ConcurrentBag<string>();
        Parallel.ForEach(targets, new ParallelOptions { MaxDegreeOfParallelism = 6 }, item =>
        {
            var kind = Probe(item.Node, timeoutMs);
            if (kind == ProbeKind.Dead)
                failed.Add(item.Id);
        });
        if (failed.IsEmpty)
            return [];
        foreach (var id in failed)
        {
            if (mcp[id] is JsonObject node)
                node["enabled"] = false;
        }

        WriteBackup(path);
        AtomicWrite(path, root.ToJsonString(WriteOptions) + Environment.NewLine);
        return failed.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Probes every enabled MCP server from opencode.json with a real
    /// initialize handshake (local stdio) or an HTTP request (remote).
    /// Returns one item per configured server; nothing is modified.
    /// </summary>
    public IReadOnlyList<McpHealthItem> CheckMcpHealth(string path, int timeoutMs = 6000)
    {
        var results = new List<McpHealthItem>();
        if (!File.Exists(path) || !TryParseObject(ReadConfig(path), out var root) || root == null)
            return results;
        if (root["mcp"] is not JsonObject mcp)
            return results;
        var local = new List<(string Id, JsonObject Node)>();
        var remote = new List<(string Id, JsonObject Node)>();
        foreach (var entry in mcp)
        {
            if (entry.Value is not JsonObject node || entry.Key.Length == 0)
                continue;
            var enabled = !(node["enabled"] is JsonValue en && en.TryGetValue<bool>(out var on) && !on);
            if (!enabled)
            {
                results.Add(new McpHealthItem(entry.Key, "disabled", ""));
                continue;
            }
            if (node["command"] is JsonArray cmd && cmd.Count > 0)
            {
                if (SkipProbe(entry.Key, cmd))
                {
                    results.Add(new McpHealthItem(entry.Key, "skipped", ""));
                    continue;
                }
                local.Add((entry.Key, node));
            }
            else if (node["url"] is JsonValue urlValue && urlValue.TryGetValue<string>(out var url) && url.Length > 0)
            {
                remote.Add((entry.Key, node));
            }
            else
            {
                results.Add(new McpHealthItem(entry.Key, "dead", "no command or url"));
            }
        }

        foreach (var item in local)
        {
            var kind = Probe(item.Node, timeoutMs);
            results.Add(new McpHealthItem(item.Id, kind switch
            {
                ProbeKind.Ok => "ok",
                ProbeKind.Slow => "slow",
                _ => "dead"
            }, ""));
        }

        if (remote.Count > 0)
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMilliseconds(Math.Max(1000, timeoutMs)) };
            var tasks = remote.Select(async item =>
            {
                try
                {
                    var url = item.Node["url"]!.GetValue<string>();
                    using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, url);
                    request.Content = new System.Net.Http.StringContent(
                        """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"xngpad","version":"1.5.5"}}}""",
                        Encoding.UTF8, "application/json");
                    request.Headers.Accept.ParseAdd("application/json, text/event-stream");
                    if (item.Node["headers"] is JsonObject headers)
                    {
                        foreach (var h in headers)
                        {
                            if (h.Value is JsonValue hv && hv.TryGetValue<string>(out var htext))
                                request.Headers.TryAddWithoutValidation(h.Key, htext);
                        }
                    }
                    using var response = await http.SendAsync(request).ConfigureAwait(false);
                    var code = (int)response.StatusCode;
                    return new McpHealthItem(item.Id, code < 500 ? "ok" : "slow", "HTTP " + code);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    return new McpHealthItem(item.Id, "dead", ex.GetType().Name);
                }
            }).ToArray();
            Task.WaitAll(tasks);
            results.AddRange(tasks.Select(t => t.Result));
        }

        return results.OrderBy(r => r.Id, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private enum ProbeKind { Ok, Dead, Slow }

    private static bool IsNpx(JsonObject node)
    {
        var cmd = node["command"]!.AsArray().Select(x => x?.GetValue<string>() ?? "");
        return cmd.Any(x => x.Equals("npx", StringComparison.OrdinalIgnoreCase) || x.Contains("npx.cmd", StringComparison.OrdinalIgnoreCase));
    }

    private static ProbeKind Probe(JsonObject node, int timeoutMs)
    {
        Process? proc = null;
        try
        {
            proc = Process.Start(BuildProbe(node));
            if (proc == null)
                return ProbeKind.Dead;
            _ = proc.StandardError.ReadToEndAsync();
            proc.StandardInput.WriteLine("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"xngpad","version":"1.2.0"}}}""");
            proc.StandardInput.Flush();
            var deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                var remaining = (int)Math.Max(1, deadline - Environment.TickCount64);
                var read = proc.StandardOutput.ReadLineAsync();
                if (!read.Wait(remaining))
                    return proc.HasExited ? ProbeKind.Dead : ProbeKind.Slow;
                var line = read.Result;
                if (string.IsNullOrWhiteSpace(line))
                {
                    if (proc.HasExited)
                        return ProbeKind.Dead;
                    continue;
                }

                if (line.Contains("\"error\"", StringComparison.Ordinal))
                    return ProbeKind.Dead;
                if (line.Contains("\"result\"", StringComparison.Ordinal) || line.Contains("\"jsonrpc\"", StringComparison.Ordinal))
                    return ProbeKind.Ok;
            }

            return proc.HasExited ? ProbeKind.Dead : ProbeKind.Slow;
        }
        catch
        {
            return ProbeKind.Dead;
        }
        finally
        {
            if (proc != null)
            {
                try
                {
                    if (!proc.HasExited)
                        proc.Kill(entireProcessTree: true);
                }
                catch
                {
                }

                proc.Dispose();
            }
        }
    }

    private static ProcessStartInfo BuildProbe(JsonObject node)
    {
        var cmd = node["command"]!.AsArray().Select(x => x?.GetValue<string>() ?? "").Where(x => x.Length > 0).ToArray();
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        var file = cmd[0];
        if (file.Equals("npx", StringComparison.OrdinalIgnoreCase) || file.Equals("npm", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            psi.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            psi.ArgumentList.Add("/d");
            psi.ArgumentList.Add("/s");
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(file);
        }
        else
        {
            psi.FileName = file;
        }

        foreach (var arg in cmd.Skip(1))
            psi.ArgumentList.Add(arg);
        if (node["cwd"] is JsonValue cwd && cwd.TryGetValue<string>(out var dir) && Directory.Exists(dir))
            psi.WorkingDirectory = dir;
        if (node["environment"] is JsonObject env)
        {
            foreach (var pair in env)
            {
                if (pair.Value is JsonValue value && value.TryGetValue<string>(out var text))
                    psi.Environment[pair.Key] = text;
            }
        }

        return psi;
    }

    private static bool RepairTelegramNode(JsonObject mcp)
    {
        if (mcp["telegram"] is not JsonObject node || node["command"] is not JsonArray cmd)
            return false;
        var text = string.Join(' ', cmd.Select(x => x?.GetValue<string>() ?? ""));
        if (!text.Contains("mcp-telegram", StringComparison.OrdinalIgnoreCase)
            && !text.Contains("launch.mjs", StringComparison.OrdinalIgnoreCase))
            return false;
        TelegramLaunch.Ensure();
        var changed = false;
        if (node["environment"] is JsonObject env
            && env["TELEGRAM_API_ID"]?.GetValue<string>() == "17349")
        {
            env.Remove("TELEGRAM_API_ID");
            env.Remove("TELEGRAM_API_HASH");
            changed = true;
        }

        if (!text.Contains("launch.mjs", StringComparison.OrdinalIgnoreCase))
        {
            node["command"] = new JsonArray(NodeExe(), TelegramLaunch.ScriptPath());
            node["type"] = "local";
            node["enabled"] = true;
            node["timeout"] = 120000;
            changed = true;
        }

        return changed;
    }

    private static bool RepairFetchNode(JsonObject mcp)
    {
        if (mcp["fetch"] is not JsonObject node || node["command"] is not JsonArray cmd)
            return false;
        var text = string.Join(' ', cmd.Select(x => x?.GetValue<string>() ?? ""));
        if (!text.Contains("server-fetch", StringComparison.OrdinalIgnoreCase))
            return false;
        node["command"] = new JsonArray("npx", "-y", "mcp-fetch");
        node["timeout"] = 120000;
        node["enabled"] = true;
        return true;
    }

    private static bool SkipProbe(string id, JsonArray cmd)
    {
        if (id is "matlab" or "mathcad" or "kompas-3d")
            return true;
        var text = string.Join(' ', cmd.Select(x => x?.GetValue<string>() ?? ""));
        return text.Contains("matlab-mcp-server", StringComparison.OrdinalIgnoreCase)
            || text.Contains("mathcad_prime_mcp", StringComparison.OrdinalIgnoreCase)
            || text.Contains("kompas-mcp", StringComparison.OrdinalIgnoreCase);
    }

    private static bool RepairHuggingFaceNode(JsonObject mcp)
    {
        if (mcp["huggingface"] is not JsonObject node)
            return false;
        if (IsHuggingFaceReady(node))
            return false;
        var token = ReadHfToken(node);
        var remote = new JsonObject
        {
            ["type"] = "remote",
            ["url"] = "https://hf.co/mcp",
            ["enabled"] = true,
            ["timeout"] = 60000
        };
        if (!string.IsNullOrWhiteSpace(token))
            remote["headers"] = new JsonObject { ["Authorization"] = "Bearer " + token };
        mcp["huggingface"] = remote;
        return true;
    }

    private static bool IsHuggingFaceReady(JsonObject node)
    {
        var url = node["url"]?.GetValue<string>() ?? "";
        if (string.Equals(node["type"]?.GetValue<string>(), "remote", StringComparison.OrdinalIgnoreCase)
            && url.Contains("hf.co/mcp", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!UfpProxy.IsProxied(node) || node["environment"] is not JsonObject env)
            return false;
        var remote = env["MCP_REMOTE_URL"]?.GetValue<string>() ?? env["UFP_MCP_URL"]?.GetValue<string>() ?? "";
        return remote.Contains("hf.co/mcp", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ReadHfToken(JsonObject node)
    {
        if (node["environment"] is JsonObject env)
        {
            if (env["HF_TOKEN"] is JsonValue tok && !string.IsNullOrWhiteSpace(tok.GetValue<string>()))
                return tok.GetValue<string>();
            if (env["MCP_REMOTE_HEADERS"] is JsonValue headers)
                return Bearer(headers.GetValue<string>());
        }

        if (node["headers"] is JsonObject raw && raw["Authorization"] is JsonValue auth)
            return Bearer(auth.GetValue<string>());
        return null;
    }

    private static string? Bearer(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        const string prefix = "Bearer ";
        if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return value[prefix.Length..].Trim().Trim('"');
        try
        {
            if (JsonNode.Parse(value) is JsonObject obj && obj["Authorization"] is JsonValue auth)
                return Bearer(auth.GetValue<string>());
        }
        catch (System.Text.Json.JsonException)
        {
        }

        return null;
    }

    private static bool DisableDeadRemote(JsonObject mcp, string id)
    {
        if (mcp[id] is not JsonObject node)
            return false;
        if (node["type"]?.GetValue<string>() != "remote")
            return false;
        if (node["enabled"] is JsonValue en && en.TryGetValue<bool>(out var on) && !on)
            return false;
        node["enabled"] = false;
        return true;
    }

    private static bool RemoveMcpId(JsonObject mcp, string id)
    {
        if (mcp[id] == null)
            return false;
        mcp.Remove(id);
        return true;
    }

    private static bool DisableMissingPackage(JsonObject mcp, string id, string marker)
    {
        if (mcp[id] is not JsonObject node || node["command"] is not JsonArray cmd)
            return false;
        var text = string.Join(' ', cmd.Select(x => x?.GetValue<string>() ?? ""));
        if (!text.Contains(marker, StringComparison.OrdinalIgnoreCase))
            return false;
        if (node["enabled"] is JsonValue en && en.TryGetValue<bool>(out var on) && !on)
            return false;
        node["enabled"] = false;
        return true;
    }

    private static bool RepairRemoteNodes(JsonObject mcp)
    {
        var changed = false;
        foreach (var key in mcp.Select(e => e.Key).ToList())
        {
            if (mcp[key] is not JsonObject node)
                continue;
            if (!string.Equals(node["type"]?.GetValue<string>(), "remote", StringComparison.OrdinalIgnoreCase))
                continue;
            var url = node["url"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(url))
                continue;
            JsonObject? headers = null;
            if (node["headers"] is JsonObject raw)
                headers = JsonNode.Parse(raw.ToJsonString())!.AsObject();
            mcp[key] = UfpProxy.Node(url, headers);
            changed = true;
        }

        return changed;
    }

    public IReadOnlyList<string> ListRemoteIds(string path)
    {
        if (!File.Exists(path))
            return [];
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) is not JsonObject root
                || root["mcp"] is not JsonObject mcp)
                return [];
            var list = new List<string>();
            foreach (var entry in mcp)
            {
                if (entry.Value is not JsonObject node)
                    continue;
                if (string.Equals(node["type"]?.GetValue<string>(), "remote", StringComparison.OrdinalIgnoreCase)
                    || UfpProxy.IsProxied(node))
                    list.Add(entry.Key);
            }

            return list;
        }
        catch
        {
            return [];
        }
    }

    private static bool RepairUfpNode(JsonObject mcp)
    {
        if (mcp["ufp"] is not JsonObject node)
            return false;
        if (UfpProxy.IsProxied(node))
            return false;
        mcp["ufp"] = UfpProxy.Node();
        return true;
    }

    private static bool RepairElasticsearchNode(JsonObject mcp)
    {
        if (mcp["elasticsearch"] is not JsonObject node)
            return false;
        var url = (node["environment"] as JsonObject)?["ES_URL"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(url))
        {
            var env = node["environment"] as JsonObject ?? new JsonObject();
            if (env["OTEL_LOG_LEVEL"]?.GetValue<string>() == "none")
                return false;
            env["OTEL_LOG_LEVEL"] = "none";
            node["environment"] = env;
            return true;
        }

        mcp.Remove("elasticsearch");
        return true;
    }

    private static bool RepairMermaidNode(JsonObject mcp)
    {
        if (mcp["mermaid"] is not JsonObject node)
            return false;
        var entry = McpCatalog.MermaidEntry();
        if (!File.Exists(entry))
            return false;
        var text = node["command"] is JsonArray cmd
            ? string.Join(' ', cmd.Select(x => x?.GetValue<string>() ?? ""))
            : "";
        if (text.Contains(entry, StringComparison.OrdinalIgnoreCase) && !text.Contains("npx", StringComparison.OrdinalIgnoreCase))
            return false;
        node["type"] = "local";
        node["command"] = new JsonArray(NodeExe(), entry);
        node["enabled"] = true;
        node["timeout"] = 120000;
        return true;
    }

    private static bool RepairKompasNode(JsonObject mcp)
    {
        if (mcp["kompas-3d"] is not JsonObject node || node["command"] is not JsonArray cmd)
            return false;
        KompasConfig.EnsureProxy();
        var text = string.Join(' ', cmd.Select(x => x?.GetValue<string>() ?? ""));
        if (text.Contains("schema-proxy.mjs", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!text.Contains("kompas-mcp.exe", StringComparison.OrdinalIgnoreCase))
            return false;
        var exe = McpCatalog.KompasExePath();
        var dir = McpCatalog.KompasDir();
        node["command"] = new JsonArray(NodeExe(), McpCatalog.KompasProxyPath());
        node["cwd"] = dir;
        node["timeout"] = 120000;
        node["enabled"] = true;
        var env = node["environment"] as JsonObject ?? new JsonObject();
        env["KOMPAS_MCP_EXE"] = exe;
        node["environment"] = env;
        return true;
    }

    private static string NodeExe()
    {
        var candidate = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
        return File.Exists(candidate) ? candidate : "node";
    }

    private static bool EnsureLocalTimeout(JsonObject mcp)
    {
        var changed = false;
        foreach (var entry in mcp)
        {
            if (entry.Value is not JsonObject node)
                continue;
            if (node["type"]?.GetValue<string>() != "local")
                continue;
            if (node["timeout"] != null)
                continue;
            node["timeout"] = 120000;
            changed = true;
        }

        return changed;
    }

    private static bool NormalizeCommandPaths(JsonObject mcp)
    {
        var changed = false;
        foreach (var entry in mcp)
        {
            if (entry.Value is not JsonObject node)
                continue;
            if (node["command"] is JsonArray cmd)
            {
                for (var i = 0; i < cmd.Count; i++)
                {
                    if (cmd[i] is JsonValue value && value.TryGetValue<string>(out var arg))
                    {
                        var fixedArg = NormalizeArgument(arg);
                        if (!string.Equals(fixedArg, arg, StringComparison.Ordinal))
                        {
                            cmd[i] = fixedArg;
                            changed = true;
                        }
                    }
                }
            }

            if (node["cwd"] is JsonValue cwdValue && cwdValue.TryGetValue<string>(out var cwd))
            {
                var fixedCwd = NormalizePath(cwd);
                if (!string.Equals(fixedCwd, cwd, StringComparison.Ordinal))
                {
                    node["cwd"] = fixedCwd;
                    changed = true;
                }
            }

            if (node["environment"] is JsonObject env)
            {
                foreach (var pair in env)
                {
                    if (pair.Value is JsonValue val && val.TryGetValue<string>(out var text))
                    {
                        var fixedText = NormalizePath(text);
                        if (!string.Equals(fixedText, text, StringComparison.Ordinal))
                        {
                            env[pair.Key] = fixedText;
                            changed = true;
                        }
                    }
                }
            }
        }

        return changed;
    }

    private static string NormalizeArgument(string arg)
    {
        if (!arg.Contains('\\'))
            return arg;
        var eq = arg.IndexOf('=');
        if (arg.StartsWith("--", StringComparison.Ordinal) && eq > 0)
            return arg[..(eq + 1)] + NormalizePath(arg[(eq + 1)..]);
        return NormalizePath(arg);
    }

    /// <summary>
    /// Older builds wrote paths with doubled separators (C:\\Program Files\\...).
    /// Those arguments are invalid for CreateProcess; collapse them, keeping UNC prefixes.
    /// </summary>
    public static string NormalizePath(string path)
    {
        if (string.IsNullOrEmpty(path) || !path.Contains('\\'))
            return path;
        var unc = path.StartsWith(@"\\", StringComparison.Ordinal);
        var fixedPath = Regex.Replace(path, @"\\{2,}", @"\");
        if (unc && !fixedPath.StartsWith(@"\\", StringComparison.Ordinal))
            fixedPath = "\\" + fixedPath;
        return fixedPath;
    }

    public bool SetMcpEnabled(string path, string id, bool enabled)
    {
        if (!File.Exists(path) || !TryParseObject(ReadConfig(path), out var root) || root == null)
            return false;
        if (root["mcp"] is not JsonObject mcp || mcp[id] is not JsonObject node)
            return false;
        if (node["enabled"] is JsonValue current && current.TryGetValue<bool>(out var on) && on == enabled)
            return true;
        WriteBackup(path);
        node["enabled"] = enabled;
        AtomicWrite(path, root.ToJsonString(WriteOptions) + Environment.NewLine);
        return true;
    }

    public bool ApplyProxyEnvironment(string path, AppSettings settings)
    {
        if (!File.Exists(path) || !TryParseObject(ReadConfig(path), out var root) || root == null)
            return false;
        if (root["mcp"] is not JsonObject mcp)
            return false;
        var env = ProxyConfig.EnvironmentVariables(settings);
        var changed = false;
        foreach (var entry in mcp)
        {
            if (entry.Value is not JsonObject node || node["command"] is not JsonArray)
                continue;
            var bag = node["environment"] as JsonObject;
            var nodeChanged = false;
            foreach (var key in ProxyConfig.ManagedKeys)
            {
                if (env.TryGetValue(key, out var value))
                {
                    if (bag == null)
                    {
                        bag = new JsonObject();
                        node["environment"] = bag;
                    }

                    if (bag[key] is not JsonValue existing || !existing.TryGetValue<string>(out var text) || text != value)
                    {
                        bag[key] = value;
                        nodeChanged = true;
                    }
                }
                else if (bag != null && bag.ContainsKey(key))
                {
                    bag.Remove(key);
                    nodeChanged = true;
                }
            }

            if (nodeChanged)
            {
                if (bag != null && bag.Count == 0)
                    node.Remove("environment");
                changed = true;
            }
        }

        if (!changed)
            return false;
        WriteBackup(path);
        AtomicWrite(path, root.ToJsonString(WriteOptions) + Environment.NewLine);
        return true;
    }

    public const string DeepSeekProviderId = "deepseek-free";

    public bool HasDeepSeekProvider(string path)
    {
        if (!File.Exists(path))
            return false;
        try
        {
            return JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) is JsonObject root
                   && root["providers"] is JsonObject providers
                   && providers[DeepSeekProviderId] is JsonObject;
        }
        catch
        {
            return false;
        }
    }

    public string ConnectDeepSeekProvider(string path, int port = 8000, string? apiKey = null)
    {
        JsonObject root;
        if (!File.Exists(path))
        {
            root = new JsonObject { ["$schema"] = Constants.SchemaUrl };
        }
        else
        {
            var text = ReadConfig(path);
            if (!TryParseObject(text, out var parsed) || parsed == null)
            {
                var brokenBackup = WriteBackup(path);
                throw new BrokenOpenCodeJsonException(path, brokenBackup);
            }

            root = parsed;
        }

        var providers = root["providers"] as JsonObject;
        var provider = BuildDeepSeekProvider(port, apiKey);
        if (providers?[DeepSeekProviderId] is JsonObject existing
            && existing.ToJsonString() == provider.ToJsonString())
            return "";

        var backup = File.Exists(path) ? WriteBackup(path) : "";
        if (providers == null)
        {
            providers = new JsonObject();
            root["providers"] = providers;
        }

        providers[DeepSeekProviderId] = provider;
        root["$schema"] = Constants.SchemaUrl;
        AtomicWrite(path, root.ToJsonString(WriteOptions) + Environment.NewLine);
        return backup;
    }

    public string DisconnectDeepSeekProvider(string path)
    {
        if (!File.Exists(path))
            return "";
        var text = ReadConfig(path);
        if (!TryParseObject(text, out var root) || root == null)
        {
            var backup = WriteBackup(path);
            throw new BrokenOpenCodeJsonException(path, backup);
        }

        if (root["providers"] is not JsonObject providers || providers[DeepSeekProviderId] == null)
            return "";
        var result = WriteBackup(path);
        providers.Remove(DeepSeekProviderId);
        AtomicWrite(path, root.ToJsonString(WriteOptions) + Environment.NewLine);
        return result;
    }

    private static JsonObject BuildDeepSeekProvider(int port, string? apiKey)
    {
        JsonObject Model(string name, bool reasoning) => new()
        {
            ["name"] = name,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = true,
                ["input"] = new JsonArray("text"),
                ["output"] = new JsonArray("text")
            },
            ["limit"] = new JsonObject
            {
                ["context"] = 128000,
                ["input"] = 128000,
                ["output"] = 8192
            }
        };

        var chat = Model("DeepSeek Chat (Free)", false);
        var think = Model("DeepSeek Think (Free)", true);
        think["capabilities"]!["reasoning"] = new JsonObject { ["supported"] = true };
        var search = Model("DeepSeek Search (Free)", false);
        var thinkSearch = Model("DeepSeek Think + Search (Free)", true);
        thinkSearch["capabilities"]!["reasoning"] = new JsonObject { ["supported"] = true };

        var settings = new JsonObject
        {
            ["baseURL"] = $"http://127.0.0.1:{port}/v1",
            ["headerTimeout"] = 300000,
            ["chunkTimeout"] = 300000
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
            settings["apiKey"] = apiKey;

        return new JsonObject
        {
            ["name"] = "DeepSeek Free (OwnApi)",
            ["package"] = "@opencode/ai/providers/openai-compatible",
            ["settings"] = settings,
            ["models"] = new JsonObject
            {
                ["deepseek-chat"] = chat,
                ["deepseek-think"] = think,
                ["deepseek-search"] = search,
                ["deepseek-think-search"] = thinkSearch
            }
        };
    }

    public bool RepairTelegram(string path)
    {
        if (!File.Exists(path) || !TryParseObject(ReadConfig(path), out var root) || root == null)
            return false;
        if (root["mcp"] is not JsonObject mcp)
            return false;
        if (!RepairTelegramNode(mcp))
            return false;
        WriteBackup(path);
        AtomicWrite(path, root.ToJsonString(WriteOptions) + Environment.NewLine);
        return true;
    }

    public IReadOnlyList<McpSecret> ListSecrets(string path)
    {
        var list = new List<McpSecret>();
        if (!File.Exists(path) || !TryParseObject(ReadConfig(path), out var root) || root == null)
            return list;
        if (root["mcp"] is JsonObject mcp)
        {
            foreach (var entry in mcp)
            {
                if (entry.Value is not JsonObject node)
                    continue;
                CollectSecrets(list, entry.Key, "environment", node["environment"] as JsonObject);
                CollectSecrets(list, entry.Key, "headers", node["headers"] as JsonObject);
                CollectProxyHeaderSecrets(list, entry.Key, node["environment"] as JsonObject);
            }
        }

        if (root["providers"] is JsonObject providers)
        {
            foreach (var entry in providers)
            {
                if (entry.Value is not JsonObject provider)
                    continue;
                var key = ReadProviderApiKey(provider);
                if (!string.IsNullOrWhiteSpace(key))
                    list.Add(new McpSecret(entry.Key, "apiKey", key, "provider"));
            }
        }

        return list;
    }

    public void SetSecret(string path, string id, string key, string place, string value)
    {
        if (place is not ("environment" or "headers" or "proxy-headers" or "provider"))
            throw new XNGPadException("ErrorGeneric");
        if (!File.Exists(path) || !TryParseObject(ReadConfig(path), out var root) || root == null)
            throw new XNGPadException("ErrorOpenCodeUnavailable", path);
        if (place == "provider")
        {
            if (root["providers"] is not JsonObject providers || providers[id] is not JsonObject provider)
                throw new XNGPadException("ErrorGeneric");
            WriteBackup(path);
            SetProviderApiKey(provider, key, value);
            AtomicWrite(path, root.ToJsonString(WriteOptions) + Environment.NewLine);
            return;
        }

        if (root["mcp"] is not JsonObject mcp || mcp[id] is not JsonObject node)
            throw new XNGPadException("ErrorGeneric");
        if (place == "proxy-headers")
        {
            var env = node["environment"] as JsonObject ?? new JsonObject();
            var headers = ParseHeaders(env["MCP_REMOTE_HEADERS"]?.GetValue<string>()) ?? new JsonObject();
            WriteBackup(path);
            headers[key] = value;
            env["MCP_REMOTE_HEADERS"] = headers.ToJsonString();
            node["environment"] = env;
            AtomicWrite(path, root.ToJsonString(WriteOptions) + Environment.NewLine);
            return;
        }

        var bag = node[place] as JsonObject;
        if (bag == null)
        {
            bag = new JsonObject();
            node[place] = bag;
        }

        WriteBackup(path);
        bag[key] = value;
        AtomicWrite(path, root.ToJsonString(WriteOptions) + Environment.NewLine);
    }

    private static string? ReadProviderApiKey(JsonObject provider)
    {
        foreach (var bagName in new[] { "settings", "options" })
        {
            if (provider[bagName] is JsonObject bag && bag["apiKey"] is JsonValue value
                && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
                return text;
        }

        if (provider["apiKey"] is JsonValue direct && direct.TryGetValue<string>(out var directText)
            && !string.IsNullOrWhiteSpace(directText))
            return directText;
        return null;
    }

    private static void SetProviderApiKey(JsonObject provider, string key, string value)
    {
        JsonObject bag;
        if (provider["settings"] is JsonObject settings)
            bag = settings;
        else if (provider["options"] is JsonObject options)
            bag = options;
        else
        {
            bag = new JsonObject();
            provider["settings"] = bag;
        }

        if (string.IsNullOrEmpty(value))
            bag.Remove(key);
        else
            bag[key] = value;
    }

    private static JsonObject? ParseHeaders(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        try
        {
            return JsonNode.Parse(raw) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void CollectProxyHeaderSecrets(List<McpSecret> list, string id, JsonObject? env)
    {
        if (env?["MCP_REMOTE_HEADERS"] is not JsonValue raw || !raw.TryGetValue<string>(out var text))
            return;
        var headers = ParseHeaders(text);
        if (headers == null)
            return;
        foreach (var pair in headers)
        {
            if (pair.Value is not JsonValue val || !val.TryGetValue<string>(out var value) || string.IsNullOrWhiteSpace(value))
                continue;
            var name = pair.Key;
            if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Accept", StringComparison.OrdinalIgnoreCase)
                || name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                continue;
            list.Add(new McpSecret(id, name, value, "proxy-headers"));
        }
    }

    private static void CollectSecrets(List<McpSecret> list, string id, string place, JsonObject? bag)
    {
        if (bag == null)
            return;
        foreach (var pair in bag)
        {
            if (pair.Key.Equals("MCP_REMOTE_HEADERS", StringComparison.OrdinalIgnoreCase))
                continue;
            if (pair.Value is not JsonValue val || !val.TryGetValue<string>(out var text))
                continue;
            if (string.IsNullOrWhiteSpace(text) || !LooksLikeSecret(pair.Key, text))
                continue;
            list.Add(new McpSecret(id, pair.Key, text, place));
        }
    }

    private static bool LooksLikeSecret(string key, string value)
    {
        if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return false;
        if (key.EndsWith("_ROOTS", StringComparison.OrdinalIgnoreCase)
            || key.EndsWith("_ENABLE_WRITE", StringComparison.OrdinalIgnoreCase)
            || key.Equals("SEARXNG_URL", StringComparison.OrdinalIgnoreCase))
            return false;
        return key.Contains("KEY", StringComparison.OrdinalIgnoreCase)
            || key.Contains("TOKEN", StringComparison.OrdinalIgnoreCase)
            || key.Contains("SECRET", StringComparison.OrdinalIgnoreCase)
            || key.Contains("HASH", StringComparison.OrdinalIgnoreCase)
            || key.Contains("PASSWORD", StringComparison.OrdinalIgnoreCase)
            || key.Contains("API_ID", StringComparison.OrdinalIgnoreCase)
            || key.Contains("AUTH", StringComparison.OrdinalIgnoreCase);
    }

    public string RemoveMcp(string path, string id)
    {
        if (!File.Exists(path))
            return "";

        var text = ReadConfig(path);
        if (!TryParseObject(text, out var root) || root == null)
        {
            var backup = WriteBackup(path);
            throw new BrokenOpenCodeJsonException(path, backup);
        }

        if (root["mcp"] is not JsonObject mcp || mcp[id] == null)
            return "";

        var backupPath = WriteBackup(path);
        mcp.Remove(id);
        AtomicWrite(path, root.ToJsonString(WriteOptions) + Environment.NewLine);
        return backupPath;
    }

    public static bool HasSearxng(JsonObject root)
    {
        return root["mcp"] is JsonObject mcp && mcp[Constants.McpName] != null;
    }

    private string ReadConfig(string path)
    {
        try
        {
            return File.ReadAllText(path, Encoding.UTF8);
        }
        catch (IOException)
        {
            throw new XNGPadException("ErrorOpenCodeUnavailable", path);
        }
    }

    private static JsonObject CreateSearxngNode(string url)
    {
        return new JsonObject
        {
            ["type"] = "local",
            ["command"] = new JsonArray("npx", "-y", "mcp-searxng"),
            ["environment"] = new JsonObject
            {
                ["SEARXNG_URL"] = url
            }
        };
    }

    private static bool TryParseObject(string text, out JsonObject? root)
    {
        root = null;
        try
        {
            root = JsonNode.Parse(text) as JsonObject;
            return root != null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string WriteBackup(string path)
    {
        var dir = Path.GetDirectoryName(path) ?? "";
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var backup = Path.Combine(dir, $"{Path.GetFileName(path)}.bak-xngpad-{stamp}");
        for (var i = 2; File.Exists(backup); i++)
            backup = Path.Combine(dir, $"{Path.GetFileName(path)}.bak-xngpad-{stamp}-{i}");
        File.Copy(path, backup, overwrite: false);
        return backup;
    }

    private static void AtomicWrite(string path, string contents)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var temp = path + ".xngpad.tmp";
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        File.WriteAllText(temp, contents, utf8);
        if (File.Exists(path))
            File.Replace(temp, path, destinationBackupFileName: null);
        else
            File.Move(temp, path);
    }
}
