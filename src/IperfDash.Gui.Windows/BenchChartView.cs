using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace IperfDash;

/// <summary>
/// Benchmark results as grouped horizontal bars: one row per server, a download bar and an upload bar.
/// Click a row to select that server.
/// </summary>
public sealed class BenchChartView : FrameworkElement
{
    static readonly Brush DownBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x4C, 0xC2, 0xFF)));
    static readonly Brush UpBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x3D, 0xD6, 0x8C)));
    static readonly Brush TrackBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x1D, 0x23, 0x2C)));
    static readonly Brush SelBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x28, 0x32, 0x3F)));
    static readonly Brush LabelBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x7D, 0x86, 0x94)));
    static readonly Brush TextBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xE6, 0xE8, 0xEB)));
    static readonly Brush RedBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xFF, 0x5C, 0x5C)));

    static readonly Typeface Face = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal,
        FontWeights.Normal, FontStretches.Normal);
    static readonly Typeface FaceBold = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal,
        FontWeights.SemiBold, FontStretches.Normal);

    List<ServerScore> _rows = new();
    ServerScore? _selected;
    string _empty = "";

    /// <summary>Raised when the user clicks a server's row.</summary>
    public event Action<ServerScore>? RowClicked;

    public BenchChartView()
    {
        Cursor = Cursors.Hand;
    }

    /// <summary>Shows <paramref name="rows"/> (best first), or <paramref name="empty"/> when there are none.</summary>
    public void SetRows(List<ServerScore> rows, ServerScore? selected, string empty)
    {
        _rows = rows;
        _selected = selected;
        _empty = empty;
        InvalidateVisual();
    }

    const double LabelW = 230, Top = 22, ValueW = 96;

    double RowH => _rows.Count == 0 ? 0 : Math.Min(44, (ActualHeight - Top - 4) / _rows.Count);

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        double y = e.GetPosition(this).Y - Top;
        if (y >= 0 && RowH > 0 && (int)(y / RowH) is var i && i < _rows.Count) RowClicked?.Invoke(_rows[i]);
        base.OnMouseLeftButtonDown(e);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        double dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h)); // whole area clickable

        // legend
        double lx = LabelW;
        dc.DrawRoundedRectangle(DownBrush, null, new Rect(lx, 5, 10, 10), 2, 2);
        lx += 16 + DrawText(dc, "Download", lx + 16, 10, LabelBrush, 11.5, dip) + 18;
        dc.DrawRoundedRectangle(UpBrush, null, new Rect(lx, 5, 10, 10), 2, 2);
        DrawText(dc, "Upload   (Mbps, both rounds weighted by length)", lx + 16, 10, LabelBrush, 11.5, dip);

        if (_rows.Count == 0)
        {
            DrawText(dc, _empty, w / 2, h / 2, LabelBrush, 13, dip, center: true);
            return;
        }

        double max = Math.Max(1, _rows.Max(r => Math.Max(r.Down, r.Up)));
        double barL = LabelW, barW = Math.Max(20, w - LabelW - ValueW);
        double rowH = RowH, barH = Math.Max(4, Math.Min(12, (rowH - 10) / 2));
        for (int i = 0; i < _rows.Count; i++)
        {
            var r = _rows[i];
            double y0 = Top + i * rowH;
            if (ReferenceEquals(r, _selected))
                dc.DrawRoundedRectangle(SelBrush, null, new Rect(0, y0 + 1, w, rowH - 2), 7, 7);
            double mid = y0 + rowH / 2;
            string name = Fit($"{(r.Rank > 0 ? r.Rank + ".  " : "")}{r.Name}", 34);
            DrawText(dc, name, 10, mid - 7, TextBrush, 12.5, dip, bold: true);
            DrawText(dc, Fit(r.Host, 40), 10, mid + 9, LabelBrush, 11, dip);

            Bar(r.Down, mid - barH - 1, DownBrush);
            Bar(r.Up, mid + 1, UpBrush);

            void Bar(double v, double y, Brush b)
            {
                dc.DrawRoundedRectangle(TrackBrush, null, new Rect(barL, y, barW, barH), 3, 3);
                if (v > 0) dc.DrawRoundedRectangle(b, null, new Rect(barL, y, Math.Max(3, v / max * barW), barH), 3, 3);
                string t = v < 0 ? "–" : v == 0 ? "failed" : IperfLog.Mbps(v);
                DrawText(dc, t, barL + barW + 10, y + barH / 2, v == 0 ? RedBrush : TextBrush, 11.5, dip);
            }
        }
    }

    static string Fit(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";

    static double DrawText(DrawingContext dc, string s, double x, double yCenter, Brush b, double size, double dip,
        bool bold = false, bool center = false)
    {
        var ft = new FormattedText(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, bold ? FaceBold : Face, size, b, dip);
        dc.DrawText(ft, new Point(center ? x - ft.Width / 2 : x, yCenter - ft.Height / 2));
        return ft.Width;
    }

    static T Frozen<T>(T f) where T : Freezable { f.Freeze(); return f; }
}
