using System.Net;
using System.Net.Http;

namespace Campus;

internal static class Messages
{
    public static string Http(HttpStatusCode code)
    {
        var reason = (int)code switch
        {
            400 => "请求参数不正确",
            401 => "需要重新认证",
            403 => "服务器拒绝访问",
            404 => "未找到请求的页面",
            429 => "请求过于频繁，请稍后再试",
            500 => "服务器内部错误，请稍后重试",
            502 or 503 or 504 => "服务暂不可用，请稍后重试",
            >= 300 and < 400 => "服务器要求跳转，请刷新认证地址",
            _ => "服务器未能处理请求"
        };
        return $"{reason}（HTTP {(int)code}）";
    }

    public static string Rejection(string? response)
    {
        // 不将网关的原始响应写入日志或弹窗。
        string text = (response ?? "").ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(text)) return "认证服务器未提供失败原因，请核对认证地址。";
        if (text.Contains("参数") || text.Contains("parameter") || text.Contains("querystring") ||
            text.Contains("用户ip") || text.Contains("用户地址"))
            return "认证参数缺失或无效，请刷新认证地址，或粘贴完整认证页链接。";
        if (text.Contains("验证码") || text.Contains("captcha")) return "请在学校登录页完成验证码验证。";
        if (text.Contains("终端") || text.Contains("同时在线") || text.Contains("在线数"))
            return "请在校园网自助服务中检查在线设备和终端限制。";
        if (text.Contains("频繁") || text.Contains("too many requests"))
            return "认证请求过于频繁，请稍后再试。";
        if (text.Contains("service") || text.Contains("运营商") || text.Contains("服务商"))
            return "服务商不匹配，请刷新列表并重新选择。";
        if (text.Contains("locked") || text.Contains("锁定")) return "账号已锁定，请联系校园网管理员。";
        if (text.Contains("password") || text.Contains("密码") || text.Contains("用户名") || text.Contains("invalid credentials"))
            return "账号或密码未通过验证，请检查账号设置。";
        if (text.Contains("already online") || text.Contains("已在线")) return "账号已在线，请刷新状态。";
        if (text.Contains("expired") || text.Contains("过期")) return "认证信息已过期，请刷新认证地址。";
        if (text.Contains("欠费") || text.Contains("余额不足")) return "账号余额不足，请检查缴费状态。";
        return "未识别服务器返回的原因，请在学校登录页查看具体提示。";
    }

    // 自定义按钮，不依赖 Windows 显示语言。涉及信任或断网时默认取消。
    public static bool Show(Form? owner, string message, string title = "校园网助手", string? confirm = null)
    {
        var cancel = new TaskDialogButton(confirm == null ? "确定" : "取消");
        var page = new TaskDialogPage
        {
            Caption = title,
            Text = message,
            AllowCancel = true,
            Icon = confirm == null ? TaskDialogIcon.Information : TaskDialogIcon.Warning,
            Buttons = { cancel },
            DefaultButton = cancel
        };
        if (confirm != null) page.Buttons.Add(new TaskDialogButton(confirm));
        var selected = owner == null ? TaskDialog.ShowDialog(page) : TaskDialog.ShowDialog(owner, page);
        return confirm != null && selected == page.Buttons[1];
    }

    public static string Describe(Exception e)
    {
        if (e is YamlDotNet.Core.YamlException) return "配置文件格式错误，请检查缩进和字段。";
        // 仅保留本程序抛出的中文提示，系统异常可能含路径、地址等隐私信息。
        if (e.TargetSite?.Module.Assembly == typeof(Messages).Assembly &&
            e.Message.Any(c => c is >= '一' and <= '鿿')) return e.Message;
        return e switch
        {
            HttpRequestException { StatusCode: { } status } => Http(status),
            HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => "无法解析服务器地址，请检查 DNS 设置。",
            HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => "安全连接失败，请核对认证地址、证书及系统时间。",
            HttpRequestException or System.Net.Sockets.SocketException => "无法连接服务器，请检查网络连接。",
            TimeoutException or OperationCanceledException => "请求超时或已取消。",
            UriFormatException => "地址格式错误，请检查服务器地址。",
            System.Text.Json.JsonException or InvalidDataException => "返回的数据格式不正确。",
            System.ComponentModel.Win32Exception { NativeErrorCode: 1223 } => "已取消管理员授权。",
            UnauthorizedAccessException => "访问被拒绝，请检查文件或系统权限。",
            IOException => "读写文件失败，请检查文件是否被占用。",
            System.Security.Cryptography.CryptographicException => "密码保护失败，请在当前账户下重新设置密码。",
            ArgumentException or FormatException => "参数格式不正确，请检查设置。",
            _ => $"操作失败，请重试（错误码 {e.HResult:X8}）。"
        };
    }
}
