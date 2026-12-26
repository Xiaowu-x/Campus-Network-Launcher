using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Campus;

internal sealed partial class Dashboard
{
    readonly Panel appearance = PagePanel();
    readonly ActionTile restoreImage = new("恢复默认", "\uE777");
    string WallpaperFile => cfg.FileName + ".wallpaper.png";

    void BuildAppearance()
    {
        surface.CustomPath = WallpaperFile;
        restoreImage.Enabled = File.Exists(WallpaperFile);
        Heading(appearance, "壁纸与透明度");
        var preview = Place(appearance, new GlassPreview(), 13, 222, 294, 42);
        transparency.Value = Math.Clamp(cfg.Number("ui", "transparency", 28), 5, 45);
        transparency.BackColor = Color.FromArgb(234, 242, 252);
        Place(appearance, transparency, 24, 283, 272, 26);
        void Preview()
        {
            surface.Alpha = (100 - transparency.Value) * 255 / 100;
            // 页面跳转时才刷新其余控件。拖动时只更新一块双缓冲的实景预览。
            preview.Text = $"面板透明度   {transparency.Value}%";
            preview.Invalidate();
        }
        Preview();
        transparency.ValueChanged += (_, _) => Preview();
        transparency.MouseUp += (_, _) => SaveTransparency();
        transparency.KeyUp += (_, _) => SaveTransparency();
        transparency.MouseCaptureChanged += (_, _) => { if (!transparency.Capture) SaveTransparency(); };
        transparency.MouseWheel += (_, _) => SaveTransparency();
        Place(appearance, new ActionTile("选择图片", "\uE8B9"), 21, 315, 135, 35).Click += (_, _) => ChooseWallpaper();
        Place(appearance, restoreImage, 164, 315, 135, 35).Click += (_, _) => ChangeWallpaper(null);
        Place(appearance, new ActionTile("完成", "\uE73E") { Kind = TileKind.Primary }, 21, 359, 278, 40).Click += (_, _) => Navigate(home);
        tips.SetToolTip(restoreImage, "恢复内置壁纸，不改动原图和透明度。");
    }

    void SaveTransparency()
    {
        int value = transparency.Value, saved = Math.Clamp(cfg.Number("ui", "transparency", 28), 5, 45);
        if (value == saved || exiting) return;
        // 外观设置不触发网络配置重载，也不禁用整个窗口。
        try { cfg.Edit(s => s.Put("ui", "transparency", value.ToString())); }
        catch (Exception e)
        {
            transparency.Value = saved;
            Messages.Show(this, "透明度未保存：" + Messages.Describe(e));
        }
    }

    void ChooseWallpaper()
    {
        using var picker = new OpenFileDialog
        {
            Title = "选择静态壁纸（居中裁剪，仅保存到本机）",
            Filter = "图片文件|*.jpg;*.jpeg;*.png;*.bmp",
            RestoreDirectory = true,
            CheckFileExists = true
        };
        if (picker.ShowDialog(this) == DialogResult.OK) ChangeWallpaper(picker.FileName);
    }

    void ChangeWallpaper(string? path)
    {
        try { SetWallpaper(path); }
        catch (Exception e) when (ImageError(e))
        {
            Messages.Show(this, "壁纸未更改。请检查图片格式、大小和目录写入权限。支持 JPG、PNG 和 BMP，最大 32 MB、4800 万像素。", "壁纸设置");
        }
    }

    internal void SetWallpaper(string? path)
    {
        string file = WallpaperFile;
        if (path == null) File.Delete(file);
        else
        {
            if (string.Equals(Path.GetFullPath(path), file, StringComparison.OrdinalIgnoreCase)) return;
            using var image = LoadPicture(path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            string tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                // 仅保存适配窗口的像素副本，不保存来源路径、EXIF 或原始大图。
                image.Save(tmp, ImageFormat.Png);
                File.Move(tmp, file, true);
            }
            finally { File.Delete(tmp); }
        }
        restoreImage.Enabled = path != null;
        surface.Reload();
    }

    static bool ImageError(Exception e) => e is IOException or UnauthorizedAccessException or InvalidDataException
        or ArgumentException or ExternalException or OutOfMemoryException;

    static Bitmap LoadPicture(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length is <= 0 or > 32 * 1024 * 1024) throw new InvalidDataException("图片大小超出限制。");
        using var image = Image.FromStream(stream);
        if ((long)image.Width * image.Height > 48_000_000 ||
            !(image.RawFormat.Equals(ImageFormat.Png) || image.RawFormat.Equals(ImageFormat.Jpeg) || image.RawFormat.Equals(ImageFormat.Bmp)))
            throw new InvalidDataException("图片格式或尺寸不支持。");
        if (image.PropertyIdList.Contains(0x112) && image.GetPropertyItem(0x112)?.Value is { Length: >= 2 } tag)
        {
            var orientation = BitConverter.ToUInt16(tag);
            image.RotateFlip(orientation switch
            {
                2 => RotateFlipType.RotateNoneFlipX, 3 => RotateFlipType.Rotate180FlipNone, 4 => RotateFlipType.Rotate180FlipX,
                5 => RotateFlipType.Rotate90FlipX, 6 => RotateFlipType.Rotate90FlipNone, 7 => RotateFlipType.Rotate270FlipX,
                8 => RotateFlipType.Rotate270FlipNone, _ => RotateFlipType.RotateNoneFlipNone
            });
        }
        var output = new Bitmap(960, 1278, PixelFormat.Format24bppRgb);
        try
        {
            using var g = Graphics.FromImage(output);
            g.Clear(Ink);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            float scale = Math.Min(image.Width / 960f, image.Height / 1278f);
            float w = 960 * scale, h = 1278 * scale;
            g.DrawImage(image, new Rectangle(0, 0, 960, 1278), (image.Width-w)/2, (image.Height-h)/2, w, h, GraphicsUnit.Pixel);
            return output;
        }
        catch { output.Dispose(); throw; }
    }

    static Bitmap RenderWallpaper(string? path, Size size)
    {
        var frame = new Bitmap(size.Width, size.Height);
        using var g = Graphics.FromImage(frame);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        if (path != null && File.Exists(path))
        {
            try
            {
                using var file = File.OpenRead(path);
                using var custom = Image.FromStream(file);
                if (custom.Width != 960 || custom.Height != 1278) throw new InvalidDataException();
                g.DrawImage(custom, new Rectangle(Point.Empty, size));
                // 浅色照片上仍要看清白色标题和联网状态。
                int height = Math.Max(1, size.Height / 2);
                using var shade = new LinearGradientBrush(new Point(0, 0), new Point(0, height), Color.FromArgb(153, Ink), Color.FromArgb(0, Ink));
                g.FillRectangle(shade, 0, 0, size.Width, height);
                return frame;
            }
            catch (Exception e) when (ImageError(e)) { Program.Log("自定义壁纸不可用，已显示默认壁纸。"); }
        }
        using var source = typeof(Dashboard).Assembly.GetManifestResourceStream("Campus.Portrait.jpg")!;
        using var image = Image.FromStream(source);
        int width = Math.Max(size.Width, image.Width * size.Height / image.Height);
        g.DrawImage(image, size.Width - width, 0, width, size.Height);
        return frame;
    }

    sealed class GlassPreview : Control
    {
        public GlassPreview()
        {
            SetStyle(ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            DoubleBuffered = true;
            TabStop = false;
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            if (Parent?.Parent is not Wallpaper paper) return;
            float d = DeviceDpi / 96f;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var shape = Rounded(new RectangleF(1, 1, Width - 2, Height - 2), 10 * d);
            using var fill = new SolidBrush(Color.FromArgb(paper.Alpha, 237, 246, 255));
            e.Graphics.FillPath(fill, shape);
            e.Graphics.DrawPath(Pens.White, shape);
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, Ink, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }
    }
}
