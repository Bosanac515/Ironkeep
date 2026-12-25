using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Ironkeep;

/// <summary>Connects a password box to its Field, which WPF deliberately doesn't do by itself.</summary>
public static class Secret
{
    public static readonly DependencyProperty FieldProperty = DependencyProperty.RegisterAttached("Field", typeof(Field), typeof(Secret), new(null, (d, e) =>
    {
        if (d is not PasswordBox box || e.NewValue is not Field { Secret: true } field) return;
        box.PasswordChanged += (_, _) => { if (field.Text != box.Password) field.Text = box.Password; };
        field.PropertyChanged += (_, _) => { if (field.Text.Length == 0 && box.Password.Length > 0) box.Clear(); };
    }));
    public static void SetField(DependencyObject d, Field? value) => d.SetValue(FieldProperty, value);
    public static Field? GetField(DependencyObject d) => (Field?)d.GetValue(FieldProperty);
}

/// <summary>Scrolls something into view each time a number goes up.</summary>
public static class Jump
{
    public static readonly DependencyProperty ToProperty = DependencyProperty.RegisterAttached("To", typeof(int), typeof(Jump), new(0, (d, e) =>
    {
        if ((int)e.NewValue > 0) _ = d.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(((FrameworkElement)d).BringIntoView));
    }));
    public static void SetTo(DependencyObject d, int value) => d.SetValue(ToProperty, value);
    public static int GetTo(DependencyObject d) => (int)d.GetValue(ToProperty);
}

/// <summary>Pressing Enter in a box presses its button.</summary>
public static class Enter
{
    public static readonly DependencyProperty RunsProperty = DependencyProperty.RegisterAttached("Runs", typeof(ICommand), typeof(Enter), new(null, (d, e) =>
    {
        if (d is not UIElement box || e.OldValue is not null) return;
        box.PreviewKeyDown += (_, k) =>
        {
            if (k.Key != Key.Enter || box is TextBox { AcceptsReturn: true } || GetRuns(box) is not { } command || !command.CanExecute(null)) return;
            k.Handled = true;
            command.Execute(null);
        };
    }));
    public static void SetRuns(DependencyObject d, ICommand? value) => d.SetValue(RunsProperty, value);
    public static ICommand? GetRuns(DependencyObject d) => (ICommand?)d.GetValue(RunsProperty);
}

/// <summary>A status sign. Its shape says as much as its color: check, diamond, octagon, dashed ring.</summary>
public class Glyph : Control
{
    public static readonly DependencyProperty StatusProperty = DependencyProperty.Register(nameof(Status), typeof(Status), typeof(Glyph), new(Status.Info));
    public Status Status { get => (Status)GetValue(StatusProperty); set => SetValue(StatusProperty, value); }
}

/// <summary>Draws one of the pixel drawings from Icons.cs, with sharp edges at any zoom.</summary>
public class Pixels : FrameworkElement
{
    public static readonly DependencyProperty ArtProperty = DependencyProperty.Register(nameof(Art), typeof(Art), typeof(Pixels), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public Art? Art { get => (Art?)GetValue(ArtProperty); set => SetValue(ArtProperty, value); }

    public Pixels() => RenderOptions.SetEdgeMode(this, EdgeMode.Aliased);

    static string? Paint(char c) => c switch { '#' => "ArtLine", '+' => "ArtBody", 'o' => "ArtLit", 'a' => "ArtAccent", 'g' => "ArtGreen", 'y' => "ArtAmber", 'r' => "ArtRed", _ => null };

    /// <summary>Draws one of the drawings anywhere, for controls that paint themselves.</summary>
    public static void Draw(DrawingContext draw, FrameworkElement owner, string name, Point at, double wide)
    {
        var size = wide / 16;
        var rows = Icons.Rows(name);
        for (var y = 0; y < 16; y++)
            for (var x = 0; x < 16;)
            {
                var end = x + 1;
                while (end < 16 && rows[y][end] == rows[y][x]) end++;
                if (Paint(rows[y][x]) is { } brush) draw.DrawRectangle((Brush)owner.FindResource(brush), null, new(at.X + x * size, at.Y + y * size, (end - x) * size, size));
                x = end;
            }
    }

    protected override void OnRender(DrawingContext draw)
    {
        if (Art is not { } art) return;
        var size = Math.Min(ActualWidth, ActualHeight) / 16;
        Draw(draw, this, art.Name, new(0, 0), size * 16);
        if (!art.Alert) return;
        // A warning diamond in the corner, on a gap so it stands out from the drawing.
        void Diamond(double r, string brush) { for (var i = 0; i < 2 * r; i++) { var half = i < r ? i + 1 : 2 * r - i; draw.DrawRectangle((Brush)FindResource(brush), null, new((12 - half) * size, (12 - r + i) * size, 2 * half * size, size)); } }
        Diamond(5, "Card");
        Diamond(4, "Warn");
        draw.DrawRectangle((Brush)FindResource("GlyphInk"), null, new(11.5 * size, 9.5 * size, size, 3 * size));
        draw.DrawRectangle((Brush)FindResource("GlyphInk"), null, new(11.5 * size, 13.3 * size, size, size));
    }
}

/// <summary>A folder drawn as blocks. Click a folder to zoom in, click a file to tick it, or use the arrow keys, Enter and Backspace.</summary>
public class StorageWall : FrameworkElement
{
    public static readonly DependencyProperty ViewProperty = DependencyProperty.Register(nameof(View), typeof(Explorer), typeof(StorageWall),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, (d, e) =>
        {
            var wall = (StorageWall)d;
            if (e.OldValue is Explorer old) { old.PropertyChanged -= wall.Fresh; old.Ticked -= wall.InvalidateVisual; }
            if (e.NewValue is Explorer now) { now.PropertyChanged += wall.Fresh; now.Ticked += wall.InvalidateVisual; }
        }));
    public Explorer? View { get => (Explorer?)GetValue(ViewProperty); set => SetValue(ViewProperty, value); }
    void Fresh(object? sender, System.ComponentModel.PropertyChangedEventArgs e) { picked = -1; InvalidateVisual(); }

    // A null entry is the block for everything too small to draw.
    readonly List<(Rect Area, Entry? What, string Name, long Size)> stones = [];
    int picked = -1;

    public StorageWall() { Focusable = true; ClipToBounds = true; }

    Brush Paint(string name) => (Brush)FindResource(name);

    protected override void OnRender(DrawingContext draw)
    {
        draw.DrawRectangle(Brushes.Transparent, null, new(RenderSize)); // so gaps still catch the mouse
        stones.Clear();
        if (View is not { } view || ActualWidth < 50) return;
        var all = view.Rows.Where(r => r.Size > 0).OrderByDescending(r => r.Size).ToList();
        if (all.Count == 0) { Write(draw, "Nothing here takes any space", 14, Paint("Soft"), new(0, 0), ActualWidth); return; }

        // Anything too small to hold its own name goes into one block, instead of a corner full of slivers.
        double total = all.Sum(r => (double)r.Size), room = ActualWidth * ActualHeight;
        var shown = all.TakeWhile((r, i) => i < 40 && r.Size / total * room >= 5200).ToList();
        if (shown.Count == 0) shown.Add(all[0]);
        var small = all.Skip(shown.Count).ToList();
        var sizes = shown.Select(r => (double)r.Size).ToList();
        if (small.Count > 0) sizes.Add(Math.Max(small.Sum(r => (double)r.Size), total * Math.Min(0.09, 9000 / room))); // big enough to click, even when it's tiny

        var places = Disk.Bricks(sizes, ActualWidth, ActualHeight);
        for (var i = 0; i < places.Count; i++)
        {
            var (x, y, w, h) = places[i];
            var area = new Rect(x + 2, y + 2, Math.Max(0, w - 4), Math.Max(0, h - 4));
            var what = i < shown.Count ? shown[i] : null;
            var name = what?.Name ?? $"{small.Count:N0} smaller {(small.Count == 1 ? "thing" : "things")}";
            var size = what?.Size ?? small.Sum(r => r.Size);
            stones.Add((area, what, name, size));
            var ticked = what?.Picked == true;
            draw.DrawRoundedRectangle(Paint(ticked ? "Active" : what is null ? "Inset" : what.IsFolder ? "StoneTop" : "Card"), new(Paint(ticked ? "Accent" : what?.IsFolder == true ? "StoneEdge" : "Line"), ticked ? 2.5 : 1), area, 4, 4);
            if (i == picked) draw.DrawRoundedRectangle(null, new(Paint("Accent"), 2.5), Rect.Inflate(area, -1.2, -1.2), 4, 4);
            if (area.Width < 40 || area.Height < 26) continue;
            var ink = Paint("Ink");
            var left = area.X + 9;
            if (area is { Width: > 96, Height: > 40 }) { Pixels.Draw(draw, this, what?.Drawing ?? "box", new(left, area.Y + 9), 24); left += 32; }
            draw.PushClip(new RectangleGeometry(area));
            Write(draw, name, area.Width > 240 && area.Height > 90 ? 15 : 13, ink, new(left, area.Y + 6), area.Right - left - 8, FontWeights.SemiBold);
            if (area.Height > 44) Write(draw, area.Width > 150 ? $"{Verdicts.Size(size)}, {size / total:P0}" : Verdicts.Size(size), 12, Paint("Soft"), new(left, area.Y + (area.Width > 240 && area.Height > 90 ? 27 : 24)), area.Right - left - 8);
            draw.Pop();
            if (what?.Inside is { } folder && area is { Width: > 130, Height: > 105 }) Peek(draw, view, folder, new(area.X + 8, area.Y + 50, area.Width - 16, area.Height - 58));
        }
    }

    /// <summary>The biggest things inside a folder, drawn small, so you can see what fills it before you zoom in.</summary>
    void Peek(DrawingContext draw, Explorer view, Folder folder, Rect room)
    {
        var inside = folder.Folders.Select(f => (f.Name, f.Size, Folder: true)).Concat(view.Scan.In(folder).Where(f => !f.InCloud).Select(f => (f.Name, f.Size, Folder: false))).Where(x => x.Size > 0).OrderByDescending(x => x.Size).ToList();
        double total = inside.Sum(x => (double)x.Size);
        var shown = inside.TakeWhile((x, i) => i < 14 && x.Size / total * room.Width * room.Height >= 900).ToList();
        if (shown.Count == 0) return;
        var rest = total - shown.Sum(x => (double)x.Size);
        var places = Disk.Bricks([.. shown.Select(x => (double)x.Size), .. rest > 0 ? new[] { rest } : []], room.Width, room.Height);
        for (var i = 0; i < shown.Count && i < places.Count; i++)
        {
            var (x, y, w, h) = places[i];
            var area = new Rect(room.X + x + 1, room.Y + y + 1, Math.Max(0, w - 2), Math.Max(0, h - 2));
            draw.DrawRoundedRectangle(Paint(shown[i].Folder ? "Active" : "Stage"), new(Paint("Line"), 1), area, 2.5, 2.5);
            if (area is { Width: > 54, Height: > 20 }) Write(draw, shown[i].Name, 11.5, Paint("Soft"), new(area.X + 6, area.Y + 2.5), area.Width - 10);
        }
    }

    void Write(DrawingContext draw, string text, double size, Brush brush, Point at, double width, FontWeight? weight = null) =>
        draw.DrawText(new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new((FontFamily)GetValue(TextBlock.FontFamilyProperty), FontStyles.Normal, weight ?? FontWeights.Normal, FontStretches.Normal), size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip)
            { MaxTextWidth = Math.Max(1, width), MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis }, at);

    void Pick(int index)
    {
        if (index == picked) return;
        picked = index;
        var stone = index >= 0 && index < stones.Count ? stones[index] : default;
        ToolTip = stone.Name is null ? null : $"{stone.Name}, {Verdicts.Size(stone.Size)}\n{(stone.What is null ? "Click to see them as a list" : stone.What.IsFolder ? "Click to zoom in. Right-click to tick it" : stone.What.Locked ?? "Click to tick it")}";
        Cursor = stone.Name is null ? null : Cursors.Hand;
        InvalidateVisual();
    }

    void Enter()
    {
        if (picked < 0 || picked >= stones.Count) return;
        if (stones[picked].What is { } what) what.Open.Execute(null); else View?.AsList.Execute(null);
    }
    void Tick() { if (picked >= 0 && picked < stones.Count && stones[picked].What is { } what) what.Picked = !what.Picked; }

    protected override void OnMouseMove(MouseEventArgs e) { var at = e.GetPosition(this); Pick(stones.FindIndex(s => s.Area.Contains(at))); }
    protected override void OnMouseLeave(MouseEventArgs e) => Pick(-1);
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) { Focus(); Enter(); }
    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e) { Focus(); Tick(); e.Handled = true; }
    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        // Ctrl and the wheel zoom, like in a map. The wheel alone still scrolls the page.
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        e.Handled = true;
        if (e.Delta < 0) View?.Up(); else if (picked >= 0 && picked < stones.Count && stones[picked].What is { IsFolder: true }) Enter();
    }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Right or Key.Down: Pick(Math.Min(stones.Count - 1, picked + 1)); break;
            case Key.Left or Key.Up: Pick(Math.Max(0, picked - 1)); break;
            case Key.Enter: Enter(); break;
            case Key.Space: Tick(); break;
            case Key.Back: View?.Up(); break;
            default: return;
        }
        e.Handled = true;
    }
}

/// <summary>The last minute of something as a line, newest on the right.</summary>
public class Graph : FrameworkElement
{
    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(nameof(Points), typeof(IReadOnlyList<double>), typeof(Graph), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public IReadOnlyList<double>? Points { get => (IReadOnlyList<double>?)GetValue(PointsProperty); set => SetValue(PointsProperty, value); }

    protected override void OnRender(DrawingContext draw)
    {
        double w = ActualWidth, h = ActualHeight;
        for (var i = 1; i < 4; i++) draw.DrawRectangle((Brush)FindResource("Line"), null, new(0, h * i / 4, w, 1));
        if (Points is not { Count: > 1 } points) return;
        Point At(int i) => new(w - (points.Count - 1 - i) * w / (Meter.Kept - 1), h - Math.Clamp(points[i], 0, 1) * (h - 2) - 1);
        var line = new StreamGeometry();
        using (var pen = line.Open()) { pen.BeginFigure(At(0), false, false); pen.PolyLineTo([.. Enumerable.Range(1, points.Count - 1).Select(At)], true, true); }
        var area = new StreamGeometry();
        using (var pen = area.Open()) { pen.BeginFigure(new(At(0).X, h), true, true); pen.PolyLineTo([.. Enumerable.Range(0, points.Count).Select(At), new(w, h)], false, false); }
        draw.PushOpacity(0.18);
        draw.DrawGeometry((Brush)FindResource("Accent"), null, area);
        draw.Pop();
        draw.DrawGeometry(null, new((Brush)FindResource("Accent"), 1.8), line);
    }
}

/// <summary>A small note in the corner of the screen when something new needs a look and Ironkeep's window is closed.</summary>
public class Nudge : Window
{
    public Nudge(Arrival a, Action show)
    {
        (Title, Width, SizeToContent, WindowStyle, ResizeMode) = ("Ironkeep", 380, SizeToContent.Height, WindowStyle.None, ResizeMode.NoResize);
        (Topmost, ShowActivated, ShowInTaskbar, WindowStartupLocation) = (true, false, false, WindowStartupLocation.Manual); // never takes the keyboard from what you're doing
        SetResourceReference(BackgroundProperty, "Card");
        SetResourceReference(BorderBrushProperty, a.Look == Status.Problem ? "Bad" : "Warn");
        BorderThickness = new(1, 1, 1, 3);
        FontFamily = new("Segoe UI Variable Text, Segoe UI");

        TextBlock Words(string text, string ink, double size, FontWeight weight)
        {
            var t = new TextBlock { Text = text, FontSize = size, FontWeight = weight, TextWrapping = TextWrapping.Wrap, MaxHeight = 90, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new(0, 0, 0, 4) };
            t.SetResourceReference(TextBlock.ForegroundProperty, ink);
            return t;
        }
        var open = new Button { Content = "Take a look", Margin = new(0, 6, 8, 0) };
        open.SetResourceReference(StyleProperty, "MainButton");
        open.Click += (_, _) => { Close(); show(); };
        var later = new Button { Content = "Later", Margin = new(0, 6, 0, 0) };
        later.Click += (_, _) => Close();

        var words = new StackPanel { Margin = new(14, 0, 0, 0) };
        words.Children.Add(Words(a.Look == Status.Problem ? "Threat found" : a.Kind switch { "app" => "Check this new app", "startup" => "Something new starts with Windows", "backup" => "Time for a backup", "nobackup" => "Your backup didn't run", _ => "Check this before you open it" }, "Ink", 15, FontWeights.SemiBold));
        words.Children.Add(Words(a.Name, "Ink", 13, FontWeights.Normal));
        words.Children.Add(Words(a.Why, "Soft", 13, FontWeights.Normal));
        words.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { open, later } });
        var art = new Pixels { Art = new(a.Look == Status.Problem ? "ghost" : "shield", true), Width = 40, Height = 40, VerticalAlignment = VerticalAlignment.Top };
        DockPanel.SetDock(art, Dock.Left);
        Content = new DockPanel { Margin = new(16), Children = { art, words } };

        SizeChanged += (_, _) => (Left, Top) = (SystemParameters.WorkArea.Right - ActualWidth - 16, SystemParameters.WorkArea.Bottom - ActualHeight - 16);
        if (a.Look == Status.Problem || a.Kind is "backup" or "nobackup") return; // these wait for you
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        timer.Tick += (_, _) => { if (IsMouseOver) return; timer.Stop(); Close(); };
        Loaded += (_, _) => timer.Start();
        Closed += (_, _) => timer.Stop();
    }
}
