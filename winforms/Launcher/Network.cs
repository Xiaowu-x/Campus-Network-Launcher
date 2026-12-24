using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Win32;

namespace Campus;

internal static class WindowsNetwork
{
    public static async Task<string[]> Profiles(CancellationToken ct) =>
        (await Wireless.Read(ct)).SelectMany(r => r.Saved).Distinct().ToArray();

    internal static (int Index, System.Net.IPAddress Address) WifiSource(string target = "")
    {
        Guid? selected = target == "" ? null : Wireless.Connected(target) ?? throw new InvalidOperationException("尚未连接指定 Wi-Fi。");
        var candidates = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 &&
                (selected == null || Guid.TryParse(n.Id, out var id) && id == selected) &&
                n.OperationalStatus == OperationalStatus.Up && n.Supports(NetworkInterfaceComponent.IPv4))
            .Select(n => n.GetIPProperties())
            .Where(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
            .ToArray();
        if (candidates.Length != 1)
            throw new InvalidOperationException("无法唯一确定已连接的无线网卡，请检查校园 Wi-Fi。");
        var properties = candidates[0];
        var ip = properties.UnicastAddresses.FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
            ?? throw new InvalidOperationException("正在等待无线网卡获取 IPv4 地址。");
        return (properties.GetIPv4Properties().Index, ip.Address);
    }

    private static NetworkInterface Adapter(Settings cfg)
    {
        var name = cfg.Get("ipfix", "interface", "auto");
        var target = cfg.Wifi == "" ? (int?)null : WifiSource(cfg.Wifi).Index;
        var active = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up
            && (target == null || n.Supports(NetworkInterfaceComponent.IPv4) && n.GetIPProperties().GetIPv4Properties().Index == target)
            && n.Supports(NetworkInterfaceComponent.IPv4));
        var choices = active.Where(n => name is "" or "auto" ?
            n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork) :
            n.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        return choices.Length == 1 ? choices[0] :
            throw new InvalidOperationException("无法唯一确定活动网卡，请指定 ipfix.interface。");
    }

    private static bool Automatic(NetworkInterface nic)
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\" + nic.Id);
        if (key == null) throw new IOException("无法读取网卡设置");
        return string.IsNullOrWhiteSpace(key.GetValue("NameServer") as string);
    }

    public static string DnsMode(Settings cfg)
    {
        var nic = Adapter(cfg);
        if (Automatic(nic)) return "carrier";
        var servers = nic.GetIPProperties().DnsAddresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork);
        return servers.Select(a => a.ToString()).SequenceEqual(cfg.Dns) ? "public" : "";
    }

    internal static async Task Elevate(string script)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        { Verb = "runas", UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add("$ErrorActionPreference='Stop';" + script);
        using var process = Process.Start(psi)!;
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new IOException("Windows 未能应用网络设置");
    }

    public static async Task SetDns(Settings cfg, string mode)
    {
        var nic = Adapter(cfg);
        int index = nic.GetIPProperties().GetIPv4Properties().Index;
        var script = "";
        if (mode == "reset" && !nic.GetIPProperties().GetIPv4Properties().IsDhcpEnabled)
            script += $"netsh.exe interface ipv4 set address name={index} source=dhcp;";
        if (mode == "public")
        {
            var servers = cfg.Dns.Select(IPAddress.Parse).ToArray();
            if (servers.Length == 0 || servers.Any(a => a.AddressFamily != AddressFamily.InterNetwork))
                throw new InvalidDataException("请检查备用 DNS 地址");
            for (int i = 0; i < servers.Length; i++)
                script += i == 0 ? $"netsh.exe interface ipv4 set dnsservers name={index} static {servers[i]} primary validate=no;" :
                    $"netsh.exe interface ipv4 add dnsservers name={index} {servers[i]} index={i + 1} validate=no;";
            script += "ipconfig.exe /flushdns;";
        }
        else script += $"netsh.exe interface ipv4 set dnsservers name={index} source=dhcp;";
        var wanted = mode == "public" ? "public" : "carrier";
        if (DnsMode(cfg) == wanted && (mode != "reset" || nic.GetIPProperties().GetIPv4Properties().IsDhcpEnabled)) return;
        await Elevate(script);
        for (int i = 0; i < 10; i++)
        {
            await Task.Delay(500);
            var active = Adapter(cfg);
            if (active.Id != nic.Id) throw new IOException("活动网卡已变化");
            if (DnsMode(cfg) == wanted && (mode != "reset" || active.GetIPProperties().GetIPv4Properties().IsDhcpEnabled)) return;
        }
        throw new IOException("网卡设置复核失败，请检查权限或网卡选择。");
    }
}

internal sealed class MonitorService(Settings cfg, Portal portal, Action<string> log)
{
    private long nextRepair, manualUntil;
    private bool attempted;
    public bool? Online { get; private set; }
    public event Action? DnsChanged;
    public WifiPolicy Wifi { get; } = new();
    public bool Waiting { get; private set; }
    public event Action<string, string>? Notice;
    bool reconnecting;
    private async Task<bool> Ready(CancellationToken ct, bool connect, Action? onConnecting = null)
    {
        Waiting = !await Wifi.Ready(cfg, ct, connect, onConnecting);
        if (!Waiting && cfg.Wifi != "" && connect)
        {
            // 关联成功后仍需等待 DHCP，不能在此期间把取不到地址当成认证失败。
            for (int i = 0; ; i++)
            {
                try { await Task.Run(() => WindowsNetwork.WifiSource(cfg.Wifi), ct); break; }
                catch (InvalidOperationException) when (i < 7) { await Task.Delay(750, ct); }
            }
        }
        if (Waiting) Online = false;
        return !Waiting;
    }
    public async Task<bool> Check(CancellationToken ct)
    {
        if (!await Ready(ct, false)) return false;
        var status = await portal.Detect(ct);
        Online = status.Online;
        return status.Online;
    }
    public async Task ManualDns(string mode)
    {
        await WindowsNetwork.SetDns(cfg, mode);
        manualUntil = Environment.TickCount64 + 300000;
        DnsChanged?.Invoke();
    }
    private async Task<bool> Recover(CancellationToken ct)
    {
        if (Program.Has("--wifi-only") || !cfg.Repair || attempted || (cfg.Wifi == "" && cfg.Server is "" or "http://127.0.0.1")
            || Environment.TickCount64 < Math.Max(nextRepair, manualUntil)
            || !await Ready(ct, false)) return false;
        attempted = true;
        nextRepair = Environment.TickCount64 + 600000;
        log("尝试恢复自动 IP 和 DNS");
        await WindowsNetwork.SetDns(cfg, "reset");
        DnsChanged?.Invoke();
        await Task.Delay(cfg.Number("ipfix", "wait_after_reset", 6) * 1000, ct);
        long until = Environment.TickCount64 + 30000;
        do
        {
            if (await portal.Reachable(ct) || await Check(ct)) return true;
            if (cfg.Auto && (await portal.Detect(ct)).Location != null) return true;
            await Task.Delay(1000, ct);
        } while (Environment.TickCount64 < until);
        return false;
    }
    private async Task Restore(CancellationToken ct)
    {
        bool repaired = attempted;
        attempted = false;
        if (Program.Has("--wifi-only") || !cfg.Repair || Environment.TickCount64 < manualUntil || !await Ready(ct, false)) return;
        if (cfg.Wifi == "" && !repaired && !await portal.Reachable(ct)) return;
        try
        {
            await WindowsNetwork.SetDns(cfg, "public");
            DnsChanged?.Invoke();
        }
        catch (Exception e) { manualUntil = Environment.TickCount64 + 600000; log("公共 DNS 未恢复：" + Messages.Describe(e)); }
    }
    public async Task Refresh(CancellationToken ct, bool saved = false)
    {
        if (!await Ready(ct, true)) throw new InvalidOperationException(Wifi.Reason);
        Page page;
        try { page = await portal.Discover(ct, saved); }
        catch (Exception e) when (e is HttpRequestException { StatusCode: null } or TimeoutException or InvalidOperationException)
        {
            if (!await Recover(ct)) throw;
            page = await portal.Discover(ct, saved);
        }
        if (string.IsNullOrWhiteSpace(page.Query))
        {
            log("认证页未返回登录参数，保留原配置。");
            return;
        }
        portal.Remember(page);
        log("认证参数已更新");
    }
    public async Task Login(CancellationToken ct)
    {
        if (cfg.NeedsSetup) throw new InvalidOperationException("请先设置账号");
        if (!await Ready(ct, true)) throw new InvalidOperationException(Wifi.Reason);
        var status = await portal.Detect(ct);
        Online = status.Online;
        if (status.Online) { log("已联网，保留当前连接"); return; }
        await LoginOffline(ct, status.Location);
    }

    private async Task LoginOffline(CancellationToken ct, Uri? entry)
    {
        bool gate = cfg.Flag("funtion", "check_school_network", true) && cfg.Server is not ("" or "http://127.0.0.1");
        try
        {
            if (gate && !cfg.Auto && !await portal.Reachable(ct)) throw new HttpRequestException("认证服务器不可达");
            log(await portal.Authenticate(false, ct, entry));
        }
        catch (Exception e) when (e is TimeoutException or HttpRequestException { StatusCode: null } or InvalidOperationException)
        {
            if (!await Recover(ct)) throw;
            var retry = await portal.Detect(ct);
            Online = retry.Online;
            if (retry.Online)
            {
                log("网络已恢复，本次未重新提交登录。");
                await Restore(ct);
                return;
            }
            if (!await Ready(ct, false)) throw new InvalidOperationException("已离开目标 Wi-Fi");
            log(await portal.Authenticate(false, ct, retry.Location));
        }
        // 接口成功不等于网关已放行，等待一次短暂的状态同步。
        if (!await Check(ct))
        {
            await Task.Delay(1200, ct);
            if (!await Check(ct)) throw new IOException("认证后仍无法联网，请确认服务商和校园网状态。");
        }
        log("登录后联网复核通过。");
        Notice?.Invoke("online", reconnecting ? "校园网已自动重连。" : "校园网登录成功，已确认可以联网。");
        reconnecting = false;
        await Restore(ct);
    }
    public async Task Logout(CancellationToken ct)
    {
        if (!await Ready(ct, false)) throw new InvalidOperationException(Wifi.Reason);
        log(await portal.Authenticate(true, ct));
        reconnecting = false;
        Online = false;
    }
    public async Task Watch(CancellationToken ct, int iterations = 0)
    {
        using var wake = new SemaphoreSlim(0, 1);
        void Wake(object? sender, EventArgs args)
        {
            try { wake.Release(); } catch (SemaphoreFullException) { } catch (ObjectDisposedException) { }
        }
        void Resume(object sender, PowerModeChangedEventArgs args)
        {
            if (args.Mode == PowerModes.Resume) Wake(sender, args);
        }
        NetworkChange.NetworkAddressChanged += Wake;
        SystemEvents.PowerModeChanged += Resume;
        try { await MonitorLoop(ct, iterations, wake); }
        finally
        {
            NetworkChange.NetworkAddressChanged -= Wake;
            SystemEvents.PowerModeChanged -= Resume;
        }
    }
    private async Task MonitorLoop(CancellationToken ct, int iterations, SemaphoreSlim wake)
    {
        int failures = 0;
        string waitingMessage = "";
        int interval = cfg.Number("daemon", "check_interval", 30);
        int keep = cfg.Number("daemon", "keepalive_interval", 0, 0);
        for (int i = 0; iterations <= 0 || i < iterations; i++)
        {
            ct.ThrowIfCancellationRequested();
            int delay = interval;
            try
            {
                var previous = Online;
                // 必须先判断目标 Wi-Fi，不能让 USB 或热点的在线结果跳过自动连接。
                // 若在本轮内连回且网关仍保留认证，后面的探测只会看到在线。
                if (!await Ready(ct, true, previous == true ? Lost : null))
                {
                    if (previous == true) Lost();
                    if (waitingMessage != Wifi.Reason) log(waitingMessage = Wifi.Reason);
                    failures = 0;
                    if (iterations > 0 && i + 1 >= iterations) return;
                    await WaitForNetwork(wake, Math.Clamp(interval, 10, 30), ct);
                    continue;
                }
                waitingMessage = "";
                var status = await portal.Detect(ct);
                Online = status.Online;
                if (status.Online)
                {
                    if (previous != true && !reconnecting) log("检测到网络已连接，本轮未提交登录。");
                    if (reconnecting)
                    {
                        log("网络连接已恢复，本轮未提交登录。");
                        Notice?.Invoke("online", "网络连接已恢复。");
                    }
                    reconnecting = false;
                    if (previous != true || attempted) await Restore(ct);
                }
                else
                {
                    if (cfg.NeedsSetup) throw new InvalidOperationException("请先设置账号");
                    if (previous == true) Lost();
                    await LoginOffline(ct, status.Location);
                }
                failures = 0;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                failures++;
                delay = (int)Math.Min(cfg.Number("daemon", "max_retry_interval", 300),
                    cfg.Number("daemon", "retry_interval", 5) * Math.Pow(2, Math.Min(16, failures - 1)));
                int threshold = cfg.Number("daemon", "cooldown_after_failures", 0, 0);
                if (threshold > 0 && failures % threshold == 0) delay = Math.Max(delay, cfg.Number("daemon", "cooldown", 180));
                var message = Messages.Describe(e);
                log($"{message.TrimEnd('。')}，{delay} 秒后重试");
                if (failures == 1) Notice?.Invoke("failure", message);
            }
            if (iterations > 0 && i + 1 >= iterations) return;
            if (keep > 0 && Online == true) delay = Math.Min(delay, keep);
            await WaitForNetwork(wake, delay, ct);
        }
    }
    void Lost()
    {
        if (reconnecting) return;
        Online = false;
        reconnecting = true;
        Notice?.Invoke("offline", "校园网连接已中断，正在等待恢复。");
    }
    static async Task WaitForNetwork(SemaphoreSlim wake, int seconds, CancellationToken ct)
    {
        if (!await wake.WaitAsync(TimeSpan.FromSeconds(seconds), ct)) return;
        // 合并 DHCP、IPv4/IPv6 等一次切换产生的连续事件。
        await Task.Delay(1500, ct);
        wake.Wait(0);
    }
}
