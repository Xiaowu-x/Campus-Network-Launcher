using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Campus;

internal record UpdateAsset(Uri Url, string Digest, long Size, bool IsDelta = false);
internal record Release(Version Version, string Notes, Uri Url, string Digest, long Size, UpdateAsset? Delta = null)
{
    public UpdateAsset Full => new(Url, Digest, Size);
    public Uri? Mirror { get; init; }
}

internal sealed class DownloadState(UpdateAsset asset, string source)
{
    public UpdateAsset Asset => asset;
    public string Source => source;
    private long bytes;
    public long Received => Interlocked.Read(ref bytes);
    public void Add(int value) => Interlocked.Add(ref bytes, value);
}

internal static class Updates
{
    public const string Repository = "Xiaowu-x/Campus-Network-Launcher";
    internal const string Exe = "Campus Network Launcher.exe";
    internal const long Limit = 256L * 1024 * 1024;
    static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 2 * 1024 * 1024 };
    static Updates()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("CampusNetworkLauncher/" + Program.Current);
        Http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    internal static Release? Parse(string json, Version current)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean())
            throw new InvalidDataException("不是正式版本。");
        var tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!Regex.IsMatch(tag, @"\Av\d+\.\d+\.\d+\z") || !Version.TryParse(tag[1..], out var version))
            throw new InvalidDataException("无法识别发布版本。");
        if (version <= current) return null;
        UpdateAsset? Find(string name, bool delta)
        {
            var expected = $"https://github.com/{Repository}/releases/download/{tag}/{name}";
            var files = root.GetProperty("assets").EnumerateArray().Where(a => a.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String && n.GetString() == name).ToList();
            if (files.Count != 1) return null;
            var file = files[0];
            if (!file.TryGetProperty("browser_download_url", out var url) || url.ValueKind != JsonValueKind.String || url.GetString() != expected ||
                !file.TryGetProperty("size", out var length) || length.ValueKind != JsonValueKind.Number || !length.TryGetInt64(out long size) || size is <= 0 or > Limit ||
                !file.TryGetProperty("digest", out var d) || d.ValueKind != JsonValueKind.String || d.GetString() is not string digest ||
                !Regex.IsMatch(digest, @"\Asha256:[a-fA-F0-9]{64}\z")) return null;
            return new(new Uri(expected), digest[7..], size, delta);
        }
        var full = Find($"Campus.Network.Launcher.{tag}.windows-x64.zip", false)
            ?? throw new InvalidDataException($"发现 {tag}，但官方 Windows x64 包或校验信息无效。");
        var patch = Find($"Campus.Network.Launcher.{tag}.from-v{current}.windows-x64.delta", true);
        var notes = root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "";
        var release = new Release(version, notes, full.Url, full.Digest, full.Size, patch?.Size < full.Size ? patch : null);
        // 只使用本仓库正式发布说明中单独一行的同名直链，不解析任意 Markdown 链接。
        var links = Regex.Matches(notes, @"(?m)^\[国内备用下载\]\((https://[^\s()]+)\)\r?$");
        if (links.Count == 1 && Uri.TryCreate(links[0].Groups[1].Value, UriKind.Absolute, out var mirror) &&
            mirror is { Scheme: "https", IsDefaultPort: true, IsLoopback: false, HostNameType: UriHostNameType.Dns, UserInfo: "", Query: "", Fragment: "" } &&
            mirror.Host.Contains('.') && mirror.Segments[^1] == full.Url.Segments[^1])
            release = release with { Mirror = mirror };
        return release;
    }

    public static async Task<Release?> Latest(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var res = await Http.GetAsync($"https://api.github.com/repos/{Repository}/releases/latest", timeout.Token);
        res.EnsureSuccessStatusCode();
        return Parse(await res.Content.ReadAsStringAsync(timeout.Token), Program.Current);
    }

    // 先请求首字节。若服务端忽略 Range，直接消费完整响应，避免同时下载多份 ZIP。
    internal static async Task Download(HttpClient http, UpdateAsset release, string output, Action<int> received, CancellationToken ct, string? original = null)
    {
        await using var archive = new FileStream(output + ".zip", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            1, FileOptions.Asynchronous | FileOptions.DeleteOnClose | FileOptions.RandomAccess);
        var handle = archive.SafeFileHandle;
        var url = release.Url;
        long reuseUntil = 0;
        bool ranged = true;
        async Task Part(long offset, long end, CancellationToken token)
        {
            byte[] buffer = new byte[81920];
            for (int attempt = 0; ; attempt++)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
                var limit = TimeSpan.FromSeconds(30);
                try
                {
                    bool reuse = attempt == 0 && Environment.TickCount64 < reuseUntil;
                    using var request = new HttpRequestMessage(HttpMethod.Get, reuse ? url : release.Url);
                    if (ranged) request.Headers.Range = new RangeHeaderValue(offset, end);
                    idle.CancelAfter(limit);
                    using var res = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token);
                    if (reuse && (int)res.StatusCode == 618) continue; // 签名地址已过期，重新走正式下载链接。
                    if (offset == 0 && ranged && res.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                    {
                        ranged = false;
                        continue;
                    }
                    res.EnsureSuccessStatusCode();
                    if (offset == 0 && res.StatusCode == HttpStatusCode.OK)
                    {
                        ranged = false;
                        end = release.Size - 1;
                    }
                    else
                    {
                        var range = res.Content.Headers.ContentRange;
                        if (res.StatusCode != HttpStatusCode.PartialContent || range?.Unit != "bytes" ||
                            range.From != offset || range.To != end || range.Length != release.Size)
                            throw new InvalidDataException("更新包分段位置不正确，已停止下载。");
                        // 仅在本次下载内复用 GitHub 的 HTTPS 附件地址，不保存或记录签名参数。
                        if (offset == 0 && res.RequestMessage?.RequestUri is { Scheme: "https", Host: "release-assets.githubusercontent.com" } asset)
                        {
                            url = asset;
                            reuseUntil = Environment.TickCount64 + 30 * 60 * 1000;
                        }
                    }
                    if (res.Content.Headers.ContentLength is long length && length != end - offset + 1)
                        throw new InvalidDataException("更新包长度与发布信息不一致。");
                    await using var input = await res.Content.ReadAsStreamAsync(idle.Token);
                    while (true)
                    {
                        idle.CancelAfter(limit);
                        int n = await input.ReadAsync(buffer, idle.Token);
                        if (n == 0) break;
                        if (offset + n > end + 1) throw new InvalidDataException("下载大小超出预期。");
                        await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, n), offset, token);
                        offset += n;
                        received(n);
                    }
                    if (offset != end + 1) throw new EndOfStreamException("更新包下载中断。");
                    return;
                }
                catch (Exception e) when (!token.IsCancellationRequested && attempt < 2 && offset <= end &&
                    (ranged || offset == 0) && (e is OperationCanceledException or IOException ||
                    e is HttpRequestException h && (h.StatusCode == null || (int)h.StatusCode >= 500 || h.StatusCode == HttpStatusCode.RequestTimeout)))
                {
                    // 已写入的区间不重复请求，也不重复计入进度。
                    await Task.Delay(500 << attempt, token);
                }
            }
        }

        await Part(0, 0, ct);
        if (ranged)
        {
            const int chunk = 1024 * 1024;
            int count = (int)((release.Size - 1 + chunk - 1) / chunk);
            var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct };
            await Parallel.ForEachAsync(Enumerable.Range(0, count), options, async (i, token) =>
            {
                long start = 1L + i * chunk;
                await Part(start, Math.Min(start + chunk, release.Size) - 1, token);
            });
        }
        // 各段可能乱序完成。按文件顺序校验整个附件，验证通过后才创建 EXE。
        archive.Position = 0;
        if (archive.Length != release.Size || !Convert.ToHexString(await SHA256.HashDataAsync(archive, ct)).Equals(release.Digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("下载不完整或 SHA-256 校验未通过。");
        archive.Position = 0;
        if (release.IsDelta)
        {
            UpdateDelta.Restore(archive, original!, output, ct);
            return;
        }
        byte[] buffer = new byte[81920];
        // 不按压缩包路径解压；只接受标准文件夹或旧版根目录中唯一的主程序。
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read, true);
        const string packagedExe = "Campus Network Launcher/" + Exe;
        var entries = zip.Entries.Where(e =>
            e.FullName.Equals(packagedExe, StringComparison.OrdinalIgnoreCase) ||
            e.FullName.Equals(Exe, StringComparison.OrdinalIgnoreCase)).ToList();
        if (entries.Count != 1 || entries[0].Length is <= 0 or > Limit)
            throw new InvalidDataException("不支持此更新包结构，请手动更新。");
        using var src = entries[0].Open();
        await using var dest = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
        while (true)
        {
            int n = await src.ReadAsync(buffer, ct);
            if (n == 0) break;
            if (dest.Position + n > entries[0].Length) throw new InvalidDataException("解压长度错误。");
            await dest.WriteAsync(buffer.AsMemory(0, n), ct);
        }
        if (dest.Length != entries[0].Length) throw new InvalidDataException("解压不完整。");
        dest.Flush(true);
    }

    internal static bool Portable => string.IsNullOrEmpty(typeof(Updates).Assembly.Location)
        && Path.GetFileName(Environment.ProcessPath) == Exe;

    // 两条线路最多各试读 64 KiB；探测不写入下载文件，不信任备用源提供的摘要。
    static async Task<bool> PreferMirror(HttpClient http, UpdateAsset asset, Uri mirror, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        async Task<bool> Probe(Uri url)
        {
            try
            {
                int n = (int)Math.Min(asset.Size, 65536);
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Range = new RangeHeaderValue(0, n - 1);
                using var response = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                var range = response.Content.Headers.ContentRange;
                if (response.StatusCode == HttpStatusCode.PartialContent ? range?.From != 0 || range.To != n - 1 || range.Length != asset.Size :
                    response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength != asset.Size) return false;
                using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
                await input.ReadExactlyAsync(new byte[n], timeout.Token);
                return true;
            }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException) { return false; }
        }
        var official = Probe(asset.Url);
        var backup = Probe(mirror);
        var first = await Task.WhenAny(official, backup);
        if (await first) timeout.Cancel();
        await Task.WhenAll(official, backup);
        ct.ThrowIfCancellationRequested();
        return await backup && (first == backup || !await official);
    }

    internal static async Task FetchAsset(HttpClient http, UpdateAsset asset, Uri? mirror, string original,
        string file, Action<DownloadState> changed, CancellationToken ct)
    {
        async Task From(Uri url)
        {
            ct.ThrowIfCancellationRequested();
            var state = new DownloadState(asset, url == asset.Url ? "GitHub 官方发布页" : "国内备用源");
            changed(state);
            await Download(http, asset with { Url = url }, file, state.Add, ct, original);
        }
        if (mirror == null) { await From(asset.Url); return; }
        var alternate = new Uri(mirror, asset.Url.Segments[^1]);
        changed(new DownloadState(asset, "正在比较下载线路…"));
        bool backupFirst = await PreferMirror(http, asset, alternate, ct);
        try { await From(backupFirst ? alternate : asset.Url); }
        catch (Exception e) when (!ct.IsCancellationRequested && !File.Exists(file) &&
            e is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
        {
            Program.Log(backupFirst ? "备用源不可用，切换至 GitHub。" : "GitHub 下载失败，切换至备用源。");
            await From(backupFirst ? asset.Url : alternate);
        }
    }

    internal static async Task Prepare(HttpClient http, Release release, string original, string file,
        Action<DownloadState> changed, CancellationToken ct)
    {
        async Task Fetch(UpdateAsset asset)
        {
            await FetchAsset(http, asset, release.Mirror, original, file, changed, ct);
            var info = FileVersionInfo.GetVersionInfo(file);
            if (new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart) != release.Version)
                throw new InvalidDataException("程序版本与发布标签不一致。");
        }
        if (release.Delta is { } patch)
        {
            try { await Fetch(patch); return; }
            catch (Exception e) when (!ct.IsCancellationRequested && e is InvalidDataException or IOException or HttpRequestException or OperationCanceledException)
            {
                Program.Log("增量包不可用，改用完整包。");
                File.Delete(file);
            }
        }
        await Fetch(release.Full);
    }

    // 让已校验的新单文件程序先启动到交接点，确认可运行后，旧进程才退出。
    public static async Task Stage(Release release, string config, bool resumeWatch, Action<DownloadState> changed, Func<Task> beforeInstall, CancellationToken ct)
    {
        if (!Portable) throw new InvalidOperationException("开发版只检查更新；原位替换需要正式单文件版。");
        string dir = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "update-" + Guid.NewGuid().ToString("N"))).FullName;
        var file = Path.Combine(dir, Exe);
        bool handedOff = false;
        try
        {
            await Task.Run(() => Prepare(Http, release, Environment.ProcessPath!, file, changed, ct), ct);
            ct.ThrowIfCancellationRequested();
            await beforeInstall();
            ct.ThrowIfCancellationRequested();
            using var ready = new EventWaitHandle(false, EventResetMode.AutoReset, EventName(dir));
            using var commit = new EventWaitHandle(false, EventResetMode.AutoReset, EventName(dir) + "-commit");
            var start = new ProcessStartInfo(file) { UseShellExecute = false, WorkingDirectory = dir };
            foreach (var arg in new[] { "--apply-release", Environment.ProcessId.ToString(), "--config", config })
                start.ArgumentList.Add(arg);
            if (!resumeWatch) start.ArgumentList.Add("--no-watch");
            foreach (var key in new[] { "--no-tray", "--quiet", "--no-toast" })
                if (Program.Has(key)) start.ArgumentList.Add(key);
            if (Program.Has("--log-file"))
            {
                start.ArgumentList.Add("--log-file");
                start.ArgumentList.Add(Program.LogFile);
            }
            using var helper = Process.Start(start)!;
            if (!await Task.Run(() => ready.WaitOne(20000))) throw new IOException("新版未响应，保留当前版本。");
            ct.ThrowIfCancellationRequested();
            commit.Set();
            handedOff = true;
        }
        finally { if (!handedOff) Cleanup(dir); }
    }

    static string EventName(string dir) => @"Local\CNL-" + Path.GetFileName(dir);
    static void Cleanup(string dir)
    {
        try
        {
            if (!Directory.Exists(dir) || File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) return;
            File.Delete(Path.Combine(dir, Exe));
            Directory.Delete(dir);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal static void Replace(string incoming, string target, string backup, Action verify)
    {
        File.Replace(incoming, target, backup);
        try { verify(); }
        catch
        {
            File.Replace(backup, target, null);
            throw;
        }
    }

    public static int Apply(string[] args)
    {
        string dir = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        if (!Portable || !Regex.IsMatch(Path.GetFileName(dir), @"\Aupdate-[a-f0-9]{32}\z") ||
           args.Length < 4 || args[0] != "--apply-release" || args[2] != "--config") return 1;
        string target = Path.Combine(Directory.GetParent(dir)!.FullName, Exe);
        using var parent = Process.GetProcessById(int.Parse(args[1]));
        if (!string.Equals(parent.MainModule?.FileName, target, StringComparison.OrdinalIgnoreCase)) return 1;
        using var ready = EventWaitHandle.OpenExisting(EventName(dir));
        var incoming = Path.Combine(dir, "incoming.exe");
        var backup = Path.Combine(dir, "previous.exe");
        File.Copy(Environment.ProcessPath!, incoming);
        using var commit = EventWaitHandle.OpenExisting(EventName(dir) + "-commit");
        ready.Set();
        if (!commit.WaitOne(25000)) { File.Delete(incoming); return 1; }
        if (!parent.WaitForExit(45000)) { File.Delete(incoming); return 1; }
        var start = new ProcessStartInfo(target) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(target)! };
        foreach (var arg in args.Skip(2)) start.ArgumentList.Add(arg);
        try
        {
            Replace(incoming, target, backup, () =>
            {
                using var healthy = new EventWaitHandle(false, EventResetMode.AutoReset, EventName(dir) + "-ok");
                start.Environment["CNL_UPDATE_ID"] = Path.GetFileName(dir);
                using var child = Process.Start(start)!;
                for (int i = 0; i < 300; i++)
                {
                    if (healthy.WaitOne(100)) return;
                    if (child.HasExited) break;
                }
                if (!child.HasExited) { child.Kill(); child.WaitForExit(); }
                throw new IOException("新版本启动失败");
            });
        }
        catch (Exception e)
        {
            start.Environment.Remove("CNL_UPDATE_ID");
            if (!File.Exists(backup) && File.Exists(target)) Process.Start(start);
            Messages.Show(null, $"更新失败：{Messages.Describe(e)}\n请检查原程序和备份目录：{dir}", "校园网更新");
            return 1;
        }
        try { File.Delete(backup); } catch (IOException) { }
        return 0;
    }

    public static void ConfirmStartup()
    {
        var id = Environment.GetEnvironmentVariable("CNL_UPDATE_ID");
        if (id == null || !Regex.IsMatch(id, @"\Aupdate-[a-f0-9]{32}\z")) return;
        Environment.SetEnvironmentVariable("CNL_UPDATE_ID", null);
        var dir = Path.Combine(AppContext.BaseDirectory, id);
        if (!EventWaitHandle.TryOpenExisting(EventName(dir) + "-ok", out var signal)) return;
        using (signal) signal.Set();
        _ = Task.Run(async () =>
        {
            await Task.Delay(5000);
            if (Directory.Exists(dir) && !File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)
                && !File.Exists(Path.Combine(dir, "previous.exe"))) Cleanup(dir);
        });
    }
}
