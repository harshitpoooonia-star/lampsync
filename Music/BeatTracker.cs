using System;

// Tempo from the bass band: onset envelope at 200 Hz, autocorrelation over the last 8 s, 80-200 BPM.
public class BeatTracker {
  const int Rate = 200;                 // envelope frames per second
  const int Len = Rate * 8;
  const double MinBpm = 80, MaxBpm = 200, MinCorr = 0.3;
  readonly int sr, hop;
  readonly double[] onset = new double[Len];   // ring, indexed by absolute frame % Len
  readonly double alpha;
  double lp, hopMax, prevEnv;
  int inHop;
  long frame;                           // frames completed so far
  double period = 0;                    // beat period in envelope frames, 0 = no tempo
  int phase;                            // frames since last beat

  public BeatTracker(int sampleRate) {
    sr = sampleRate; hop = Math.Max(1, sampleRate / Rate);
    alpha = 1 - Math.Exp(-2 * Math.PI * BandEnergy.BassHz / sampleRate);
  }

  public double? Bpm { get { return period > 0 ? (double?)(60.0 * Rate / period) : null; } }

  // Seconds until the next expected beat; NaN when there is no steady tempo.
  public double SecondsToNextBeat() {
    if (period <= 0) return double.NaN;
    double sinceFrames = phase + (double)inHop / hop;
    double t = (period - sinceFrames) / Rate;
    while (t < 0) t += period / Rate;
    return t;
  }

  public void Feed(float[] s, int offset, int count) {
    int frames = count / 2;
    for (int i = 0; i < frames; i++) {
      double m = (Clean(s[offset + 2 * i]) + Clean(s[offset + 2 * i + 1])) * 0.5;
      lp += alpha * (m - lp);
      double v = Math.Abs(lp);
      if (v > hopMax) hopMax = v;
      if (++inHop >= hop) {
        double on = Math.Max(0, hopMax - prevEnv);
        prevEnv = hopMax; hopMax = 0; inHop = 0;
        onset[frame % Len] = on; frame++; phase++;
        if (frame % 20 == 0) Analyse();   // every 100 ms
      }
    }
  }

  static double Clean(float v) { return float.IsNaN(v) || float.IsInfinity(v) ? 0 : v; }

  double At(long idx) { return onset[((idx % Len) + Len) % Len]; }

  void Analyse() {
    int n = (int)Math.Min(frame, Len);
    int minLag = (int)Math.Floor(60.0 * Rate / MaxBpm), maxLag = (int)Math.Ceiling(60.0 * Rate / MinBpm);
    if (n < maxLag * 3) { period = 0; return; }
    double mean = 0;
    for (int k = 0; k < n; k++) mean += At(frame - 1 - k);
    mean /= n;
    double r0 = 0;
    for (int k = 0; k < n; k++) { double x = At(frame - 1 - k) - mean; r0 += x * x; }
    if (r0 < 1e-12) { period = 0; return; }
    double[] r = new double[maxLag + 2];
    for (int lag = minLag - 1; lag <= maxLag + 1; lag++) {
      double sum = 0;
      for (int k = 0; k + lag < n; k++) sum += (At(frame - 1 - k) - mean) * (At(frame - 1 - k - lag) - mean);
      r[lag] = sum / r0 * n / Math.Max(1, n - lag);
    }
    int best = minLag;
    for (int lag = minLag; lag <= maxLag; lag++) if (r[lag] > r[best]) best = lag;
    if (r[best] < MinCorr || r[best] < r[best - 1] || r[best] < r[best + 1]) { period = 0; return; }
    double d = r[best - 1] - 2 * r[best] + r[best + 1];
    double p = d != 0 ? best + 0.5 * (r[best - 1] - r[best + 1]) / d : best;   // parabolic peak
    period = p;
    // phase: shift of the beat grid that collects the most onset energy
    int per = (int)Math.Round(p), bestPh = 0; double bestScore = -1;
    for (int ph = 0; ph < per; ph++) {
      double score = 0;
      for (int j = 0; j * p < n - 2; j++) {
        long idx = frame - 1 - ph - (long)Math.Round(j * p);
        score += At(idx - 1) + At(idx) + At(idx + 1);
      }
      if (score > bestScore) { bestScore = score; bestPh = ph; }
    }
    phase = bestPh + 1;
  }
}
