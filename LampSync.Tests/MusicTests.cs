using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Xunit;

public class AudioTests {
  const int SR = 48000;

  static float[] Tone(double hz, double sec, bool left, bool right, double amp = 0.3) {
    int n = (int)(SR * sec); float[] s = new float[n * 2];
    for (int i = 0; i < n; i++) { float v = (float)(amp * Math.Sin(2 * Math.PI * hz * i / SR)); if (left) s[2 * i] = v; if (right) s[2 * i + 1] = v; }
    return s;
  }

  static float[] Clicks(double bpm, double sec) {
    int n = (int)(SR * sec); float[] s = new float[n * 2];
    double period = 60.0 / bpm * SR;
    for (double p = 0; p < n - 50; p += period) for (int k = 0; k < 40; k++) { s[2 * ((int)p + k)] = 0.8f; s[2 * ((int)p + k) + 1] = 0.8f; }
    return s;
  }

  [Fact] public void LeftOnlyToneGivesLeftGreaterThanRight() {
    float[] s = Tone(100, 0.02, true, false);
    AudioFrame f = BandEnergy.Analyze(s, 0, s.Length, SR);
    Assert.True(f.Left > f.Right); Assert.Equal(0f, f.Right);
  }

  [Fact] public void SilenceGivesZerosNoNaN() {
    float[] s = new float[1920];
    AudioFrame f = BandEnergy.Analyze(s, 0, s.Length, SR);
    Assert.Equal(0f, f.Left); Assert.Equal(0f, f.Right); Assert.Equal(0f, f.Bass);
    float[] bad = { float.NaN, float.PositiveInfinity, 0, 0 };
    f = BandEnergy.Analyze(bad, 0, 4, SR);
    Assert.False(float.IsNaN(f.Left) || float.IsNaN(f.Bass));
    f = BandEnergy.Analyze(new float[0], 0, 0, SR);
    Assert.Equal(0f, f.Bass);
  }

  [Fact] public void BassToneRegistersAsBassButTrebleDoesNot() {
    float[] lo = Tone(80, 0.05, true, true), hi = Tone(5000, 0.05, true, true);
    Assert.True(BandEnergy.Analyze(lo, 0, lo.Length, SR).Bass > 3 * BandEnergy.Analyze(hi, 0, hi.Length, SR).Bass);
  }

  static BeatTracker Run(float[] s) {
    BeatTracker b = new BeatTracker(SR);
    for (int o = 0; o < s.Length; o += 1920) b.Feed(s, o, Math.Min(1920, s.Length - o));
    return b;
  }

  [Fact] public void ClickTrack150BpmFoundWithin2() {
    BeatTracker b = Run(Clicks(150, 12));
    Assert.NotNull(b.Bpm); Assert.InRange(b.Bpm.Value, 148, 152);
  }

  [Fact] public void NextBeatWithin30ms() {
    // 12 s of 150 BPM clicks: clicks at k*0.4 s, so the next one after t=12.0 is at 12.0 (exact multiple) -> use 12.1
    float[] s = Clicks(150, 12.1);
    BeatTracker b = Run(s);
    double truth = 0.4 - (12.1 % 0.4);   // seconds to the next click after the end
    double got = b.SecondsToNextBeat();
    double diff = Math.Abs(got - truth); diff = Math.Min(diff, 0.4 - diff);
    Assert.True(diff < 0.03, "got " + got + " truth " + truth);
  }

  [Fact] public void WhiteNoiseGivesNoBpm() {
    Random r = new Random(1); float[] s = new float[SR * 2 * 12];
    for (int i = 0; i < s.Length; i++) s[i] = (float)(r.NextDouble() - 0.5) * 0.5f;
    BeatTracker b = Run(s);
    Assert.Null(b.Bpm); Assert.True(double.IsNaN(b.SecondsToNextBeat()));
  }

  [Fact] public void SilenceGivesNoBpm() { Assert.Null(Run(new float[SR * 2 * 10]).Bpm); }
}

public class DropAndVolumeTests {
  [Fact] public void BuildupThenDropThenNormalWithin4s() {
    DropDetector d = new DropDetector(); double t = 0;
    for (; t < 12; t += 0.05) d.Update(0.8, 0.8, t);
    Assert.Equal(MusicState.Normal, d.State);
    bool build = false;
    for (double e = t + 4; t < e; t += 0.05) { d.Update(0.03, 0.4 + 0.1 * (t % 4), t); build |= d.State == MusicState.Buildup; }
    Assert.True(build);
    for (int k = 0; k < 8; k++) d.Update(0.9, 0.9, t += 0.05);
    Assert.Equal(MusicState.Drop, d.State);
    double dropAt = t;
    for (; t < dropAt + 4; t += 0.05) d.Update(0.8, 0.8, t);
    Assert.Equal(MusicState.Normal, d.State);
  }

  [Fact] public void SilenceStaysNormal() {
    DropDetector d = new DropDetector();
    for (double t = 0; t < 60; t += 0.05) Assert.Equal(MusicState.Normal, d.Update(0, 0, t));
    for (double t = 60; t < 70; t += 0.05) Assert.Equal(MusicState.Normal, d.Update(double.NaN, double.NaN, t));
  }

  [Fact] public void SteadyMusicStaysNormal() {
    DropDetector d = new DropDetector();
    for (double t = 0; t < 60; t += 0.05) Assert.Equal(MusicState.Normal, d.Update(0.7, 0.7, t));
  }

  [Fact] public void CurveEndpointsAndMonotonic() {
    Assert.Equal(0.2f, VolumeCurve.Intensity(0), 3); Assert.Equal(1f, VolumeCurve.Intensity(1), 3);
    Assert.Equal(0.2f, VolumeCurve.Intensity(-5), 3); Assert.Equal(1f, VolumeCurve.Intensity(7), 3); Assert.Equal(0.2f, VolumeCurve.Intensity(float.NaN), 3);
    float prev = -1; for (int i = 0; i <= 100; i++) { float v = VolumeCurve.Intensity(i / 100f); Assert.True(v >= prev); prev = v; }
  }

  [Fact] public void DelayLineOrdersAndHolds() {
    DelayLine<int> q = new DelayLine<int>(); q.Add(2, 2); q.Add(1, 1); q.Add(3, 3);
    Assert.Empty(q.PopDue(0.5)); Assert.Equal(new[] { 1, 2 }, q.PopDue(2).ToArray()); Assert.Equal(1, q.Count);
  }
}

public class MixerTests {
  class Rec : ILampSink {
    public List<Tuple<double, int, Color, float>> Log = new List<Tuple<double, int, Color, float>>();
    public Func<double> Now; public bool Throw;
    public void Send(int i, Color c, float b) { if (Throw) throw new InvalidOperationException("board down"); Log.Add(Tuple.Create(Now(), i, c, b)); }
  }
  double clock;
  Rec rec; LampMixer m;
  public MixerTests() {
    rec = new Rec { Now = () => clock }; m = new LampMixer(rec, () => clock);
    IrBudget.CommandsPerSecond = 8; IrBudget.LagSeconds = 0.12;
  }
  AudioFrame Loud = new AudioFrame(0.5f, 0.5f, 0.5f);

  // run for `sec` seconds at 50 Hz; beats arrive every `period` s (NaN = no tempo)
  void Run(double sec, double period, float vol = 1f, AudioFrame? f = null, MusicState s = MusicState.Normal) {
    double end = clock + sec, nextBeat = clock + 0.3;
    for (; clock < end; clock += 0.02) {
      double toBeat = double.IsNaN(period) ? double.NaN : nextBeat - clock;
      if (!double.IsNaN(period) && toBeat < 0) { nextBeat += period; toBeat = nextBeat - clock; }
      m.Tick(Color.Red, Color.Blue, f ?? Loud, s, toBeat, vol);
    }
  }

  [Fact] public void BeatFlashesBothLamps() {
    Run(3, 0.5);
    var bright = rec.Log.Where(x => x.Item4 >= 0.95f).ToList();
    Assert.Contains(bright, x => x.Item2 == 0); Assert.Contains(bright, x => x.Item2 == 1);
  }

  [Fact] public void PingPongAlternates() {
    m.PingPong = true; Run(4, 0.5);
    var seq = rec.Log.Where(x => x.Item4 >= 0.95f).Select(x => x.Item2).ToList();
    Assert.True(seq.Count >= 4);
    for (int i = 1; i < seq.Count; i++) Assert.NotEqual(seq[i - 1], seq[i]);
  }

  [Fact] public void BudgetRespectedInAnyOneSecond() {
    IrBudget.CommandsPerSecond = 6; Run(10, 0.2);
    double cap = Math.Max(3, 6 * 0.25);
    foreach (var a in rec.Log) Assert.True(rec.Log.Count(b => b.Item1 >= a.Item1 && b.Item1 < a.Item1 + 1) <= 6 + cap + 0.001);
  }

  [Fact] public void StereoLeftLoudMakesLeftBrighter() {
    m.Tick(Color.White, Color.White, new AudioFrame(0.9f, 0.1f, 0.2f), MusicState.Normal, double.NaN, 1f);
    var l = rec.Log.First(x => x.Item2 == 0); var r = rec.Log.First(x => x.Item2 == 1);
    Assert.True(l.Item4 > r.Item4);
  }

  [Fact] public void VolumeZeroIsCalm() { Run(3, 0.4, 0f); Assert.True(rec.Log.Max(x => x.Item4) <= 0.2001f); Assert.True(rec.Log.Count > 0); }

  [Fact] public void NoTempoMeansNoFlashes() {
    Run(5, double.NaN, 1f, new AudioFrame(0.6f, 0.6f, 0.6f));
    Assert.DoesNotContain(rec.Log, x => x.Item4 >= 0.95f);
  }

  [Fact] public void SoundDelay300msShiftsFlash() {
    Run(2, 1.0); double t0 = rec.Log.First(x => x.Item4 >= 0.95f).Item1;
    clock = 0; rec.Log.Clear(); m = new LampMixer(rec, () => clock); m.SoundDelayMs = 300;
    Run(2, 1.0); double t1 = rec.Log.First(x => x.Item4 >= 0.95f).Item1;
    Assert.InRange(t1 - t0, 0.26, 0.34);
  }

  [Fact] public void FlashIsSentEarlyByIrLag() {
    // beat at t=0.3 (first); lag 0.12 -> flash due ~0.18
    Run(1, 1.0); double t = rec.Log.First(x => x.Item4 >= 0.95f).Item1;
    Assert.InRange(t, 0.16, 0.22);
  }

  [Fact] public void FailingSinkIsSwallowedAndCounted() {
    rec.Throw = true; Run(2, 0.5);
    Assert.True(m.SendFailures > 0);
  }

  [Fact] public void DropFlashesWhite() {
    Run(0.2, double.NaN); m.Tick(Color.Red, Color.Blue, Loud, MusicState.Drop, double.NaN, 1f);
    Assert.Contains(rec.Log, x => x.Item3.ToArgb() == Color.White.ToArgb() && x.Item4 >= 0.95f);
  }
}

public class CoverAndCalibrationTests {
  static byte[] Img(int w, int h, Func<int, int, Color> f) {
    byte[] b = new byte[w * h * 4];
    for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) { Color c = f(x, y); int i = 4 * (y * w + x); b[i] = c.B; b[i + 1] = c.G; b[i + 2] = c.R; b[i + 3] = 255; }
    return b;
  }

  [Fact] public void DominantSkipsNearBlackBackground() {
    byte[] px = Img(20, 20, (x, y) => x < 15 ? Color.FromArgb(5, 5, 5) : Color.Red);
    Color[] p = DominantColor.Palette(px, 20, 20);
    Assert.True(p[0].R > 200 && p[0].G < 50 && p[0].B < 50);
  }

  [Fact] public void AllBlackGivesNull() { Assert.Null(DominantColor.Palette(Img(8, 8, (x, y) => Color.Black), 8, 8)); Assert.Null(DominantColor.Palette(null, 0, 0)); }

  [Fact] public void TwoDifferentColoursGiveTwoEntries() {
    Color[] p = DominantColor.Palette(Img(20, 20, (x, y) => x < 12 ? Color.Blue : Color.Yellow), 20, 20);
    Assert.True(p[0].B > 200); Assert.True(p[1].R > 200 && p[1].G > 200);
  }

  [Fact] public void MissingCoverFallsBackToScreen() {
    Color[] c = ColorChoice.Choose(true, null, Color.Red, Color.Green);
    Assert.Equal(Color.Red.ToArgb(), c[0].ToArgb()); Assert.Equal(Color.Green.ToArgb(), c[1].ToArgb());
    c = ColorChoice.Choose(true, new[] { Color.Blue, Color.Pink }, Color.Red, Color.Green);
    Assert.Equal(Color.Blue.ToArgb(), c[0].ToArgb());
    c = ColorChoice.Choose(false, new[] { Color.Blue, Color.Pink }, Color.Red, Color.Green);
    Assert.Equal(Color.Red.ToArgb(), c[0].ToArgb());
  }

  static float[] Mic(int rate, double sec, double clickAt, double amp, int seed = 3) {
    Random r = new Random(seed); float[] m = new float[(int)(rate * sec)];
    for (int i = 0; i < m.Length; i++) m[i] = (float)((r.NextDouble() - 0.5) * 0.004);
    if (clickAt >= 0) for (int k = 0; k < 180; k++) m[(int)(clickAt * rate) + k] += (float)(amp * Math.Sin(2 * Math.PI * 2000 * k / rate));
    return m;
  }

  [Fact] public void CalibratorMeasuresKnownOffset() {
    double off = DelayCalibrator.OffsetMs(Mic(44100, 3, 0.74, 0.5), 44100, 0.5);
    Assert.InRange(off, 235, 250);
  }

  [Fact] public void CalibratorNaNWhenNoClick() {
    Assert.True(double.IsNaN(DelayCalibrator.OffsetMs(Mic(44100, 3, -1, 0), 44100, 0.5)));
    Assert.True(double.IsNaN(DelayCalibrator.OffsetMs(new float[0], 44100, 0.5)));
    Assert.True(double.IsNaN(DelayCalibrator.OffsetMs(null, 44100, 0.5)));
  }

  [Fact] public void SliderValueClampedAndSubtractsLampLag() {
    IrBudget.LagSeconds = 0.12;
    Assert.Equal(180, DelayCalibrator.ToSliderMs(300)); Assert.Equal(500, DelayCalibrator.ToSliderMs(5000)); Assert.Equal(0, DelayCalibrator.ToSliderMs(50)); Assert.Equal(-1, DelayCalibrator.ToSliderMs(double.NaN));
  }
}

public class BrightnessStepsTests {
  [Fact] public void FivePercentsMatchFirmwareLevels() {
    // board: level = round-ish((pct-5)/50*(steps-1)); each percent must land exactly on its level
    for (int steps = 2; steps <= 10; steps++)
      for (int l = 0; l < steps; l++) {
        int pct = BrightnessSteps.Percent(l / (float)(steps - 1), steps);
        Assert.Equal(l, (int)Math.Round((pct - 5) / 50.0 * (steps - 1)));
      }
  }
  [Fact] public void DefaultFiveStepsAreDistinct() {
    var seen = new System.Collections.Generic.HashSet<int>();
    for (float b = 0; b <= 1.001f; b += 0.01f) seen.Add(BrightnessSteps.Percent(b, 5));
    Assert.Equal(5, seen.Count);
  }
  [Fact] public void ClampsRange() {
    Assert.Equal(2, BrightnessSteps.Clamp(0)); Assert.Equal(10, BrightnessSteps.Clamp(99));
    Assert.Equal(0, BrightnessSteps.Level(-1, 5)); Assert.Equal(4, BrightnessSteps.Level(2, 5));
  }
}

public class AutoRuleTests {
  [Xunit.Theory]
  [Xunit.InlineData(0.5, true, 5, true)]    // sound on the desktop: follow the beat
  [Xunit.InlineData(2.5, true, 5, false)]   // silence: back to the screen
  [Xunit.InlineData(0.5, true, 2, false)]   // full-screen film: stay with the picture
  [Xunit.InlineData(0.5, true, 3, false)]   // full-screen game
  [Xunit.InlineData(0.5, false, 2, true)]   // "Music" was chosen by hand: full screen changes nothing
  [Xunit.InlineData(0.5, true, 0, true)]    // Windows would not say: treat as not full screen
  public void AutoPicksSoundOrScreen(double quiet, bool auto, int state, bool sound) {
    Xunit.Assert.Equal(sound, AutoRule.FollowSound(quiet, auto, state));
  }
}
