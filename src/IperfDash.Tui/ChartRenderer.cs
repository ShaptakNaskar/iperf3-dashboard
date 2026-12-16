namespace IperfDash;

/// <summary>Braille area chart of the visible time window (2x4 dots per cell). Call under the log's lock.</summary>
static class ChartRenderer
{
    public static void Draw(Grid g, IperfLog l, int top, int rows, int left, int cols, double plan, int count, double win)
    {
        int pw = cols * 2, ph = rows * 4;
        bool live = l.State == RunState.Running && l.LastSampleTicks != 0 && (DateTime.UtcNow - l.LastGrowthUtc).TotalSeconds < 5;
        double since = l.SecondsSinceLastSample;
        double head = l.LastT + (live ? Math.Min(since, 1.0) : 0);
        double v0, v1;
        if (win > 0) { v1 = Math.Max(head, win); v0 = v1 - win; }
        else { v0 = 0; v1 = Math.Max(head, 60); }
        double span = v1 - v0;

        // Value per pixel column (NaN = no data). Several samples per column -> average; fewer -> interpolate.
        var colV = new double[pw];
        Array.Fill(colV, double.NaN);
        int i0 = Math.Max(0, l.LowerBound(v0) - 1);
        var s = l.Samples;
        int inView = count - i0;
        double visMax = 0;
        if (inView > pw)
        {
            var sum = new double[pw];
            var n = new int[pw];
            for (int i = i0; i < count; i++)
            {
                int px = (int)((s[i].T - v0) / span * pw);
                if (px < 0 || px >= pw) continue;
                sum[px] += s[i].Mbps; n[px]++;
                visMax = Math.Max(visMax, s[i].Mbps);
            }
            for (int px = 0; px < pw; px++) if (n[px] > 0) colV[px] = sum[px] / n[px];
        }
        else
        {
            double prevX = double.NaN, prevV = 0;
            for (int i = i0; i < count; i++)
            {
                double xx = (s[i].T - v0) / span * pw, vv = s[i].Mbps;
                if (i == count - 1 && live && since < 0.35 && !double.IsNaN(prevX))
                {
                    double p = 1 - Math.Pow(1 - Math.Clamp(since / 0.35, 0, 1), 3);
                    xx = prevX + (xx - prevX) * p;
                    vv = prevV + (vv - prevV) * p;
                }
                if (xx >= 0) visMax = Math.Max(visMax, vv);
                if (!double.IsNaN(prevX))
                {
                    for (int px = (int)Math.Ceiling(prevX); px <= (int)Math.Floor(xx); px++)
                    {
                        if (px < 0 || px >= pw) continue;
                        double f = xx > prevX ? (px - prevX) / (xx - prevX) : 1;
                        colV[px] = prevV + (vv - prevV) * f;
                    }
                }
                else if (xx >= 0 && xx < pw) colV[(int)xx] = vv;
                prevX = xx; prevV = vv;
            }
        }

        var (yMax, step) = IperfLog.NiceScale(Math.Max(visMax, plan) * 1.02, Math.Max(2, rows / 3));
        int PixY(double v) => (ph - 1) - (int)Math.Round(Math.Clamp(v / yMax, 0, 1) * (ph - 1));

        // Rasterise into braille dots.
        var line = new bool[pw, ph];
        var fill = new bool[pw, ph];
        int prevY = -1;
        for (int px = 0; px < pw; px++)
        {
            if (double.IsNaN(colV[px])) { prevY = -1; continue; }
            int y = PixY(colV[px]);
            int a = prevY < 0 ? y : Math.Min(prevY, y), b = prevY < 0 ? y : Math.Max(prevY, y);
            for (int yy = a; yy <= b; yy++) line[px, yy] = true;
            for (int yy = y + 1; yy < ph; yy++) fill[px, yy] = true;
            prevY = y;
        }

        int gridRowPlan = plan > 0 && plan <= yMax ? PixY(plan) / 4 : -1;
        var gridRows = new HashSet<int>();
        for (double v = step; v <= yMax + 1e-6; v += step) gridRows.Add(PixY(v) / 4);

        int lastDataCol = -1;
        for (int px = pw - 1; px >= 0; px--) if (!double.IsNaN(colV[px])) { lastDataCol = px / 2; break; }

        ReadOnlySpan<int> bitL = stackalloc int[] { 0x01, 0x02, 0x04, 0x40 };
        ReadOnlySpan<int> bitR = stackalloc int[] { 0x08, 0x10, 0x20, 0x80 };
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                int bits = 0;
                bool hasLine = false, hasFill = false;
                for (int dy = 0; dy < 4; dy++)
                {
                    int py = r * 4 + dy;
                    if (line[c * 2, py]) { bits |= bitL[dy]; hasLine = true; }
                    else if (fill[c * 2, py]) { bits |= bitL[dy]; hasFill = true; }
                    if (line[c * 2 + 1, py]) { bits |= bitR[dy]; hasLine = true; }
                    else if (fill[c * 2 + 1, py]) { bits |= bitR[dy]; hasFill = true; }
                }
                int gx = left + c, gy = top + r;
                if (bits != 0)
                {
                    int col = hasLine ? (live && c == lastDataCol ? Pal.Head : Pal.Accent) : Pal.Fill(r, rows);
                    g.Set(gx, gy, (char)(0x2800 + bits), col);
                }
                else if (r == gridRowPlan) g.Set(gx, gy, c % 2 == 0 ? '╌' : ' ', Pal.Amber);
                else if (gridRows.Contains(r)) g.Set(gx, gy, '─', Pal.GridLine);
                _ = hasFill;
            }
        }

        // Axis labels.
        for (double v = 0; v <= yMax + 1e-6; v += step)
        {
            int r = PixY(v) / 4;
            string lv = v.ToString("N0");
            g.Put(left - 1 - lv.Length, top + r, lv, Pal.Muted);
            g.Put(left + cols + 1, top + r, (v / 8).ToString(v / 8 % 1 == 0 ? "0" : "0.#"), Pal.Muted);
        }
        if (gridRowPlan >= 0) g.Put(left + cols - 9, top + gridRowPlan, $"plan {plan:N0}", Pal.Amber);

        int maxTicks = Math.Max(2, cols / 12);
        double tStep = IperfLog.TimeSteps[^1];
        foreach (var ts in IperfLog.TimeSteps) if (span / ts <= maxTicks) { tStep = ts; break; }
        int lastEnd = -1;
        for (double t = Math.Ceiling(v0 / tStep) * tStep; t <= v1 + 1e-6; t += tStep)
        {
            int cx = left + (int)Math.Round((t - v0) / span * (cols - 1));
            string lab = IperfLog.Elapsed(t);
            int lx = Math.Clamp(cx - lab.Length / 2, left, left + cols - lab.Length);
            if (lx <= lastEnd + 1) continue;
            g.Set(cx, top + rows, '╵', Pal.Dim);
            g.Put(lx, top + rows + 1, lab, Pal.Muted);
            lastEnd = lx + lab.Length;
        }

        if (count == 0)
        {
            string msg = l.Loading ? "loading log…" : "waiting for data…";
            g.Put(left + (cols - msg.Length) / 2, top + rows / 2, msg, Pal.Dim);
        }
    }
}
