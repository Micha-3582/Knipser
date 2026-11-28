using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;

namespace Knipser;

public partial class App : Application
{
    Mutex? mutex;
    Forms.NotifyIcon? tray;
    HwndSource? hotkeyWindow;
    readonly Dictionary<int, Action> hotkeys = new();
    bool busy;
    public Settings Settings { get; private set; } = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Length > 0 && (e.Args[0] == "--menu-on" || e.Args[0] == "--menu-off"))
        { Shutdown(ShellMenu.Apply(e.Args[0] == "--menu-on")); return; }
        mutex = new Mutex(true, "Knipser.SingleInstance", out bool created);
        var fileArg = e.Args.FirstOrDefault(File.Exists);
        if (!created)
        {
            // Läuft schon: Datei an die laufende Instanz weiterreichen
            if (fileArg != null) SendToRunning(fileArg);
            Shutdown(); return;
        }
        StartPipeServer();

        Settings = Settings.Load();
        BuildTray();

        var p = new HwndSourceParameters("KnipserHotkeys") { ParentWindow = new IntPtr(-3), Width = 0, Height = 0 };
        hotkeyWindow = new HwndSource(p);
        hotkeyWindow.AddHook(WndProc);
        if (Settings.CheckUpdates) SilentUpdateCheck();
        var failed = RegisterAll();
        if (failed.Count > 0)
            tray!.ShowBalloonTip(5000, "Knipser",
                "Tastenkürzel belegt (läuft evtl. noch ein anderes Screenshot-Programm?): " + string.Join(", ", failed),
                Forms.ToolTipIcon.Warning);
        if (fileArg != null) Dispatcher.BeginInvoke(() => OpenFile(fileArg));
        ApplyQuickBar();
    }

    // ---------- Schnellzugriffsleiste am oberen Bildschirmrand ----------
    QuickBar? quickBar;

    /// <summary>Erzeugt/entfernt die Schnellzugriffsleiste je nach Einstellung.</summary>
    public void ApplyQuickBar()
    {
        if (Settings.QuickBar && quickBar == null)
        {
            quickBar = new QuickBar(new List<(string, Func<System.Windows.UIElement>, Action)?>
            {
                ("Bereich", QuickBar.IcRegion, CaptureRegion),
                ("Fenster", QuickBar.IcWindow, () => CaptureWindow(true)),
                ("Vollbild", QuickBar.IcFull, CaptureFullscreen),
                ("Scrollen", QuickBar.IcScroll, CaptureScroll),
                ("Freihand", QuickBar.IcFree, CaptureFreehand),
                ("Overlay", QuickBar.IcOverlay, ToggleOverlay),
                null,
                ("Pipette", QuickBar.IcPicker, () => PixelTool(PixelMode.Picker)),
                ("Lupe", QuickBar.IcLoupe, () => PixelTool(PixelMode.Magnifier)),
                ("Lineal", QuickBar.IcRuler, () => PixelTool(PixelMode.Ruler)),
                null,
                ("Einstellungen", QuickBar.IcGear, () => { ShowSettings(); quickBar?.Resume(); }),
            }, Settings.QuickBarOffset, Settings.QuickBarScreen, (o, sc) => { Settings.QuickBarOffset = o; Settings.QuickBarScreen = sc; Settings.Save(); });
            quickBar.Show();
        }
        else if (!Settings.QuickBar && quickBar != null)
        {
            quickBar.Close(); quickBar = null;
        }
    }

    const string PipeName = "Knipser.OpenFile";

    static void SendToRunning(string path)
    {
        try
        {
            using var c = new System.IO.Pipes.NamedPipeClientStream(".", PipeName, System.IO.Pipes.PipeDirection.Out);
            c.Connect(3000);
            using var w = new StreamWriter(c, new System.Text.UTF8Encoding(false));
            w.Write(path);
        }
        catch { }
    }

    void StartPipeServer()
    {
        var t = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    using var s = new System.IO.Pipes.NamedPipeServerStream(PipeName, System.IO.Pipes.PipeDirection.In);
                    s.WaitForConnection();
                    using var r = new StreamReader(s, System.Text.Encoding.UTF8);
                    var path = r.ReadToEnd();
                    if (File.Exists(path)) Dispatcher.BeginInvoke(() => OpenFile(path));
                }
                catch { Thread.Sleep(500); }
            }
        }) { IsBackground = true };
        t.Start();
    }

    /// <summary>Öffnet eine Bilddatei (Kontextmenü „Mit Knipser bearbeiten“) im Editor.</summary>
    void OpenFile(string path)
    {
        try
        {
            BitmapSource bmp;
            if (Path.GetExtension(path).Equals(".webp", StringComparison.OrdinalIgnoreCase))
            {
                using var sk = SkiaSharp.SKBitmap.Decode(path);
                using var img = SkiaSharp.SKImage.FromBitmap(sk);
                using var data = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
                var ms = new MemoryStream(data.ToArray());
                var bi = new BitmapImage();
                bi.BeginInit(); bi.CacheOption = BitmapCacheOption.OnLoad; bi.StreamSource = ms; bi.EndInit(); bi.Freeze();
                bmp = bi;
            }
            else
            {
                var bi = new BitmapImage();
                bi.BeginInit(); bi.CacheOption = BitmapCacheOption.OnLoad; bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bi.UriSource = new Uri(path); bi.EndInit(); bi.Freeze();
                bmp = bi;
            }
            OpenEditor(bmp);
        }
        catch (Exception ex)
        {
            tray?.ShowBalloonTip(4000, "Knipser", "Bild konnte nicht geöffnet werden: " + ex.Message, Forms.ToolTipIcon.Error);
        }
    }

    /// <summary>Registriert alle Tastenkürzel neu (auch nach Änderung in den Einstellungen). Liefert die nicht registrierbaren.</summary>
    public List<string> RegisterAll()
    {
        foreach (var id in hotkeys.Keys) Native.UnregisterHotKey(hotkeyWindow!.Handle, id);
        hotkeys.Clear();
        var failed = new List<string>();
        Register(1, Settings.HotkeyRegion, CaptureRegion, failed);
        Register(2, Settings.HotkeyFullscreen, CaptureFullscreen, failed);
        Register(3, Settings.HotkeyWindow, () => CaptureWindow(), failed);
        Register(4, Settings.HotkeyScroll, CaptureScroll, failed);
        Register(5, Settings.HotkeyPicker, () => PixelTool(PixelMode.Picker), failed);
        Register(6, Settings.HotkeyMagnifier, () => PixelTool(PixelMode.Magnifier), failed);
        Register(7, Settings.HotkeyRuler, () => PixelTool(PixelMode.Ruler), failed);
        Register(8, Settings.HotkeyFixed, CaptureFixed, failed);
        Register(9, Settings.HotkeyRepeat, CaptureRepeat, failed);
        Register(10, Settings.HotkeyFreehand, CaptureFreehand, failed);
        Register(11, Settings.HotkeyOverlay, ToggleOverlay, failed);
        return failed;
    }

    // ---------- Updates ----------
    Forms.ToolStripMenuItem? updateItem;
    public Updater.Info? PendingUpdate { get; private set; }

    /// <summary>Sucht nach einer neuen Version. Wirft bei Netzwerkfehlern.</summary>
    public async System.Threading.Tasks.Task<Updater.Info?> CheckForUpdate()
    {
        var info = await Updater.CheckAsync();
        PendingUpdate = info;
        if (updateItem != null)
        {
            updateItem.Visible = info != null;
            if (info != null) updateItem.Text = $"Update auf {info.Tag} installieren";
        }
        return info;
    }

    /// <summary>Lädt die neue Version und startet Knipser neu. Wirft bei Fehlern.</summary>
    public async System.Threading.Tasks.Task InstallUpdate(Updater.Info info)
    {
        await Updater.PrepareInstallAsync(info);
        Quit();
    }

    async void InstallFromTray()
    {
        if (PendingUpdate == null) return;
        try { await InstallUpdate(PendingUpdate); }
        catch (Exception ex) { tray?.ShowBalloonTip(4000, "Knipser", "Update fehlgeschlagen: " + ex.Message, Forms.ToolTipIcon.Error); }
    }

    async void SilentUpdateCheck()
    {
        await System.Threading.Tasks.Task.Delay(8000);
        try { await CheckForUpdate(); } catch { }   // offline o. Ä.: still ignorieren
    }

    SettingsWindow? settingsWin;

    public void ShowSettings()
    {
        if (settingsWin != null) { settingsWin.Activate(); return; }
        settingsWin = new SettingsWindow(Settings, this);
        settingsWin.Closed += (_, _) => settingsWin = null;
        settingsWin.Show();
        settingsWin.Activate();
    }

    void Register(int id, string text, Action action, List<string> failed)
    {
        if (string.IsNullOrWhiteSpace(text)) return;   // leer = nicht belegt
        if (!TryParse(text, out uint mod, out uint vk) ||
            !Native.RegisterHotKey(hotkeyWindow!.Handle, id, mod | Native.MOD_NOREPEAT, vk))
        { failed.Add(text); return; }
        hotkeys[id] = action;
    }

    static bool TryParse(string text, out uint mod, out uint vk)
    {
        mod = 0; vk = 0;
        var parts = text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        foreach (var m in parts[..^1])
        {
            switch (m.ToLowerInvariant())
            {
                case "ctrl": case "strg": mod |= Native.MOD_CONTROL; break;
                case "alt": mod |= Native.MOD_ALT; break;
                case "shift": mod |= Native.MOD_SHIFT; break;
                default: return false;
            }
        }
        if (!Enum.TryParse<Forms.Keys>(parts[^1], true, out var key)) return false;
        vk = (uint)key;
        return true;
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_HOTKEY && hotkeys.TryGetValue(wParam.ToInt32(), out var action))
        {
            handled = true;
            Dispatcher.BeginInvoke(action);
        }
        return IntPtr.Zero;
    }

    void BuildTray()
    {
        var menu = new Forms.ContextMenuStrip();
        updateItem = new Forms.ToolStripMenuItem("Update installieren") { Visible = false, Font = new Font(menu.Font, System.Drawing.FontStyle.Bold) };
        updateItem.Click += (_, _) => InstallFromTray();
        menu.Items.Add(updateItem);
        menu.Items.Add("Bereich aufnehmen", null, (_, _) => CaptureRegion());
        menu.Items.Add("Vollbild aufnehmen", null, (_, _) => CaptureFullscreen());
        menu.Items.Add("Fenster unter Mauszeiger", null, (_, _) => CaptureWindow());
        menu.Items.Add("Fester Bereich", null, (_, _) => CaptureFixed());
        menu.Items.Add("Freihand-Auswahl", null, (_, _) => CaptureFreehand());
        menu.Items.Add("Letzten Bereich wiederholen", null, (_, _) => CaptureRepeat());
        menu.Items.Add("Scrollende Aufnahme", null, (_, _) => CaptureScroll());
        menu.Items.Add("Overlay: auf den Bildschirm zeichnen", null, (_, _) => ToggleOverlay());
        menu.Items.Add("Farbpipette", null, (_, _) => PixelTool(PixelMode.Picker));
        menu.Items.Add("Lupe", null, (_, _) => PixelTool(PixelMode.Magnifier));
        menu.Items.Add("Messen (Lineal)", null, (_, _) => PixelTool(PixelMode.Ruler));
        menu.Items.Add("Bild aus Zwischenablage öffnen", null, (_, _) => OpenClipboard());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Einstellungen…", null, (_, _) => ShowSettings());
        menu.Items.Add("Speicherordner öffnen", null, (_, _) =>
        {
            Directory.CreateDirectory(Settings.SaveFolder);
            Process.Start("explorer.exe", Settings.SaveFolder);
        });
        menu.Items.Add("Einstellungsdatei öffnen", null, (_, _) =>
        {
            var f = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Knipser", "settings.json");
            Process.Start(new ProcessStartInfo(f) { UseShellExecute = true });
        });
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Beenden", null, (_, _) => Quit());

        tray = new Forms.NotifyIcon { Icon = MakeIcon(), Text = "Knipser", Visible = true, ContextMenuStrip = menu };
        tray.MouseDoubleClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) CaptureRegion(); };
    }

    /// <summary>Fenster-Symbol (Editor, Einstellungen).</summary>
    public static System.Windows.Media.ImageSource WindowIcon { get; } =
        BitmapFrame.Create(new Uri("pack://application:,,,/Knipser.ico"));

    static Icon MakeIcon()
    {
        try
        {
            var sr = GetResourceStream(new Uri("pack://application:,,,/Knipser.ico"));
            if (sr != null) return new Icon(sr.Stream, Forms.SystemInformation.SmallIconSize);
        }
        catch { }
        return MakeFallbackIcon();
    }

    static Icon MakeFallbackIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var bg = new SolidBrush(Color.FromArgb(30, 136, 229));
            g.FillEllipse(bg, 0, 0, 31, 31);
            using var pen = new Pen(Color.White, 2.5f);
            g.DrawLine(pen, 8, 14, 8, 8); g.DrawLine(pen, 8, 8, 14, 8);
            g.DrawLine(pen, 24, 14, 24, 8); g.DrawLine(pen, 24, 8, 18, 8);
            g.DrawLine(pen, 8, 18, 8, 24); g.DrawLine(pen, 8, 24, 14, 24);
            g.DrawLine(pen, 24, 18, 24, 24); g.DrawLine(pen, 24, 24, 18, 24);
        }
        var h = bmp.GetHicon();
        var icon = (Icon)Icon.FromHandle(h).Clone();
        Native.DestroyIcon(h);
        return icon;
    }

    void Quit()
    {
        tray!.Visible = false;
        tray.Dispose();
        if (hotkeyWindow != null)
            foreach (var id in hotkeys.Keys) Native.UnregisterHotKey(hotkeyWindow.Handle, id);
        hotkeyWindow?.Dispose();
        Shutdown();
    }

    /// <summary>Wartezeit vor der Aufnahme mit kleiner Zähler-Anzeige (wird vor dem Foto wieder geschlossen).</summary>
    readonly List<Window> hiddenEditors = new();

    /// <summary>Offene Editor-Fenster kurz ausblenden, damit sie nicht mit fotografiert werden.</summary>
    async System.Threading.Tasks.Task HideEditors()
    {
        if (!Settings.HideEditorOnCapture) return;
        foreach (var w in Windows)
            if (w is EditorWindow ew && ew.IsVisible) { hiddenEditors.Add(ew); }
        foreach (var w in hiddenEditors) w.Hide();
        if (hiddenEditors.Count > 0) await System.Threading.Tasks.Task.Delay(220);
    }

    void RestoreEditors()
    {
        foreach (var w in hiddenEditors) { w.ShowActivated = false; w.Show(); w.ShowActivated = true; }
        hiddenEditors.Clear();
        quickBar?.Resume();
    }

    async System.Threading.Tasks.Task Delay()
    {
        int sec = Math.Clamp(Settings.CaptureDelay, 0, 30);
        if (sec <= 0) { await HideEditors(); return; }
        var w = new Countdown();
        w.Show();
        try { for (int i = sec; i > 0; i--) { w.Set(i); await System.Threading.Tasks.Task.Delay(1000); } }
        finally { w.Close(); }
        await System.Threading.Tasks.Task.Delay(150);   // Fenster ist sicher weg
        await HideEditors();
    }

    async void CaptureRegion()
    {
        if (busy) return;
        busy = true;
        try
        {
            await Delay();
            var vs = Capture.VirtualScreen;
            var shot = Capture.Grab(vs, Settings.IncludeCursor);
            var ov = new SelectionOverlay(shot, vs, null, false, Settings.DimOutside);
            ov.ShowDialog();
            if (ov.Result is Int32Rect r)
            {
                lastRegion = new Rectangle(vs.X + r.X, vs.Y + r.Y, r.Width, r.Height);
                var crop = new CroppedBitmap(shot, r);
                crop.Freeze();
                Finish(crop);
            }
        }
        finally { busy = false; RestoreEditors(); }
    }

    Rectangle? lastRegion;

    async void CaptureFixed()
    {
        if (busy) return;
        busy = true;
        try
        {
            await Delay();
            var vs = Capture.VirtualScreen;
            var shot = Capture.Grab(vs, Settings.IncludeCursor);
            var ov = new SelectionOverlay(shot, vs, new System.Windows.Size(Math.Max(10, Settings.FixedWidth), Math.Max(10, Settings.FixedHeight)), false, Settings.DimOutside);
            ov.ShowDialog();
            if (ov.Result is Int32Rect r)
            {
                lastRegion = new Rectangle(vs.X + r.X, vs.Y + r.Y, r.Width, r.Height);
                var crop = new CroppedBitmap(shot, r);
                crop.Freeze();
                Finish(crop);
            }
        }
        finally { busy = false; RestoreEditors(); }
    }

    async void CaptureRepeat()
    {
        if (busy) return;
        if (lastRegion is not Rectangle rect)
        {
            tray?.ShowBalloonTip(2500, "Knipser", "Es wurde noch kein Bereich aufgenommen.", Forms.ToolTipIcon.Info);
            return;
        }
        busy = true;
        try { await Delay(); Finish(Capture.Grab(rect, Settings.IncludeCursor)); }
        finally { busy = false; RestoreEditors(); }
    }

    async void CaptureFreehand()
    {
        if (busy) return;
        busy = true;
        try
        {
            await Delay();
            var vs = Capture.VirtualScreen;
            var shot = Capture.Grab(vs, Settings.IncludeCursor);
            var ov = new SelectionOverlay(shot, vs, null, true, Settings.DimOutside);
            ov.ShowDialog();
            if (ov.Result is Int32Rect r && ov.FreePoints is { } pts)
            {
                var crop = new CroppedBitmap(shot, r);
                var geo = new System.Windows.Media.StreamGeometry();
                using (var c = geo.Open())
                {
                    c.BeginFigure(new System.Windows.Point(pts[0].X - r.X, pts[0].Y - r.Y), true, true);
                    for (int i = 1; i < pts.Count; i++) c.LineTo(new System.Windows.Point(pts[i].X - r.X, pts[i].Y - r.Y), true, false);
                }
                geo.Freeze();
                var dv = new System.Windows.Media.DrawingVisual();
                using (var dc = dv.RenderOpen())
                {
                    // Außerhalb der Auswahl bleibt das Bild immer transparent; der Editor zeigt je nach Format Schachbrett (PNG/WebP) oder Weiß (JPG)
                    dc.PushClip(geo);
                    dc.DrawImage(crop, new System.Windows.Rect(0, 0, r.Width, r.Height));
                    dc.Pop();
                }
                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(r.Width, r.Height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                rtb.Render(dv);
                rtb.Freeze();
                Finish(rtb);
            }
        }
        finally { busy = false; RestoreEditors(); }
    }

    /// <summary>Farbwert (#RRGGBB) im eingestellten Format.</summary>
    string FormatColor(string hex)
    {
        try
        {
            int r = Convert.ToInt32(hex.Substring(1, 2), 16), g = Convert.ToInt32(hex.Substring(3, 2), 16), b = Convert.ToInt32(hex.Substring(5, 2), 16);
            return Settings.ColorFormat switch
            {
                "rgb" => $"rgb({r}, {g}, {b})",
                "cpp" => $"0x{r:X2}{g:X2}{b:X2}",
                _ => hex,
            };
        }
        catch { return hex; }
    }

    void PixelTool(PixelMode mode)
    {
        if (busy) return;
        busy = true;
        try
        {
            var vs = Capture.VirtualScreen;
            var ov = new PixelOverlay(Capture.Grab(vs), vs, mode);
            ov.ShowDialog();
            if (ov.Result is string hex)
            {
                var txt = FormatColor(hex);
                try { Clipboard.SetText(txt); } catch { }
                tray?.ShowBalloonTip(1500, "Knipser", $"Farbe {txt} in die Zwischenablage kopiert.", Forms.ToolTipIcon.Info);
            }
        }
        finally { busy = false; RestoreEditors(); }
    }

    LiveOverlay? overlay;

    /// <summary>Overlay-Modus öffnen bzw. (bei erneutem Aufruf) schließen. Andere Aufnahmen bleiben währenddessen möglich.</summary>
    void ToggleOverlay()
    {
        if (overlay != null) { overlay.Close(); return; }
        if (busy) return;
        var w = new LiveOverlay(Settings);
        w.Closed += (_, _) => { overlay = null; quickBar?.Resume(); };
        w.Done += msg => tray?.ShowBalloonTip(1500, "Knipser", msg, Forms.ToolTipIcon.Info);
        w.Edit += OpenEditor;
        overlay = w;
        w.Show();
    }

    async void CaptureScroll()
    {
        if (busy) return;
        busy = true;
        try
        {
            await Delay();
            var vs = Capture.VirtualScreen;
            var shot = Capture.Grab(vs);
            var ov = new SelectionOverlay(shot, vs, null, false, Settings.DimOutside);
            ov.ShowDialog();
            if (ov.Result is not Int32Rect r) return;
            await System.Threading.Tasks.Task.Delay(250);   // Overlay ist weg
            var rect = new Rectangle(vs.X + r.X, vs.Y + r.Y, r.Width, r.Height);
            var frame = new RegionFrame(rect);
            frame.Show();
            System.Windows.Media.Imaging.BitmapSource? result;
            ScrollCapture.WheelDelay = Math.Clamp(Settings.ScrollDelayMs, 100, 2000);
            try { result = await ScrollCapture.Run(rect); }
            finally { frame.Close(); }
            if (result != null) Finish(result);
        }
        catch (Exception ex)
        {
            tray?.ShowBalloonTip(4000, "Knipser", "Scroll-Aufnahme fehlgeschlagen: " + ex.Message, Forms.ToolTipIcon.Error);
        }
        finally { busy = false; RestoreEditors(); }
    }

    async void CaptureFullscreen()
    {
        if (busy) return;
        busy = true;
        try { await Delay(); Finish(Capture.Grab(Capture.VirtualScreen, Settings.IncludeCursor)); }
        finally { busy = false; RestoreEditors(); }
    }

    /// <summary>Fenster fotografieren. Aus der Schnellleiste (activeWindow): das zuletzt aktive Fenster; sonst das unter dem Mauszeiger.</summary>
    async void CaptureWindow(bool activeWindow = false)
    {
        if (busy) return;
        busy = true;
        try
        {
            var active = activeWindow ? Capture.ActiveWindow() : IntPtr.Zero;
            await Delay();
            var r = (active != IntPtr.Zero ? Capture.WindowRect(active) : null) ?? Capture.WindowUnderCursor();
            if (r is Rectangle rect) Finish(Capture.Grab(rect, Settings.IncludeCursor));
        }
        finally { busy = false; RestoreEditors(); }
    }

    void OpenClipboard()
    {
        if (Clipboard.ContainsImage() && Clipboard.GetImage() is BitmapSource bmp)
            OpenEditor(bmp);
    }

    void Finish(BitmapSource bmp)
    {
        RestoreEditors();
        if (Settings.CopyToClipboard)
        {
            try { Clipboard.SetImage(Settings.ImageFormat.Equals("jpg", StringComparison.OrdinalIgnoreCase) ? EditorWindow.FlattenOnWhite(bmp) : bmp); } catch { }
        }
        if (Settings.OpenEditor) OpenEditor(bmp);
        else tray?.ShowBalloonTip(1500, "Knipser", "In die Zwischenablage kopiert.", Forms.ToolTipIcon.Info);
    }

    void OpenEditor(BitmapSource bmp)
    {
        var w = new EditorWindow(bmp, Settings);
        w.Show();
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
        w.Topmost = true;   // Trick, damit das Fenster sicher nach vorn kommt
        w.Activate();
        w.Topmost = false;
        w.Focus();
    }
}
