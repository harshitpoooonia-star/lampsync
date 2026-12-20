using System;

public static class BandEnergy {
  public const double BassHz = 150;
  const float Gain = 4f;  // rms -> 0..1: typical loud music sits around 0.2 rms

  // interleaved stereo float samples [offset, offset+count). Stateless: one 20 ms block in, one frame out.
  public static AudioFrame Analyze(float[] s, int offset, int count, int sampleRate) {
    int frames = count / 2;
    if (s == null || frames <= 0 || sampleRate <= 0) return new AudioFrame(0, 0, 0);
    double l2 = 0, r2 = 0, b2 = 0, lp = 0;
    double a = 1 - Math.Exp(-2 * Math.PI * BassHz / sampleRate);
    for (int i = 0; i < frames; i++) {
      double l = Clean(s[offset + 2 * i]), r = Clean(s[offset + 2 * i + 1]);
      l2 += l * l; r2 += r * r;
      lp += a * ((l + r) * 0.5 - lp);
      b2 += lp * lp;
    }
    return new AudioFrame(Level(l2 / frames), Level(r2 / frames), Level(b2 / frames));
  }

  static double Clean(float v) { return float.IsNaN(v) || float.IsInfinity(v) ? 0 : v; }
  static float Level(double meanSquare) { return (float)Math.Min(1, Math.Sqrt(meanSquare) * Gain); }
}
