using System.Runtime.InteropServices;
using System.Text;

namespace Campus;

internal sealed record Radio(Guid Id, string? Current, string[] Saved, string[] Nearby, string[] Unsaved, bool Restricted);

// 只使用 Windows 已保存的配置名称，不读取配置 XML 或无线密码。
internal sealed class Wireless : IDisposable
{
    const string Wlan = "wlanapi.dll";
    [DllImport(Wlan)] static extern uint WlanOpenHandle(uint version, IntPtr reserved, out uint selected, out IntPtr handle);
    [DllImport(Wlan)] static extern uint WlanCloseHandle(IntPtr handle, IntPtr reserved);
    [DllImport(Wlan)] static extern void WlanFreeMemory(IntPtr data);
    [DllImport(Wlan)] static extern uint WlanEnumInterfaces(IntPtr handle, IntPtr reserved, out IntPtr data);
    [DllImport(Wlan)] static extern uint WlanGetProfileList(IntPtr handle, ref Guid id, IntPtr reserved, out IntPtr data);
    [DllImport(Wlan)] static extern uint WlanGetAvailableNetworkList(IntPtr handle, ref Guid id, uint flags, IntPtr reserved, out IntPtr data);
    [DllImport(Wlan)] static extern uint WlanQueryInterface(IntPtr handle, ref Guid id, uint code, IntPtr reserved, out uint size, out IntPtr data, IntPtr type);
    [DllImport(Wlan)] static extern uint WlanScan(IntPtr handle, ref Guid id, IntPtr ssid, IntPtr ies, IntPtr reserved);
    [DllImport(Wlan)] static extern uint WlanConnect(IntPtr handle, ref Guid id, ref Connection options, IntPtr reserved);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Adapter
    {
        public Guid Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Description;
        public int State;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Profile
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Name;
        public uint Flags;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Available
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Profile;
        public uint Length;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] Ssid;
        public uint BssType, BssCount, Connectable, Reason, PhyCount;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public uint[] Types;
        public uint More, Quality, Security, Auth, Cipher, Flags, Reserved;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Connection
    {
        public uint Mode;
        [MarshalAs(UnmanagedType.LPWStr)] public string Profile;
        public IntPtr Ssid, Bssid;
        public uint BssType, Flags;
    }
    readonly IntPtr handle;
    Wireless() => Check(WlanOpenHandle(2, 0, out _, out handle));
    public void Dispose() => WlanCloseHandle(handle, 0);
    static void Check(uint code)
    {
        if (code == 0) return;
        throw new InvalidOperationException(code switch
        {
            5 => "Windows 拒绝访问无线网络，请在隐私设置中允许桌面应用访问位置。",
            1062 => "无线网络服务未启动，请检查 WLAN 自动配置服务。",
            0x80342002 => "无线网络已关闭，请开启 Wi-Fi。",
            _ => $"Windows 无线网络操作未完成（错误码 {code}）。"
        });
    }
    // WLAN 列表头包含两个 DWORD（数量与索引），返回的缓冲区由 wlanapi 分配。
    static T[] Items<T>(uint result, IntPtr data) where T : struct
    {
        Check(result);
        try
        {
            var items = new T[Marshal.ReadInt32(data)];
            int stride = Marshal.SizeOf<T>();
            for (int i = 0; i < items.Length; i++) items[i] = Marshal.PtrToStructure<T>(data + 8 + i * stride);
            return items;
        }
        finally { WlanFreeMemory(data); }
    }
    Adapter[] Adapters() => Items<Adapter>(WlanEnumInterfaces(handle, 0, out var data), data);
    string? Current(Adapter adapter, out bool restricted)
    {
        restricted = false;
        if (adapter.State == 4) return ""; // disconnected；切换中或读取失败时不能把未知当作未连接。
        if (adapter.State != 1) return null;
        var id = adapter.Id;
        uint error = WlanQueryInterface(handle, ref id, 7, 0, out var size, out var data, 0);
        if (error != 0) { restricted = error == 5; return null; }
        try
        {
            // WLAN_CONNECTION_ATTRIBUTES 的两个枚举之后是 WCHAR strProfileName[256]。
            var name = size >= 520 ? Marshal.PtrToStringUni(data + 8, 256).TrimEnd('\0') : "";
            return name.Length == 0 ? null : name;
        }
        finally { WlanFreeMemory(data); }
    }
    internal static Guid? Connected(string target)
    {
        using var api = new Wireless();
        foreach (var nic in api.Adapters())
            if (api.Current(nic, out _) == target) return nic.Id;
        return null;
    }
    internal static async Task<Radio[]> Read(CancellationToken ct, bool scan = false)
    {
        return await Task.Run(async () =>
        {
            using var api = new Wireless();
            var adapters = api.Adapters();
            if (scan)
            {
                bool started = false;
                foreach (var nic in adapters)
                {
                    var id = nic.Id;
                    started |= WlanScan(api.handle, ref id, 0, 0, 0) == 0;
                }
                if (started) await Task.Delay(1800, ct);
            }
            return adapters.Select(api.ReadRadio).ToArray();
        }, ct);
    }
    Radio ReadRadio(Adapter nic)
    {
        var id = nic.Id;
        var current = Current(nic, out var restricted);
        var saved = Items<Profile>(WlanGetProfileList(handle, ref id, 0, out var data), data).Select(p => p.Name).ToArray();
        var result = WlanGetAvailableNetworkList(handle, ref id, 0, 0, out var list);
        var networks = result == 0 ? Items<Available>(result, list) : [];
        var nearby = networks.Where(n => n.Profile.Length > 0 && n.Connectable != 0).Select(n => n.Profile).Distinct().ToArray();
        var unsaved = networks.Where(n => n.Profile.Length == 0 && n.Length is > 0 and <= 32)
            .Select(n => Encoding.UTF8.GetString(n.Ssid, 0, (int)n.Length)).Distinct().ToArray();
        return new(id, current, saved, nearby, unsaved, restricted || result == 5);
    }
    internal static void Connect(Guid id, string target)
    {
        using var api = new Wireless();
        var options = new Connection { Profile = target, BssType = 1 };
        Check(WlanConnect(api.handle, ref id, ref options, 0));
    }
}

internal enum WifiAction { Ready, Wait, Ask, Connect }
internal sealed class WifiPolicy
{
    public Func<string, bool>? Confirm;
    string? declined;
    long retryAfter, nextScan;
    string target = "", mode = "";
    public string Reason { get; private set; } = "";
    public static WifiAction Decide(Radio[] radios, string name, string policy, bool auto, out Radio? chosen)
    {
        chosen = radios.FirstOrDefault(r => r.Current == name);
        if (chosen != null || name == "") return WifiAction.Ready;
        if (!auto) return WifiAction.Wait;
        chosen = radios.Where(r => r.Current != null && r.Nearby.Contains(name) && r.Saved.Contains(name))
            .OrderBy(r => r.Current != "").FirstOrDefault();
        if (chosen == null) return WifiAction.Wait;
        if (radios.All(r => r.Current == "") || policy == "switch") return WifiAction.Connect;
        return policy == "ask" && radios.Any(r => !string.IsNullOrEmpty(r.Current)) ? WifiAction.Ask : WifiAction.Wait;
    }
    public async Task<bool> Ready(Settings cfg, CancellationToken ct, bool connect, Action? onConnecting = null)
    {
        Reason = "";
        if (cfg.Wifi == "") { target = ""; return true; }
        if (target != cfg.Wifi || mode != cfg.Get("wifi", "switch_policy", "keep"))
        {
            target = cfg.Wifi;
            mode = cfg.Get("wifi", "switch_policy", "keep");
            declined = null;
            retryAfter = nextScan = 0;
        }
        var radios = await Wireless.Read(ct);
        if (radios.Any(r => r.Current == target)) { declined = null; retryAfter = 0; return true; }
        bool auto = connect && cfg.Flag("wifi", "auto_connect", true);
        if (auto && !radios.Any(r => r.Current == target || r.Nearby.Contains(target)) &&
            radios.Any(r => r.Saved.Contains(target) && !r.Restricted) && Environment.TickCount64 >= nextScan &&
            (mode != "keep" || radios.All(r => r.Current == "")))
        {
            nextScan = Environment.TickCount64 + 60000;
            radios = await Wireless.Read(ct, true);
        }
        ct.ThrowIfCancellationRequested();
        var action = Decide(radios, target, mode, auto, out var radio);
        if (action == WifiAction.Ready) { declined = null; retryAfter = 0; return true; }
        if (!radios.Any(r => r.Nearby.Contains(target))) declined = null;
        Reason = radios.Length == 0 ? "未找到无线网卡，等待 Wi-Fi 就绪。" :
            radios.Any(r => r.Restricted) ? "请在 Windows 隐私设置中允许桌面应用访问位置，以检测 Wi-Fi。" :
            !radios.Any(r => r.Saved.Contains(target)) ? "指定网络未保存，请在 Windows 中先连接一次。" :
            radios.Any(r => !string.IsNullOrEmpty(r.Current)) && mode == "keep" ? "已保留当前 Wi-Fi，未切换到校园网。" : "等待指定 Wi-Fi 可用。";
        if (action == WifiAction.Wait || Environment.TickCount64 < retryAfter) return false;
        if (action == WifiAction.Ask)
        {
            var other = radios.First(r => !string.IsNullOrEmpty(r.Current)).Current;
            if (declined == other || Confirm?.Invoke(target) != true)
            {
                declined = other;
                Reason = "已保留当前 Wi-Fi，未切换到校园网。";
                return false;
            }
        }
        // 等待用户确认期间无线环境可能已改变，切换前复核。
        var fresh = await Wireless.Read(ct);
        if (fresh.Any(r => r.Current == target)) return true;
        if (Decide(fresh, target, mode, auto, out var now) != action || now?.Id != radio!.Id || now.Current != radio.Current) return false;
        ct.ThrowIfCancellationRequested();
        retryAfter = Environment.TickCount64 + 30000;
        onConnecting?.Invoke();
        Wireless.Connect(radio.Id, target);
        Program.Log("已向 Windows 提交指定 Wi-Fi 连接请求。");
        for (int i = 0; i < 12; i++)
        {
            await Task.Delay(750, ct);
            if (await Task.Run(() => Wireless.Connected(target), ct) == radio.Id)
            {
                Program.Log("已确认连接到指定 Wi-Fi。");
                declined = null;
                retryAfter = 0;
                return true;
            }
        }
        Reason = "指定 Wi-Fi 尚未连接，稍后自动重试。";
        return false;
    }
}
