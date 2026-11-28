using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;
using Path = System.Windows.Shapes.Path;

namespace Knipser;

/// <summary>
/// Overlay-Modus: Bereich auf dem laufenden Bildschirm wählen und direkt hineinzeichnen. Der Bildschirm läuft darunter weiter.
/// Die Zeichenfläche ist ein durchsichtiges Fenster über einem Monitor, die Werkzeugleisten sind eigene Fenster darüber
/// (so bleiben sie auch bedienbar, wenn die Klicks durch die Zeichenfläche durchgereicht werden).
/// </summary>
internal class LiveOverlay : Window
{
    enum Mode { Pen, Line, Arrow, Rect, Ellipse, Marker, Text }

    static readonly Brush Ink = new SolidColorBrush(Color.FromRgb(0xEE, 0xEE, 0xEE));
    static readonly Brush Accent = new SolidColorBrush(Color.FromRgb(0x42, 0xA5, 0xF5));
    static readonly Brush PanelBg = new SolidColorBrush(Color.FromRgb(0x23, 0x23, 0x23));
    static readonly Brush PanelEdge = new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55));
    static readonly string[] Colors_ =
    {
        "#FF0000", "#FF7A00", "#FFE600", "#00E640", "#00D5FF", "#0066FF",
        "#B300FF", "#FF00A8", "#000000", "#FFFFFF", "#9E9E9E", "#795548",
    };
    static readonly double[] Widths = { 2, 4, 7, 12 };

    // Einstellungen bleiben für die laufende Sitzung erhalten
    static Color lastColor = Color.FromRgb(0xFF, 0, 0);
    static double lastWidth = 4;
    static Mode lastMode = Mode.Pen;

    readonly Settings settings;
    readonly Drawing.Rectangle mon;          // Monitor in Pixeln
    double scale = 1;                         // Pixel je WPF-Einheit auf diesem Monitor

    readonly Canvas root = new();
    readonly Path dim = new() { Fill = new SolidColorBrush(Color.FromArgb(0x70, 0, 0, 0)) };
    // Fast durchsichtiger Hintergrund, damit die Fläche Mausklicks annimmt (ganz durchsichtige Pixel lässt Windows durch)
    static readonly Brush Catch = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
    readonly Canvas art = new() { Background = Catch };
    readonly Rectangle frame = new() { Stroke = Brushes.White, StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 4, 3 }, IsHitTestVisible = false };
    readonly Rectangle frameShadow = new() { Stroke = Brushes.Black, StrokeThickness = 1, IsHitTestVisible = false };
    readonly Border sizeLabel = new() { Background = new SolidColorBrush(Color.FromArgb(0xE0, 0x20, 0x20, 0x20)), CornerRadius = new CornerRadius(4), Padding = new Thickness(7, 2, 7, 2), Cursor = Cursors.SizeAll, ToolTip = "Ziehen, um den Bereich zu verschieben" };
    readonly TextBlock sizeText = new() { Foreground = Brushes.White, FontSize = 12 };
    readonly Border hint = new() { Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x20, 0x20, 0x20)), CornerRadius = new CornerRadius(6), Padding = new Thickness(14, 8, 14, 8), IsHitTestVisible = false };
    readonly Rectangle[] handles = new Rectangle[8];

    Rect region;
    bool chosen;                 // Bereich steht fest
    bool through;                // Klicks gehen durch (Bildschirm bedienen)
    Point? selStart;
    int dragHandle = -1;         // 0..7 Anfasser, 8 = verschieben
    Point dragFrom; Rect dragRegion;

    Shape? cur; Point p0;
    TextBox? editBox;
    readonly List<UIElement> items = new();

    Window? toolBar, actionBar, flyout;
    readonly Dictionary<Mode, Border> modeButtons = new();
    Border? throughButton;
    Border? colorSwatch;
    Ellipse? widthDot;

    public LiveOverlay(Settings settings)
    {
        this.settings = settings;
        var p = Forms.Cursor.Position;
        mon = Forms.Screen.FromPoint(p).Bounds;

        Title = "Knipser Overlay";
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize; ShowInTaskbar = false; Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = mon.X; Top = mon.Y; Width = 200; Height = 200;
        Cursor = Cursors.Cross;

        sizeLabel.Child = sizeText;
        hint.Child = new TextBlock { Text = "Bereich aufziehen  ·  Klick = ganzer Bildschirm  ·  Esc = abbrechen", Foreground = Brushes.White, FontSize = 14 };

        root.Background = Brushes.Transparent;
        root.Children.Add(dim);
        root.Children.Add(art);
        root.Children.Add(frameShadow);
        root.Children.Add(frame);
        root.Children.Add(sizeLabel);
        string[] cursors = { "SizeNWSE", "SizeNS", "SizeNESW", "SizeWE", "SizeNWSE", "SizeNS", "SizeNESW", "SizeWE" };
        for (int i = 0; i < 8; i++)
        {
            int idx = i;
            var h = new Rectangle { Width = 9, Height = 9, Fill = Brushes.White, Stroke = Brushes.Black, StrokeThickness = 1, Cursor = (Cursor)new CursorConverter().ConvertFromString(cursors[i])! };
            h.MouseLeftButtonDown += (_, e) => StartDrag(idx, e);
            handles[i] = h;
            root.Children.Add(h);
        }
        root.Children.Add(hint);
        sizeLabel.MouseLeftButtonDown += (_, e) => StartDrag(8, e);
        Content = root;

        SourceInitialized += (_, _) => Place();
        Loaded += (_, _) => { Place(); Layout_(); };
        ContentRendered += (_, _) => { Place(); Layout_(); Activate(); Focus(); Native.SetForegroundWindow(new WindowInteropHelper(this).Handle); };
        SizeChanged += (_, _) => Layout_();
        MouseLeftButtonDown += OnDown;
        MouseMove += OnMove;
        MouseLeftButtonUp += OnUp;
        MouseRightButtonDown += (_, _) => { if (!chosen) Close(); else CloseFlyout(); };
        PreviewKeyDown += OnKey;
        Closed += (_, _) => { flyout?.Close(); toolBar?.Close(); actionBar?.Close(); };
    }

    void Place()
    {
        var h = new WindowInteropHelper(this).Handle;
        Native.SetWindowPos(h, Native.HWND_TOPMOST, mon.X, mon.Y, mon.Width, mon.Height, Native.SWP_SHOWWINDOW);
        scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
    }

    double W => mon.Width / scale;
    double H => mon.Height / scale;

    // ---------- Anordnung ----------
    void Layout_()
    {
        scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        art.Width = W; art.Height = H;
        var full = new RectangleGeometry(new Rect(0, 0, W, H));
        bool has = region.Width >= 1 && region.Height >= 1 && (chosen || selStart != null);
        dim.Data = has ? new CombinedGeometry(GeometryCombineMode.Exclude, full, new RectangleGeometry(region)) : full;
        dim.Visibility = through ? Visibility.Collapsed : Visibility.Visible;
        // Vor der Auswahl ist die Zeichenfläche leer, danach auf den Bereich beschnitten
        art.Clip = new RectangleGeometry(has ? region : new Rect(0, 0, 0, 0));
        var vis = has ? Visibility.Visible : Visibility.Collapsed;
        foreach (var r in new[] { frame, frameShadow })
        {
            r.Visibility = vis;
            if (!has) continue;
            double o = r == frame ? 1 : 2;     // knapp außerhalb des Bereichs
            Canvas.SetLeft(r, region.X - o); Canvas.SetTop(r, region.Y - o);
            r.Width = region.Width + 2 * o; r.Height = region.Height + 2 * o;
        }
        sizeLabel.Visibility = has && !through ? Visibility.Visible : Visibility.Collapsed;
        if (has)
        {
            sizeText.Text = $"{(int)Math.Round(region.Width * scale)} × {(int)Math.Round(region.Height * scale)}";
            Canvas.SetLeft(sizeLabel, region.X);
            Canvas.SetTop(sizeLabel, region.Y >= 28 ? region.Y - 28 : region.Y + 6);
        }
        double[] hx = { 0, .5, 1, 1, 1, .5, 0, 0 }, hy = { 0, 0, 0, .5, 1, 1, 1, .5 };
        for (int i = 0; i < 8; i++)
        {
            handles[i].Visibility = chosen && !through ? Visibility.Visible : Visibility.Collapsed;
            Canvas.SetLeft(handles[i], Math.Clamp(region.X + hx[i] * region.Width - 4.5, 0, Math.Max(0, W - 9)));
            Canvas.SetTop(handles[i], Math.Clamp(region.Y + hy[i] * region.Height - 4.5, 0, Math.Max(0, H - 9)));
        }
        hint.Visibility = chosen || selStart != null ? Visibility.Collapsed : Visibility.Visible;
        hint.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(hint, (W - hint.DesiredSize.Width) / 2);
        Canvas.SetTop(hint, H * 0.12);
        PlaceBars();
    }

    // ---------- Maus ----------
    Point Clamp(Point p) => new(Math.Clamp(p.X, 0, W), Math.Clamp(p.Y, 0, H));

    void StartDrag(int idx, MouseButtonEventArgs e)
    {
        CommitText(); CloseFlyout();
        dragHandle = idx; dragFrom = e.GetPosition(root); dragRegion = region;
        CaptureMouse();
        e.Handled = true;
    }

    void OnDown(object s, MouseButtonEventArgs e)
    {
        var p = Clamp(e.GetPosition(root));
        if (!chosen) { selStart = p; region = new Rect(p, p); CaptureMouse(); Layout_(); return; }
        CloseFlyout();
        if (editBox != null)
        {
            if (editBox.IsMouseOver) return;
            CommitText(); return;      // Klick neben den Text: Text fertig
        }
        if (!region.Contains(p)) return;
        p0 = p;
        var brush = new SolidColorBrush(lastColor);
        switch (lastMode)
        {
            case Mode.Pen:
                var pl = new Polyline { Stroke = brush, StrokeThickness = lastWidth, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
                pl.Points.Add(p); pl.Points.Add(new Point(p.X + 0.1, p.Y));
                cur = pl; break;
            case Mode.Line:
            case Mode.Arrow:
                cur = new Path { Stroke = brush, StrokeThickness = lastWidth, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round, Fill = lastMode == Mode.Arrow && settings.ArrowStyle != 2 ? brush : null };
                break;
            case Mode.Rect: cur = EditorWindow.NewForm(settings.RectShape, brush, lastWidth); break;
            case Mode.Ellipse: cur = new Ellipse { Stroke = brush, StrokeThickness = lastWidth }; break;
            case Mode.Marker: cur = new Rectangle { Fill = new SolidColorBrush(Color.FromArgb(0x70, lastColor.R, lastColor.G, lastColor.B)) }; break;
            case Mode.Text: AddText(p); e.Handled = true; return;
        }
        if (cur == null) return;
        if (lastMode is Mode.Rect or Mode.Ellipse or Mode.Marker)
        {
            Canvas.SetLeft(cur, p.X); Canvas.SetTop(cur, p.Y);
            cur.Width = cur.Height = 0;
        }
        art.Children.Add(cur);
        CaptureMouse();
    }

    void OnMove(object s, MouseEventArgs e)
    {
        var p = Clamp(e.GetPosition(root));
        if (selStart is Point a) { region = new Rect(a, p); Layout_(); return; }
        if (dragHandle >= 0) { Resize_(e.GetPosition(root)); return; }
        if (cur == null) return;
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        switch (cur)
        {
            case Polyline pl: pl.Points.Add(p); break;
            case Path path when lastMode is Mode.Line or Mode.Arrow:
                var end = p;
                if (shift)
                {
                    var v = p - p0;
                    double ang = Math.Round(Math.Atan2(v.Y, v.X) / (Math.PI / 4)) * (Math.PI / 4);
                    end = new Point(p0.X + Math.Cos(ang) * v.Length, p0.Y + Math.Sin(ang) * v.Length);
                }
                path.Data = EditorWindow.ArrowGeo(p0, end, lastMode == Mode.Arrow, lastWidth, settings.ArrowStyle, lastMode == Mode.Arrow && settings.ArrowBoth);
                break;
            default:
                double w = Math.Abs(p.X - p0.X), h = Math.Abs(p.Y - p0.Y);
                if (shift) w = h = Math.Max(w, h);
                Canvas.SetLeft(cur, p.X < p0.X ? p0.X - w : p0.X);
                Canvas.SetTop(cur, p.Y < p0.Y ? p0.Y - h : p0.Y);
                cur.Width = w; cur.Height = h;
                break;
        }
    }

    void Resize_(Point p)
    {
        var d = p - dragFrom;
        double l = dragRegion.Left, t = dragRegion.Top, r = dragRegion.Right, b = dragRegion.Bottom;
        if (dragHandle == 8)
        {
            double x = Math.Clamp(l + d.X, 0, Math.Max(0, W - dragRegion.Width));
            double y = Math.Clamp(t + d.Y, 0, Math.Max(0, H - dragRegion.Height));
            region = new Rect(x, y, dragRegion.Width, dragRegion.Height);
        }
        else
        {
            if (dragHandle is 0 or 6 or 7) l = Math.Clamp(l + d.X, 0, W);
            if (dragHandle is 2 or 3 or 4) r = Math.Clamp(r + d.X, 0, W);
            if (dragHandle is 0 or 1 or 2) t = Math.Clamp(t + d.Y, 0, H);
            if (dragHandle is 4 or 5 or 6) b = Math.Clamp(b + d.Y, 0, H);
            region = new Rect(new Point(Math.Min(l, r), Math.Min(t, b)), new Point(Math.Max(l, r), Math.Max(t, b)));
            if (region.Width < 20) region.Width = 20;
            if (region.Height < 20) region.Height = 20;
        }
        Layout_();
    }

    void OnUp(object s, MouseButtonEventArgs e)
    {
        if (selStart != null)
        {
            selStart = null;
            if (region.Width < 8 || region.Height < 8) region = new Rect(0, 0, W, H);
            chosen = true;
            ReleaseMouseCapture();
            BuildBars();
            ApplyCursor();
            Layout_();
            return;
        }
        if (dragHandle >= 0) { dragHandle = -1; ReleaseMouseCapture(); return; }
        if (cur != null)
        {
            // versehentliche Klicks ohne Ziehen nicht als Element behalten
            bool empty = lastMode switch
            {
                Mode.Pen => false,
                Mode.Line or Mode.Arrow => cur is Path { Data: null },
                _ => cur.Width < 2 && cur.Height < 2,
            };
            if (empty) art.Children.Remove(cur); else items.Add(cur);
            cur = null;
            ReleaseMouseCapture();
        }
    }

    // ---------- Text ----------
    void AddText(Point p)
    {
        var brush = new SolidColorBrush(lastColor);
        var tb = new TextBox
        {
            FontSize = 14 + lastWidth * 2, FontWeight = FontWeights.SemiBold, Foreground = brush, CaretBrush = brush,
            Background = new SolidColorBrush(Color.FromArgb(0x33, 128, 128, 128)), BorderBrush = Brushes.White,
            BorderThickness = new Thickness(1), AcceptsReturn = true, MinWidth = 80, Padding = new Thickness(2),
        };
        Canvas.SetLeft(tb, p.X); Canvas.SetTop(tb, p.Y);
        art.Children.Add(tb);
        editBox = tb;
        Dispatcher.BeginInvoke(new Action(() => tb.Focus()), System.Windows.Threading.DispatcherPriority.Input);
    }

    void CommitText()
    {
        if (editBox == null) return;
        var tb = editBox; editBox = null;
        art.Children.Remove(tb);
        if (!string.IsNullOrWhiteSpace(tb.Text))
        {
            var t = new TextBlock { Text = tb.Text, FontSize = tb.FontSize, FontWeight = tb.FontWeight, Foreground = tb.Foreground, IsHitTestVisible = false };
            Canvas.SetLeft(t, Canvas.GetLeft(tb) + 5); Canvas.SetTop(t, Canvas.GetTop(tb) + 3);
            art.Children.Add(t);
            items.Add(t);
        }
        Focus();
    }

    void Undo()
    {
        if (editBox != null) { art.Children.Remove(editBox); editBox = null; Focus(); return; }
        if (items.Count == 0) return;
        art.Children.Remove(items[^1]);
        items.RemoveAt(items.Count - 1);
    }

    void ClearAll()
    {
        if (editBox != null) { art.Children.Remove(editBox); editBox = null; }
        art.Children.Clear();
        items.Clear();
    }

    void OnKey(object s, KeyEventArgs e)
    {
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (e.Key == Key.Escape)
        {
            if (editBox != null) CommitText();
            else if (flyout != null) CloseFlyout();
            else Close();
            e.Handled = true;
            return;
        }
        if (editBox != null || !chosen) return;     // beim Tippen gehören alle Tasten dem Textfeld
        if (ctrl && e.Key == Key.Z) Undo();
        else if (ctrl && e.Key == Key.C) CopyImage();
        else if (ctrl && e.Key == Key.S) SaveImage();
        else return;
        e.Handled = true;
    }

    // ---------- Klicks durchreichen ----------
    void SetThrough(bool on)
    {
        CommitText(); CloseFlyout();
        through = on;
        var h = new WindowInteropHelper(this).Handle;
        int ex = Native.GetWindowLong(h, Native.GWL_EXSTYLE);
        Native.SetWindowLong(h, Native.GWL_EXSTYLE, on ? ex | Native.WS_EX_TRANSPARENT : ex & ~Native.WS_EX_TRANSPARENT);
        if (!on) { Activate(); Focus(); }
        ApplyCursor();
        MarkButtons();
        Layout_();
    }

    void SetMode(Mode m)
    {
        CommitText(); CloseFlyout();
        lastMode = m;
        if (through) SetThrough(false);
        ApplyCursor();
        MarkButtons();
    }

    void ApplyCursor() => Cursor = !chosen ? Cursors.Cross : lastMode == Mode.Text ? Cursors.IBeam : Cursors.Cross;

    // ---------- Werkzeugleisten ----------
    static Window BarWindow(Window owner, UIElement content)
    {
        var w = new Window
        {
            Owner = owner, WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, Topmost = true, ShowActivated = false,
            SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000, Top = -10000,
            Content = new Border { Background = PanelBg, BorderBrush = PanelEdge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7), Padding = new Thickness(3), Child = content },
        };
        w.SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(w).Handle;
            int ex = Native.GetWindowLong(h, Native.GWL_EXSTYLE);
            Native.SetWindowLong(h, Native.GWL_EXSTYLE, ex | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW);
        };
        return w;
    }

    static Border Btn(UIElement icon, string tip, Action click)
    {
        var b = new Border
        {
            Width = 34, Height = 34, CornerRadius = new CornerRadius(5), Background = Brushes.Transparent, ToolTip = tip, Cursor = Cursors.Hand,
            BorderThickness = new Thickness(1), BorderBrush = Brushes.Transparent, Margin = new Thickness(1),
            Child = new Viewbox { Width = 22, Height = 22, Child = icon, IsHitTestVisible = false },
        };
        b.MouseEnter += (_, _) => b.Background = new SolidColorBrush(Color.FromRgb(0x3C, 0x3C, 0x3C));
        b.MouseLeave += (_, _) => b.Background = Equals(b.Tag, true) ? new SolidColorBrush(Color.FromRgb(0x33, 0x44, 0x55)) : Brushes.Transparent;
        b.MouseLeftButtonUp += (_, e) => { click(); e.Handled = true; };
        return b;
    }

    /// <summary>Knopf mit Untermenü wie im Editor: kleine Ecke am Symbol, öffnet bei langem Druck oder Rechtsklick.</summary>
    static Border MenuBtn(UIElement icon, string tip, Action click, Action<FrameworkElement> menu)
    {
        bool longPress = false;
        Border b = null!;
        b = Btn(icon, tip + "  ·  langer Druck oder Rechtsklick: Auswahl", () => { if (!longPress) click(); });
        var view = (UIElement)b.Child;
        b.Child = null;
        var g = new Grid();
        g.Children.Add(view);
        g.Children.Add(new Path { Data = Geometry.Parse("M0,6 L6,6 L6,0 Z"), Fill = new SolidColorBrush(Color.FromRgb(0xAA, 0xAA, 0xAA)), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 2, 2), IsHitTestVisible = false });
        b.Child = g;
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += (_, _) => { timer.Stop(); longPress = true; menu(b); };
        b.PreviewMouseLeftButtonDown += (_, _) => { longPress = false; timer.Start(); };
        b.PreviewMouseLeftButtonUp += (_, _) => timer.Stop();
        b.MouseLeave += (_, _) => timer.Stop();
        b.MouseRightButtonUp += (_, e) => { timer.Stop(); menu(b); e.Handled = true; };
        return b;
    }

    readonly Path arrowIcon = new() { Stroke = Ink, StrokeThickness = 1.8, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
    readonly Path rectIcon = new() { Stroke = Ink, StrokeThickness = 1.8, StrokeLineJoin = PenLineJoin.Round };

    void UpdateIcons()
    {
        int st = Math.Clamp(settings.ArrowStyle, 0, 4);
        arrowIcon.Data = EditorWindow.ArrowGeo(new Point(4, 20), new Point(20, 4), true, st == 4 ? 0 : -1.5, st, settings.ArrowBoth);
        arrowIcon.Fill = st == 2 ? null : Ink;
        int id = Math.Clamp(settings.RectShape, 0, EditorWindow.FormIcons.Length - 1);
        rectIcon.Data = Geometry.Parse(id == 0 ? "M4,6 H20 V18 H4 Z" : EditorWindow.FormIcons[id]);
    }

    static UIElement Box(Path p) { var c = new Canvas { Width = 24, Height = 24 }; c.Children.Add(p); return c; }

    /// <summary>Zeile eines Untermenüs: Häkchen, Vorschau, Name.</summary>
    static Border MenuRow(bool on, UIElement preview, string text, Action click)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new TextBlock { Text = on ? "\u2713" : "", Foreground = Ink, Width = 16, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(preview);
        row.Children.Add(new TextBlock { Text = text, Foreground = Ink, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 10, 0), MinWidth = 70 });
        var normal = on ? new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x44)) : Brushes.Transparent;
        var b = new Border { Child = row, Background = normal, CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 3, 6, 3), Cursor = Cursors.Hand };
        b.MouseEnter += (_, _) => b.Background = new SolidColorBrush(Color.FromRgb(0x4C, 0x4C, 0x4C));
        b.MouseLeave += (_, _) => b.Background = normal;
        b.MouseLeftButtonUp += (_, e) => { e.Handled = true; click(); };
        return b;
    }

    static Path ArrowPreview(int style, bool both) => new()
    {
        Data = EditorWindow.ArrowGeo(new Point(both ? 6 : 4, 12), new Point(!both && style == 4 ? 50 : 58, 12), true, both ? 1.2 : 2.5, style, both),
        Stroke = Ink, StrokeThickness = 2.5, Fill = style == 2 ? null : Ink, Width = 64, Height = 24,
        StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
    };

    /// <summary>Einstellung aus einem Untermenü übernehmen (gilt wie im Editor dauerhaft).</summary>
    void Choose(Mode m, Action set)
    {
        set();
        settings.Save();
        UpdateIcons();
        SetMode(m);
    }

    void ShowArrows(FrameworkElement anchor)
    {
        var panel = new StackPanel();
        foreach (int st in EditorWindow.ArrowOrder)
        {
            int i = st;
            panel.Children.Add(MenuRow(i == settings.ArrowStyle, ArrowPreview(i, false), EditorWindow.ArrowNames[i], () => Choose(Mode.Arrow, () => settings.ArrowStyle = i)));
        }
        panel.Children.Add(new Border { Height = 1, Background = PanelEdge, Margin = new Thickness(4, 3, 4, 3) });
        panel.Children.Add(MenuRow(settings.ArrowBoth, ArrowPreview(settings.ArrowStyle, true), "Doppelpfeil", () => Choose(Mode.Arrow, () => settings.ArrowBoth = !settings.ArrowBoth)));
        ShowFlyout(anchor, panel);
    }

    void ShowForms(FrameworkElement anchor)
    {
        var panel = new StackPanel();
        foreach (int i in new[] { 0, 1, 7, 2, 3, 4, 5, 6 })    // Reihenfolge wie im Editor
        {
            int id = i;
            var preview = new Path { Data = Geometry.Parse(EditorWindow.FormIcons[id]), Stroke = Ink, StrokeThickness = 1.8, StrokeLineJoin = PenLineJoin.Round, Width = 24, Height = 24 };
            panel.Children.Add(MenuRow(id == settings.RectShape, preview, EditorWindow.FormNames[id], () => Choose(Mode.Rect, () => settings.RectShape = id)));
        }
        ShowFlyout(anchor, panel);
    }

    static UIElement Icon(params string[] data)
    {
        var c = new Canvas { Width = 24, Height = 24 };
        foreach (var d in data)
            c.Children.Add(new Path { Data = Geometry.Parse(d), Stroke = Ink, StrokeThickness = 1.8, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
        return c;
    }

    static UIElement Sep(bool vertical) => new Border
    {
        Background = PanelEdge, Width = vertical ? 24 : 1, Height = vertical ? 1 : 24,
        Margin = new Thickness(vertical ? 0 : 4, vertical ? 4 : 0, vertical ? 0 : 4, vertical ? 4 : 0),
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };

    void BuildBars()
    {
        var v = new StackPanel();
        void Add(Mode m, UIElement icon, string tip)
        {
            var b = Btn(icon, tip, () => SetMode(m));
            modeButtons[m] = b; v.Children.Add(b);
        }
        Add(Mode.Pen, Icon("M4,20 L5,15.5 L16,4.5 L19.5,8 L8.5,19 Z", "M13.5,7 L17,10.5"), "Stift");
        Add(Mode.Line, Icon("M5,19 L19,5"), "Linie (Umschalt = 45°)");
        void AddMenu(Mode m, UIElement icon, string tip, Action<FrameworkElement> menu)
        {
            var b = MenuBtn(icon, tip, () => SetMode(m), menu);
            modeButtons[m] = b; v.Children.Add(b);
        }
        UpdateIcons();
        AddMenu(Mode.Arrow, Box(arrowIcon), "Pfeil (Umschalt = 45°)", ShowArrows);
        AddMenu(Mode.Rect, Box(rectIcon), "Rahmen (Umschalt = gleiche Breite und Höhe)", ShowForms);
        Add(Mode.Ellipse, Icon("M12,5 A9,7 0 1 0 12,19 A9,7 0 1 0 12,5 Z"), "Ellipse (Umschalt = Kreis)");
        Add(Mode.Marker, Icon("M7,14 L15,4 L20,8 L12,18 Z", "M7,14 L5,18 L9,19 L12,18", "M4,22 H20"), "Marker");
        Add(Mode.Text, Icon("M5,7 V4.5 H19 V7", "M12,4.5 V19.5", "M9,19.5 H15"), "Text");
        v.Children.Add(Sep(true));
        colorSwatch = new Border { Width = 20, Height = 20, CornerRadius = new CornerRadius(4), BorderBrush = Brushes.White, BorderThickness = new Thickness(1.5), Background = new SolidColorBrush(lastColor), Margin = new Thickness(1) };
        var colorHost = new Grid { Width = 24, Height = 24 }; colorHost.Children.Add(colorSwatch);
        Border colorBtn = null!;
        colorBtn = Btn(colorHost, "Farbe", () => ShowColors(colorBtn));
        v.Children.Add(colorBtn);
        widthDot = new Ellipse { Fill = Ink, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        SetDot();
        var dotHost = new Grid { Width = 24, Height = 24 }; dotHost.Children.Add(widthDot);
        Border widthBtn = null!;
        widthBtn = Btn(dotHost, "Stärke", () => ShowWidths(widthBtn));
        v.Children.Add(widthBtn);
        v.Children.Add(Sep(true));
        v.Children.Add(Btn(Icon("M8,5 L4,9 L8,13", "M4,9 H15 C18,9 20,11.5 20,14.5 C20,17.5 18,20 15,20 H9"), "Rückgängig (Strg+Z)", Undo));

        var h = new StackPanel { Orientation = Orientation.Horizontal };
        throughButton = Btn(Icon("M6,3 L6,18 L10,14.5 L12.5,20.5 L15,19.5 L12.5,13.5 L18,13.5 Z"), "Maus freigeben: Bildschirm bedienen, die Zeichnungen bleiben stehen (nochmal klicken = weiterzeichnen)", () => SetThrough(!through));
        h.Children.Add(throughButton);
        h.Children.Add(Btn(Icon("M5,7 H19", "M9,7 V4.5 H15 V7", "M7,7 L8,20 H16 L17,7", "M10,10.5 V16.5 M14,10.5 V16.5"), "Alle Zeichnungen löschen", () => { CloseFlyout(); ClearAll(); }));
        h.Children.Add(Sep(false));
        h.Children.Add(Btn(Icon("M8,8 H20 V21 H8 Z", "M16,8 V3 H4 V16 H8"), "In die Zwischenablage kopieren und schließen (Strg+C)", CopyImage));
        h.Children.Add(Btn(Icon("M4,4 H17 L20,7 V20 H4 Z", "M8,4 V9 H15 V4", "M7,20 V13.5 H17 V20"), "Speichern und schließen (Strg+S)", SaveImage));
        h.Children.Add(Btn(Icon("M4,4 H20 V20 H4 Z", "M8,16 L9,12.5 L15,6.5 L17.5,9 L11.5,15 Z"), "Im Knipser-Editor weiterbearbeiten", EditImage));
        h.Children.Add(Sep(false));
        h.Children.Add(Btn(Icon("M6,6 L18,18 M18,6 L6,18"), "Overlay schließen (Esc)", Close));

        toolBar = BarWindow(this, v);
        actionBar = BarWindow(this, h);
        toolBar.Show(); actionBar.Show();
        toolBar.SizeChanged += (_, _) => PlaceBars();
        actionBar.SizeChanged += (_, _) => PlaceBars();
        foreach (var w in new[] { toolBar, actionBar }) w.PreviewKeyDown += OnKey;
        MarkButtons();
        Activate(); Focus();
    }

    void MarkButtons()
    {
        void Mark(Border b, bool on)
        {
            b.Tag = on;
            b.Background = on ? new SolidColorBrush(Color.FromRgb(0x33, 0x44, 0x55)) : Brushes.Transparent;
            b.BorderBrush = on ? Accent : Brushes.Transparent;
        }
        foreach (var kv in modeButtons) Mark(kv.Value, !through && kv.Key == lastMode);
        if (throughButton != null) Mark(throughButton, through);
    }

    /// <summary>Leisten wie bei bekannten Werkzeugen: senkrecht rechts neben dem Bereich, waagrecht darunter; ohne Platz auf der anderen Seite bzw. innen.</summary>
    void PlaceBars()
    {
        if (toolBar == null || actionBar == null || !chosen) return;
        const double gap = 8;
        double tw = toolBar.ActualWidth, th = toolBar.ActualHeight, aw = actionBar.ActualWidth, ah = actionBar.ActualHeight;
        if (tw <= 0 || aw <= 0) return;

        double ax = Math.Clamp(region.Right - aw, 0, Math.Max(0, W - aw));
        double ay; bool aInside = false;
        if (region.Bottom + gap + ah <= H) ay = region.Bottom + gap;
        else if (region.Top - gap - ah >= 30) ay = region.Top - gap - ah - 24;
        else { ay = region.Bottom - gap - ah; aInside = true; }
        ay = Math.Clamp(ay, 0, Math.Max(0, H - ah));

        double tx;
        if (region.Right + gap + tw <= W) tx = region.Right + gap;
        else if (region.Left - gap - tw >= 0) tx = region.Left - gap - tw;
        else tx = region.Right - gap - tw;
        double ty = Math.Clamp(region.Bottom - th, 0, Math.Max(0, H - th));
        tx = Math.Clamp(tx, 0, Math.Max(0, W - tw));
        // Beide innen: die senkrechte Leiste über die waagrechte schieben
        if (aInside && tx < ax + aw && ty + th > ay - gap) ty = Math.Max(0, ay - gap - th);

        MoveBar(toolBar, tx, ty);
        MoveBar(actionBar, ax, ay);
    }

    /// <summary>Fenster an eine Position (WPF-Einheiten relativ zum Monitor) setzen – in Pixeln, damit es auf jedem Monitor stimmt.</summary>
    void MoveBar(Window w, double x, double y)
    {
        var h = new WindowInteropHelper(w).Handle;
        if (h == IntPtr.Zero) return;
        Native.SetWindowPos(h, Native.HWND_TOPMOST, mon.X + (int)Math.Round(x * scale), mon.Y + (int)Math.Round(y * scale), 0, 0,
            0x0001 /* SWP_NOSIZE */ | Native.SWP_NOACTIVATE);
    }

    void SetDot()
    {
        if (widthDot == null) return;
        double d = 5 + Array.IndexOf(Widths, lastWidth) * 4.5;
        widthDot.Width = widthDot.Height = Math.Clamp(d, 5, 19);
    }

    void CloseFlyout() { var f = flyout; flyout = null; flyoutAnchor = null; f?.Close(); }

    FrameworkElement? flyoutAnchor;

    void ShowFlyout(FrameworkElement anchor, UIElement content)
    {
        bool same = flyoutAnchor == anchor;
        CloseFlyout();
        if (same || toolBar == null) return;     // zweiter Klick schließt
        flyoutAnchor = anchor;
        flyout = BarWindow(this, content);
        var f = flyout;
        f.Show();
        f.UpdateLayout();
        var at = anchor.PointToScreen(new Point(0, 0));
        var bar = toolBar.PointToScreen(new Point(0, 0));
        double fw = f.ActualWidth * scale, fh = f.ActualHeight * scale;
        double x = bar.X - fw - 4;                                  // links neben der Leiste …
        if (x < mon.X) x = bar.X + toolBar.ActualWidth * scale + 4; // … sonst rechts
        double y = Math.Clamp(at.Y, mon.Y, Math.Max(mon.Y, mon.Bottom - fh));
        Native.SetWindowPos(new WindowInteropHelper(f).Handle, Native.HWND_TOPMOST, (int)x, (int)y, 0, 0, 0x0001 | Native.SWP_NOACTIVATE);
    }

    void ShowColors(FrameworkElement anchor)
    {
        var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 4 };
        foreach (var hex in Colors_)
        {
            var c = (Color)ColorConverter.ConvertFromString(hex);
            var sw = new Border { Width = 24, Height = 24, Margin = new Thickness(3), CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(c), Cursor = Cursors.Hand, BorderThickness = new Thickness(c == lastColor ? 2.5 : 1), BorderBrush = c == lastColor ? Accent : PanelEdge };
            sw.MouseLeftButtonUp += (_, e) =>
            {
                lastColor = c;
                if (colorSwatch != null) colorSwatch.Background = new SolidColorBrush(c);
                if (editBox != null) editBox.Foreground = editBox.CaretBrush = new SolidColorBrush(c);
                e.Handled = true;
                CloseFlyout();
            };
            grid.Children.Add(sw);
        }
        ShowFlyout(anchor, grid);
    }

    void ShowWidths(FrameworkElement anchor)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        for (int i = 0; i < Widths.Length; i++)
        {
            double wd = Widths[i];
            double d = 5 + i * 4.5;
            var host = new Grid { Width = 24, Height = 24 };
            host.Children.Add(new Ellipse { Width = d, Height = d, Fill = Ink });
            var b = Btn(host, $"Stärke {wd}", () => { lastWidth = wd; SetDot(); if (editBox != null) editBox.FontSize = 14 + wd * 2; CloseFlyout(); });
            if (wd == lastWidth) b.BorderBrush = Accent;
            row.Children.Add(b);
        }
        ShowFlyout(anchor, row);
    }

    // ---------- Ausgabe ----------
    /// <summary>Bereich samt Zeichnungen vom Bildschirm fotografieren; Rahmen, Anfasser und Leisten sind dabei ausgeblendet.</summary>
    async System.Threading.Tasks.Task<BitmapSource?> Snapshot()
    {
        CommitText(); CloseFlyout();
        var r = new Drawing.Rectangle(mon.X + (int)Math.Round(region.X * scale), mon.Y + (int)Math.Round(region.Y * scale),
            (int)Math.Round(region.Width * scale), (int)Math.Round(region.Height * scale));
        r.Intersect(mon);
        if (r.Width < 2 || r.Height < 2) return null;
        var hide = new List<UIElement> { dim, frame, frameShadow, sizeLabel };
        hide.AddRange(handles);
        foreach (var el in hide) el.Visibility = Visibility.Hidden;
        art.Background = Brushes.Transparent;
        toolBar?.Hide(); actionBar?.Hide();
        Cursor = Cursors.None;
        await System.Threading.Tasks.Task.Delay(180);   // Windows hat neu gezeichnet
        try { return Capture.Grab(r, settings.IncludeCursor); }
        finally
        {
            foreach (var el in hide) el.Visibility = Visibility.Visible;
            art.Background = Catch;
            toolBar?.Show(); actionBar?.Show();
            ApplyCursor();
            Layout_();
        }
    }

    bool exporting;

    async void Export(Action<BitmapSource> use)
    {
        if (exporting) return;
        exporting = true;
        try
        {
            if (await Snapshot() is not BitmapSource bmp) return;
            use(bmp);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Knipser", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { exporting = false; }
    }

    /// <summary>Meldung für den Hinweis am Infobereich.</summary>
    public event Action<string>? Done;
    /// <summary>Aufnahme soll im Editor geöffnet werden.</summary>
    public event Action<BitmapSource>? Edit;

    void CopyImage() => Export(bmp => { Clipboard.SetImage(bmp); Close(); Done?.Invoke("In die Zwischenablage kopiert."); });

    void SaveImage() => Export(bmp =>
    {
        Directory.CreateDirectory(settings.SaveFolder);
        var ext = settings.ImageFormat.ToLowerInvariant() switch { "png" => "png", "webp" => "webp", _ => "jpg" };
        var path = settings.UniquePath(ext);
        if (ext == "webp") File.WriteAllBytes(path, EditorWindow.WebpBytes(bmp, settings.WebpQuality));
        else
        {
            BitmapEncoder enc = ext == "png" ? new PngBitmapEncoder() : new JpegBitmapEncoder { QualityLevel = Math.Clamp(settings.JpgQuality, 1, 100) };
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = File.Create(path);
            enc.Save(fs);
        }
        Close();
        Done?.Invoke("Gespeichert: " + path);
    });

    void EditImage() => Export(bmp => { Close(); Edit?.Invoke(bmp); });
}
