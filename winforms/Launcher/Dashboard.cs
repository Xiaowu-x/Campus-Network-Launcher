using System.Diagnostics;

namespace Campus;

internal sealed partial class Dashboard : Form
{
    readonly Settings cfg;
    readonly Portal portal;
    readonly MonitorService monitor;
    readonly NotifyIcon tray = new();
    readonly Notifications notices;
    readonly CheckBox notifications = Check("Windows 通知");
    readonly ActionTile testNotice = new("测试通知", "\uEA8F");
    readonly Dictionary<string, Icon> icons = [];
    readonly RichTextBox history = new() { ReadOnly = true, BackColor = Color.White, BorderStyle = BorderStyle.None, DetectUrls = false };
    readonly RadioButton pub = new() { Text = "公共DNS", AutoSize = true }, carrier = new() { Text = "运营商DNS", AutoSize = true };
    readonly CheckBox startup = new GlassCheck("开机自启"), suppress = Check("屏蔽开机弹窗"), repair = Check("DNS 自动修复");
    readonly System.Windows.Forms.Timer timer = new() { Interval = 1000 };
    readonly CancellationTokenSource life = new();
    CancellationTokenSource? watchStop;
    Task watching = Task.CompletedTask;
    bool exiting, busy, dnsReading, lastRunning;
    long started, nextDns;
    int dnsRevision;
    static Label LabelOf(string text, int size = 10) => new()
    {
        Text = text,
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        Font = new Font("Microsoft YaHei UI", size, size >= 13 ? FontStyle.Bold : FontStyle.Regular)
    };
    static Button Btn(string text) => new() { Text = text, Height = 36, Width = 108, UseVisualStyleBackColor = true };
    static CheckBox Check(string text) => new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left };
    static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = new Padding(0, 4, 0, 4), Dock = DockStyle.Top };
        row.Controls.AddRange(controls);
        return row;
    }
    public Dashboard(Settings settings, Portal client)
    {
        SuspendLayout();
        cfg = settings;
        portal = client;
        monitor = new(cfg, portal, Report);
        notices = new(cfg, tray);
        monitor.Notice += Notify;
        monitor.Wifi.Confirm = name =>
        {
            if (exiting || !Enabled || installing) return false;
            Notify("switch", "已发现指定校园 Wi-Fi，请确认是否切换。");
            return Messages.Show(Visible ? this : null, $"发现指定网络「{name}」。切换会中断当前 Wi-Fi，是否继续？", "切换校园网", "切换网络");
        };
        portal.Approve = uri => Visible && ConfirmServer(this, uri);
        monitor.DnsChanged += InvalidateDns;
        Text = $"校园网助手   ·   Campus Network Launcher   v{Program.Current}";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Font = new Font("Microsoft YaHei UI", 10);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        StartPosition = FormStartPosition.CenterScreen;
        BuildView();
        startup.Checked = Startup.Enabled(cfg);
        suppress.Checked = Startup.Suppressed;
        repair.Checked = cfg.Repair;
        notifications.Checked = notices.Enabled;
        testNotice.Enabled = notices.Enabled && !Notifications.Muted;
        notifications.Click += (_, _) => Run(_ =>
        {
            cfg.Edit(s => { s.Put("notify", "toast", notifications.Checked ? "true" : "false"); s.Put("notify", "quiet", "false"); });
            return Task.CompletedTask;
        });
        testNotice.Click += (_, _) => Report(notices.Send("test", "测试通知：校园网助手可以向你发送连接提醒。"));
        startup.Click += (_, _) => ToggleStartup(startup.Checked);
        repair.Click += (_, _) => Run(_ =>
        {
            cfg.Edit(s => s.Put("ipfix", "enabled", repair.Checked ? "true" : "false"));
            return Task.CompletedTask;
        });
        suppress.Click += (_, _) => Run(async _ =>
        {
            await Startup.Suppress(suppress.Checked);
            cfg.Edit(s => s.Put("system", "suppress_portal_popup", suppress.Checked ? "true" : "false"));
            Report("开机弹窗设置已修改，重启系统后生效");
        });
        pub.Click += (_, _) => Run(_ => monitor.ManualDns("public"));
        carrier.Click += (_, _) => Run(_ => monitor.ManualDns("carrier"));
        watch.Click += (_, _) => ToggleWatch();
        update.Click += (_, _) => CheckUpdate(false);
        if (!Program.Has("--no-tray"))
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("显示主界面", null, (_, _) => Reveal());
            var toggle = menu.Items.Add("开始守护", null, (_, _) => ToggleWatch());
            menu.Items.Add("立即登录", null, (_, _) => Login());
            menu.Items.Add("立即断网", null, (_, _) => Run(monitor.Logout, false));
            menu.Items.Add("刷新状态", null, (_, _) => Run(async ct => Report(await monitor.Check(ct) ? "已联网" : "未联网")));
            var auto = new ToolStripMenuItem("开机自启", null, (_, _) => ToggleStartup(!Startup.Enabled(cfg)));
            menu.Items.Add(auto);
            menu.Opening += (_, _) => { toggle.Text = watching.IsCompleted ? "开始守护" : "停止守护"; auto.Checked = Startup.Enabled(cfg); };
            menu.Items.Add("打开日志", null, (_, _) => Open(Program.LogFile));
            menu.Items.Add("配置文件", null, (_, _) => Open(cfg.FileName));
            menu.Items.Add("检查更新", null, (_, _) => { Reveal(); CheckUpdate(false); });
            menu.Items.Add("退出", null, (_, _) => ExitApp());
            tray.ContextMenuStrip = menu;
            tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) Reveal(); };
            tray.Icon = Icon;
            tray.Visible = true;
        }
        ResumeLayout(true);
        VisibleChanged += (_, _) => { InvalidateDns(); if (Visible && timer.Enabled) Tick(); };
        Resize += (_, _) => { if (WindowState != FormWindowState.Minimized) InvalidateDns(); };
        timer.Tick += (_, _) => Tick();
        Shown += (_, _) =>
        {
            Updates.ConfirmStartup();
            if ((Program.Has("--watch") || Program.Has("-w")) && tray.Visible && !cfg.NeedsSetup) Hide();
            timer.Start();
            Report("就绪");
            if (cfg.NeedsSetup) { Setup(); Tick(); }
            else if (!Program.Has("--no-watch")) StartWatch();
            else Run(async ct => Report(await monitor.Check(ct) ? "已联网" : "未联网"));
        };
        FormClosing += (_, e) =>
        {
            if (!exiting && e.CloseReason == CloseReason.UserClosing && tray.Visible) { e.Cancel = true; Hide(); return; }
            if (!exiting && (busy || updating) && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; return; }
            exiting = true;
            life.Cancel();
            timer.Dispose();
            tips.Dispose();
            tray.Visible = false;
            tray.Dispose();
            foreach (var icon in icons.Values) icon.Dispose();
        };
    }

    void ExitApp()
    {
        if (busy || updating) { Reveal(); Report("请等待当前操作完成后退出"); return; }
        exiting = true;
        Close();
    }
    void Reveal() { Show(); WindowState = FormWindowState.Normal; Activate(); InvalidateDns(); }
    void ToggleStartup(bool enabled) => Run(_ => { Startup.Set(cfg, enabled); return Task.CompletedTask; });
    void Open(string path)
    {
        try { Process.Start(new ProcessStartInfo("notepad.exe") { ArgumentList = { path } }); }
        catch (Exception e) { Report(Messages.Describe(e)); }
    }
    void Report(string text)
    {
        if (exiting) return;
        Program.Log(text);
        if (history.TextLength > 64000) history.Clear();
        history.AppendText($"{DateTime.Now:HH:mm:ss}    {text}\n");
        tips.SetToolTip(logButton, text);
        if (preferences.Visible) feedback.Text = text;
        if (journal.Visible) history.ScrollToCaret();
    }
    void Notify(string kind, string text)
    {
        if (exiting || !notices.Enabled || Notifications.Muted) return;
        var result = notices.Send(kind, text);
        if (result.StartsWith("Windows")) Program.Log(result);
    }
    void InvalidateDns() { dnsRevision++; nextDns = 0; }
    async void Tick()
    {
        var label = monitor.Waiting ? "待连接" : monitor.Online switch { true => "已联网", false => "未联网", _ => "检测中" };
        var running = !watching.IsCompleted;
        if (tray.Visible && (lastRunning != running || status.Text != label))
            tray.Text = "校园网 · " + label + (running ? " · 守护中" : " · 守护已停止");
        lastRunning = running;
        if (status.Text != label || !primary.Enabled && !busy && !installing)
        {
            status.Text = label;
            signal.ForeColor = monitor.Online switch { true => Color.FromArgb(27, 248, 221), false => Color.FromArgb(255, 184, 98), _ => Color.White };
            tips.SetToolTip(status, monitor.Waiting ? monitor.Wifi.Reason : "点击刷新网络状态");
            showDisconnect = monitor.Online == true;
            primary.Text = showDisconnect ? "断开校园网" : "连接校园网";
            primary.Enabled = true;
            SyncProfile();
            if (tray.Visible)
            {
                if (!icons.ContainsKey(label))
                {
                    using var bmp = new Bitmap(32, 32);
                    using var g = Graphics.FromImage(bmp);
                    g.DrawIcon(Icon!, new Rectangle(0, 0, 32, 32));
                    using var brush = new SolidBrush(signal.ForeColor);
                    g.FillEllipse(brush, 18, 18, 14, 14);
                    var handle = bmp.GetHicon();
                    icons[label] = (Icon)Icon.FromHandle(handle).Clone();
                    DestroyIcon(handle);
                }
                tray.Icon = icons[label];
            }
        }
        if (!checkedOnce && !busy && Enabled && monitor.Online == true &&
            (!Program.Has("--quiet") && Visible || !Notifications.Muted && notices.Enabled)) CheckUpdate(true);
        if (!Visible || WindowState == FormWindowState.Minimized) return;
        watch.Checked = running;
        if (home.Visible)
        {
            var elapsed = TimeSpan.FromMilliseconds(Environment.TickCount64 - started);
            uptime.Text = running ? $"守护中  {(int)elapsed.TotalHours:D2}:{elapsed:mm\\:ss}" : "守护已暂停";
        }
        if (!preferences.Visible || busy || dnsReading || Environment.TickCount64 < nextDns) return;
        dnsReading = true;
        nextDns = Environment.TickCount64 + 10000;
        int revision = dnsRevision;
        string mode = "";
        try { mode = await Task.Run(() => WindowsNetwork.DnsMode(cfg)); }
        catch (InvalidOperationException) { }
        catch (Exception e) { Program.Log(Messages.Describe(e)); }
        finally { dnsReading = false; }
        if (revision != dnsRevision || exiting || busy) return;
        pub.Checked = mode == "public";
        carrier.Checked = mode == "carrier";
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr icon);
    void StartWatch()
    {
        if (exiting || !watching.IsCompleted || cfg.NeedsSetup) return;
        watchStop?.Dispose();
        watchStop = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
        started = Environment.TickCount64;
        watching = Watch(watchStop.Token);
    }
    async Task Watch(CancellationToken ct)
    {
        try { await monitor.Watch(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) { Report(Messages.Describe(e)); }
    }
    async void ToggleWatch()
    {
        if (busy || installing) return;
        if (watching.IsCompleted) { if (cfg.NeedsSetup) Setup(); else StartWatch(); }
        else { watchStop?.Cancel(); await watching; }
        if (!exiting) Tick();
    }
    void Login() => Run(monitor.Login);
    async void Run(Func<CancellationToken, Task> action, bool resume = true, bool start = false)
    {
        if (busy || installing || exiting) return;
        if (preferences.Visible) feedback.Text = "正在处理…";
        busy = true;
        bool restart = start || (resume && !watching.IsCompleted);
        Controls[0].Enabled = false;
        try
        {
            watchStop?.Cancel();
            await watching;
            life.Token.ThrowIfCancellationRequested();
            await action(life.Token);
        }
        catch (Exception e)
        {
            var message = Messages.Describe(e);
            Report(message);
            if (Visible && home.Visible) tips.Show(message, logButton, 0, -38, 4600);
            if (!monitor.Waiting && (action == (Func<CancellationToken, Task>)monitor.Login || message.StartsWith("登录失败"))) Notify("failure", message);
            if (Visible && (message.Contains("服务商") || message.Contains("运营商")))
            { BeginInvoke(ShowServices); restart = false; }
        }
        finally
        {
            busy = false;
            if (!exiting)
            {
                Controls[0].Enabled = true;
                SyncProfile();
                if (feedback.Text == "正在处理…") feedback.Text = "设置已生效";
                notifications.Checked = notices.Enabled;
                testNotice.Enabled = notices.Enabled && !Notifications.Muted;
                startup.Checked = Startup.Enabled(cfg);
                repair.Checked = cfg.Repair;
                suppress.Checked = Startup.Suppressed;
                InvalidateDns();
                if (restart) StartWatch();
                Tick();
            }
        }
    }
    static bool ConfirmServer(Form owner, Uri uri) => Messages.Show(owner,
        $"请向学校核实认证服务器：\n{uri.GetLeftPart(UriPartial.Authority)}\n" +
        (uri.Scheme == "http" ? "HTTP 连接不安全，账号信息可能泄露。\n" : "") + "信任并保存此地址用于登录？",
        "确认校园认证服务器", "信任并保存");

    void Setup()
    {
        if (busy || installing) return;
        using var dialog = new Form
        {
            AutoScaleMode = AutoScaleMode.Dpi,
            Text = "校园网账号设置",
            Font = new Font("Microsoft YaHei UI", 10),
            StartPosition = FormStartPosition.CenterParent,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Color.FromArgb(246, 250, 255),
            ForeColor = Ink,
            Padding = new Padding(18),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MinimizeBox = false,
            MaximizeBox = false
        };
        dialog.SuspendLayout();
        dialog.AutoScaleDimensions = new SizeF(96, 96);
        var user = new TextBox { Width = 230, Text = cfg.User == "00000000000" ? "" : cfg.User };
        var password = new TextBox { Width = 230, UseSystemPasswordChar = true, Text = cfg.Password };
        var list = new ComboBox { Width = 230, Text = cfg.Service };
        list.Items.AddRange(serviceNames);
        var show = Check("显示密码");
        show.Click += (_, _) => password.UseSystemPasswordChar = !show.Checked;
        string original = cfg.Server == "http://127.0.0.1" ? "" : cfg.Server;
        var address = new TextBox { Width = 344, Text = original, PlaceholderText = "留空自动获取，或输入 IP、域名、认证页链接" };
        var hint = LabelOf("留空自动获取。未指定协议时使用 HTTP，建议填写学校提供的完整网址。", 9);
        hint.ForeColor = Color.DimGray;
        Uri? entry = null;
        bool changed = false;
        var save = new ActionTile("保存并登录", "\uE73E") { Kind = TileKind.Primary, Size = new Size(140, 38) };
        save.Click += (_, _) =>
        {
            if (user.Text.Trim() == "" || password.Text == "")
            {
                Messages.Show(dialog, "请填写学号和密码。", "校园网账号设置");
                return;
            }
            changed = address.Text.Trim() != original;
            if (changed)
            {
                try { entry = Portal.ParseEntry(address.Text); }
                catch (InvalidDataException e)
                {
                    Messages.Show(dialog, e.Message, "认证地址无效");
                    address.Focus();
                    return;
                }
                if (entry != null && !ConfirmServer(dialog, entry)) return;
            }
            dialog.DialogResult = DialogResult.OK;
        };
        var refresh = new ActionTile("刷新列表", "\uE72C") { Size = new Size(110, 30) };
        refresh.Click += async (_, _) =>
        {
            refresh.Enabled = false;
            try
            {
                using var separate = new Portal(cfg);
                var input = address.Text.Trim();
                var manual = input != original ? Portal.ParseEntry(input) : null;
                var page = manual != null ? await separate.LoadPage(manual, life.Token)
                    : await separate.Discover(life.Token, input == original, reuseWhenOnline: false);
                var names = page.Names;
                if (!dialog.IsDisposed && address.Text.Trim() == input && names.Length > 0) { list.Items.Clear(); list.Items.AddRange(names); }
            }
            catch (Exception e) { if (!dialog.IsDisposed) Messages.Show(dialog, Messages.Describe(e), "刷新服务商列表失败"); }
            finally { if (!dialog.IsDisposed) refresh.Enabled = true; }
        };
        var stack = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        var cancel = new ActionTile("取消", "\uE711") { Size = new Size(108, 38), DialogResult = DialogResult.Cancel };
        dialog.CancelButton = cancel;
        stack.Controls.AddRange([Row(LabelOf("学号　　"), user), Row(LabelOf("密码　　"), password, show),
            Row(LabelOf("服务商　"), list, refresh), Row(LabelOf("认证地址"), address), hint,
            Row(save, cancel)]);
        dialog.Controls.Add(stack);
        dialog.AcceptButton = save;
        dialog.ResumeLayout(true);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        string id = user.Text.Trim(), secret = password.Text, service = list.Text.Trim();
        var options = list.Items.Cast<string>().ToArray();
        Run(async ct =>
        {
            cfg.Edit(s =>
            {
                s.Put("auto", "enabled", "true"); s.Put("auto", "user_id", id); s.SetPassword(secret);
                s.Put("auto", "service", service); s.PutServices(options);
                if (changed) Portal.StoreEntry(s, entry, entry?.Query.TrimStart('?') ?? "");
            });
            if (changed) Report(entry == null ? "已恢复自动获取认证地址" : "已保存手动填写的认证地址");
            serviceNames = options;
            await monitor.Login(ct);
        }, start: !Program.Has("--no-watch"));
    }
}
