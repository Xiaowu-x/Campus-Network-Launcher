using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace Campus;

internal sealed partial class Dashboard
{
    static readonly Color Ink = Color.FromArgb(14, 49, 111);
    static readonly Color Blue = Color.FromArgb(12, 96, 215);
    readonly Wallpaper surface = new() { Dock = DockStyle.Fill };
    readonly Panel home = PagePanel(), preferences = PagePanel(), journal = PagePanel();
    readonly ToolTip tips = new();
    readonly CheckBox watch = new GlassCheck("断线自动重连") { AutoCheck = false };
    readonly Label uptime = LabelOf("守护已暂停", 10), info = LabelOf("", 9), status = LabelOf("检测中", 15);
    readonly ActionTile primary = new("连接校园网", "\uE7E8") { Kind = TileKind.Primary };
    readonly ActionTile wifi = new("自动登录网络", "\uE701") { Kind = TileKind.Row };
    readonly ActionTile account = new("账号设置", "\uE77B") { Kind = TileKind.Row };
    readonly ActionTile provider = new("服务商", "\uE774") { Kind = TileKind.Row };
    readonly ActionTile logButton = new("运行日志", "\uE9D5"), update = new("检查更新", "\uE895");
    readonly Label feedback = LabelOf("", 9);
    readonly Signal signal = new();
    readonly ComboBox policy = new() { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "连接其他 Wi-Fi 时" };
    readonly TrackBar transparency = new() { Minimum = 5, Maximum = 45, TickStyle = TickStyle.None, AutoSize = false, AccessibleName = "面板透明度" };
    bool showDisconnect, loadingWifi;
    string[] serviceNames = [];
    static Panel PagePanel() => new() { BackColor = Color.Transparent, Dock = DockStyle.Fill, Visible = false };
    static T Place<T>(Panel page, T control, int x, int y, int w, int h) where T : Control
    {
        if (control is Label label)
        {
            label.AutoSize = false;
            label.AutoEllipsis = true;
            label.TextAlign = ContentAlignment.MiddleLeft;
            label.UseMnemonic = false;
            label.BackColor = Color.Transparent;
        }
        if (control is ButtonBase b) b.AutoSize = false;
        control.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        control.Bounds = new Rectangle(x, y, w, h);
        page.Controls.Add(control);
        return control;
    }
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr handle, int msg, IntPtr w, IntPtr l);
    void DragWindow(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        ReleaseCapture();
        SendMessage(Handle, 0xA1, 2, 0); // WM_NCLBUTTONDOWN, HTCAPTION
    }
    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (ClientSize.Width < 50 || ClientSize.Height < 50 || WindowState == FormWindowState.Minimized) return;
        using var path = Rounded(ClientRectangle, 13 * ClientSize.Width / 320f);
        Region = new Region(path);
    }
    void Heading(Panel page, string title)
    {
        page.MouseDown += DragWindow;
        if (page != home)
        {
            var back = Place(page, new ActionTile("", "\uE72B") { Kind = TileKind.Caption, AccessibleName = "返回主页" }, 6, 3, 32, 32);
            back.Click += (_, _) => Navigate(home);
        }
        else Place(page, new Signal { Wifi = true, ForeColor = Color.White }, 13, 10, 18, 18).MouseDown += DragWindow;
        var caption = Place(page, LabelOf(title), 37, 1, 194, 35);
        caption.Font = new Font(Font, FontStyle.Bold);
        caption.ForeColor = Color.White;
        caption.MouseDown += DragWindow;
        var min = Place(page, new ActionTile("", "\uE921") { Kind = TileKind.Caption, AccessibleName = "最小化" }, 254, 2, 30, 32);
        min.Click += (_, _) => WindowState = FormWindowState.Minimized;
        var close = Place(page, new ActionTile("", "\uE8BB") { Kind = TileKind.Caption, AccessibleName = "关闭" }, 284, 2, 32, 32);
        close.Click += (_, _) => Close();
        tips.SetToolTip(close, Program.Has("--no-tray") ? "关闭" : "隐藏到托盘");
    }
    void BuildView()
    {
        FormBorderStyle = FormBorderStyle.None;
        ClientSize = new Size(320, 426);
        MaximizeBox = false;
        BackColor = Color.FromArgb(20, 69, 128);
        ForeColor = Ink;
        Controls.Add(surface);
        surface.Controls.AddRange([home, preferences, journal]);
        home.Visible = true;
        serviceNames = cfg.Services;
        Heading(home, "校园网助手");
        Place(home, signal, 14, 83, 14, 14).ForeColor = Color.White;
        Place(home, status, 36, 69, 116, 40).ForeColor = Color.White;
        status.Cursor = Cursors.Hand;
        status.Click += (_, _) => Run(async ct => Report(await monitor.Check(ct) ? "已联网" : "未联网"));
        Place(home, uptime, 12, 104, 142, 23).ForeColor = Color.White;
        uptime.Font = new Font(Font.FontFamily, 9.5f, FontStyle.Bold);
        uptime.MouseDown += DragWindow;
        Place(home, primary, 13, 182, 294, 40);
        primary.Font = new Font(Font.FontFamily, 13, FontStyle.Bold);
        primary.Click += (_, _) =>
        {
            if (showDisconnect != (monitor.Online == true)) { Tick(); return; }
            if (showDisconnect) Run(monitor.Logout, false);
            else if (cfg.NeedsSetup) Setup();
            else Login();
        };
        Place(home, wifi, 15, 233, 290, 30).Click += (_, _) => ShowWifi();
        Place(home, account, 15, 263, 290, 30).Click += (_, _) => Setup();
        Place(home, provider, 15, 293, 290, 30).Click += (_, _) => ShowServices();
        Place(home, watch, 28, 334, 137, 27);
        Place(home, startup, 175, 334, 116, 27);
        Place(home, new ActionTile("设置", "\uE713"), 13, 369, 142, 38).Click += (_, _) => Navigate(preferences);
        Place(home, logButton, 165, 369, 142, 38).Click += (_, _) => Navigate(journal);
        home.Font = new Font(Font, FontStyle.Bold);
        BuildSettings();
        Heading(journal, "运行日志");
        Place(journal, history, 23, 58, 274, 283);
        history.ForeColor = Ink;
        history.AccessibleName = "本次运行日志";
        Place(journal, new ActionTile("打开日志文件", "\uE8E5"), 23, 350, 274, 32).Click += (_, _) => Open(Program.LogFile);
        Place(journal, LabelOf(Path.GetFileName(Program.LogFile), 9), 24, 384, 272, 23);
        SyncProfile();
        primary.Enabled = false;
        ActiveControl = null;
    }
    void BuildSettings()
    {
        Heading(preferences, "设置");
        preferences.Font = new Font(Font.FontFamily, 9);
        Place(preferences, LabelOf("已连其他 Wi-Fi", 9), 21, 55, 99, 26);
        policy.Items.AddRange(["保持当前网络", "切换前询问", "自动切换到指定网络"]);
        Place(preferences, policy, 123, 57, 175, 26);
        policy.SelectionChangeCommitted += (_, _) => Run(_ =>
        {
            var choice = policy.SelectedIndex switch { 1 => "ask", 2 => "switch", _ => "keep" };
            cfg.Edit(s => s.Put("wifi", "switch_policy", choice));
            return Task.CompletedTask;
        });
        var percent = Place(preferences, LabelOf("", 9), 21, 88, 103, 28);
        tips.SetToolTip(policy, "指定校园网可用时，选择是否离开当前 Wi-Fi。默认不切换。");
        transparency.Value = Math.Clamp(cfg.Number("ui", "transparency", 28), 5, 45);
        Place(preferences, transparency, 123, 90, 175, 26);
        void Preview()
        {
            percent.Text = $"透明度  {transparency.Value}%";
            surface.Alpha = (100 - transparency.Value) * 255 / 100;
            surface.Invalidate(true);
        }
        Preview();
        transparency.ValueChanged += (_, _) => Preview();
        void SaveTransparency()
        {
            int value = transparency.Value;
            if (value == cfg.Number("ui", "transparency", 28)) return;
            Run(_ => { cfg.Edit(s => s.Put("ui", "transparency", value.ToString())); return Task.CompletedTask; });
        }
        transparency.MouseUp += (_, _) => SaveTransparency();
        transparency.KeyUp += (_, _) => SaveTransparency();
        Place(preferences, notifications, 23, 125, 132, 28);
        Place(preferences, testNotice, 163, 123, 135, 31);
        Place(preferences, suppress, 23, 162, 132, 27);
        Place(preferences, repair, 169, 162, 129, 27);
        Place(preferences, pub, 23, 197, 132, 27);
        Place(preferences, carrier, 169, 197, 129, 27);
        Place(preferences, info, 21, 232, 277, 24);
        Place(preferences, new ActionTile("刷新认证地址", "\uE72C"), 20, 265, 135, 34).Click += (_, _) => Run(ct => monitor.Refresh(ct));
        Place(preferences, new ActionTile("自动获取参数", "\uE721"), 163, 265, 135, 34).Click += (_, _) => Run(ct => monitor.Refresh(ct, true));
        Place(preferences, new ActionTile("配置文件", "\uE8A5"), 20, 307, 135, 34).Click += (_, _) => Open(cfg.FileName);
        Place(preferences, update, 163, 307, 135, 34);
        Place(preferences, feedback, 23, 347, 274, 51).Cursor = Cursors.Hand;
        feedback.Click += (_, _) => Navigate(journal);
    }
    void SyncProfile()
    {
        var id = cfg.User;
        account.Value = id is "" or "00000000000" ? "未设置" : id.Length > 6 ? id[..3] + "••••" + id[^3..] : id;
        provider.Value = cfg.Service == "" ? "自动选择" : cfg.Service;
        wifi.Value = cfg.Wifi == "" ? "不限网络" : cfg.Wifi;
        policy.SelectedIndex = cfg.Get("wifi", "switch_policy") switch { "ask" => 1, "switch" => 2, _ => 0 };
        tips.SetToolTip(wifi, cfg.Wifi == "" ? "选择一个 Windows 已保存的 Wi-Fi" : cfg.Wifi);
        tips.SetToolTip(provider, cfg.Service);
        info.Text = "认证服务器：" + (cfg.Server is "" or "http://127.0.0.1" ? "待获取" : cfg.Server);
        tips.SetToolTip(info, info.Text);
    }
    void Navigate(Panel page)
    {
        surface.Secondary = page != home;
        foreach (Control item in surface.Controls) item.Visible = item == page;
        surface.Invalidate(true);
        if (page == preferences)
        {
            feedback.Text = $"校园网助手  v{Program.Current}   ·   Xiaowu";
            InvalidateDns();
        }
        if (page == journal) history.ScrollToCaret();
        Tick();
        ActiveControl = null;
    }
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape && !home.Visible && !policy.DroppedDown && !busy && !installing)
        {
            Navigate(home);
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }
    async void ShowWifi(bool scan = false)
    {
        if (busy || installing || exiting || loadingWifi) return;
        loadingWifi = true;
        wifi.Value = "正在刷新…";
        try
        {
            var radios = await Wireless.Read(life.Token, scan);
            if (exiting || !home.Visible || busy || installing) return;
            var menu = new ContextMenuStrip { Font = Font };
            void Add(string name, string label)
            {
                var item = new ToolStripMenuItem(label.Replace("&", "&&")) { Checked = name == cfg.Wifi };
                item.Click += (_, _) => Run(async ct =>
                {
                    cfg.Edit(s => { s.Put("wifi", "ssid", name); s.Put("wifi", "auto_connect", "true"); });
                    Report(name == "" ? "已取消无线网络限制。" : "已保存指定网络。");
                    await monitor.Check(ct);
                });
                menu.Items.Add(item);
            }
            Add("", "不限网络");
            menu.Items.Add(new ToolStripSeparator());
            var nearby = radios.SelectMany(r => r.Nearby).ToHashSet();
            var saved = radios.SelectMany(r => r.Saved).Distinct().OrderByDescending(n => radios.Any(r => r.Current == n)).ThenByDescending(nearby.Contains).ToArray();
            foreach (var name in saved)
                Add(name, name + (radios.Any(r => r.Current == name) ? "  ·  已连接" : nearby.Contains(name) ? "  ·  可用" : ""));
            if (saved.Length == 0) menu.Items.Add(radios.Length == 0 ? "未找到无线网卡" : "暂无已保存的网络").Enabled = false;
            if (radios.Any(r => r.Restricted)) menu.Items.Add("请在 Windows 中允许位置访问").Enabled = false;
            var unsaved = radios.SelectMany(r => r.Unsaved).Distinct().Except(saved).ToArray();
            if (unsaved.Length > 0)
            {
                var group = new ToolStripMenuItem("附近其他网络（需先在系统中连接）");
                foreach (var n in unsaved) group.DropDownItems.Add(n.Replace("&", "&&")).Enabled = false;
                menu.Items.Add(group);
            }
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("刷新网络列表", null, (_, _) => ShowWifi(true));
            menu.Closed += (_, _) => { if (IsHandleCreated) BeginInvoke(menu.Dispose); else menu.Dispose(); };
            menu.Show(wifi, new Point(0, wifi.Height));
        }
        catch (Exception e)
        {
            if (exiting) return;
            Report(Messages.Describe(e));
            tips.Show(Messages.Describe(e), wifi, 0, -30, 5000);
        }
        finally { loadingWifi = false; if (!exiting) SyncProfile(); }
    }
    void ShowServices()
    {
        if (busy || installing || exiting || !Visible) return;
        if (!home.Visible) Navigate(home);
        var menu = new ContextMenuStrip { Font = Font };
        foreach (var name in serviceNames.Distinct())
        {
            var option = new ToolStripMenuItem(name.Replace("&", "&&")) { Checked = name == cfg.Service };
            option.Click += (_, _) => Run(_ =>
            {
                cfg.Edit(s => { s.Put("auto", "service", name); s.PutServices(serviceNames); });
                Report("服务商已保存");
                return Task.CompletedTask;
            });
            menu.Items.Add(option);
        }
        if (menu.Items.Count > 0) menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("刷新服务商列表", null, (_, _) => Run(async ct =>
        {
            var names = (await portal.Discover(ct)).Names;
            if (names.Length == 0) throw new InvalidDataException("未获取到服务商，请检查认证地址。");
            serviceNames = names;
            BeginInvoke(ShowServices);
        }));
        menu.Items.Add("手动填写…", null, (_, _) => Setup());
        menu.Closed += (_, _) => { if (IsHandleCreated) BeginInvoke(menu.Dispose); else menu.Dispose(); };
        menu.Show(provider, new Point(0, provider.Height));
    }

    static GraphicsPath Rounded(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        path.AddRoundedRectangle(rect, new SizeF(radius, radius));
        return path;
    }
    // 壁纸只解码一次。透明控件只回绘当前裁剪区域，透明度不作用于文字或桌面。
    sealed class Wallpaper : Panel
    {
        Bitmap? cache;
        internal int Alpha = 184;
        internal bool Secondary;
        public Wallpaper() => DoubleBuffered = true;
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (Width <= 0 || Height <= 0) return;
            if (cache?.Size != ClientSize)
            {
                cache?.Dispose();
                using var source = typeof(Dashboard).Assembly.GetManifestResourceStream("Campus.Portrait.jpg")!;
                using var image = Image.FromStream(source);
                cache = new Bitmap(Width, Height);
                using var canvas = Graphics.FromImage(cache);
                canvas.InterpolationMode = InterpolationMode.HighQualityBicubic;
                int width = Math.Max(Width, image.Width * Height / image.Height);
                canvas.DrawImage(image, Width - width, 0, width, Height);
            }
            var g = e.Graphics;
            g.DrawImageUnscaled(cache, 0, 0);
            float scale = Width / 320f;
            var state = g.Save();
            g.ScaleTransform(scale, Height / 426f);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var edge = new Pen(Color.FromArgb(215, Color.White), .8f);
            void Card(int x, int y, int w, int h, int a)
            {
                using var path = Rounded(new RectangleF(x, y, w, h), 12);
                using var ice = new SolidBrush(Color.FromArgb(a, 237, 246, 255));
                g.FillPath(ice, path);
                g.DrawPath(edge, path);
            }
            if (Secondary) Card(10, 43, 300, 371, 140 + Alpha * 105 / 255);
            else
            {
                Card(14, 232, 292, 92, Alpha);
                g.DrawLine(edge, 28, 263, 292, 263);
                g.DrawLine(edge, 28, 293, 292, 293);
                Card(14, 333, 292, 29, Alpha);
            }
            g.Restore(state);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) cache?.Dispose();
            base.Dispose(disposing);
        }
    }
    enum TileKind { Normal, Primary, Row, Caption }
    sealed class ActionTile : Button
    {
        readonly string glyph;
        Font? symbols;
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        internal TileKind Kind { get; init; }
        string value = "";
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        internal string Value
        {
            set
            {
                if (this.value == value) return;
                this.value = value;
                AccessibleName = Text + "，" + value;
                Invalidate();
            }
        }
        public ActionTile(string text, string symbol)
        {
            Text = text;
            glyph = symbol;
            Cursor = Cursors.Hand;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            BackColor = Color.Transparent;
            SetStyle(ControlStyles.Opaque, false);
            DoubleBuffered = true;
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) symbols?.Dispose();
            base.Dispose(disposing);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            float scale = DeviceDpi / 96f;
            int D(int n) => (int)Math.Round(n * scale);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            bool main = Kind == TileKind.Primary, caption = Kind == TileKind.Caption;
            int icon = D(main ? 20 : caption ? 12 : 16);
            if (symbols == null || symbols.Size != icon)
            {
                symbols?.Dispose();
                symbols = new Font("Segoe MDL2 Assets", icon, GraphicsUnit.Pixel);
            }
            bool hover = Enabled && ClientRectangle.Contains(PointToClient(MousePosition));
            int alpha = Parent?.Parent is Wallpaper paper && !paper.Secondary ? paper.Alpha : 236;
            using var path = Rounded(new RectangleF(1, 1, Width - 2, Height - 2), D(11));
            if (main || Kind == TileKind.Normal || hover)
            {
                var color = main ? Color.FromArgb(Math.Max(165, alpha), 13, 80, 189) :
                    caption || Kind == TileKind.Row ? Color.FromArgb(50, Color.White) : Color.FromArgb(alpha, 230, 241, 255);
                using var tint = new SolidBrush(hover && main ? Color.FromArgb(222, 14, 96, 218) : hover && !caption && Kind != TileKind.Row ? Color.White : color);
                g.FillPath(tint, path);
                if (!caption && Kind != TileKind.Row) g.DrawPath(Pens.White, path);
            }
            var fg = main || caption ? Color.White : Ink;
            if (!Enabled) fg = main ? Color.LightSteelBlue : Color.SlateGray;
            const TextFormatFlags flags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis;
            void Write(string text, Font f, Color c, int x, int w, TextFormatFlags align = TextFormatFlags.Left) =>
                TextRenderer.DrawText(g, text, f, new Rectangle(x, 0, w, Height), c, flags | align);
            if (Kind == TileKind.Row)
            {
                Write(glyph, symbols, Ink, D(14), D(22));
                Write(Text, Font, Ink, D(44), D(94));
                Write(value, Font, Ink, D(139), Width - D(173), TextFormatFlags.Right);
                Write(glyph == "\uE701" ? "\uE70D" : "\uE76C", symbols, Ink, Width - D(26), D(20));
            }
            else
            {
                int gap = Text == "" ? 0 : D(7);
                int width = TextRenderer.MeasureText(g, Text, Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
                int left = Math.Max(0, (Width - icon - D(3) - gap - width) / 2);
                Write(glyph, symbols, fg, left, icon + D(3), TextFormatFlags.HorizontalCenter);
                if (Text != "") Write(Text, Font, fg, left + icon + D(3) + gap, Width - left - icon - gap - D(4));
            }
            if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(ClientRectangle, -D(4), -D(4)), fg, BackColor);
        }
    }
    sealed class GlassCheck : CheckBox
    {
        public GlassCheck(string text)
        {
            Text = text;
            Cursor = Cursors.Hand;
            BackColor = Color.Transparent;
            FlatStyle = FlatStyle.Flat;
            DoubleBuffered = true;
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            float d = DeviceDpi / 96f, y = (Height - 16 * d) / 2;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var box = Rounded(new RectangleF(d, y, 16*d, 16*d), 4*d);
            using var fill = new SolidBrush(Checked ? Blue : Color.FromArgb(188, Color.White));
            g.FillPath(fill, box);
            using var outline = new Pen(Blue, d);
            g.DrawPath(outline, box);
            if (Checked)
            {
                using var pen = new Pen(Color.White, 2*d);
                g.DrawLines(pen, new PointF[] { new(4*d,y+8*d), new(8*d,y+12*d), new(14*d,y+5*d) });
            }
            TextRenderer.DrawText(g, Text, Font, new Rectangle((int)(23*d),0,Width-(int)(23*d),Height), Ink,
                TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, ClientRectangle);
        }
    }
    sealed class Signal : Control
    {
        internal bool Wifi;
        public Signal()
        {
            SetStyle(ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            DoubleBuffered = true;
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var ink = new SolidBrush(ForeColor);
            if (!Wifi) { g.FillEllipse(ink, 0, 0, Width-1, Height-1); return; }
            g.ScaleTransform(Width/20f, Height/20f);
            using var pen = new Pen(ink, 2.5f);
            foreach (int r in new[] { 6, 11 }) g.DrawArc(pen, 10-r, 16-r, r*2, r*2, 222, 96);
            g.FillEllipse(ink, 8, 14, 4, 4);
        }
    }
}
