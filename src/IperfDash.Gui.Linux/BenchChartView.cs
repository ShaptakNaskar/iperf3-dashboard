using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace IperfDash;

/// <summary>
/// Benchmark results as grouped horizontal bars: one row per server, a download bar and an upload bar.
/// Click a row to select that server.
/// </summary>
public sealed class BenchChartView : Control
{
    static readonly IBrush DownBrush = Solid(Color.FromRgb(0x4C, 0xC2, 0xFF));
    static readonly IBrush UpBrush = Solid(Color.FromRgb(0x3D, 0xD6, 0x8C));
    static readonly IBrush TrackBrush = Solid(Color.FromRgb(0x1D, 0x23, 0x2C));
    static readonly IBrush SelBrush = Solid(Color.FromRgb(0x28, 0x32, 0x3F));
    static readonly IBrush LabelBrush = Solid(Color.FromRgb(0x7D, 0x86, 0x94));
    static readonly IBrush TextBrush = Solid(Color.FromRgb(0xE6, 0xE8, 0xEB));
    static readonly IBrush RedBrush = Solid(Color.FromRgb(0xFF, 0x5C, 0x5C));

    static readonly FontFamily Font = new("Segoe UI Variable Text, Segoe UI");
    static readonly Typeface Face = new(Font, FontStyle.Normal, FontWeight.Normal);
    static readonly Typeface FaceBold = new(Font, FontStyle.Normal, FontWeight.SemiBold);

    List<ServerScore> _rows = new();
    ServerScore? _selected;
    string _empty = "";

    /// <summary>Raised when the user clicks a server's row.</summary>
    public event Action<ServerScore>? RowClicked;

    public BenchChartView()
    {
        Cursor = new Cursor(StandardCursorType.Hand);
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

    double RowH => _rows.Count == 0 ? 0 : Math.Min(44, (Bounds.Height - Top - 4) / _rows.Count);

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        double y = e.GetPosition(this).Y - Top;
        if (y >= 0 && RowH > 0 && (int)(y / RowH) is var i && i < _rows.Count) RowClicked?.Invoke(_rows[i]);
        base.OnPointerPressed(e);
    }

    public override void Render(DrawingContext dc)
    {
        double w = Bounds.Width, h = Bounds.Height;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h)); // whole area clickable

        // legend
        double lx = LabelW;
        dc.DrawRectangle(DownBrush, null, new Rect(lx, 5, 10, 10), 2, 2);
        lx += 16 + DrawText(dc, "Download", lx + 16, 10, LabelBrush, 11.5) + 18;
        dc.DrawRectangle(UpBrush, null, new Rect(lx, 5, 10, 10), 2, 2);
        DrawText(dc, "Upload   (Mbps, both rounds weighted by length)", lx + 16, 10, LabelBrush, 11.5);

        if (_rows.Count == 0)
        {
            DrawText(dc, _empty, w / 2, h / 2, LabelBrush, 13, center: true);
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
                dc.DrawRectangle(SelBrush, null, new Rect(0, y0 + 1, w, rowH - 2), 7, 7);
            double mid = y0 + rowH / 2;
            string name = Fit($"{(r.Rank > 0 ? r.Rank + ".  " : "")}{r.Name}", 34);
            DrawText(dc, name, 10, mid - 7, TextBrush, 12.5, bold: true);
            DrawText(dc, Fit(r.Host, 40), 10, mid + 9, LabelBrush, 11);

            Bar(r.Down, mid - barH - 1, DownBrush);
            Bar(r.Up, mid + 1, UpBrush);

            void Bar(double v, double y, IBrush b)
            {
                dc.DrawRectangle(TrackBrush, null, new Rect(barL, y, barW, barH), 3, 3);
                if (v > 0) dc.DrawRectangle(b, null, new Rect(barL, y, Math.Max(3, v / max * barW), barH), 3, 3);
                string t = v < 0 ? "–" : v == 0 ? "failed" : IperfLog.Mbps(v);
                DrawText(dc, t, barL + barW + 10, y + barH / 2, v == 0 ? RedBrush : TextBrush, 11.5);
            }
        }
    }

    static string Fit(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";

    static double DrawText(DrawingContext dc, string s, double x, double yCenter, IBrush b, double size,
        bool bold = false, bool center = false)
    {
        var ft = new FormattedText(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, bold ? FaceBold : Face, size, b);
        dc.DrawText(ft, new Point(center ? x - ft.Width / 2 : x, yCenter - ft.Height / 2));
        return ft.Width;
    }

    static IImmutableBrush Solid(Color c) => new ImmutableSolidColorBrush(c);
}
