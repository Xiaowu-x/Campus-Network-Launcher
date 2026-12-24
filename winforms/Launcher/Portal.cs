using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Numerics;
using System.Globalization;
using System.Web;
using YamlDotNet.RepresentationModel;

namespace Campus;

internal record Probe(string Url, string Contains = "", int[]? Expected = null)
{
    public bool Matches(int code, string text) =>
        (Expected is { Length: > 0 } ? Expected.Contains(code) :
         Url.TrimEnd('/').EndsWith("generate_204") ? code == 204 : code is >= 200 and < 300)
        && text.Contains(Contains, StringComparison.OrdinalIgnoreCase);
}

internal record Page(Uri Address, string Query, string Mac, Dictionary<string, string[]> Services,
    string DefaultService, string Modulus, string Exponent)
{
    public string Server => Address.GetLeftPart(UriPartial.Authority);
    public string[] Names => Services.Select(x => x.Value.LastOrDefault(n => n != "") ?? x.Key).Distinct().ToArray();

    // 保持 ePortal 浏览器表单的字节顺序及固定宽度十六进制格式。
    internal static string Encode(string value, string modulus, string exponent)
    {
        if (modulus.Length is < 4 or > 2048 || exponent.Length is < 1 or > 16) throw new InvalidDataException("认证页公钥格式异常");
        var n = BigInteger.Parse("0" + modulus, NumberStyles.HexNumber);
        var e = BigInteger.Parse("0" + exponent, NumberStyles.HexNumber);
        if (n <= 1 || e <= 1) throw new InvalidDataException("认证页公钥无效");
        int digits = (modulus.Length + 3) / 4;
        var blocks = value.EnumerateRunes().Select(c => (byte)c.Value).Reverse().Chunk(Math.Max(2, 2 * (digits - 1)));
        return string.Join(" ", blocks.Select(bytes => Convert.ToHexStringLower(
            BigInteger.ModPow(new BigInteger(bytes, true), e, n).ToByteArray(true, true)).PadLeft(digits * 4, '0')));
    }

    public Dictionary<string, string> Form(string user, string password, string service)
    {
        var wanted = Uri.UnescapeDataString(service).Trim();
        var key = wanted == "" ? DefaultService : Services.FirstOrDefault(s =>
            s.Key == wanted || s.Value.Contains(wanted)).Key ?? wanted;
        return new()
        {
            ["userId"] = user,
            ["service"] = Uri.EscapeDataString(Uri.UnescapeDataString(key)),
            ["password"] = Modulus == "" ? password : Encode(password + ">" + Mac, Modulus, Exponent),
            ["queryString"] = Uri.EscapeDataString(Query),
            ["passwordEncrypt"] = Modulus == "" ? "false" : "true",
            ["validcode"] = "",
            ["operatorPwd"] = "",
            ["operatorUserId"] = ""
        };
    }
}

internal sealed class Portal : IDisposable
{
    private readonly Settings cfg;
    private HttpClient client;
    private string boundWifi;
    private readonly bool useTransport;
    private readonly List<Probe> probes = [];
    private const string Api = "/eportal/InterFace.do?method=";
    public Func<Uri, bool>? Approve { get; set; }

    public Portal(Settings settings, HttpMessageHandler? handler = null)
    {
        cfg = settings;
        boundWifi = cfg.Wifi;
        useTransport = handler == null;
        client = CreateClient(boundWifi, handler);
        if (cfg.Node("network", "probes") is YamlSequenceNode list)
        {
            foreach (var entry in list)
            {
                if (entry is YamlMappingNode map)
                {
                    var status = map.Children.GetValueOrDefault("expect_status") ?? map.Children.GetValueOrDefault("expect");
                    int[] codes = status switch
                    {
                        YamlSequenceNode seq => seq.Select(v => int.Parse(v.ToString())).ToArray(),
                        YamlScalarNode s => [int.Parse(s.ToString())],
                        _ => []
                    };
                    probes.Add(new(map["url"].ToString(), map.Children.GetValueOrDefault("contains")?.ToString() ?? "", codes));
                }
                else probes.Add(new(entry.ToString()));
            }
        }
        else probes.AddRange([new("http://connect.rom.miui.com/generate_204"),
            new("http://www.msftconnecttest.com/connecttest.txt","Microsoft Connect Test")]);
    }

    static HttpClient CreateClient(string target, HttpMessageHandler? handler = null)
    {
        var http = new HttpClient(handler ?? CreateTransport(target))
        { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 512 * 1024 };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/99.0.4844.51 Safari/537.36 Edg/99.0.1150.39");
        http.DefaultRequestHeaders.Accept.ParseAdd("*/*");
        http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9");
        return http;
    }
    // 仅约束认证和复核连接；切换目标时不复用旧网卡上的连接或 Cookie。
    private static SocketsHttpHandler CreateTransport(string wifi)
    {
        var http = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.All
        };
        if (wifi != "" || Program.Has("--wifi-only"))
        {
            http.PooledConnectionLifetime = TimeSpan.Zero;
            http.ConnectCallback = (context, ct) => ConnectWifi(context.DnsEndPoint, wifi, ct);
        }
        return http;
    }

    private static async ValueTask<Stream> ConnectWifi(DnsEndPoint target, string wifi, CancellationToken ct)
    {
        var (index, ip) = await Task.Run(() => WindowsNetwork.WifiSource(wifi), ct);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            const SocketOptionName IP_UNICAST_IF = (SocketOptionName)31; // Windows 要求 IPv4 接口号为网络字节序。
            socket.SetSocketOption(SocketOptionLevel.IP, IP_UNICAST_IF,
                IPAddress.HostToNetworkOrder(index));
            socket.Bind(new IPEndPoint(ip, 0));
            await socket.ConnectAsync(target.Host, target.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    private static Uri Web(Uri uri) => uri.IsAbsoluteUri && uri.Scheme is "http" or "https" && uri.UserInfo == ""
        ? uri : throw new InvalidDataException("认证地址无效");
    private async Task<HttpResponseMessage> Send(HttpRequestMessage req, int seconds, CancellationToken ct)
    {
        if (useTransport && boundWifi != cfg.Wifi)
        {
            client.Dispose();
            client = CreateClient(boundWifi = cfg.Wifi);
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        try { return await client.SendAsync(req, limit.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("请求超时"); }
    }

    public async Task<bool> Reachable(CancellationToken ct)
    {
        if (!Uri.TryCreate(cfg.Server, UriKind.Absolute, out var uri)) return false;
        using var tcp = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(cfg.Number("daemon", "probe_timeout", 3)));
        try
        {
            if (cfg.Wifi != "" || Program.Has("--wifi-only"))
            {
                using var stream = await ConnectWifi(new DnsEndPoint(uri.Host, uri.Port), cfg.Wifi, timeout.Token);
                return true;
            }
            await tcp.ConnectAsync(uri.Host, uri.Port, timeout.Token);
            return true;
        }
        catch (SocketException) { return false; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
    }

    private static readonly Probe[] Fallbacks = [
        new("http://connect.rom.miui.com/generate_204"),
        new("http://www.msftconnecttest.com/connecttest.txt","Microsoft Connect Test"),
        new("http://captive.apple.com/hotspot-detect.html","Success"),
        new("http://detectportal.firefox.com/success.txt","success"),
        new("http://www.bilibili.com/","哔哩哔哩"), new("http://www.baidu.com/","百度一下")];

    private static bool PortalHint(string value) =>
        Regex.IsMatch(value, @"eportal|wlanuserip|login\.jsp|method=pageInfo", RegexOptions.IgnoreCase);

    private static Uri? Jump(Uri source, string html, bool probe)
    {
        const string pattern = @"(?:\blocation(?:\.href|\.replace|\.assign)?\s*[=(]\s*['""]|<meta\b[^>]*?\burl\s*=\s*['""]?|<iframe\b[^>]+?\bsrc\s*=\s*['""])([^'""\s<>]+)";
        foreach (Match match in Regex.Matches(html, pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(300)))
        {
            if (Uri.TryCreate(source, match.Groups[1].Value, out var dest) && dest != source &&
                (PortalHint(dest.PathAndQuery) || probe && dest.Host != source.Host)) return Web(dest);
        }
        if (probe)
            foreach (Match m in Regex.Matches(html, @"https?://[^\s'""<>]+", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(300)))
                if (PortalHint(m.Value) && Uri.TryCreate(m.Value, UriKind.Absolute, out var link)) return Web(link);
        return null;
    }

    private async Task<(bool Online, Uri? Location)> ProbeOnce(Probe probe, CancellationToken ct, Action<string>? trace = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, Web(new Uri(probe.Url)));
        using var res = await Send(req, cfg.Number("network", "timeout", 3), ct);
        trace?.Invoke($"检测响应：HTTP {(int)res.StatusCode}，跳转头{(res.Headers.Location == null ? "无" : "有")}。");
        if (res.Headers.Location is Uri target) return (false, Web(new Uri(req.RequestUri!, target)));
        if (!res.IsSuccessStatusCode && probe.Expected is not { Length: > 0 }) return (false, null);
        var body = WebUtility.HtmlDecode(await ReadText(res.Content, ct));
        trace?.Invoke($"检测页：{PageShape(body)}");
        var jump = Jump(req.RequestUri!, body, true);
        if (jump != null || PortalHint(body)) return (false, jump);
        return (probe.Matches((int)res.StatusCode, body), null);
    }

    private static bool CandidateError(Exception e) => e is HttpRequestException or TimeoutException
        or RegexMatchTimeoutException or InvalidDataException or UriFormatException or System.Text.Json.JsonException;

    public async Task<(bool Online, Uri? Location)> Detect(CancellationToken ct)
    {
        Uri? location = null;
        foreach (var probe in probes.DistinctBy(p => p.Url))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var result = await ProbeOnce(probe, ct);
                if (result.Online) return result;
                if (result.Location is Uri candidate && (location == null ||
                    !HasClient(PortalQuery(location)) && HasClient(PortalQuery(candidate))))
                    location = candidate;
            }
            catch (Exception e) when (CandidateError(e)) { }
        }
        return (false, location);
    }

    // 部分校园网接口返回 GBK 且不声明字符集。避免替换字符掩盖中文拒绝原因。
    private static async Task<string> ReadText(HttpContent content, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(content.Headers.ContentType?.CharSet))
            return await content.ReadAsStringAsync(ct);
        var bytes = await content.ReadAsByteArrayAsync(ct);
        try { return new System.Text.UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'); }
        catch (System.Text.DecoderFallbackException) { return System.Text.Encoding.GetEncoding(936).GetString(bytes); }
    }

    private static void CheckResponse(HttpResponseMessage response, string stage)
    {
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"{stage}失败：{Messages.Http(response.StatusCode)}", null, response.StatusCode);
    }

    private async Task<JsonObject> Post(Uri url, Uri? referer, Dictionary<string, string> form, CancellationToken ct, bool legacy = false)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, Web(url)) { Content = new FormUrlEncodedContent(form) };
        req.Headers.Referrer = referer;
        req.Content.Headers.ContentType!.CharSet = "UTF-8";
        if (legacy) req.Headers.Add("Origin", url.GetLeftPart(UriPartial.Authority));
        if (legacy)
        {
            foreach (var pair in cfg.Fields("headers"))
                if (pair.Value != "" && !pair.Key.Equals("Host", StringComparison.OrdinalIgnoreCase))
                    req.Headers.Add(pair.Key, pair.Value);
            if (cfg.Cookie != "") req.Headers.Add("Cookie", cfg.Cookie);
        }
        var stage = url.Query == "?method=pageInfo" ? "获取认证参数" : url.Query == "?method=logout" ? "断网" : "提交登录";
        using var response = await Request(req, cfg.Number("daemon", "login_timeout", 10), stage, ct);
        CheckResponse(response, stage);
        try
        {
            return JsonNode.Parse(await ReadText(response.Content, ct)) as JsonObject
                ?? throw new InvalidDataException(stage + "失败：服务器响应格式异常。");
        }
        catch (System.Text.Json.JsonException) { throw new InvalidDataException(stage + "失败：服务器未返回有效数据。"); }
    }

    private async Task<HttpResponseMessage> Request(HttpRequestMessage req, int seconds, string stage, CancellationToken ct)
    {
        try { return await Send(req, seconds, ct); }
        catch (TimeoutException) { throw new TimeoutException(stage + "超时，请检查校园网连接。"); }
        catch (HttpRequestException e) { throw new HttpRequestException(stage + "失败：" + Messages.Describe(e), e, e.StatusCode); }
    }

    public static Uri? ParseEntry(string input)
    {
        var text = input.Trim();
        if (text == "") return null;
        if (!text.Contains("://")) text = "http://" + text;
        if (text.Any(char.IsWhiteSpace) || text.Contains('\\') ||
            !Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo != "" || uri.Port == 0 ||
            uri.HostNameType == UriHostNameType.Basic || uri.Fragment != "" ||
            HttpUtility.ParseQueryString(uri.Query).AllKeys.Any(k =>
                k?.ToLowerInvariant() is "password" or "passwd" or "pwd" or "token" or "access_token") ||
            uri.AbsolutePath.EndsWith("/InterFace.do", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请填写服务器 IP、域名或完整的 HTTP/HTTPS 认证页链接，不要填写登录接口或账号密码。");
        return uri.AbsolutePath == "/" && uri.Query == "" ? new Uri(uri, "/eportal/index.jsp") : uri;
    }

    // 传入已确认的入口；换服或清空时不能沿用旧网络的参数。
    public static void StoreEntry(Settings settings, Uri? entry, string query)
    {
        settings.Put("url", "server", entry?.GetLeftPart(UriPartial.Authority) ?? "");
        settings.Put("url", "login", Api + "login");
        settings.Put("url", "logout", Api + "logout");
        settings.Put("headers", "Referer", entry?.AbsoluteUri ?? "");
        settings.Put("login_data", "queryString", Uri.EscapeDataString(query));
    }

    public async Task<Page> Discover(CancellationToken ct, bool useSaved = true, bool reuseWhenOnline = true, bool forLogin = false, Uri? initial = null)
    {
        // 只切换未提交账号的候选地址；登录和断网操作不在此循环中重试。
        bool online = false;
        var seen = new HashSet<Uri>();
        var failed = new HashSet<string>();
        Exception? last = null;
        var deadline = Environment.TickCount64 + 18000;
        // 检测时已经取到的首个跳转可能只返回一次。失败后才重新探测。
        var candidates = probes.Concat(Fallbacks).DistinctBy(p => p.Url);
        foreach (var probe in initial == null ? candidates : candidates.Cast<Probe?>().Prepend(null))
        {
            ct.ThrowIfCancellationRequested();
            if (Environment.TickCount64 >= deadline) break;
            try
            {
                var result = probe == null ? (Online: false, Location: initial) : await ProbeOnce(probe, ct);
                if (result.Online && seen.Count == 0) { online = true; break; }
                if (result.Location is not Uri address || !seen.Add(address)) continue;
                // 仅同一轮内、同一入口已返回 500 且仅回跳网址不同的请求才合并。
                var identity = address.GetLeftPart(UriPartial.Path) + "?" + string.Join("&",
                    address.Query.TrimStart('?').Split('&').Where(p => !p.StartsWith("url=", StringComparison.OrdinalIgnoreCase)));
                if (failed.Contains(identity)) continue;
                try
                {
                    var page = await LoadPage(address, ct);
                    if (forLogin && string.IsNullOrWhiteSpace(page.Query))
                        throw new InvalidDataException("认证参数为空，未提交账号。请填写跳转后的完整认证页链接或刷新认证地址。");
                    return page;
                }
                catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.InternalServerError)
                {
                    failed.Add(identity);
                    throw;
                }
            }
            catch (Exception e) when (CandidateError(e))
            {
                Program.Log("查找认证地址：" + Messages.Describe(e));
                if (last == null || e is HttpRequestException { StatusCode: not null }) last = e;
            }
        }
        if (online && forLogin) throw new InvalidDataException("检测到网络已放行，本轮未提交登录，请刷新状态。");
        if ((useSaved || (online && reuseWhenOnline)) && cfg.Server is not ("" or "http://127.0.0.1"))
        {
            var referer = cfg.Get("headers", "Referer");
            if (referer == "") referer = cfg.Server + "/eportal/index.jsp?" + Uri.UnescapeDataString(cfg.Get("login_data", "queryString"));
            if (Uri.TryCreate(referer, UriKind.Absolute, out var saved) && seen.Add(saved)
                && string.Equals(saved.GetLeftPart(UriPartial.Authority), cfg.Server, StringComparison.OrdinalIgnoreCase))
            {
                Program.Log(online ? "已联网，尝试使用已保存的认证地址。" : "未取得有效的新认证页，尝试已保存的地址。");
                try
                {
                    var page = await LoadPage(Web(saved), ct);
                    if (forLogin && string.IsNullOrWhiteSpace(page.Query))
                        throw new InvalidDataException("自动获取认证参数失败，已保存的地址也没有认证参数。请在账号设置中粘贴校园网跳转后的完整认证页链接。");
                    return page;
                }
                catch (Exception e) when (online && CandidateError(e))
                {
                    throw new InvalidDataException("已联网，但已保存的认证页不可用：" + Messages.Describe(e), e);
                }
            }
        }
        if (online) throw new InvalidDataException("已联网，未收到认证页跳转。请在“账号设置”中填写认证地址，或下次认证前自动获取。");
        if (last != null) throw last;
        throw new InvalidOperationException("未获取到认证页，请确认已连接校园网且尚未认证，再点击“刷新认证地址”。");
    }

    // 只展开明确包含校园网字段的整串编码，普通参数中的 %26 不能当作分隔符。
    private static string PortalQuery(Uri uri)
    {
        var query = uri.Query.TrimStart('?');
        if (query.Contains('&')) return query;
        var packed = query.StartsWith("queryString=", StringComparison.OrdinalIgnoreCase);
        if (!packed && query.Contains('=')) return query;
        var decoded = packed ? query["queryString=".Length..] : query;
        for (int i = 0; i < 2 && decoded.Contains('%'); i++)
        {
            decoded = Uri.UnescapeDataString(decoded);
            if (HasClient(decoded)) return decoded;
        }
        return query;
    }

    private static bool HasClient(string query) =>
        Regex.IsMatch(query, @"(?:^|&)(?:wlanuserip|mac|wlanusermac|userip)=[^&]+", RegexOptions.IgnoreCase);

    // 只输出预定义字段标签，不记录未知名称、值、主机、路径、网页正文或请求头。
    private static string Shape(Uri uri)
    {
        var query = uri.Query.TrimStart('?');
        var fields = HttpUtility.ParseQueryString(query);
        var labels = "wlanuserip mac wlanacip wlanacname userip wlanusermac nasid nasip ssid url queryString redirect redirectUrl target lang t service".Split()
            .Where(k => fields[k] != null);
        var path = uri.AbsolutePath.EndsWith("/index.jsp", StringComparison.OrdinalIgnoreCase)
            ? "索引页" : PortalHint(uri.AbsolutePath) ? "门户路径" : "其他路径";
        return $"{uri.Scheme} {path}，字段数 {fields.Count}，已知项 [{string.Join(",", labels)}]，" +
            $"编码分隔符 {(query.Contains("%3D", StringComparison.OrdinalIgnoreCase) || query.Contains("%26", StringComparison.OrdinalIgnoreCase) ? "有" : "无")}，片段长度 {uri.Fragment.Length}";
    }

    private static string PageShape(string body) =>
        $"正文长度 {body.Length}，标记 [{string.Join(",", "eportal wlanuserip wlanacname mac queryString location iframe refresh".Split()
            .Where(k => body.Contains(k, StringComparison.OrdinalIgnoreCase)))}]。";

    internal async Task Diagnose(Action<string> trace, CancellationToken ct)
    {
        var seen = new HashSet<Uri>();
        int index = 0;
        foreach (var probe in probes.Concat(Fallbacks).DistinctBy(p => p.Url))
        {
            ct.ThrowIfCancellationRequested();
            trace($"检测点 {++index}");
            try
            {
                var result = await ProbeOnce(probe, ct, trace);
                if (result.Online)
                {
                    trace("检测点可直接联网，未触发认证。");
                    if (seen.Count == 0) return;
                    continue;
                }
                if (result.Location is not Uri entry) { trace("未解析到跳转入口。"); continue; }
                if (!seen.Add(entry)) { trace("跳转入口重复，跳过。"); continue; }
                var parsed = await ReadEntry(entry, ct, trace);
                trace($"解析完成：终端字段{(HasClient(parsed.Query) ? "存在" : "缺失")}。");
                if (HasClient(parsed.Query)) return;
            }
            catch (Exception e) when (CandidateError(e)) { trace(Messages.Describe(e)); }
        }
    }

    private async Task<(Uri Referer, string Query, string Mac)> ReadEntry(Uri address, CancellationToken ct, Action<string> trace)
    {
        string html;
        Uri referer = address;
        for (int hop = 0; ; hop++)
        {
            trace($"第 {hop + 1} 页：{Shape(address)}");
            using var req = new HttpRequestMessage(HttpMethod.Get, address);
            req.Headers.Referrer = new Uri(address, "/");
            using var res = await Request(req, cfg.Number("network", "timeout", 3), "打开认证页", ct);
            var next = res.Headers.Location is Uri dest ? Web(new Uri(address, dest)) : null;
            bool redirected = next != null;
            html = WebUtility.HtmlDecode(await ReadText(res.Content, ct));
            trace($"HTTP {(int)res.StatusCode}，{PageShape(html)}");
            if (next == null)
            {
                CheckResponse(res, "打开认证页");
                if (!HasClient(PortalQuery(referer)))
                {
                    var jump = Jump(address, html, false);
                    if (jump != null && (HasClient(PortalQuery(jump)) || address.Query == "" && referer.Query == "" || !PortalHint(address.PathAndQuery)))
                        next = jump;
                }
            }
            if (next == null) break;
            if (hop >= 5) throw new InvalidDataException("认证页跳转次数过多，请重新连接校园网。");
            bool sameOrigin = next.GetLeftPart(UriPartial.Authority) == address.GetLeftPart(UriPartial.Authority);
            bool upgrade = address.Scheme == "http" && next.Scheme == "https" && address.IsDefaultPort &&
                next.IsDefaultPort && address.IdnHost == next.IdnHost;
            trace($"{(redirected ? "服务器" : "网页")}跳转：{(sameOrigin ? "同源" : upgrade ? "同主机升级到 HTTPS" : "不同来源")}，目标 {Shape(next)}。");
            // ePortal 索引页可能跳到仅供浏览器使用的统一登录页。
            // 保持原 API 与原参数成对使用，不向统一登录站点投递表单。
            if (redirected && !sameOrigin && next.Scheme == "https" &&
                referer.AbsolutePath.Equals("/eportal/index.jsp", StringComparison.OrdinalIgnoreCase) &&
                HasClient(PortalQuery(referer)) && !HasClient(PortalQuery(next)) &&
                HttpUtility.ParseQueryString(next.Query)["service"] is { Length: > 0 })
            {
                trace("识别到统一登录跳转，保留原校园网入口及终端字段。");
                html = "";
                break;
            }
            // 不向其他主机或降级连接携带原入口参数。
            if (upgrade && HasClient(PortalQuery(referer)) && !HasClient(PortalQuery(next)))
            {
                referer = new UriBuilder(referer) { Scheme = "https", Port = -1 }.Uri;
                trace("保留升级前的终端参数，使用安全连接。");
            }
            else if (!sameOrigin || next.Query != "" && (HasClient(PortalQuery(next)) || referer.Query == ""))
                referer = next;
            address = next;
        }
        string query = PortalQuery(referer);
        var format = query != referer.Query.TrimStart('?') ? "整串编码" :
            query == "" ? "空" : HasClient(query) ? "含终端字段" :
            query.StartsWith("url=", StringComparison.OrdinalIgnoreCase) ? "回跳网址" : "其他";
        if (!HasClient(query))
        {
            var hidden = Regex.Match(html,
                @"<input\b(?=[^>]*\s(?:name|id)\s*=\s*['""]queryString['""])[^>]*\svalue\s*=\s*['""](?<q>[^'""]+)['""]",
                RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(300));
            if (hidden.Success)
            {
                var raw = hidden.Groups["q"].Value.TrimStart('?');
                var decoded = HasClient(raw) ? raw : Uri.UnescapeDataString(raw);
                if (HasClient(decoded))
                {
                    query = decoded;
                    format = "网页隐藏字段";
                }
            }
        }
        var fields = HttpUtility.ParseQueryString(query);
        foreach (var key in "wlanuserip wlanacname mac nasid ssid nasip vid port nasportid t".Split())
        {
            if (fields[key] != null) continue;
            // 只采集实际值，避免将 t = new Date()、port = getPort() 中的代码当成认证参数。
            var pattern = $@"[?&]{key}=(?<v>[a-z0-9%._:-]+)" +
                $@"|\b{key}['""]?\s*[:=]\s*['""](?<v>[^'""\r\n]+)['""]" +
                $@"|\bname\s*=\s*['""]{key}['""][^>]*?\bvalue\s*=\s*['""](?<v>[^'""]+)['""]";
            var match = Regex.Match(html, pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(300));
            if (!match.Success) continue;
            string value = Uri.UnescapeDataString(match.Groups["v"].Value);
            fields[key] = value;
            query += (query.Length == 0 ? "" : "&") + key + "=" + Uri.EscapeDataString(value);
        }
        if (query == "" && !PortalHint(address.AbsolutePath) && !PortalHint(html))
            throw new InvalidDataException("跳转目标不是校园网认证页。");
        trace($"认证入口：{format}，原始字段数 {(referer.Query == "" ? 0 : referer.Query.Count(c => c == '&') + 1)}。");
        if (fields.Count == 1 && fields["service"] != null)
            throw new InvalidDataException("这是统一登录页，缺少校园网入口参数，请重新获取认证地址。");
        if (fields.Count == 1 && fields["url"] != null)
            throw new InvalidDataException("网关只返回了回跳网址，未取得完整的认证参数，未提交账号。");
        trace($"获取认证参数：参数数目 {fields.Count}，用户地址{(string.IsNullOrEmpty(fields["wlanuserip"]) ? "缺失" : "存在")}，设备地址{(string.IsNullOrEmpty(fields["mac"]) ? "缺失" : "存在")}。");
        return (referer, query, string.IsNullOrWhiteSpace(fields["mac"]) ? "111111111" : fields["mac"]!);
    }

    internal async Task<Page> LoadPage(Uri address, CancellationToken ct)
    {
        var (referer, query, mac) = await ReadEntry(address, ct, Program.Log);
        var info = await Post(new Uri(referer, Api + "pageInfo"), referer, new() { ["queryString"] = Uri.EscapeDataString(query) }, ct);
        if (!info.ContainsKey("service") && !info.ContainsKey("passwordEncrypt") && !info.ContainsKey("publicKeyModulus"))
            throw new InvalidDataException("未获取到有效认证参数，请刷新认证地址。");
        Dictionary<string, string[]> services = new();
        string preferred = "";
        if (info["service"] is JsonObject options)
            foreach (var (key, node) in options)
            {
                var data = node as JsonObject;
                services[key] = [data?["serviceName"]?.ToString() ?? "", data?["serviceShowName"]?.ToString() ?? ""];
                if (bool.TryParse(data?["serviceDefault"]?.ToString(), out bool def) && def) preferred = key;
            }
        var encrypt = bool.TryParse(info["passwordEncrypt"]?.ToString(), out bool yes) && yes;
        var modulus = encrypt ? info["publicKeyModulus"]?.ToString() ?? "" : "";
        if (encrypt && modulus == "") throw new InvalidDataException("认证服务器未提供加密公钥");
        return new(referer, query, mac,
            services, preferred == "" ? services.Keys.FirstOrDefault() ?? "" : preferred, modulus, info["publicKeyExponent"]?.ToString() ?? "10001");
    }

    public void Remember(Page page)
    {
        // 只信任用户确认的服务器，避免陌生网络重定向后自动提交账号。
        if (!string.Equals(page.Server, cfg.Server, StringComparison.OrdinalIgnoreCase) && Approve?.Invoke(page.Address) != true)
            throw new UnauthorizedAccessException("需在主窗口确认校园认证服务器。");
        if (page.Server == cfg.Server && cfg.Get("headers", "Referer") == page.Address.AbsoluteUri &&
            cfg.Get("login_data", "queryString") == Uri.EscapeDataString(page.Query)) return;
        cfg.Edit(s =>
        {
            StoreEntry(s, page.Address, page.Query);
            if (page.Names.Length > 0) s.PutServices(page.Names);
        });
    }

    public async Task<string> Authenticate(bool logout, CancellationToken ct, Uri? initial = null)
    {
        JsonObject result;
        if (cfg.Auto && !logout)
        {
            var page = await Discover(ct, forLogin: true, initial: initial);
            Remember(page);
            if (cfg.NeedsSetup) throw new InvalidOperationException("请先完成账号设置");
            var selected = Uri.UnescapeDataString(cfg.Service).Trim();
            var selection = selected == "" ? "使用默认值" :
                page.Services.Any(s => s.Key == selected || s.Value.Contains(selected)) ? "匹配" : "未在列表中找到";
            Program.Log($"提交登录：服务商选项 {page.Services.Count} 个，已选项{selection}。");
            result = await Post(new Uri(page.Address, Api + "login"), page.Address, page.Form(cfg.User, cfg.Password, cfg.Service), ct);
        }
        else
        {
            string action = logout ? "logout" : "login";
            var server = Web(new Uri(cfg.Server));
            var url = new Uri(server, cfg.Get("url", action, Api + action));
            if (url.GetLeftPart(UriPartial.Authority) != server.GetLeftPart(UriPartial.Authority)) throw new InvalidDataException("认证路径与服务器不匹配");
            var data = cfg.Fields(action + "_data");
            if (logout && !cfg.Auto && data.Count == 0) data = cfg.Fields("login_data");
            result = await Post(url, null, data, ct, !cfg.Auto);
        }
        if (result["result"]?.ToString() != "success")
        {
            var message = new[] { "message", "msg", "errorMessage", "replyMessage" }
                .Select(key => result[key]?.ToString()).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
            var code = (result["errorCode"] ?? result["code"])?.ToString();
            var suffix = code != null && Regex.IsMatch(code, @"\A-?[0-9]{1,6}\z") ? $"（错误码 {code}）" : "";
            string reason = result["result"] == null && message == null
                ? "认证接口未返回操作结果，请核对认证页地址。" : Messages.Rejection(message);
            throw new InvalidDataException((logout ? "断网失败：" : "登录失败：") + reason.TrimEnd('。') + suffix + "。");
        }
        return logout ? "已断网" : "认证成功";
    }

    public void Dispose() => client.Dispose();
}
