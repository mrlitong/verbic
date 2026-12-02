using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal static class UpdateHost
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length != 8) return 2;
        string msi = args[0], hash = args[1], app = args[2], lockPath = args[3];
        bool quiet = args[5] == "tray";
        using (var gate = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        using (var package = File.Open(msi, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var sha = SHA256.Create())
        using (var parent = Process.GetProcessById(int.Parse(args[4])))
        using (var progress = quiet ? null : new UpdateWindow(args[6], args[7] == "dark"))
        {
            if (progress != null) { progress.Show(); Application.DoEvents(); }
            if (!String.Equals(BitConverter.ToString(sha.ComputeHash(package)).Replace("-", ""), hash, StringComparison.OrdinalIgnoreCase)) return 3;
            Console.WriteLine("READY"); Console.Out.Flush();
            if (Console.ReadLine() != "APPLY") return 4;
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (!parent.WaitForExit(80)) { Application.DoEvents(); if (DateTime.UtcNow > deadline) return 5; }
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
                "/i \"" + msi + "\" /qn /norestart MSIRESTARTMANAGERCONTROL=Disable") { UseShellExecute = false };
            using (var installer = Process.Start(info))
                while (!installer.WaitForExit(20)) Application.DoEvents();
        }
        // Windows Installer rolled back an unsuccessful transaction. Reopen the available version.
        Process.Start(new ProcessStartInfo(app, quiet ? "--tray" : "") { UseShellExecute = false });
        return 0;
    }
}

internal sealed class UpdateWindow : Form
{
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    readonly Timer timer = new Timer { Interval = 20 };
    readonly Stopwatch elapsed = Stopwatch.StartNew();
    readonly Color track, accent;
    readonly Image brand;
    readonly Font messageFont;
    readonly string message;
    readonly bool dark;

    public UpdateWindow(string message, bool dark)
    {
        this.message = message;
        this.dark = dark;
        Text = "琢言";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ClientSize = new Size(354, 98);
        DoubleBuffered = true;
        BackColor = dark ? Color.FromArgb(16, 19, 24) : Color.FromArgb(248, 250, 252);
        ForeColor = dark ? Color.FromArgb(248, 250, 252) : Color.FromArgb(15, 23, 42);
        track = dark ? Color.FromArgb(38, 45, 58) : Color.FromArgb(219, 228, 232);
        accent = dark ? Color.FromArgb(20, 184, 166) : Color.FromArgb(15, 118, 110);
        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Verbic.Brand"))
        using (var source = Image.FromStream(stream)) brand = new Bitmap(source);
        messageFont = new Font(message.Contains("琢言") ? "Microsoft YaHei UI" : "Segoe UI", 12, FontStyle.Bold);
        AccessibleName = message;
        timer.Tick += delegate { Invalidate(new Rectangle(88, 58, 246, 15)); };
        timer.Start();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int useDark = dark ? 1 : 0;
        DwmSetWindowAttribute(Handle, 20, ref useDark, sizeof(int));
    }
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
        base.OnFormClosing(e);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.DrawImage(brand, new Rectangle(22, 23, 52, 52));
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using (var ink = new SolidBrush(ForeColor))
        using (var format = new StringFormat { LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            g.DrawString(message, messageFont, ink, new RectangleF(88, 24, 246, 27), format);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        const int left = 92, right = 329, y = 64, segment = 64;
        float phase = (float)((1 - Math.Cos(elapsed.Elapsed.TotalSeconds * Math.PI)) / 2);
        using (var line = new Pen(track, 5))
        {
            line.StartCap = line.EndCap = LineCap.Round;
            g.DrawLine(line, left, y, right, y);
            line.Color = accent;
            float x = left + (right - left - segment) * phase;
            g.DrawLine(line, x, y, x + segment, y);
        }
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing) { timer.Dispose(); messageFont.Dispose(); brand.Dispose(); }
        base.Dispose(disposing);
    }
}
