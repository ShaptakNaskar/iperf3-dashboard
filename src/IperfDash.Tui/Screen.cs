using System.Text;

namespace IperfDash;

/// <summary>A screen-sized buffer of styled cells that can emit only what changed since the last frame.</summary>
sealed class Grid
{
    public readonly int W, H;
    readonly char[] _ch;
    readonly int[] _fg, _bg;
    readonly bool[] _bold;

    public Grid(int w, int h)
    {
        W = w; H = h;
        _ch = new char[w * h];
        _fg = new int[w * h];
        _bg = new int[w * h];
        _bold = new bool[w * h];
        Array.Fill(_ch, ' ');
        Array.Fill(_fg, Pal.Text);
        Array.Fill(_bg, -1);
    }

    public void Put(int x, int y, string s, int fg, int bg = -1, bool bold = false)
    {
        if (y < 0 || y >= H) return;
        for (int i = 0; i < s.Length; i++)
        {
            int xx = x + i;
            if (xx < 0) continue;
            if (xx >= W - 1) break; // never touch the last column: avoids auto-wrap scrolling
            int k = y * W + xx;
            _ch[k] = s[i]; _fg[k] = fg; _bg[k] = bg; _bold[k] = bold;
        }
    }

    public void Set(int x, int y, char c, int fg, int bg = -1, bool bold = false)
    {
        if (x < 0 || y < 0 || x >= W - 1 || y >= H) return;
        int k = y * W + x;
        _ch[k] = c; _fg[k] = fg; _bg[k] = bg; _bold[k] = bold;
    }

    public char Get(int x, int y) => x >= 0 && y >= 0 && x < W && y < H ? _ch[y * W + x] : ' ';

    public string Diff(Grid? prev)
    {
        bool full = prev == null || prev.W != W || prev.H != H;
        var sb = new StringBuilder();
        int cf = int.MinValue, cb = int.MinValue;
        bool cbold = false;
        for (int y = 0; y < H; y++)
        {
            int first = -1, last = -1;
            for (int x = 0; x < W - 1; x++)
            {
                int k = y * W + x;
                if (full || _ch[k] != prev!._ch[k] || _fg[k] != prev._fg[k] || _bg[k] != prev._bg[k] || _bold[k] != prev._bold[k])
                {
                    if (first < 0) first = x;
                    last = x;
                }
            }
            if (first < 0) continue;
            sb.Append("\x1b[").Append(y + 1).Append(';').Append(first + 1).Append('H');
            for (int x = first; x <= last; x++)
            {
                int k = y * W + x;
                if (_fg[k] != cf || _bg[k] != cb || _bold[k] != cbold)
                {
                    cf = _fg[k]; cb = _bg[k]; cbold = _bold[k];
                    sb.Append("\x1b[0");
                    if (cbold) sb.Append(";1");
                    sb.Append(";38;2;").Append((cf >> 16) & 255).Append(';').Append((cf >> 8) & 255).Append(';').Append(cf & 255);
                    if (cb >= 0) sb.Append(";48;2;").Append((cb >> 16) & 255).Append(';').Append((cb >> 8) & 255).Append(';').Append(cb & 255);
                    sb.Append('m');
                }
                sb.Append(_ch[k]);
            }
        }
        if (sb.Length > 0) sb.Append("\x1b[0m");
        return sb.ToString();
    }

    public string ToPlain()
    {
        var sb = new StringBuilder();
        for (int y = 0; y < H; y++)
        {
            sb.Append(_ch, y * W, W - 1);
            sb.Append('\n');
        }
        return sb.ToString();
    }
}

static class Pal
{
    public const int Text = 0xE6E8EB, Muted = 0x8B93A1, Dim = 0x5A6270, GridLine = 0x2A303B,
        Accent = 0x4CC2FF, Head = 0xFFFFFF, Green = 0x3DD68C, Amber = 0xF5A524, Red = 0xFF5C5C,
        Blue = 0x4CC2FF, TabBg = 0x28323F, Track = 0x2A303B, PanelBg = 0x161A21, Input = 0xFFFFFF;

    static readonly int[] FillRamp = { 0x2B6E90, 0x24607E, 0x1E526C, 0x19455B, 0x14394B, 0x102E3C };

    public static int Fill(int row, int rows) => FillRamp[Math.Min(FillRamp.Length - 1, row * FillRamp.Length / Math.Max(1, rows))];
}

