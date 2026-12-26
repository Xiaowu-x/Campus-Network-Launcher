using Campus;
using System.Net;
using System.Net.Http;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

internal sealed class FakePortal : HttpMessageHandler
{
    public bool Online;
    public int Logins;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var url = req.RequestUri!;
        if (url.Host == "probe.test")
        {
            if (Online) return new(HttpStatusCode.NoContent);
            var res = new HttpResponseMessage(HttpStatusCode.Redirect);
            res.Headers.Location = new Uri("https://campus.test/eportal/index.jsp?mac=123&wlanuserip=10.0.0.8");
            return res;
        }
        if (url.Host != "campus.test") throw new Exception("unexpected host");
        string content = "OK";
        if (url.Query == "?method=pageInfo")
            content = """{"service":{"ISP":{"serviceShowName":"中国电信","serviceDefault":true}}}""";
        if (url.Query == "?method=login")
        {
            string body = await req.Content!.ReadAsStringAsync(ct);
            if (!body.Contains("service=ISP") || !body.Contains("queryString=mac%253D123")) throw new Exception("form");
            Logins++;
            Online = true;
            content = """{"result":"success"}""";
        }
        if (url.Query == "?method=logout")
        {
            Online = false;
            content = """{"result":"success"}""";
        }
        return new(HttpStatusCode.OK) { Content = new StringContent(content) };
    }
}

internal sealed class DiscoveryHandler(string failure) : HttpMessageHandler
{
    public int PageRequests;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var uri = req.RequestUri!;
        static HttpResponseMessage Redirect(string to) => new(HttpStatusCode.Redirect) { Headers = { Location = new Uri(to, UriKind.RelativeOrAbsolute) } };
        if (uri.Host == "probe.test") return Redirect("https://old.test/eportal/index.jsp?mac=123");
        if (uri.Host == "old.test")
        {
            if (uri.Query == "?method=pageInfo") PageRequests++;
            if (failure == "get" || req.Method == HttpMethod.Post) return new(HttpStatusCode.InternalServerError);
            return new(HttpStatusCode.OK);
        }
        if (uri.Host != "campus.test")
            return failure == "all" ? Redirect("https://old.test/eportal/index.jsp?mac=123") :
                new(HttpStatusCode.OK) { Content = new StringContent("<script>location.replace('https://campus.test/start')</script>") };
        if (uri.AbsolutePath == "/start") return Redirect("/eportal/index.jsp?wlanuserip=10.0.0.8&mac=123");
        if (uri.AbsolutePath == "/eportal/index.jsp") return Redirect("/eportal/form");
        if (req.Method == HttpMethod.Get)
            return new(HttpStatusCode.OK) { Content = new StringContent(
                """<script>var t = new Date(); var port = getPort();</script><input name="nasid" value="campus01">""") };
        if (uri.Query != "?method=pageInfo") throw new Exception("unexpected submission");
        var form = await req.Content!.ReadAsStringAsync(ct);
        if (!form.Contains("mac%253D123") || !form.Contains("wlanuserip%253D10.0.0.8") ||
            req.Content.Headers.ContentType?.CharSet != "UTF-8") return new(HttpStatusCode.InternalServerError);
        return new(HttpStatusCode.OK) { Content = new StringContent("""{"service":{"ISP":{}}}""") };
    }
}

// 多个探测地址指向同一认证页，手填入口只返回服务商列表。
internal sealed class PortalFailure(string scenario) : HttpMessageHandler
{
    public int Requests, Logins;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var uri = req.RequestUri!;
        HttpResponseMessage Reply(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };
        HttpResponseMessage Respond()
        {
            if (uri.Host != "campus.test")
                return new(HttpStatusCode.Redirect) { Headers = { Location =
                    new Uri("https://campus.test/eportal/index.jsp?wlanuserip=1&url=" + uri.Host) } };
            if (req.Method == HttpMethod.Get)
                return Reply(scenario == "jump" && uri.Query == "" ?
                    "<script>location.href='/eportal/index.jsp?wlanuserip=1&amp;mac=123&amp;wlanacip=2'</script>" : "OK");
            if (uri.Query == "?method=pageInfo")
            {
                if (req.Headers.Referrer?.Query.Length > 0 && scenario == "missing")
                {
                    Requests++;
                    return new(HttpStatusCode.InternalServerError);
                }
                return Reply("""{"service":{"ISP":{}}}""");
            }
            if (uri.Query != "?method=login") throw new Exception("unexpected request");
            Logins++;
            var json = """{"result":"fail","msg":"认证参数错误：私密内容","errorCode":1002}""";
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(System.Text.Encoding.GetEncoding(936).GetBytes(json)) };
        }
        return Task.FromResult(Respond());
    }
}

internal sealed class RedirectPortal(string mode) : HttpMessageHandler
{
    const string Query = "wlanuserip=abc&mac=123&wlanacname=ac&ssid=&url=xyz";
    const string Entry = "https://campus.test/eportal/index.jsp?";
    public int Probes, Logins, Failures, Posts;
    public bool Online;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        static HttpResponseMessage Reply(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
        var uri = req.RequestUri!;
        if (uri.Host == "sso.test")
        {
            if (req.Method != HttpMethod.Get) { Failures++; return new(HttpStatusCode.InternalServerError); }
            return Reply("eportal");
        }
        if (uri.Host != "campus.test")
        {
            if (Online) return new(HttpStatusCode.NoContent);
            Probes++;
            var query = mode switch
            {
                "first" when Probes > 1 => "url=xyz",
                "script" or "hidden" or "only-url" => "url=xyz",
                "encoded" => Uri.EscapeDataString(Query),
                "wrapped" => "queryString=" + Uri.EscapeDataString(Query),
                _ => Query
            };
            if (mode == "sso") query += "&nasid=id&nasip=n&vid=v&port=p&nasportid=a&t=b&apmac=&snmpagentip=";
            var start = mode is "upgrade" or "sso" ? Entry.Replace("https:", "http:") : Entry;
            return new(HttpStatusCode.Redirect) { Headers = { Location = new Uri(start + query) } };
        }
        if (mode == "sso" && req.Method == HttpMethod.Get)
            return new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://sso.test/login?service=https%3A%2F%2Fcampus.test%2F") } };
        if (mode == "sso" && (uri.Scheme != "http" || req.Headers.Referrer?.Query.Split('&').Length != 13))
            throw new Exception("lost original portal");
        if (mode == "upgrade" && uri.Scheme == "http")
            return new(HttpStatusCode.Redirect) { Headers = { Location = new Uri(Entry + "lang=zh") } };
        if (req.Method == HttpMethod.Get)
            return Reply(mode == "script" && uri.Query == "?url=xyz"
                ? $"<script>location.replace('{Entry + Query}')</script>"
                : mode == "hidden" ? $"<input value='{Uri.EscapeDataString(Query)}' name='queryString' type='hidden'>" : "OK");
        var body = await req.Content!.ReadAsStringAsync(ct);
        Posts++;
        if (mode == "only-url" && uri.Query == "?method=pageInfo") return Reply("""{"service":{"ISP":{}}}""");
        if (!body.Contains("queryString=" + Uri.EscapeDataString(Uri.EscapeDataString(Query))))
        {
            Failures++;
            return new(HttpStatusCode.InternalServerError);
        }
        if (uri.Query == "?method=pageInfo") return Reply("""{"service":{"ISP":{}}}""");
        if (uri.Query != "?method=login") throw new Exception("unexpected action");
        Logins++;
        Online = mode != "not-online";
        return Reply("""{"result":"success"}""");
    }
}

static class Tests
{
    static void Check(bool ok, string name)
    {
        if (!ok) throw new Exception(name);
        Console.WriteLine("PASS " + name);
    }
    static async Task Reject(Func<Task> action, string name)
    {
        try { await action(); }
        catch (InvalidDataException) { Check(true, name); return; }
        throw new Exception("accepted " + name);
    }
    sealed class UpdateServer(byte[] data, string mode) : HttpMessageHandler
    {
        public readonly System.Collections.Concurrent.ConcurrentBag<int> Starts = [];
        public int Active, Peak;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var range = request.Headers.Range?.Ranges.Single();
            var start = (int)(range?.From ?? 0);
            Starts.Add(start);
            if (mode == "full" || range == null) return new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
            if (mode == "no-range") return new(HttpStatusCode.RequestedRangeNotSatisfiable);
            int end = (int)range.To!.Value;
            int current = Interlocked.Increment(ref Active);
            lock (Starts) Peak = Math.Max(Peak, current);
            try { await Task.Delay(start == 1 ? 60 : 15, ct); }
            finally { Interlocked.Decrement(ref Active); }
            int length = end - start + 1;
            if (mode == "resume" && start == 1) length = 127;
            var content = new StreamContent(new MemoryStream(data, start, length, false));
            content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(start, end, data.Length + (mode == "bad" && start != 0 ? 1 : 0));
            if (length != end - start + 1) content.Headers.ContentLength = end - start + 1;
            return new(HttpStatusCode.PartialContent) { Content = content };
        }
    }

    static async Task TestSegments(string dir, Release release)
    {
        using var stream = new MemoryStream();
        byte[] binary = new byte[5 * 1024 * 1024 + 37];
        new Random(42).NextBytes(binary);
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        using (var file = zip.CreateEntry("Campus Network Launcher/" + Updates.Exe, CompressionLevel.NoCompression).Open()) file.Write(binary);
        var data = stream.ToArray();
        var item = release with { Size = data.Length, Digest = Convert.ToHexString(SHA256.HashData(data)) };
        foreach (var mode in new[] { "resume", "bad", "cancel", "no-range", "full" })
        {
            var server = new UpdateServer(data, mode);
            using var http = new HttpClient(server);
            using var stop = new CancellationTokenSource();
            var output = Path.Combine(dir, mode + ".exe");
            long bytes = 0;
            Task Fetch() => Updates.Download(http, item.Full, output, n =>
            {
                if (Interlocked.Add(ref bytes, n) > 1000 && mode == "cancel") stop.Cancel();
            }, stop.Token);
            if (mode == "bad") await Reject(Fetch, "reject inconsistent Content-Range");
            else if (mode == "cancel")
            {
                try { await Fetch(); throw new Exception("cancel ignored"); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
            else
            {
                await Fetch();
                Check(bytes == item.Size && File.ReadAllBytes(output).SequenceEqual(binary), "download and verify: " + mode);
                if (mode == "resume") Check(server.Peak is >= 2 and <= 4 && server.Starts.Contains(128) && server.Starts.Count(i => i == 1) == 1, "parallel bounded, retry missing suffix only");
                else Check(server.Starts.Count == (mode == "full" ? 1 : 2), "single stream fallback: " + mode);
            }
            Check(!File.Exists(output + ".zip") && (mode is not ("bad" or "cancel") || !File.Exists(output)), "cleanup: " + mode);
        }
    }

    sealed class MirrorServer(byte[] data, string mode) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            bool mirror = req.RequestUri!.Host == "cdn.example.test";
            if (!mirror && req.RequestUri.Host != "github.com") throw new Exception("Unexpected host");
            var probe = req.Headers.Range?.Ranges.Single().To > 0;
            if (probe && mirror == (mode == "official-first")) await Task.Delay(300, ct);
            if (!probe && mode == "official-first" && !mirror) return new(HttpStatusCode.NotFound);
            if (mode == "missing" && mirror) return new(HttpStatusCode.NotFound);
            byte[] body = data.ToArray();
            if (mirror && mode == "corrupt") body[^1] ^= 1;
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        }
    }

    static async Task TestMirrors(string dir, byte[] data, Release item)
    {
        foreach (string mode in new[] { "fast", "missing", "corrupt", "official-first" })
        {
            using var http = new HttpClient(new MirrorServer(data, mode));
            var states = new List<DownloadState>();
            var output = Path.Combine(dir, "mirror-" + mode);
            await Updates.FetchAsset(http, item.Full, item.Mirror, "", output, states.Add, default);
            string expected = mode is "fast" or "official-first" ? "国内备用源" : "GitHub 官方发布页";
            Check(states.Last().Source == expected && states.Last().Received == data.Length &&
                states.Count == (mode is "corrupt" or "official-first" ? 3 : 2) && File.ReadAllText(output) == "new", "mirror: " + mode);
        }
        using var cancelled = new CancellationTokenSource();
        using var client = new HttpClient(new MirrorServer(data, "fast"));
        int attempts = 0;
        try
        {
            await Updates.FetchAsset(client, item.Full, item.Mirror, "", Path.Combine(dir,"cancel-mirror"), _ =>
            {
                if (++attempts == 2) cancelled.Cancel();
            }, cancelled.Token);
            throw new Exception("mirror cancellation ignored");
        }
        catch (OperationCanceledException) { Check(attempts == 2, "cancel does not switch sources"); }
    }

    static async Task TestDelta(string dir, Release release)
    {
        byte[] basis = "abcdef"u8.ToArray(), expected = "abc123def"u8.ToArray();
        string original = Path.Combine(dir, "basis"), output = Path.Combine(dir, "merged");
        File.WriteAllBytes(original, basis);
        byte[] Build(int offset, byte[] hash)
        {
            using var patch = new MemoryStream();
            using (var deflate = new GZipStream(patch, CompressionMode.Compress, true))
            using (var writer = new BinaryWriter(deflate))
            {
                writer.Write("CNL1"u8); writer.Write(SHA256.HashData(basis)); writer.Write(hash); writer.Write(expected.Length);
                writer.Write(offset); writer.Write(3);
                writer.Write(-1); writer.Write(3); writer.Write("123"u8);
                writer.Write(3); writer.Write(3);
            }
            return patch.ToArray();
        }
        async Task Restore(byte[] bytes, string path)
        {
            using var http = new HttpClient(new UpdateServer(bytes, "full"));
            var asset = new UpdateAsset(release.Url, Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length, true);
            await Updates.Download(http, asset, path, _ => { }, default, original);
        }
        var good = Build(0, SHA256.HashData(expected));
        await Restore(good, output);
        Check(File.ReadAllBytes(output).SequenceEqual(expected) && File.ReadAllBytes(original).SequenceEqual(basis), "delta copy + literal, base untouched");
        await Reject(() => Restore(Build(5, SHA256.HashData(expected)), output + "-range"), "reject delta out of bounds");
        await Reject(() => Restore(Build(0, new byte[32]), output + "-hash"), "reject wrong reconstructed hash");
        File.WriteAllText(original, "changed");
        await Reject(() => Restore(good, output + "-base"), "reject modified base");
    }

    static async Task TestUpdates(string dir)
    {
        using var stream = new MemoryStream();
        void BuildZip(params string[] paths)
        {
            stream.SetLength(0);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Create, true);
            foreach (var entry in paths)
            {
                using var writer = new StreamWriter(zip.CreateEntry(entry).Open());
                writer.Write("new");
            }
        }
        BuildZip(Updates.Exe, "config.yml", "../extra.txt");
        var hash = Convert.ToHexString(SHA256.HashData(stream.ToArray()));
        string name = "Campus.Network.Launcher.v2.0.10.windows-x64.zip";
        var json = JsonSerializer.Serialize(new
        {
            draft = false,
            prerelease = false,
            tag_name = "v2.0.10",
            body = "notes",
            assets = new object[]{new{name="source.zip"},new{name,digest="sha256:"+hash,size=stream.Length,
                browser_download_url=$"https://github.com/{Updates.Repository}/releases/download/v2.0.10/{name}"}}
        });
        var release = Updates.Parse(json, new Version(2, 0, 9))!;
        Check(release.Notes == "notes" && release.Version.Build == 10 && release.Mirror == null, "numeric version and correct asset");
        Release WithMirror(string link) => Updates.Parse(json.Replace("notes", $"[国内备用下载]({link})"), new Version(2, 0, 9))!;
        string mirror = $"https://cdn.example.test/v2.0.10/{name}";
        var mirrored = WithMirror(mirror);
        Check(mirrored.Mirror?.AbsoluteUri == mirror, "release-provided mirror");
        foreach (string bad in new[] { mirror.Replace("https:", "http:"), mirror + "?secret=123", mirror + "x", mirror.Replace("cdn.example.test", "127.0.0.1"), mirror.Replace("cdn.", "u@cdn.") })
            Check(WithMirror(bad).Mirror == null, "ignore invalid mirror");
        await TestMirrors(dir, stream.ToArray(), mirrored);
        Release WithPatch(long size, string digest)
        {
            string filename = "Campus.Network.Launcher.v2.0.10.from-v2.0.9.windows-x64.delta";
            var asset = JsonSerializer.Serialize(new { name = filename, size, digest, browser_download_url = $"https://github.com/{Updates.Repository}/releases/download/v2.0.10/{filename}" });
            return Updates.Parse(json.Replace("{\"name\":\"source.zip\"}", asset), new Version(2, 0, 9))!;
        }
        Check(WithPatch(1, "sha256:" + hash).Delta?.IsDelta == true && WithPatch(1, "").Delta == null &&
            WithPatch(stream.Length, "sha256:" + hash).Delta == null, "only use smaller, verified version-specific patch");
        Check(Updates.Parse(json, release.Version) == null && Updates.Parse(json, new Version(3, 0, 0)) == null, "no downgrade");
        foreach (var bad in new[] { json.Replace("github.com", "example.org"), json.Replace(hash, ""), json.Replace("false", "true"), json.Replace("windows-x64", "source") })
            await Reject(() => Task.FromResult(Updates.Parse(bad, new Version(2, 0, 4))), "reject invalid metadata");
        var incoming = Path.Combine(dir, "incoming");
        var target = Path.Combine(dir, "app");
        var backup = Path.Combine(dir, "backup");
        var cfg = Path.Combine(dir, "config.yml");
        File.WriteAllText(cfg, "preserved");
        File.WriteAllText(target, "old");
        await TestSegments(dir, release);
        await TestDelta(dir, release);
        async Task Extract(Release item)
        {
            using var http = new HttpClient(new UpdateServer(stream.ToArray(), "full"));
            await Updates.Download(http, item.Full, incoming, _ => { }, CancellationToken.None);
        }
        await Reject(() => Extract(release with { Digest = new string('0', 64) }), "reject corrupt download");
        await Reject(() => Extract(release with { Size = 1 }), "reject wrong size");
        await Extract(release);
        Check(File.ReadAllText(incoming) == "new" && File.ReadAllText(cfg) == "preserved" &&
            !File.Exists(Path.Combine(dir, "..", "extra.txt")), "only main executable extracted");
        try { Updates.Replace(incoming, target, backup, () => throw new TimeoutException()); }
        catch (TimeoutException) { }
        Check(File.ReadAllText(target) == "old", "rollback");

        const string nested = "Campus Network Launcher/Campus Network Launcher.exe";
        Task ExtractZip(params string[] paths)
        {
            BuildZip(paths);
            return Extract(release with { Size = stream.Length, Digest = Convert.ToHexString(SHA256.HashData(stream.ToArray())) });
        }
        await Reject(() => ExtractZip(Updates.Exe, nested), "reject duplicate main executables");
        await Reject(() => ExtractZip("other/" + Updates.Exe), "reject unexpected folder");
        await ExtractZip(nested, "Campus Network Launcher/config.yml");
        Check(File.ReadAllText(incoming) == "new" && File.ReadAllText(cfg) == "preserved" &&
            !Directory.Exists(Path.Combine(dir, "Campus Network Launcher")), "folder update without extra nesting");
        Updates.Replace(incoming, target, backup, () => { });
        Check(File.ReadAllText(target) == "new" && File.ReadAllText(backup) == "old", "atomic replace");
    }

    static async Task TestRejections(string path)
    {
        var cfg = new Settings(path);
        var entry = Portal.ParseEntry("https://campus.test")!;
        cfg.Edit(s => Portal.StoreEntry(s, entry, ""));
        var missing = new PortalFailure("missing");
        using var portal = new Portal(cfg, missing);
        string reason = "";
        try { await portal.Authenticate(false, default); }
        catch (InvalidDataException e) { reason = Messages.Describe(e); }
        Console.WriteLine($"模拟网关：相同参数失败次数={missing.Requests}，无参数登录次数={missing.Logins}，提示={reason}");
        var response = new PortalFailure("jump");
        using var other = new Portal(cfg, response);
        var page = await other.LoadPage(entry, default);
        string detail = "";
        try { await other.Authenticate(false, default); }
        catch (InvalidDataException e) { detail = Messages.Describe(e); }
        Console.WriteLine($"模拟网关：跳转参数数目={page.Query.Split('&', StringSplitOptions.RemoveEmptyEntries).Length}，提示={detail}");
        Check(missing.Requests == 1 && missing.Logins == 0 && reason.Contains("完整"), "avoid repeated 500 and empty login");
        Check(page.Mac == "123" && page.Query == "wlanuserip=1&mac=123&wlanacip=2" && page.Address.Query == "?" + page.Query, "follow login page script with parameters");
        Check(response.Logins == 1 && detail.Contains("参数") && detail.Contains("1002") && !detail.Contains("私密"),
            "localized GBK rejection without raw server text");
    }

    static async Task TestCore(Settings cfg, FakePortal server, Portal portal)
    {
        Check(cfg.User == "00123" && cfg.Password == "demo" && cfg.Get("auto", "password").StartsWith("dpapi:"), "v3 and DPAPI");
        var monitor = new MonitorService(cfg, portal, Console.WriteLine);
        Check(Portal.ParseEntry("  ") == null && Portal.ParseEntry(" 10.0.0.1:8080 ")?.AbsoluteUri ==
            "http://10.0.0.1:8080/eportal/index.jsp", "blank or IP with port");
        Check(Portal.ParseEntry("campus.test")?.Host == "campus.test", "bare hostname");
        foreach (var bad in new[] { "ftp://campus.test", "https://user:pass@campus.test", "bad host",
            "https://campus.test/?password=x", "https://campus.test/eportal/InterFace.do?method=login" })
        {
            try { Portal.ParseEntry(bad); throw new Exception("invalid entry accepted"); }
            catch (InvalidDataException) { }
        }
        Check(true, "reject unsafe manual addresses");
        server.Online = true;
        var entry = Portal.ParseEntry("https://campus.test/eportal/index.jsp?mac=123&ssid=a%20b")!;
        cfg.Edit(s => Portal.StoreEntry(s, entry, entry.Query.TrimStart('?')));
        var profile = new Settings(cfg.FileName);
        Check(profile.Server == "https://campus.test" && profile.Get("headers", "Referer") == entry.AbsoluteUri &&
            profile.Get("login_data", "queryString") == Uri.EscapeDataString("mac=123&ssid=a%20b"), "manual URL persisted");
        await monitor.Login(default);
        await monitor.Refresh(default);
        Check(server.Online && server.Logins == 0 && cfg.Services.Contains("中国电信"), "online manual refresh without login");
        try { await portal.Discover(default, false, false); throw new Exception("reused cleared entry"); }
        catch (InvalidDataException e) { Check(e.Message.Contains("已联网"), "no stale lookup when cleared"); }
        cfg.Edit(s => Portal.StoreEntry(s, null, ""));
        Check(cfg.Server == "" && cfg.Get("headers", "Referer") == "" && cfg.Get("login_data", "queryString") == "",
            "clear saved address and parameters");
        try { await monitor.Refresh(default); throw new Exception("missing online warning"); }
        catch (InvalidDataException e) { Check(e.Message.Contains("账号设置"), "online without saved address"); }
        server.Online = false;
        try { await monitor.Login(default); } catch (UnauthorizedAccessException) { }
        Check(server.Logins == 0, "no account submitted before server confirmation");
        portal.Approve = addr => addr.Host == "campus.test";
        await monitor.Watch(default, 1);
        Check(server.Logins == 1 && monitor.Online == true, "watch and login");
        await monitor.Login(default);
        Check(server.Logins == 1, "online connection preserved");
        await monitor.Logout(default);
        Check(monitor.Online == false && !server.Online, "logout");
        var saved = new Settings(cfg.FileName);
        Check(saved.Password == "demo" && saved.Services.Contains("中国电信") && saved.Server == "https://campus.test", "profile persisted");
        File.AppendAllText(saved.FileName, "\n# edited");
        try { saved.Edit(s => s.Put("wifi", "ssid", "changed")); throw new Exception("lost edits"); }
        catch (IOException) { Check(true, "external edits protected"); }
    }

    static void TestWireless()
    {
        const string school = "校园网-5G";
        var saved = new Radio(Guid.NewGuid(), "", [school], [school], [], false);
        WifiAction Plan(Radio r, string mode = "keep", bool auto = true) => WifiPolicy.Decide([r], school, mode, auto, out _);
        Check(Plan(saved) == WifiAction.Connect, "boot: connect visible saved campus profile");
        Check(Plan(saved with { Nearby = [] }) == WifiAction.Wait && Plan(saved with { Saved = [] }) == WifiAction.Wait,
            "absent or unknown network: no switch");
        Check(Plan(saved with { Current = school }) == WifiAction.Ready, "already on target");
        var hotspot = saved with { Current = "mobile" };
        Check(Plan(hotspot) == WifiAction.Wait && Plan(hotspot, "ask") == WifiAction.Ask && Plan(hotspot, "switch") == WifiAction.Connect,
            "hotspot: keep, ask or switch");
        Check(Plan(saved with { Current = null }, "switch") == WifiAction.Wait && Plan(saved, "switch", false) == WifiAction.Wait,
            "unknown status or disabled: do not switch");
        Check(WifiPolicy.Decide([], school, "keep", true, out _) == WifiAction.Wait, "no adapter at boot");
    }

    static async Task CheckView(Dashboard window, FakePortal server)
    {
        var view = window.Controls[0];
        Button Find(string name) => view.Controls.Cast<Control>().Where(p => p.Visible)
            .SelectMany(p => p.Controls.OfType<Button>()).Single(b => b.Text == name || b.AccessibleName == name);
        void Render(string name)
        {
            var page = view.Controls.Cast<Control>().Single(c => c.Visible);
            var clipped = page.Controls.Cast<Control>().Where(c => !page.ClientRectangle.Contains(c.Bounds)).ToList();
            using var image = new Bitmap(view.Width, view.Height);
            view.DrawToBitmap(image, view.ClientRectangle);
            image.Save(Path.Combine(Path.GetTempPath(), $"view-{window.DeviceDpi}-{name}.png"), System.Drawing.Imaging.ImageFormat.Png);
            foreach (var c in clipped) Console.WriteLine($"{c.GetType().Name} {c.Text}: {c.Bounds} in {page.Bounds}");
            Check(view.ClientRectangle.Contains(page.Bounds) && clipped.Count == 0, $"{name} layout at {window.DeviceDpi} dpi");
        }
        Check(server.Online && Find("断开校园网").Enabled, "online action");
        Render("home");
        Find("设置").PerformClick();
        await Task.Delay(450);
        Render("settings");
        var settings = view.Controls.Cast<Control>().Single(p => p.Visible);
        Check(Find("测试通知").Enabled == false, "quiet preview suppresses notifications");
        var policy = settings.Controls.OfType<ComboBox>().Single();
        Check(policy.SelectedIndex == 0 && policy.Items.Count == 3, "non-disruptive Wi-Fi default");
        Find("壁纸与透明度").PerformClick();
        var appearance = view.Controls.Cast<Control>().Single(p => p.Visible);
        var slider = appearance.Controls.OfType<TrackBar>().Single();
        Render("appearance");
        int previous = slider.Value;
        void SaveSlider() => typeof(TrackBar).GetMethod("OnKeyUp", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(slider, [new KeyEventArgs(Keys.Right)]);
        int fullRefreshes = 0, disabled = 0;
        void OnInvalidated(object? s, InvalidateEventArgs a) { if (a.InvalidRect.Contains(view.ClientRectangle)) fullRefreshes++; }
        void OnEnabled(object? s, EventArgs a) { if (!view.Enabled) disabled++; }
        view.Invalidated += OnInvalidated;
        view.EnabledChanged += OnEnabled;
        for (int i = slider.Minimum; i <= slider.Maximum; i++) { slider.Value = i; view.Update(); }
        SaveSlider();
        view.Invalidated -= OnInvalidated;
        view.EnabledChanged -= OnEnabled;
        Console.WriteLine($"Transparency sweep: full surface invalidations={fullRefreshes}, view disabled={disabled}");
        Check(fullRefreshes == 0 && disabled == 0, "slider does not invalidate entire window or suspend controls");
        Check(new Settings(Path.Combine(Path.GetDirectoryName(Campus.Program.LogFile)!, "demo.yml")).Number("ui", "transparency", 0) == slider.Maximum, "persist transparency");
        Find("完成").PerformClick();
        Render("clear");
        Find("设置").PerformClick();
        Find("壁纸与透明度").PerformClick();
        slider.Value = previous;
        SaveSlider();
        var dir = Path.GetDirectoryName(Campus.Program.LogFile)!;
        var path = Path.Combine(dir, "demo.yml");
        var custom = path + ".wallpaper.png";
        Check(!Find("恢复默认").Enabled && !File.Exists(custom), "built-in wallpaper by default");
        using (var photo = new Bitmap(1080, 840))
        {
            using (var g = Graphics.FromImage(photo))
            {
                using var sky = new System.Drawing.Drawing2D.LinearGradientBrush(new Point(0,0), new Point(0,840), Color.FromArgb(98,151,182), Color.FromArgb(255,221,171));
                g.FillRectangle(sky,0,0,1080,840);
                g.FillEllipse(Brushes.LightYellow, 613, 126, 97, 97);
                for (int j=0;j<5;j++)
                {
                    using var brush = new SolidBrush(Color.FromArgb(121-j*23, 164-j*21, 173-j*18));
                    var ridge = Enumerable.Range(0,109).Select(x=>new Point(10*x, 355+j*86+(int)(65*Math.Cos(x*.12+j*1.7)+26*Math.Sin(x*.22-j)+12*Math.Cos(.65*x+j)))).ToList();
                    ridge.AddRange([new Point(1080,840),new Point(0,840)]);
                    g.FillPolygon(brush, ridge.ToArray());
                }
            }
            foreach (var format in new[] { System.Drawing.Imaging.ImageFormat.Jpeg, System.Drawing.Imaging.ImageFormat.Bmp, System.Drawing.Imaging.ImageFormat.Png })
            {
                var picture = Path.Combine(dir, "测试风景." + format);
                photo.Save(picture, format);
                window.SetWallpaper(picture);
                File.Delete(picture);
                Check(File.Exists(custom) && Find("恢复默认").Enabled, "import and release source: " + format);
            }
        }
        var good = File.ReadAllBytes(custom);
        var invalid = Path.Combine(dir, "bad.png");
        File.WriteAllText(invalid, "not an image");
        try { window.SetWallpaper(invalid); throw new Exception("corrupt file accepted"); }
        catch (Exception e) when (e is ArgumentException or OutOfMemoryException or InvalidDataException) { }
        Check(File.ReadAllBytes(custom).SequenceEqual(good), "bad file leaves current wallpaper intact");
        Render("custom-settings");
        Find("完成").PerformClick();
        Render("custom");
        using (var freshPortal = new Portal(new Settings(path), server))
        using (var reopened = new Dashboard(new Settings(path), freshPortal))
        {
            reopened.StartPosition = FormStartPosition.Manual;
            reopened.Location = window.Location;
            reopened.Show();
            await Task.Delay(400);
            var fresh = reopened.Controls[0];
            using var image = new Bitmap(fresh.Width, fresh.Height);
            fresh.DrawToBitmap(image, fresh.ClientRectangle);
            using var before = new Bitmap(Path.Combine(Path.GetTempPath(), $"view-{window.DeviceDpi}-custom.png"));
            Check(image.Size == before.Size && image.GetPixel(image.Width/2,image.Height/3) == before.GetPixel(before.Width/2,before.Height/3), "reopen after deleting original");
            reopened.Close();
        }
        Find("设置").PerformClick();
        Find("壁纸与透明度").PerformClick();
        Find("恢复默认").PerformClick();
        Check(!File.Exists(custom) && !Find("恢复默认").Enabled && slider.Value == previous, "restore default without changing transparency");
        Find("返回设置").PerformClick();
        Find("返回主页").PerformClick();
        Render("restored");
        Find("断开校园网").PerformClick();
        await Task.Delay(350);
        Check(!server.Online && Find("连接校园网").Enabled, "offline action");
        Render("offline");
        Find("连接校园网").PerformClick();
        await Task.Delay(500);
        Check(server.Online && server.Logins == 1, "primary button login");
        Find("运行日志").PerformClick();
        Render("log");
        Find("返回主页").PerformClick();
        Check(Find("断开校园网").Enabled, "back to home");
        window.BeginInvoke(() =>
        {
            var setup = window.OwnedForms.Single();
            using var image = new Bitmap(setup.Width, setup.Height);
            setup.DrawToBitmap(image, new Rectangle(Point.Empty, setup.Size));
            image.Save(Path.Combine(Path.GetTempPath(), $"view-{window.DeviceDpi}-setup.png"), System.Drawing.Imaging.ImageFormat.Png);
            setup.Close();
        });
        Find("账号设置").PerformClick();
        var guard = view.Controls.Cast<Control>().Single(p => p.Visible).Controls.OfType<CheckBox>().Single(c => c.Text == "断线自动重连");
        var click = typeof(CheckBox).GetMethod("OnClick", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        click.Invoke(guard, [EventArgs.Empty]);
        await Task.Delay(1200);
        Check(guard.Checked, "automatic reconnect enabled");
        var boot = guard.Parent!.Controls.OfType<CheckBox>().Single(c => c.Text == "开机自启");
        bool original = boot.Checked;
        boot.Checked = true; // 只设演示控件的状态，不触发自启注册。
        for (int i = 0; i < 4; i++)
        {
            Find("设置").PerformClick();
            Find("返回主页").PerformClick();
            boot.Checked = false;
            boot.Refresh();
            boot.Checked = true;
            guard.Refresh();
        }
        Render("watch");
        foreach (var box in new[] { guard, boot })
        {
            // 复用带有上一个控件文字的缓冲区，按 WinForms 的 Opaque 标志重绘。
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            var opaque = (bool)typeof(Control).GetMethod("GetStyle", flags)!.Invoke(box, [ControlStyles.Opaque])!;
            using var image = new Bitmap(box.Width, box.Height);
            void Paint(bool dirty)
            {
                using var g = Graphics.FromImage(image);
                g.Clear(Color.White);
                if (dirty) TextRenderer.DrawText(g, "服务商", box.Font, new Point(17, 4), Color.Navy);
                using var args = new PaintEventArgs(g, box.ClientRectangle);
                if (!opaque) box.GetType().GetMethod("OnPaintBackground", flags)!.Invoke(box, [args]);
                box.GetType().GetMethod("OnPaint", flags)!.Invoke(box, [args]);
            }
            Paint(false);
            using var clean = new Bitmap(image);
            Paint(true);
            int diff = 0;
            for (int y = 0; y < image.Height; y++)
                for (int x = 0; x < image.Width; x++)
                    if (clean.GetPixel(x, y) != image.GetPixel(x, y)) diff++;
            Console.WriteLine($"{box.Text} Opaque={opaque}, residual pixels={diff}");
            Check(diff == 0, "clear stale text: " + box.Text);
        }
        boot.Checked = original;
        click.Invoke(guard, [EventArgs.Empty]);
        await Task.Delay(250);
        Check(!guard.Checked, "automatic reconnect disabled");
        var example = new Release(new Version(2, 0, 5), "", new Uri("https://example.invalid/"), "", 52896827);
        var state = new DownloadState(example.Full, "GitHub 官方发布页");
        state.Add((int)((example.Size * 9 + 99) / 100));
        window.ShowDownload(example, state, 18 * 1024);
        await Task.Delay(650);
        Check(Find("取消下载").Enabled && view.Controls.Cast<Control>().Single(c => c.Visible).Controls.OfType<ProgressBar>().Single().Value == 90, "download 9% and cancel available");
        Render("download");
        var delta = new UpdateAsset(new Uri("https://example.invalid/test.delta"), "", 6696408, true);
        var demo = example with { Version = new Version(2, 0, 6), Delta = delta, Mirror = new Uri("https://cdn.example.test/demo.zip"), Notes = "演示更新（非真实发布）\r\n\r\n• 修复勾选框重影\r\n• 支持增量更新和备用源" };
        window.BeginInvoke(() =>
        {
            var prompt = window.OwnedForms.Single();
            using var preview = new Bitmap(prompt.Width, prompt.Height);
            prompt.DrawToBitmap(preview, new Rectangle(Point.Empty, prompt.Size));
            preview.Save(Path.Combine(Path.GetTempPath(), $"view-{window.DeviceDpi}-offer.png"), System.Drawing.Imaging.ImageFormat.Png);
            prompt.Close();
        });
        Check(!window.ConfirmUpdate(demo, true), "dismiss update without download");
        var progress = new DownloadState(delta, "国内备用源");
        progress.Add(2511153);
        window.ShowDownload(demo, progress, 1280 * 1024);
        await Task.Delay(600);
        Render("delta");
        Find("取消下载").PerformClick();
        Check(!Find("取消下载").Enabled, "prevent duplicate cancellation");
    }

    [STAThread]
    static void Main(string[] args)
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var dir = Directory.CreateTempSubdirectory("cnl-tests-");
        try
        {
            var path = Path.Combine(dir.FullName, "demo.yml");
            File.WriteAllText(path, "main:\n  version: 3\nauto:\n  enabled: true\n  user_id: '00123'\n  password: demo\nnetwork:\n  probes: [http://probe.test/generate_204]\n");
            var cfg = new Settings(path);
            cfg.Edit(s => s.Put("auto", "service", "中国电信"));
            var server = new FakePortal();
            using var portal = new Portal(cfg, server);
            if (args.Contains("--preview"))
            {
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                Application.EnableVisualStyles();
                Campus.Program.Args = ["--no-watch", "--no-tray", "--quiet"];
                Campus.Program.LogFile = Path.Combine(dir.FullName, "demo.log");
                server.Online = !args.Contains("--offline");
                cfg.Edit(s => s.Put("auto", "user_id", "2026000108"));
                if (args.Contains("--preview-setup")) cfg.Edit(s => s.Put("auto", "user_id", "00000000000"));
                else cfg.Edit(s => s.Put("url", "server", "https://campus.test"));
                using var window = new Dashboard(cfg, portal);
                window.Text += " [界面预览]";
                if (args.Contains("--primary-screen") || args.Contains("--second-screen"))
                {
                    var screen = args.Contains("--primary-screen") ? Screen.PrimaryScreen : Screen.AllScreens.FirstOrDefault(s => !s.Primary);
                    if (screen != null)
                    {
                        window.StartPosition = FormStartPosition.Manual;
                        window.Location = screen.WorkingArea.Location + new Size(80, 80);
                    }
                }
                if (args.Contains("--view-test")) window.Shown += async (_, _) =>
                {
                    try { await Task.Delay(1300); await CheckView(window, server); }
                    catch (Exception e) { Console.Error.WriteLine(e); Environment.ExitCode = 1; }
                    finally { window.Close(); }
                };
                using var timer = new System.Windows.Forms.Timer { Interval = 120000 };
                timer.Tick += (_, _) =>
                {
                    foreach (Form dialog in window.OwnedForms) dialog.Close();
                    window.Close();
                };
                timer.Start();
                if (args.Contains("--preview-error"))
                    window.Shown += (_, _) => window.BeginInvoke(async () =>
                    {
                        using var failing = new Portal(cfg, new DiscoveryHandler("all"));
                        try { await failing.Discover(default, false); }
                        catch (HttpRequestException e) { Messages.Show(window, Messages.Describe(e), "刷新服务商列表失败"); }
                    });
                if (args.Contains("--preview-update"))
                    window.Shown += (_, _) => window.BeginInvoke(() =>
                    {
                        var example = new Release(new Version(2, 0, 5),
                            "演示更新（非真实发布）\r\n\r\n• 优化断线重连提示\r\n• 改进服务商列表刷新",
                            new Uri("https://example.invalid/"), "", 20 * 1048576);
                        window.ConfirmUpdate(example, true);
                    });
                Application.Run(window);
                return;
            }
            Campus.Program.Args = ["--watch", "--quiet"];
            Check(!Notifications.Muted, "legacy silent startup keeps notifications");
            Campus.Program.Args = ["--watch", "--no-toast"];
            Check(Notifications.Muted, "explicit notification opt-out");
            Campus.Program.Args = [];
            using var tray = new NotifyIcon();
            var alerts = new Notifications(cfg, tray);
            Check(alerts.Accept("offline", 10) && !alerts.Accept("offline", 15) && alerts.Accept("online", 20) && alerts.Accept("offline", 60010), "deduplicate notifications by event");
            var toast = Notifications.Build("test", "校园网 <测试> & 提醒");
            Check(toast.Content.GetXml().Contains("&lt;测试&gt; &amp;") && toast.Tag == "test", "Windows toast XML and identity");
            cfg.Put("notify", "toast", "false");
            Check(!alerts.Accept("test", 1), "notification switch");
            cfg.Put("notify", "toast", "true");
            TestWireless();
            TestUpdates(dir.FullName).GetAwaiter().GetResult();
            foreach (var failure in new[] { "get", "post", "all" })
            {
                var handler = new DiscoveryHandler(failure);
                using var discovery = new Portal(cfg, handler);
                try
                {
                    var page = discovery.Discover(default, false).GetAwaiter().GetResult();
                    Check(failure != "all" && page.Server == "https://campus.test" && page.Mac == "123" &&
                        page.Query == "wlanuserip=10.0.0.8&mac=123&nasid=campus01", "alternate portal after " + failure);
                }
                catch (HttpRequestException e) when (failure == "all")
                {
                    var description = Messages.Describe(e);
                    Check(description.Contains("500") && description.Contains("认证参数") && !description.Contains("mac=")
                        && handler.PageRequests == 1, "deduplicate and explain HTTP 500");
                }
            }
            Check(Messages.Describe(new HttpRequestException("Internal Server Error", null, HttpStatusCode.InternalServerError))
                .Contains("服务器内部错误"), "Chinese HTTP error");
            Check(Messages.Describe(new IOException("Access denied: 测试目录")).StartsWith("读写文件失败"), "hide raw paths");
            Check(Messages.Rejection("Invalid password").Contains("密码") && Messages.Rejection("Unknown service").Contains("服务商"), "Chinese portal errors");
            var rejectionPath = Path.Combine(dir.FullName, "rejection.yml");
            File.Copy(path, rejectionPath);
            var diag = new RedirectPortal("upgrade");
            using (var client = new Portal(new Settings(), diag))
            {
                var trace = new List<string>();
                client.Diagnose(trace.Add, default).GetAwaiter().GetResult();
                string report = string.Join("\n", trace);
                Check(diag.Posts == 0 && report.Contains("终端字段存在") && report.Contains("升级到 HTTPS") &&
                    !report.Contains("campus.test") && !report.Contains("abc") && !report.Contains("123") &&
                    !report.Contains("xyz") && !report.Contains("lang=zh"), "GET-only offline report without raw addresses or values");
            }
            var passed = true;
            foreach (var mode in new[] { "first", "script", "encoded", "wrapped", "hidden", "upgrade", "sso", "only-url", "not-online" })
            {
                var test = Path.Combine(dir.FullName, mode + ".yml");
                File.Copy(path, test);
                var profile = new Settings(test);
                profile.Edit(s => Portal.StoreEntry(s, Portal.ParseEntry(mode == "sso" ? "http://campus.test" : "https://campus.test"), ""));
                var handler = new RedirectPortal(mode);
                using var gateway = new Portal(profile, handler);
                var events = new List<string>();
                var service = new MonitorService(profile, gateway, events.Add);
                try
                {
                    if (mode == "not-online") service.Login(default).GetAwaiter().GetResult();
                    else service.Watch(default, 1).GetAwaiter().GetResult();
                }
                catch (IOException e) { events.Add(e.Message); }
                Console.WriteLine($"{mode}: probes {handler.Probes}, HTTP 500 {handler.Failures}, logins {handler.Logins}, online {service.Online}: {string.Join(" / ", events)}");
                passed &= handler.Logins == (mode == "only-url" ? 0 : 1) && handler.Failures == 0 &&
                    service.Online == (mode is not ("not-online" or "only-url"));
            }
            Check(passed, "preserve gateway parameters and verify connectivity");
            TestRejections(rejectionPath).GetAwaiter().GetResult();
            TestCore(cfg, server, portal).GetAwaiter().GetResult();
            if (args.Contains("--github"))
                Console.WriteLine("Latest: " + (Updates.Latest(default).GetAwaiter().GetResult()?.Version.ToString() ?? "no newer release"));
        }
        finally { dir.Delete(true); }
    }
}
