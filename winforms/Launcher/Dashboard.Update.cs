namespace Campus;

internal sealed partial class Dashboard
{
    bool updating, checkedOnce, installing;
    readonly Panel download = PagePanel();
    readonly Label downloadTitle = LabelOf("", 13), downloadBytes = LabelOf(""), downloadRate = LabelOf(""), downloadHint = LabelOf("", 9);
    readonly ProgressBar downloadBar = new() { Maximum = 1000 };
    readonly ActionTile cancelDownload = new("取消下载", "\uE711");
    CancellationTokenSource? transfer;

    void BuildDownload()
    {
        Heading(download, "在线更新");
        Place(download, downloadTitle, 26, 69, 268, 36);
        Place(download, downloadBytes, 26, 119, 268, 27);
        Place(download, downloadBar, 26, 155, 268, 12);
        Place(download, downloadRate, 26, 184, 268, 28).ForeColor = Blue;
        Place(download, downloadHint, 26, 223, 268, 79);
        Place(download, cancelDownload, 25, 341, 270, 43).Click += (_, _) =>
        {
            cancelDownload.Enabled = false;
            downloadRate.Text = "正在取消…";
            transfer?.Cancel();
        };
    }

    internal void ShowDownload(Release release, DownloadState state, double speed)
    {
        long bytes = state.Received, size = state.Asset.Size;
        bool done = bytes == size;
        string kind = state.Asset.IsDelta ? "增量包" : "完整包";
        downloadTitle.Text = done ? "正在校验更新包" : $"v{release.Version}  ·  {kind}";
        downloadBar.Value = (int)(1000 * bytes / size);
        downloadBytes.Text = $"{bytes / 1048576.0:F2} / {size / 1048576.0:F2} MiB   ·   {downloadBar.Value / 10.0:F1}%";
        downloadRate.Text = done ? "核对文件大小、SHA-256 和版本号" : speed <= 0 ? "正在等待下载源响应…" :
            speed >= 1048576 ? $"下载速度  {speed / 1048576:F2} MiB/s" : $"下载速度  {speed / 1024:F1} KiB/s";
        var hint = !state.Asset.IsDelta && release.Delta != null ? "增量包不可用，已切换到完整包。" : "下载慢时，可取消后换个网络再试。";
        downloadHint.Text = $"来源：{state.Source}\n{hint}\n取消会保留现有版本和配置。";
        if (!download.Visible && Visible) Navigate(download);
    }

    internal bool ConfirmUpdate(Release release, bool portable)
    {
        using var prompt = new Form
        {
            Text = "发现新版本",
            StartPosition = FormStartPosition.CenterParent,
            Font = new Font("Microsoft YaHei UI", 10),
            ClientSize = new Size(520, 354),
            Padding = new Padding(16),
            MinimizeBox = false,
            MaximizeBox = false,
            FormBorderStyle = FormBorderStyle.FixedDialog
        };
        prompt.SuspendLayout();
        prompt.AutoScaleMode = AutoScaleMode.Dpi;
        prompt.AutoScaleDimensions = new SizeF(96, 96);
        string sizes = release.Delta is { } patch ? $"增量 {patch.Size / 1048576.0:F2} MiB，失败时下载完整包 {release.Size / 1048576.0:F1} MiB" : $"完整包 {release.Size / 1048576.0:F1} MiB";
        var source = release.Mirror == null ? "GitHub" : $"GitHub / 国内备用源：{release.Mirror.IdnHost}";
        var summary = new Label
        {
            Dock = DockStyle.Top,
            Height = 80,
            AutoEllipsis = true,
            Text = $"v{Program.Current}  →  v{release.Version}     Windows x64\n{sizes}\n{source}",
            UseMnemonic = false
        };
        var notes = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            Dock = DockStyle.Fill,
            ScrollBars = ScrollBars.Vertical,
            Text = release.Notes.ReplaceLineEndings()
        };
        var later = Btn("稍后"); later.DialogResult = DialogResult.Cancel;
        var accept = Btn("更新并重启"); accept.DialogResult = DialogResult.OK;
        accept.Enabled = portable;
        var actions = Row(later, accept);
        actions.Dock = DockStyle.Bottom;
        actions.WrapContents = false;
        var hint = new Label
        {
            Dock = DockStyle.Bottom,
            Height = 36,
            TextAlign = ContentAlignment.MiddleLeft,
            Text = accept.Enabled ? "确认后下载并校验，只替换主程序，保留配置和日志。" : "开发目录不执行替换，请使用正式单文件版。"
        };
        prompt.Controls.AddRange([notes, summary, hint, actions]);
        prompt.ActiveControl = later;
        prompt.CancelButton = later;
        prompt.AcceptButton = later;
        prompt.ResumeLayout(true);
        return prompt.ShowDialog(this) == DialogResult.OK;
    }

    async void CheckUpdate(bool automatic)
    {
        if (updating || exiting || busy) return;
        checkedOnce = updating = true;
        update.Enabled = false;
        update.Text = "检查中…";
        bool resume = false;
        var previous = appearance.Visible ? appearance : preferences.Visible ? preferences : journal.Visible ? journal : home;
        try
        {
            var release = await Updates.Latest(life.Token);
            if (exiting) return;
            if (release == null)
            {
                if (!automatic) Messages.Show(this, $"当前版本 v{Program.Current}，没有更新的正式版。", "检查更新");
                return;
            }
            if (automatic) Notify("update", $"发现新版本 v{release.Version}，请在设置中查看更新。");
            if (!Visible || !Enabled || busy) { Report($"发现 v{release.Version}，请点击检查更新。"); return; }
            if (!ConfirmUpdate(release, Updates.Portable) || busy || exiting) return;

            installing = true;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
            transfer = stop;
            cancelDownload.Enabled = true;
            Report("正在下载更新包。");
            var active = new DownloadState(release.Delta ?? release.Full, release.Mirror == null ? "GitHub 官方发布页" : "正在比较下载线路…");
            var shown = active;
            ShowDownload(release, active, 0);
            long last = 0, sample = Environment.TickCount64;
            using var meter = new System.Windows.Forms.Timer { Interval = 1000 };
            meter.Tick += (_, _) =>
            {
                if (stop.IsCancellationRequested || !Visible) return;
                var state = Volatile.Read(ref active);
                long now = Environment.TickCount64, current = state.Received;
                if (shown != state) { last = 0; shown = state; }
                ShowDownload(release, state, (current - last) * 1000.0 / Math.Max(1, now - sample));
                sample = now;
                last = current;
            };
            meter.Start();
            // 下载期间保留校园网守护，在校验通过、准备交接时才暂停。
            await Updates.Stage(release, cfg.FileName, !watching.IsCompleted, state => Volatile.Write(ref active, state), async () =>
            {
                meter.Stop();
                ShowDownload(release, Volatile.Read(ref active), 0);
                downloadTitle.Text = "校验通过，正在重启";
                downloadRate.Text = "正在启动新版本…";
                downloadHint.Text = "正在交接主程序，配置和日志会保留。";
                cancelDownload.Enabled = false;
                resume = !watching.IsCompleted;
                watchStop?.Cancel();
                await watching;
            }, stop.Token);
            exiting = true;
            Close();
        }
        catch (OperationCanceledException) when (transfer?.IsCancellationRequested == true)
        {
            Report("已取消下载，保留当前版本。");
        }
        catch (Exception e)
        {
            if (exiting) return;
            cancelDownload.Enabled = false;
            var message = (installing ? "更新失败，当前版本未替换" : "检查更新失败") + "：" + Messages.Describe(e);
            Report(message);
            if (!automatic || installing) Messages.Show(this, message, "校园网更新");
        }
        finally
        {
            updating = false;
            if (!exiting)
            {
                transfer = null;
                bool restore = installing;
                installing = false;
                if (restore) Navigate(previous);
                update.Text = "检查更新";
                update.Enabled = true;
                if (resume) StartWatch();
            }
        }
    }
}
