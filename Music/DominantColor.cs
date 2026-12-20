using System;
using System.Drawing;

public static class DominantColor {
  const int Buckets = 12;

  // BGRA pixels (w*h*4). Up to two colours, most dominant first; null if the image is (nearly) all black.
  // Near-black pixels are skipped so a dark cover's background doesn't win; greys only count when nothing is colourful.
  public static Color[] Palette(byte[] bgra, int w, int h) {
    if (bgra == null || w <= 0 || h <= 0 || bgra.Length < w * h * 4) return null;
    double[] wt = new double[Buckets], r = new double[Buckets], g = new double[Buckets], b = new double[Buckets];
    double greyW = 0, gr = 0, gg = 0, gb = 0;
    for (int i = 0; i < w * h; i++) {
      int bb = bgra[4 * i], gn = bgra[4 * i + 1], rr = bgra[4 * i + 2];
      int mx = Math.Max(rr, Math.Max(gn, bb)), mn = Math.Min(rr, Math.Min(gn, bb));
      if (mx < 40) continue;
      double s = (mx - mn) / (double)mx, v = mx / 255.0;
      if (s < 0.2) { greyW += v; gr += rr * v; gg += gn * v; gb += bb * v; continue; }
      double hue = Hue(rr, gn, bb, mx, mn);
      int k = (int)(hue / 360 * Buckets) % Buckets;
      double ww = s * s * v;
      wt[k] += ww; r[k] += rr * ww; g[k] += gn * ww; b[k] += bb * ww;
    }
    int top = 0;
    for (int k = 1; k < Buckets; k++) if (wt[k] > wt[top]) top = k;
    if (wt[top] <= 0) {
      if (greyW <= 0) return null;
      Color gc = Color.FromArgb((int)(gr / greyW), (int)(gg / greyW), (int)(gb / greyW));
      return new Color[] { gc, gc };
    }
    Color first = Avg(r, g, b, wt, top);
    int second = -1;
    for (int k = 0; k < Buckets; k++) {
      int dist = Math.Min((k - top + Buckets) % Buckets, (top - k + Buckets) % Buckets);
      if (dist >= 2 && wt[k] >= 0.25 * wt[top] && (second < 0 || wt[k] > wt[second])) second = k;
    }
    return new Color[] { first, second < 0 ? first : Avg(r, g, b, wt, second) };
  }

  static Color Avg(double[] r, double[] g, double[] b, double[] w, int k) { return Color.FromArgb((int)(r[k] / w[k]), (int)(g[k] / w[k]), (int)(b[k] / w[k])); }

  static double Hue(int r, int g, int b, int mx, int mn) {
    double d = mx - mn, h;
    if (mx == r) h = ((g - b) / d) % 6; else if (mx == g) h = (b - r) / d + 2; else h = (r - g) / d + 4;
    h *= 60; return h < 0 ? h + 360 : h;
  }
}

// Which colours the lamps show: the cover's when asked and available, otherwise the screen's.
public static class ColorChoice {
  public static Color[] Choose(bool useCover, Color[] cover, Color screenLeft, Color screenRight) {
    if (useCover && cover != null && cover.Length >= 2) return new Color[] { cover[0], cover[1] };
    return new Color[] { screenLeft, screenRight };
  }
}
