using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Campus;

internal record Release(Version Version, string Notes, Uri Url, string Digest, long Size);

internal static class Updates
{
    public const string Repository = "Xiaowu-x/Campus-Network-Launcher";
    internal const string Exe = "Campus Network Launcher.exe";
    const long Limit = 256L * 1024 * 1024;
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
        var name = $"Campus.Network.Launcher.{tag}.windows-x64.zip";
        var expected = $"https://github.com/{Repository}/releases/download/{tag}/{name}";
        var files = root.GetProperty("assets").EnumerateArray().Where(a => a.GetProperty("name").GetString() == name).ToList();
        if (files.Count != 1 || files[0].GetProperty("browser_download_url").GetString() != expected)
            throw new InvalidDataException($"发现 {tag}，但未找到对应的官方 Windows x64 包。");
        var file = files[0];
        long size = file.GetProperty("size").GetInt64();
        var digest = file.TryGetProperty("digest", out var d) ? d.GetString() ?? "" : "";
        if (size <= 0 || size > Limit || !Regex.IsMatch(digest, @"\Asha256:[a-fA-F0-9]{64}\z"))
            throw new InvalidDataException("附件大小或 SHA-256 信息无效，不执行自动更新。");
        var notes = root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "";
        return new(version, notes, new Uri(expected), digest[7..], size);
    }

    public static async Task<Release?> Latest(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var res = await Http.GetAsync($"https://api.github.com/repos/{Repository}/releases/latest", timeout.Token);
        res.EnsureSuccessStatusCode();
        return Parse(await res.Content.ReadAsStringAsync(timeout.Token), Program.Current);
    }

    // 不按压缩包路径解压；只接受标准文件夹或旧版根目录中唯一的主程序，忽略说明、示例配置等。
    internal static async Task Extract(Stream input, Release release, string output, IProgress<int> progress, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var archive = new FileStream(output + ".zip", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        byte[] buffer = new byte[81920];
        int last = -1;
        while (true)
        {
            int n = await input.ReadAsync(buffer, ct);
            if (n == 0) break;
            if (archive.Position + n > release.Size) throw new InvalidDataException("下载大小超出预期。");
            hash.AppendData(buffer, 0, n);
            await archive.WriteAsync(buffer.AsMemory(0, n), ct);
            int percent = (int)(100 * archive.Position / release.Size);
            if (percent != last) { progress.Report(percent); last = percent; }
        }
        if (archive.Length != release.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(release.Digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("下载不完整或 SHA-256 校验未通过。");
        archive.Position = 0;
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

    // 让已校验的新单文件程序先启动到交接点，确认可运行后，旧进程才退出。
    public static async Task Stage(Release release, string config, bool resumeWatch, IProgress<int> progress, CancellationToken ct)
    {
        if (!Portable) throw new InvalidOperationException("开发版只检查更新；原位替换需要正式单文件版。");
        string dir = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "update-" + Guid.NewGuid().ToString("N"))).FullName;
        var file = Path.Combine(dir, Exe);
        bool handedOff = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            using var res = await Http.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            res.EnsureSuccessStatusCode();
            await using var input = await res.Content.ReadAsStreamAsync(timeout.Token);
            await Extract(input, release, file, progress, timeout.Token);
            var info = FileVersionInfo.GetVersionInfo(file);
            if (new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart) != release.Version)
                throw new InvalidDataException("程序版本与发布标签不一致。");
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
