using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using NAudio.Wave;

// Plays clicks and listens with the laptop mic: the gap between "played" and "heard" is the sound path's lag
// (output buffer + Bluetooth). Lamp lag (IrBudget.LagSeconds) is subtracted when the delay is applied.
public static class DelayCalibrator {
  // mic: mono samples starting at mic start. clickPlayedAtSec: when Play() was called, on the same clock.
  public static double OffsetMs(float[] mic, int rate, double clickPlayedAtSec) {
    if (mic == null || rate <= 0 || mic.Length == 0) return double.NaN;
    int start = (int)Math.Max(0, clickPlayedAtSec * rate);
    int before = Math.Min(start, mic.Length);
    float noise = 0.002f;
    if (before > rate / 50) {
      float[] a = new float[before];
      for (int i = 0; i < before; i++) a[i] = Math.Abs(Clean(mic[i]));
      Array.Sort(a); noise = Math.Max(noise, a[(int)(before * 0.98)]);
    }
    float thr = Math.Max(0.03f, 6 * noise);
    int end = Math.Min(mic.Length, start + 2 * rate);
    for (int i = start; i < end; i++)
      if (Math.Abs(Clean(mic[i])) > thr) return (i / (double)rate - clickPlayedAtSec) * 1000.0;
    return double.NaN;
  }

  static float Clean(float v) { return float.IsNaN(v) || float.IsInfinity(v) ? 0 : v; }

  // SoundDelayMs to use for a measured round trip: sound lag minus the lamps' own lag, within the slider's range.
  public static int ToSliderMs(double offsetMs) {
    if (double.IsNaN(offsetMs)) return -1;
    return (int)Math.Max(0, Math.Min(500, Math.Round(offsetMs - IrBudget.LagSeconds * 1000)));
  }

  // Hardware part: 3 clicks through the default output, mic on the default input. Returns median offset ms or NaN.
  public static double Measure() {
    const int Rate = 44100;
    List<float> mic = new List<float>(); object sync = new object();
    Stopwatch clock = new Stopwatch();
    WaveInEvent input = new WaveInEvent { WaveFormat = new WaveFormat(Rate, 16, 1), BufferMilliseconds = 20 };
    input.DataAvailable += delegate (object s, WaveInEventArgs e) {
      lock (sync) for (int i = 0; i + 1 < e.BytesRecorded; i += 2) mic.Add(BitConverter.ToInt16(e.Buffer, i) / 32768f);
    };
    List<double> playedAt = new List<double>();
    BufferedWaveProvider prov = new BufferedWaveProvider(new WaveFormat(Rate, 16, 1)) { ReadFully = true, BufferDuration = TimeSpan.FromSeconds(2) };
    WaveOutEvent output = new WaveOutEvent { DesiredLatency = 60 };
    try {
      output.Init(prov); output.Play();
      input.StartRecording(); clock.Start();
      Thread.Sleep(400);
      byte[] click = new byte[(int)(Rate * 0.004) * 2];
      for (int i = 0; i < click.Length / 2; i++) { short v = (short)(26000 * Math.Sin(2 * Math.PI * 2000 * i / Rate)); click[2 * i] = (byte)(v & 255); click[2 * i + 1] = (byte)(v >> 8); }
      for (int n = 0; n < 3; n++) {
        prov.ClearBuffer(); playedAt.Add(clock.Elapsed.TotalSeconds); prov.AddSamples(click, 0, click.Length);
        Thread.Sleep(1100);
      }
    } finally { try { input.StopRecording(); } catch { } input.Dispose(); output.Dispose(); }
    float[] m; lock (sync) m = mic.ToArray();
    List<double> res = new List<double>();
    foreach (double at in playedAt) {
      float[] seg = m;   // each click is judged against its own quiet lead-in by OffsetMs
      double off = OffsetMs(Slice(seg, (int)((at - 0.3) * Rate)), Rate, 0.3);
      if (!double.IsNaN(off) && off >= 0) res.Add(off);
    }
    if (res.Count == 0) return double.NaN;
    res.Sort(); return res[res.Count / 2];
  }

  static float[] Slice(float[] a, int from) {
    from = Math.Max(0, Math.Min(a.Length, from)); float[] r = new float[a.Length - from]; Array.Copy(a, from, r, 0, r.Length); return r;
  }
}
