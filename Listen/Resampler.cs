using System;

// Mono float samples at any rate -> 16-bit samples at 16 kHz (what the Windows speech recogniser wants).
// Averages the input samples that fall into each output sample; carries its phase between calls.
public class Resampler16k {
  public const int OutRate = 16000;
  double acc; int cnt, phase;

  public int Feed(float[] x, int n, int rate, short[] outBuf) {
    if (rate <= 0) return 0;
    int o = 0;
    for (int i = 0; i < n; i++) {
      float v = x[i]; if (float.IsNaN(v) || float.IsInfinity(v)) v = 0;
      acc += v; cnt++; phase += OutRate;
      if (phase >= rate) {
        phase -= rate;
        double s = acc / cnt * 32767.0;
        if (o < outBuf.Length) outBuf[o++] = (short)Math.Max(-32768, Math.Min(32767, s));
        acc = 0; cnt = 0;
      }
    }
    return o;
  }
}
