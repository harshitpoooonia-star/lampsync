using System;
using System.Drawing;

// Screen picks the colour, music picks the timing and strength. Never blocks, never exceeds IrBudget.
public class LampMixer {
  const double FlashLen = 0.12, Keepalive = 2.0;
  struct Flash { public int Lamp; public bool White; }   // Lamp -1 = both

  readonly ILampSink sink;
  readonly Func<double> now;
  readonly DelayLine<Flash> pending = new DelayLine<Flash>();
  readonly double[] flashUntil = new double[2];
  readonly Color[] lastColor = new Color[2];
  readonly float[] lastBr = { -1, -1 };
  readonly double[] lastAt = { -100, -100 };
  readonly Color[] screen = { Color.White, Color.White };
  double lastBeatAbs = -1e9, tokens, tokenAt = -1, capacity;
  int beatCount;
  bool dropFired;

  public bool PingPong;
  public int SoundDelayMs;
  public int SendFailures, Dropped, Sent;

  public LampMixer(ILampSink sink, Func<double> now) { this.sink = sink; this.now = now; }

  public void Tick(Color screenLeft, Color screenRight, AudioFrame f, MusicState s, double secondsToBeat, float volume01) {
    double t = now();
    Refill(t);
    screen[0] = screenLeft; screen[1] = screenRight;
    float intensity = VolumeCurve.Intensity(volume01);

    if (!double.IsNaN(secondsToBeat) && secondsToBeat >= 0 && secondsToBeat < 10) {
      double beatAbs = t + secondsToBeat;
      if (Math.Abs(beatAbs - lastBeatAbs) > 0.15) {
        pending.Add(beatAbs + SoundDelayMs / 1000.0 - IrBudget.LagSeconds, new Flash { Lamp = PingPong ? beatCount % 2 : -1 });
        lastBeatAbs = beatAbs; beatCount++;
      }
    }
    if (s == MusicState.Drop) { if (!dropFired) { pending.Add(t, new Flash { Lamp = -1, White = true }); dropFired = true; } }
    else dropFired = false;

    foreach (Flash fl in pending.PopDue(t)) {
      for (int i = 0; i < 2; i++) {
        if (fl.Lamp >= 0 && fl.Lamp != i) continue;
        Color c = fl.White ? Color.White : screen[i];
        flashUntil[i] = t + FlashLen;
        Send(i, c, intensity, true, t);
      }
    }

    float tension = s == MusicState.Buildup ? 0.6f : 1f;
    for (int i = 0; i < 2; i++) {
      if (t < flashUntil[i]) continue;
      float level = Clamp01(i == 0 ? f.Left : f.Right);
      Send(i, screen[i], intensity * (0.35f + 0.65f * level) * 0.7f * tension, false, t);
    }
  }

  void Refill(double t) {
    capacity = Math.Max(3, IrBudget.CommandsPerSecond * 0.25);
    if (tokenAt < 0) { tokens = capacity; tokenAt = t; return; }
    tokens = Math.Min(capacity, tokens + (t - tokenAt) * IrBudget.CommandsPerSecond);
    tokenAt = t;
  }

  void Send(int i, Color c, float br, bool priority, double t) {
    bool same = c.ToArgb() == lastColor[i].ToArgb() && Math.Abs(br - lastBr[i]) < 0.03f;
    if (same && t - lastAt[i] < Keepalive) return;
    if (tokens < (priority ? 1 : 2)) { if (priority) Dropped++; return; }
    tokens -= 1;
    try { sink.Send(i, c, br); Sent++; } catch { SendFailures++; }   // a dead board must not stall audio
    lastColor[i] = c; lastBr[i] = br; lastAt[i] = t;
  }

  static float Clamp01(float v) { return float.IsNaN(v) ? 0 : v < 0 ? 0 : v > 1 ? 1 : v; }
}
