using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;

namespace Campus;

internal static class Startup
{
    const string Name = "Campus Network Launcher";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ProbeKey = @"SYSTEM\CurrentControlSet\Services\NlaSvc\Parameters\Internet";
    static string Shortcut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), Name + ".lnk");
    static bool UseRegistry(Settings s) => s.Get("autostart", "method") == "registry";
    public static bool Enabled(Settings s)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return UseRegistry(s) ? key?.GetValue(Name) != null : File.Exists(Shortcut);
    }
    public static void Set(Settings s, bool enabled)
    {
        var exe = Environment.ProcessPath!;
        var args = s.Get("autostart", "args", "--watch --quiet");
        if (!args.Contains("--config")) args += " --config \"" + s.FileName + "\"";
        if (UseRegistry(s))
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled) key.SetValue(Name, "\"" + exe + "\" " + args);
            else key.DeleteValue(Name, false);
        }
        else if (!enabled) File.Delete(Shortcut);
        else
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
            dynamic link = shell.CreateShortcut(Shortcut);
            link.TargetPath = exe;
            link.WorkingDirectory = AppContext.BaseDirectory;
            link.Arguments = args;
            link.Save();
        }
    }
    public static bool Suppressed => Registry.GetValue(@"HKEY_LOCAL_MACHINE\" + ProbeKey, "EnableActiveProbing", 1) is 0;
    public static async Task Suppress(bool on)
    {
        await WindowsNetwork.Elevate($"Set-ItemProperty -Path 'HKLM:\\{ProbeKey}' -Name EnableActiveProbing -Type DWord -Value {(on ? 0 : 1)}");
        if (Suppressed != on) throw new IOException("未能确认开机弹窗设置");
    }
}

internal static class Program
{
    public static readonly Version Current = Version.Parse(typeof(Program).Assembly.GetName().Version!.ToString(3));
    public static string LogFile = "";
    public static string[] Args = [];
    public static bool Has(string key) => Args.Contains(key);
    static string? Option(string key)
    {
        int i = Array.IndexOf(Args, key);
        return i < 0 ? null : i + 1 < Args.Length ? Args[i + 1] : throw new ArgumentException(key + " 缺少值");
    }
    public static void Log(string text)
    {
        if (LogFile == "") return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!);
            if (new FileInfo(LogFile) is { Exists: true, Length: > 1048576 }) File.Move(LogFile, LogFile + ".1", true);
            File.AppendAllText(LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}\r\n");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [STAThread]
    static int Main(string[] args)
    {
        Args = args;
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        try
        {
            if (Has("--version")) { Console.WriteLine(Current); return 0; }
            if (Has("--diagnose-portal"))
            {
                using var diagnostic = new Portal(new Settings());
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                var output = Path.Combine(AppContext.BaseDirectory, "portal-diagnostic.log");
                var report = new List<string> { $"诊断开始 {DateTime.Now:yyyy-MM-dd HH:mm:ss}，仅获取网页，不提交账号。" };
                if (Has("--wifi-only")) report.Add($"仅使用无线网卡，接口号 {WindowsNetwork.WifiSource().Index}。");
                try { diagnostic.Diagnose(report.Add, timeout.Token).GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { report.Add("达到诊断时限，已保留现有记录。"); }
                report.Add("诊断结束。");
                File.AppendAllLines(output, report);
                return 0;
            }
            if (Has("--apply-release")) return Updates.Apply(args);
            using var mutex = new Mutex(false, "campus_network_launcher_tool", out bool first);
            if (!first && !Has("--status") && !Has("--allow-multiple"))
            {
                if (!Has("--quiet")) Messages.Show(null, "程序已在运行，请从系统托盘打开。");
                return 1;
            }
            var cfg = new Settings(Option("--config") ?? Environment.GetEnvironmentVariable("RUJIE_EPORTA_CONFIG")
                ?? Path.Combine(AppContext.BaseDirectory, "config.yml"));
            var file = Option("--log-file") ?? cfg.Get("daemon", "log_file");
            LogFile = Path.GetFullPath(file == "" ? Path.Combine(AppContext.BaseDirectory, "logs", "campus-network-launcher.log") : file);
            if (Has("--wifi-only")) Log($"双网测试：仅使用无线网卡 {WindowsNetwork.WifiSource().Index}，暂停自动修改 IP 和 DNS。");
            if (Has("--install-autostart") || Has("--remove-autostart"))
            {
                Startup.Set(cfg, Has("--install-autostart")); return 0;
            }
            using var portal = new Portal(cfg);
            if (Has("--login") || Has("--logout") || Has("--once") || Has("--status") || Has("--auto-setup")
                || (Has("--watch") || Has("-w")) && Has("--no-tray"))
                return ConsoleRun(cfg, portal).GetAwaiter().GetResult();
            using var window = new Dashboard(cfg, portal);
            Application.Run(window);
            return 0;
        }
        catch (Exception e)
        {
            var msg = Messages.Describe(e);
            Console.Error.WriteLine(msg);
            if (LogFile != "") Log(msg);
            if (!Has("--quiet") && !Has("--status")) Messages.Show(null, msg, "校园网助手");
            return 1;
        }
    }

    static async Task<int> ConsoleRun(Settings cfg, Portal portal)
    {
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        var ct = cancellation.Token;
        var monitor = new MonitorService(cfg, portal, s => { Log(s); Console.Error.WriteLine(s); });
        if (Has("--status"))
        {
            var online = await monitor.Check(ct);
            var school_network = await portal.Reachable(ct);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                online,
                school_network,
                server = cfg.Server,
                config_version = 3,
                autostart = new { installed = Startup.Enabled(cfg), method = cfg.Get("autostart", "method", "startup") }
            }));
            return online || school_network ? 0 : 1;
        }
        if (Has("--auto-setup")) await monitor.Refresh(ct, true);
        else if (Has("--logout")) await monitor.Logout(ct);
        else if (Has("--once") && await monitor.Check(ct))
        {
            if (cfg.Flag("funtion", "disconnect_network", true) && (Has("--yes") || !Has("--no") &&
                Messages.Show(null, "当前已联网，是否断网？", "校园网", "确认断网")))
                await monitor.Logout(ct);
        }
        else if (Has("--watch") || Has("-w")) await monitor.Watch(ct, int.Parse(Option("--iterations") ?? "0"));
        else await monitor.Login(ct);
        return 0;
    }
}
