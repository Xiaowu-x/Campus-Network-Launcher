namespace Campus;

internal sealed partial class Dashboard
{
    bool updating, checkedOnce, installing;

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
        var summary = new Label
        {
            Dock = DockStyle.Top,
            Height = 60,
            Text = $"v{Program.Current}  →  v{release.Version}     Windows x64 · {release.Size / 1048576.0:F1} MB\nGitHub · {Updates.Repository}"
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
            Controls[0].Enabled = false;
            resume = !watching.IsCompleted;
            watchStop?.Cancel();
            await watching;
            Report("正在下载新版本并验证 SHA-256…");
            var progress = new Progress<int>(n => { if (installing && !exiting) update.Text = n == 100 ? "校验中…" : $"下载 {n}%"; });
            await Updates.Stage(release, cfg.FileName, resume, progress, life.Token);
            exiting = true;
            Close();
        }
        catch (Exception e)
        {
            if (exiting) return;
            var message = (installing ? "更新失败，当前版本未替换" : "检查更新失败") + "：" + Messages.Describe(e);
            Report(message);
            if (!automatic || installing) Messages.Show(this, message, "校园网更新");
        }
        finally
        {
            updating = false;
            if (!exiting)
            {
                if (installing) Controls[0].Enabled = true;
                installing = false;
                update.Text = "检查更新";
                update.Enabled = true;
                if (resume) StartWatch();
            }
        }
    }
}
