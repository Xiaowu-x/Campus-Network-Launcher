using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Campus;

internal sealed class Notifications(Settings cfg, NotifyIcon tray)
{
    const string AppId = "Xiaowu.CampusNetworkLauncher";
    readonly Dictionary<string, long> sent = [];
    ToastNotifier? notifier;
    public bool Enabled => cfg.Flag("notify", "toast", true) && !cfg.Flag("notify", "quiet");
    // 旧版自启捷径默认带 --watch --quiet；托盘守护的静默启动不应覆盖界面里的通知选择。
    public static bool Muted => Program.Has("--no-toast") ||
        Program.Has("--quiet") && !Program.Has("--watch") && !Program.Has("-w");

    internal bool Accept(string kind, long now)
    {
        if (!Enabled || Muted) return false;
        if (kind == "test") return true;
        if (sent.TryGetValue(kind, out var previous) && now - previous < 60000) return false;
        sent[kind] = now;
        return true;
    }
    internal static ToastNotification Build(string kind, string text)
    {
        var doc = new XmlDocument();
        doc.LoadXml("<toast><visual><binding template='ToastGeneric'><text>校园网助手</text><text/></binding></visual></toast>");
        doc.GetElementsByTagName("text")[1].InnerText = text;
        return new ToastNotification(doc) { Tag = kind, Group = "campus", ExpirationTime = DateTimeOffset.Now.AddMinutes(10) };
    }
    static ToastNotifier Create()
    {
        // 非打包桌面应用使用独立身份，通知中心显示本程序名称，而非终端或脚本宿主。
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\AppUserModelId\" + AppId);
        if (key.GetValue("DisplayName") as string != "校园网助手") key.SetValue("DisplayName", "校园网助手");
        return ToastNotificationManager.CreateToastNotifier(AppId);
    }
    public string Send(string kind, string text)
    {
        if (!Accept(kind, Environment.TickCount64)) return "通知已关闭或处于静默模式。";
        try
        {
            notifier ??= Create();
            try
            {
                if (notifier.Setting != NotificationSetting.Enabled)
                    return "Windows 已限制通知，请在系统设置中检查通知权限。";
            }
            catch (System.Runtime.InteropServices.COMException e) when (e.HResult == unchecked((int)0x80070490))
            {
                // 首次发送前，未打包应用可能还没有通知设置记录。由 Windows 在 Show 时执行权限检查。
            }
            var toast = Build(kind, text);
            toast.Failed += (_, _) => Program.Log("Windows 通知未送达，请检查系统通知设置。");
            notifier.Show(toast);
            return "已提交通知，请检查通知中心和勿扰模式。";
        }
        catch (Exception e)
        {
            Program.Log($"Windows 通知发送失败（错误码 {e.HResult:X8}）。");
            if (!tray.Visible) return "Windows 通知不可用，请检查系统通知设置。";
            tray.ShowBalloonTip(3000, "校园网助手", text, ToolTipIcon.Info);
            return "Windows 通知不可用，已改用托盘提示。";
        }
    }
}
