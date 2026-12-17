using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace IperfDash;

/// <summary>
/// Throughput chart drawn straight into a DrawingContext. Redrawn on the compositor's frame clock only while
/// something moves (live scroll, new point growing in, axis easing, hover), so it never flickers or busy-loops.
/// </summary>
public sealed class ChartView : Control
{
    readonly record struct Pt(double T, double V, double Lo, double Hi);

    static readonly Color Accent = Color.FromRgb(0x4C, 0xC2, 0xFF);
    static readonly IImmutableBrush GridBrush = Solid(Color.FromRgb(0x23, 0x28, 0x33));
    static readonly IBrush LabelBrush = Solid(Color.FromRgb(0x7D, 0x86, 0x94));
    static readonly IBrush TextBrush = Solid(Color.FromRgb(0xE6, 0xE8, 0xEB));
    static readonly IImmutableBrush AmberBrush = Solid(Color.FromRgb(0xF5, 0xA5, 0x24));
    static readonly IBrush BandBrush = Solid(Color.FromArgb(0x30, 0x4C, 0xC2, 0xFF));
    static readonly IBrush GlowBrush = Solid(Color.FromArgb(0x40, 0x4C, 0xC2, 0xFF));
    static readonly IImmutableBrush AccentBrush = Solid(Accent);
    static readonly IBrush TipBg = Solid(Color.FromArgb(0xF2, 0x1C, 0x22, 0x2B));
    static readonly IBrush AreaBrush = new ImmutableLinearGradientBrush(
        [
            new ImmutableGradientStop(0, Color.FromArgb(0x70, 0x4C, 0xC2, 0xFF)),
            new ImmutableGradientStop(1, Color.FromArgb(0x08, 0x4C, 0xC2, 0xFF)),
        ],
        startPoint: new RelativePoint(0, 0, RelativeUnit.Relative),
        endPoint: new RelativePoint(0, 1, RelativeUnit.Relative));

    static readonly IPen GridPen = MakePen(GridBrush, 1);
    static readonly IPen LinePen = MakePen(AccentBrush, 2, round: true);
    static readonly IPen PlanPen = MakePen(AmberBrush, 1.2, dash: [5, 4]);
    static readonly IPen CrossPen = MakePen(Solid(Color.FromArgb(0x70, 0xE6, 0xE8, 0xEB)), 1);
    static readonly IPen TipPen = MakePen(Solid(Color.FromRgb(0x30, 0x37, 0x44)), 1);

    static readonly FontFamily Font = new("Segoe UI Variable Text, Segoe UI");
    static readonly Typeface Face = new(Font, FontStyle.Normal, FontWeight.Normal);
    static readonly Typeface FaceBold = new(Font, FontStyle.Normal, FontWeight.SemiBold);

    readonly List<Pt> _pts = new();
    double _windowSec = 300;
    double _yMax, _yMaxTarget;
    int _seenVersion = -1;
    bool _dirty = true;
    Point? _hover;

    public IperfLog? Log { get; set; }

    double _plan;

    /// <summary>Your plan's speed for the dashed reference line; 0 hides it.</summary>
    public double PlanMbps
    {
        get => _plan;
        set { _plan = value; _dirty = true; }
    }

    /// <summary>Visible span in seconds; 0 shows the whole run.</summary>
    public double WindowSec
    {
        get => _windowSec;
        set { _windowSec = value; _dirty = true; }
    }

    public ChartView()
    {
        ClipToBounds = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        _hover = e.GetPosition(this);
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hover = null;
        InvalidateVisual();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        _dirty = true;
    }

    /// <summary>Called once per display frame; decides whether anything needs repainting.</summary>
    public void OnFrame(double dt)
    {
        if (Log == null) return;
        int version;
        bool moving;
        lock (Log.Sync)
        {
            version = Log.Version;
            moving = IsLive(Log) && Log.SecondsSinceLastSample < 1.15;
        }
        bool easing = _yMax != _yMaxTarget;
        if (easing)
        {
            _yMax += (_yMaxTarget - _yMax) * (1 - Math.Exp(-dt / 0.22));
            if (Math.Abs(_yMax - _yMaxTarget) < 0.05) _yMax = _yMaxTarget;
        }
        if (moving || easing || _dirty || version != _seenVersion)
        {
            _seenVersion = version;
            _dirty = false;
            InvalidateVisual();
        }
    }

    static bool IsLive(IperfLog l) =>
        l.State == RunState.Running && l.LastSampleTicks != 0 && (DateTime.UtcNow - l.LastGrowthUtc).TotalSeconds < 5;

    public override void Render(DrawingContext dc)
    {
        var size = Bounds.Size;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(size)); // hit-testing surface for hover
        if (Log == null) return;

        const double dip = 1; // Avalonia scales text with the rest of the visual tree
        const double padL = 52, padR = 56, padT = 10, padB = 26;
        var plot = new Rect(padL, padT, Math.Max(0, size.Width - padL - padR), Math.Max(0, size.Height - padT - padB));
        if (plot.Width < 60 || plot.Height < 50) return;

        // ---- snapshot the data we need for the visible window ----
        double viewStart, viewEnd, plan, since;
        bool live, bucketed;
        int count;
        DateTime? startClock;
        _pts.Clear();
        lock (Log.Sync)
        {
            var l = Log;
            count = l.Count;
            plan = _plan;
            startClock = l.StartClock;
            live = IsLive(l);
            since = l.SecondsSinceLastSample;
            double head = l.LastT + (live ? Math.Min(since, 1.0) : 0);

            if (_windowSec > 0)
            {
                viewEnd = Math.Max(head, _windowSec);
                viewStart = viewEnd - _windowSec;
            }
            else
            {
                viewStart = 0;
                viewEnd = Math.Max(head, 60);
            }

            double span = viewEnd - viewStart;
            double secPerPx = span / plot.Width;
            bucketed = secPerPx > 0.75;
            if (!bucketed)
            {
                for (int i = Math.Max(0, l.LowerBound(viewStart) - 1); i < count; i++)
                {
                    var s = l.Samples[i];
                    _pts.Add(new Pt(s.T, s.Mbps, s.Mbps, s.Mbps));
                }
            }
            else
            {
                double bs = IperfLog.BucketSizes[^1];
                foreach (var b in IperfLog.BucketSizes)
                    if (b >= secPerPx * 2) { bs = b; break; }
                var buckets = l.Buckets(bs);
                int lo = 0, hi = buckets.Count;
                while (lo < hi)
                {
                    int mid = (lo + hi) >>> 1;
                    if (buckets[mid].T1 < viewStart) lo = mid + 1; else hi = mid;
                }
                for (int i = Math.Max(0, lo - 1); i < buckets.Count; i++)
                {
                    var b = buckets[i];
                    double tc = Math.Min((b.T0 + b.T1) / 2, l.LastT);
                    _pts.Add(new Pt(tc, b.Avg, b.Min, b.Max));
                }
            }
        }

        // New point "grows" out of the previous one for a smooth hand-off.
        if (live && !bucketed && _pts.Count >= 2 && since < 0.35)
        {
            double p = Ease(since / 0.35);
            var a = _pts[^2];
            var b = _pts[^1];
            double v = a.V + (b.V - a.V) * p;
            _pts[^1] = new Pt(a.T + (b.T - a.T) * p, v, v, v);
        }

        // ---- y scale (eased) ----
        double visMax = 0;
        foreach (var p in _pts)
            if (p.T >= viewStart - 2) visMax = Math.Max(visMax, bucketed ? p.Hi : p.V);
        int maxTicks = Math.Max(3, (int)(plot.Height / 48));
        var (top, _) = IperfLog.NiceScale(Math.Max(visMax, plan) * 1.02, maxTicks);
        if (count == 0) top = _yMaxTarget > 0 ? _yMaxTarget : top; // don't rescale while waiting
        _yMaxTarget = top;
        if (_yMax <= 0) _yMax = top;
        double yMax = _yMax;
        var (_, step) = IperfLog.NiceScale(_yMaxTarget, maxTicks);

        double spanT = viewEnd - viewStart;
        double X(double t) => plot.Left + (t - viewStart) / spanT * plot.Width;
        double Y(double v) => plot.Bottom - Math.Clamp(v / yMax, 0, 1.02) * plot.Height;

        // ---- grid + axis labels ----
        for (double v = 0; v <= yMax + step * 0.02; v += step)
        {
            double y = Snap(Y(v));
            dc.DrawLine(GridPen, new Point(plot.Left, y), new Point(plot.Right, y));
            DrawText(dc, v.ToString("N0"), plot.Left - 9, y, LabelBrush, 11, dip, HAlign.Right);
            DrawText(dc, (v / 8).ToString(v / 8 % 1 == 0 ? "0" : "0.#"), plot.Right + 9, y, LabelBrush, 11, dip, HAlign.Left);
        }

        int maxXTicks = Math.Max(2, (int)(plot.Width / 95));
        double tStep = IperfLog.TimeSteps[^1];
        foreach (var s in IperfLog.TimeSteps)
            if (spanT / s <= maxXTicks) { tStep = s; break; }
        for (double t = Math.Ceiling(viewStart / tStep) * tStep; t <= viewEnd + 1e-6; t += tStep)
        {
            double x = Snap(X(t));
            dc.DrawLine(GridPen, new Point(x, plot.Bottom), new Point(x, plot.Bottom + 4));
            DrawText(dc, IperfLog.Elapsed(t), x, plot.Bottom + 14, LabelBrush, 11, dip, HAlign.Center);
        }

        // ---- plan line ----
        if (plan > 0 && plan <= yMax)
        {
            double y = Snap(Y(plan));
            dc.DrawLine(PlanPen, new Point(plot.Left, y), new Point(plot.Right, y));
            DrawText(dc, $"plan {plan:N0}", plot.Right - 6, y - 9, AmberBrush, 11, dip, HAlign.Right);
        }

        if (count == 0)
        {
            DrawText(dc, "Waiting for data…", plot.Left + plot.Width / 2, plot.Top + plot.Height / 2,
                LabelBrush, 15, dip, HAlign.Center);
            return;
        }

        // ---- data ----
        using (dc.PushClip(new Rect(plot.Left, plot.Top - 4, plot.Width + 1, plot.Height + 4)))
        {
            if (_pts.Count >= 2)
            {
                if (bucketed)
                {
                    var band = new StreamGeometry();
                    using (var g = band.Open())
                    {
                        g.BeginFigure(new Point(X(_pts[0].T), Y(_pts[0].Hi)), true);
                        for (int i = 1; i < _pts.Count; i++) g.LineTo(new Point(X(_pts[i].T), Y(_pts[i].Hi)));
                        for (int i = _pts.Count - 1; i >= 0; i--) g.LineTo(new Point(X(_pts[i].T), Y(_pts[i].Lo)));
                        g.EndFigure(true);
                    }
                    dc.DrawGeometry(BandBrush, null, band);
                }

                var area = new StreamGeometry();
                using (var g = area.Open())
                {
                    g.BeginFigure(new Point(X(_pts[0].T), plot.Bottom), true);
                    foreach (var p in _pts) g.LineTo(new Point(X(p.T), Y(p.V)));
                    g.LineTo(new Point(X(_pts[^1].T), plot.Bottom));
                    g.EndFigure(true);
                }
                dc.DrawGeometry(AreaBrush, null, area);

                var line = new StreamGeometry();
                using (var g = line.Open())
                {
                    g.BeginFigure(new Point(X(_pts[0].T), Y(_pts[0].V)), false);
                    for (int i = 1; i < _pts.Count; i++) g.LineTo(new Point(X(_pts[i].T), Y(_pts[i].V)));
                    g.EndFigure(false);
                }
                dc.DrawGeometry(null, LinePen, line);
            }
        }

        if (_pts.Count > 0 && live)
        {
            var head = new Point(X(_pts[^1].T), Y(_pts[^1].V));
            double pulse = 6 + 2.5 * (0.5 + 0.5 * Math.Cos(Environment.TickCount64 / 1000.0 * Math.PI * 1.25));
            dc.DrawEllipse(GlowBrush, null, head, pulse, pulse);
            dc.DrawEllipse(AccentBrush, null, head, 3.5, 3.5);
        }

        // ---- hover ----
        if (_hover is { } h && plot.Contains(h) && _pts.Count > 0)
        {
            double t = viewStart + (h.X - plot.Left) / plot.Width * spanT;
            int best = 0;
            double bestD = double.MaxValue;
            for (int i = 0; i < _pts.Count; i++)
            {
                double d = Math.Abs(_pts[i].T - t);
                if (d < bestD) { bestD = d; best = i; }
            }
            var p = _pts[best];
            double x = X(p.T), y = Y(p.V);
            dc.DrawLine(CrossPen, new Point(Snap(x), plot.Top), new Point(Snap(x), plot.Bottom));
            dc.DrawEllipse(TextBrush, null, new Point(x, y), 4, 4);
            dc.DrawEllipse(AccentBrush, null, new Point(x, y), 2.5, 2.5);

            string l1 = $"{IperfLog.Mbps(p.V)} Mbps   {p.V / 8:0.0} MB/s";
            string l2 = bucketed ? $"range {IperfLog.Mbps(p.Lo)} – {IperfLog.Mbps(p.Hi)} Mbps" : "";
            string l3 = $"+{IperfLog.Elapsed(p.T)}" + (startClock is { } sc ? $"   ·   {sc.AddSeconds(p.T):HH:mm:ss}" : "");
            var f1 = Text(l1, TextBrush, 13, dip, FaceBold);
            var f2 = l2.Length > 0 ? Text(l2, LabelBrush, 11.5, dip) : null;
            var f3 = Text(l3, LabelBrush, 11.5, dip);
            double w = Math.Max(f1.Width, Math.Max(f2?.Width ?? 0, f3.Width)) + 22;
            double hgt = 14 + f1.Height + (f2 != null ? f2.Height + 2 : 0) + f3.Height + 2;
            double bx = x + 14 + w > plot.Right ? x - 14 - w : x + 14;
            double by = Math.Clamp(y - hgt / 2, plot.Top, plot.Bottom - hgt);
            dc.DrawRectangle(TipBg, TipPen, new Rect(bx, by, w, hgt), 8, 8);
            double ty = by + 7;
            dc.DrawText(f1, new Point(bx + 11, ty)); ty += f1.Height + 2;
            if (f2 != null) { dc.DrawText(f2, new Point(bx + 11, ty)); ty += f2.Height + 2; }
            dc.DrawText(f3, new Point(bx + 11, ty));
        }
    }

    enum HAlign { Left, Center, Right }

    static void DrawText(DrawingContext dc, string s, double x, double yCenter, IBrush b, double size, double dip, HAlign a)
    {
        var ft = Text(s, b, size, dip);
        double left = a switch { HAlign.Right => x - ft.Width, HAlign.Center => x - ft.Width / 2, _ => x };
        dc.DrawText(ft, new Point(left, yCenter - ft.Height / 2));
    }

    static FormattedText Text(string s, IBrush b, double size, double dip, Typeface? face = null) =>
        new(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face ?? Face, size * dip, b);

    static double Snap(double v) => Math.Round(v) + 0.5;
    static double Ease(double p) { p = Math.Clamp(p, 0, 1); return 1 - Math.Pow(1 - p, 3); }

    static IImmutableBrush Solid(Color c) => new ImmutableSolidColorBrush(c);

    static IPen MakePen(IImmutableBrush b, double w, bool round = false, double[]? dash = null) =>
        new ImmutablePen(b, w,
            dash != null ? new ImmutableDashStyle(dash, 0) : null,
            round ? PenLineCap.Round : PenLineCap.Flat,
            round ? PenLineJoin.Round : PenLineJoin.Miter);
}
