// Checks for docs/spec/music.md.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Xunit;
using Xunit.Abstractions;

public class MusicSpec {
  const int SR = 48000, Block = SR / 50;   // 20 ms of stereo = Block frames
  readonly ITestOutputHelper output;
  public MusicSpec(ITestOutputHelper o) { output = o; IrBudget.CommandsPerSecond = 8; IrBudget.LagSeconds = 0.12; }

  class Sink : ILampSink {
    public Func<double> Now; public bool Throw; public int SleepMs;
    public readonly List<Tuple<double, int, Color, float>> Log = new List<Tuple<double, int, Color, float>>();
    public void Send(int i, Color c, float b) {
      if (SleepMs > 0) Thread.Sleep(SleepMs);
      lock (Log) Log.Add(Tuple.Create(Now == null ? 0 : Now(), i, c, b));
      if (Throw) throw new InvalidOperationException("board down");
    }
  }

  static readonly float[] Odd = { float.NaN, float.PositiveInfinity, float.NegativeInfinity, float.Epsilon, -float.Epsilon, float.MaxValue, -float.MaxValue, 0f, -1f, 1f, 7f };
  static float AnyFloat(Random r) { return r.Next(3) == 0 ? Odd[r.Next(Odd.Length)] : (float)(r.NextDouble() * 2 - 1); }
  static Color AnyColor(Random r) { return Color.FromArgb(r.Next(256), r.Next(256), r.Next(256)); }

  // interleaved stereo thumps: 40 samples at 0.8 on every beat
  static float[] Clicks(double bpm, double sec) {
    float[] s = new float[(int)(SR * sec) * 2];
    for (double p = 0; p < s.Length / 2 - 50; p += 60.0 / bpm * SR) for (int k = 0; k < 40; k++) s[2 * ((int)p + k)] = s[2 * ((int)p + k) + 1] = 0.8f;
    return s;
  }
  static BeatTracker Track(float[] s, int sr = SR) {
    BeatTracker b = new BeatTracker(sr);
    for (int o = 0; o < s.Length; o += sr / 25) b.Feed(s, o, Math.Min(sr / 25, s.Length - o));
    return b;
  }

  // ---------- analysis ----------
  [Fact] public void FrameValuesStayInRangeForAnyInput() {
    const int N = 3000; const int Seed = 11; Random r = new Random(Seed);
    for (int n = 0; n < N; n++) {
      float[] s = new float[r.Next(0, 200)];
      for (int i = 0; i < s.Length; i++) s[i] = AnyFloat(r);
      int sr = new[] { -1, 0, 1, 100, 8000, 44100, 192000 }[r.Next(7)];
      AudioFrame f = BandEnergy.Analyze(r.Next(20) == 0 ? null : s, 0, s.Length, sr);
      foreach (float v in new[] { f.Left, f.Right, f.Bass }) Assert.True(v >= 0 && v <= 1, "seed " + Seed + " iteration " + n + " sr " + sr + " value " + v);
    }
  }

  [Fact] public void FrameIsRmsTimesFourPerSideAndBassIsBelow150Hz() {
    float[] s = new float[Block * 2];
    for (int i = 0; i < Block; i++) { s[2 * i] = i % 2 == 0 ? 0.1f : -0.1f; s[2 * i + 1] = i % 2 == 0 ? 0.05f : -0.05f; }
    AudioFrame f = BandEnergy.Analyze(s, 0, s.Length, SR);
    Assert.InRange(f.Left, 0.399f, 0.401f); Assert.InRange(f.Right, 0.199f, 0.201f);
    Func<double, float> bass = hz => { float[] t = new float[SR]; for (int i = 0; i < SR / 2; i++) t[2 * i] = t[2 * i + 1] = (float)(0.2 * Math.Sin(2 * Math.PI * hz * i / SR)); return BandEnergy.Analyze(t, 0, t.Length, SR).Bass; };
    float flat = (float)(4 * 0.2 / Math.Sqrt(2));
    Assert.InRange(bass(30) / flat, 0.93f, 1.0f); Assert.InRange(bass(150) / flat, 0.64f, 0.76f); Assert.True(bass(3000) / flat < 0.1f);
  }

  // ---------- beat tracker ----------
  [Fact] public void TempoAccuracyOnRandomClickTracks() {
    const int N = 32; const int Seed = 21; Random r = new Random(Seed);
    int close = 0, half = 0, twice = 0, none = 0; double worst = 0; string worstCase = "";
    for (int n = 0; n < N; n++) {
      double bpm = 80 + 120 * r.NextDouble(), noise = 0.05 * r.NextDouble(), jitter = 0.01 * r.NextDouble();
      float[] s = new float[SR * 10 * 2];
      for (int i = 0; i < s.Length / 2; i++) s[2 * i] = s[2 * i + 1] = (float)((r.NextDouble() - 0.5) * noise);
      for (double p = 0; p < 10; p += 60 / bpm) {
        int at = Math.Max(0, (int)((p + (r.NextDouble() * 2 - 1) * jitter) * SR)); double amp = 0.5 + 0.4 * r.NextDouble();
        for (int k = 0; k < 2400 && at + k < s.Length / 2; k++) { float v = (float)(amp * Math.Sin(2 * Math.PI * 60 * k / SR) * Math.Exp(-k / 600.0)); s[2 * (at + k)] += v; s[2 * (at + k) + 1] += v; }
      }
      double? got = Track(s).Bpm;
      if (got == null) { none++; continue; }
      Assert.InRange(got.Value, 79.5, 202);
      double err = Math.Abs(got.Value - bpm);
      if (err <= 2) close++;
      else if (Math.Abs(got.Value * 2 - bpm) <= 4) half++; else if (Math.Abs(got.Value / 2 - bpm) <= 2) twice++;
      if (err > worst) { worst = err; worstCase = "seed " + Seed + " iteration " + n + ": " + bpm.ToString("0.0") + " BPM read as " + got.Value.ToString("0.0") + " (noise " + noise.ToString("0.000") + ", jitter " + (1000 * jitter).ToString("0.0") + " ms)"; }
    }
    output.WriteLine("within2=" + close + " half=" + half + " double=" + twice + " none=" + none + " of " + N + "; worst " + worstCase);
    Assert.True(close >= N * 75 / 100, "within 2 BPM: " + close + "/" + N + ", worst " + worstCase);
  }

  [Fact] public void FirstTempoAppearsAfter2point3To4seconds() {
    foreach (double bpm in new double[] { 90, 120, 150, 180 }) {
      float[] s = Clicks(bpm, 8); BeatTracker b = new BeatTracker(SR); double locked = -1;
      for (int o = 0; o + Block * 2 <= s.Length; o += Block * 2) {
        b.Feed(s, o, Block * 2);
        if (b.Bpm.HasValue) { locked = (o + Block * 2) / 2.0 / SR; break; }
        Assert.True(double.IsNaN(b.SecondsToNextBeat()));
      }
      output.WriteLine(bpm + " BPM locked at " + locked);
      Assert.InRange(locked, 2.25, 4.0);
    }
  }

  // worst error of SecondsToNextBeat over random click tracks; `length` picks how long each one runs
  double WorstPhase(int seed, Func<Random, double> length) {
    const int N = 10; Random r = new Random(seed); double worst = 0; string at = "";
    for (int n = 0; n < N; n++) {
      double bpm = 85 + 70 * r.NextDouble(), sec = length(r), per = 60 / bpm;
      double got = Track(Clicks(bpm, sec)).SecondsToNextBeat(); KnownGap.Setup(!double.IsNaN(got), "a tempo for " + bpm + " BPM");
      double truth = per - sec % per, diff = Math.Abs(got - truth); diff = Math.Min(diff, per - diff);
      if (diff > worst) { worst = diff; at = "seed " + seed + " iteration " + n + " bpm " + bpm + " length " + sec + " got " + got + " truth " + truth; }
    }
    output.WriteLine("worst phase error " + worst + ": " + at);
    return worst;
  }

  [Fact] public void NextBeatPredictionWithin30msRightAfterAnAnalysis() { Assert.InRange(WorstPhase(31, r => r.Next(90, 110) / 10.0 + 0.001), 0, 0.03); }

  [Fact] public void NextBeatPredictionWithin30msAtAnyMoment() {
    KnownGap.Reproduces("F-MUS-06", () => Assert.InRange(WorstPhase(32, r => r.Next(90, 110) / 10.0 + 0.09), 0, 0.03));
  }

  [Fact] public void FastTempoIsNotReadAtHalfSpeed() {
    KnownGap.Reproduces("F-MUS-10", () => {
      foreach (double bpm in new double[] { 170, 175, 180 }) {
        double? got = Track(Clicks(bpm, 12)).Bpm;
        Assert.True(got.HasValue && Math.Abs(got.Value - bpm) <= 2, bpm + " BPM read as " + got);
      }
    });
  }

  [Fact] public void NoSteadyBeatMeansNoBpm() {
    foreach (int seed in new[] { 1, 2 }) {
      Random r = new Random(seed); float[] s = new float[SR * 2 * 10];
      for (int i = 0; i < s.Length; i++) s[i] = (float)(r.NextDouble() - 0.5) * 0.5f;
      BeatTracker b = Track(s);
      Assert.Null(b.Bpm); Assert.True(double.IsNaN(b.SecondsToNextBeat()), "seed " + seed);
    }
    Assert.Null(Track(new float[SR * 2 * 10]).Bpm);
    float[] bad = new float[SR * 2 * 4]; for (int i = 0; i < bad.Length; i++) bad[i] = Odd[i % 3];
    Assert.Null(Track(bad).Bpm);
  }

  // ---------- mixer ----------
  // most sends in any closed 1 s window
  static int Busiest(List<Tuple<double, int, Color, float>> log) {
    int best = 0;
    for (int i = 0, j = 0; i < log.Count; i++) { while (log[i].Item1 - log[j].Item1 > 1.0) j++; best = Math.Max(best, i - j + 1); }
    return best;
  }
  // random 1-200 ms clock steps, random input, stretches where the engine would not call Tick
  int Drive(int seed, int ticks, Action<int, LampMixer, Sink> check) {
    Random r = new Random(seed); double t = 0; Sink s = new Sink { Now = () => t }; LampMixer m = new LampMixer(s, () => t);
    bool active = true; MusicState state = MusicState.Normal;
    for (int n = 0; n < ticks; n++) {
      t += r.Next(1, 201) / 1000.0;
      if (r.Next(50) == 0) active = !active;
      if (r.Next(20) == 0) state = (MusicState)r.Next(3);
      if (r.Next(30) == 0) { m.PingPong = r.Next(2) == 0; m.SoundDelayMs = r.Next(501); s.Throw = r.Next(10) == 0; }
      if (!active) continue;
      double beat = r.Next(3) == 0 ? double.NaN : r.Next(10) == 0 ? (double)AnyFloat(r) : r.NextDouble() * 0.6;
      m.Tick(AnyColor(r), AnyColor(r), new AudioFrame(AnyFloat(r), AnyFloat(r), AnyFloat(r)), state, beat, AnyFloat(r));
      if (check != null) check(n, m, s);
    }
    return Busiest(s.Log);
  }

  [Fact] public void BudgetIsSharedByBothLampsAndAllowsABurstOf3() {
    const int Seeds = 40; int worst = 0;
    for (int seed = 0; seed < Seeds; seed++) {
      int n = Drive(seed, 2000, null); worst = Math.Max(worst, n);
      Assert.True(n <= 11, "seed " + seed + ": " + n + " sends in one second");
    }
    output.WriteLine("most sends in one second in random runs, both lamps together: " + worst);
    Assert.Equal(11, Burst());
  }

  // drops that come and go while the volume moves: every send is a flash
  static int Burst() {
    double t = 0; Sink s = new Sink { Now = () => t }; LampMixer m = new LampMixer(s, () => t);
    for (int n = 0; n < 500; n++) { t = n / 128.0; m.Tick(Color.Red, Color.Blue, new AudioFrame(), n % 2 == 0 ? MusicState.Drop : MusicState.Normal, double.NaN, n / 2 * 3 % 7 / 6f); }
    return Busiest(s.Log);
  }

  [Fact] public void NeverMoreThanEightSendsInAnySecond() {
    KnownGap.Reproduces("F-MUS-01", () => {
      Assert.True(Burst() <= 8, Burst() + " sends in one second");
      for (int seed = 0; seed < 40; seed++) { int n = Drive(seed, 2000, null); Assert.True(n <= 8, "seed " + seed + ": " + n + " sends in one second"); }
    });
  }

  [Fact] public void TickNeverThrowsAndSendsOnlyBrightness0To1() {
    const int Seeds = 40;
    for (int seed = 100; seed < 100 + Seeds; seed++) {
      int seen = 0;
      Drive(seed, 1000, (n, m, s) => {
        for (; seen < s.Log.Count; seen++) {
          var x = s.Log[seen];
          Assert.True(x.Item4 >= 0 && x.Item4 <= 1 && (x.Item2 == 0 || x.Item2 == 1), "seed " + seed + " tick " + n + " lamp " + x.Item2 + " brightness " + x.Item4);
        }
      });
    }
  }

  [Fact] public void FailingSinkIsCountedAndDoesNotStopTheNextSends() {
    double t = 0; Sink s = new Sink { Now = () => t, Throw = true }; LampMixer m = new LampMixer(s, () => t);
    for (; t < 5; t += 0.02) m.Tick(Color.Red, Color.Blue, new AudioFrame(1, 1, 1), MusicState.Normal, double.NaN, 1f);
    Assert.Equal(s.Log.Count, m.SendFailures); Assert.Equal(0, m.Sent); Assert.True(m.SendFailures >= 4);
  }

  static List<Tuple<double, int, Color, float>> Beats(double sec, double period, Action<LampMixer> setup = null, float vol = 1f, MusicState state = MusicState.Normal) {
    double t = 0; Sink s = new Sink { Now = () => t }; LampMixer m = new LampMixer(s, () => t);
    if (setup != null) setup(m);
    double next = 1.0;
    for (int n = 0; n * 0.01 < sec; n++) {
      t = n * 0.01;
      if (next - t < 0) next += period;
      m.Tick(Color.Red, Color.Blue, new AudioFrame(0.5f, 0.5f, 0.5f), state, next - t, vol);
    }
    return s.Log;
  }
  static List<Tuple<double, int, Color, float>> Flashes(List<Tuple<double, int, Color, float>> log, float vol = 1f) { return log.Where(x => x.Item4 == VolumeCurve.Intensity(vol)).ToList(); }

  [Fact] public void FlashIsFullVolumeStrengthAndEndsAfter120ms() {
    foreach (float vol in new[] { 0f, 0.5f, 1f }) {
      List<Tuple<double, int, Color, float>> log = Beats(2.5, 1.0, null, vol), f = Flashes(log, vol);
      Assert.Equal(new[] { 0, 1, 0, 1 }, f.Select(x => x.Item2).ToArray());
      Assert.InRange(f[0].Item1, 0.87, 0.90);   // beat at 1.0 s, sent LagSeconds early
      var back = log.First(x => x.Item1 > f[0].Item1 && x.Item2 == 0);
      Assert.InRange(back.Item1 - f[0].Item1, 0.119, 0.14);
      float baseLevel = VolumeCurve.Intensity(vol) * (0.35f + 0.65f * 0.5f) * 0.7f;
      Assert.InRange(back.Item4, baseLevel - 0.001f, baseLevel + 0.001f);
    }
  }

  [Fact] public void PingPongAlternatesAndBuildupDimsAndDropFlashesWhiteOnce() {
    int[] lamps = Flashes(Beats(5, 0.6, m => m.PingPong = true)).Select(x => x.Item2).ToArray();
    Assert.True(lamps.Length >= 6); for (int i = 1; i < lamps.Length; i++) Assert.NotEqual(lamps[i - 1], lamps[i]);
    double t = 0; Sink s = new Sink { Now = () => t }; LampMixer mx = new LampMixer(s, () => t);
    AudioFrame f = new AudioFrame(1, 0, 0);
    mx.Tick(Color.Red, Color.Blue, f, MusicState.Buildup, double.NaN, 1f);
    Assert.InRange(s.Log[0].Item4, 0.419f, 0.421f);   // left loud: (0.35+0.65)*0.7*0.6
    Assert.InRange(s.Log[1].Item4, 0.146f, 0.148f);   // right silent: 0.35*0.7*0.6
    for (t = 1; t < 3; t += 0.02) mx.Tick(Color.Red, Color.Blue, f, MusicState.Drop, double.NaN, 1f);
    Assert.Equal(new[] { 0, 1 }, s.Log.Where(x => x.Item3.ToArgb() == Color.White.ToArgb()).Select(x => x.Item2).ToArray());
  }

  [Fact] public void SoundDelayMovesTheFlashLater() {
    double a = Flashes(Beats(2, 1.0))[0].Item1, b = Flashes(Beats(2, 1.0, m => m.SoundDelayMs = 300))[0].Item1;
    Assert.InRange(b - a, 0.29, 0.31);
  }

  [Fact] public void CalibratedDelayPutsTheLampChangeOnTheSound() {
    KnownGap.Reproduces("F-MUS-02", () => {
      const double soundLag = 0.3;   // the calibrator heard the click 300 ms after playing it
      var flashes = Flashes(Beats(2, 1.0, m => m.SoundDelayMs = DelayCalibrator.ToSliderMs(soundLag * 1000)));
      KnownGap.Setup(flashes.Count > 0, "a flash was sent");
      double sent = flashes[0].Item1;
      double lampChanges = sent + IrBudget.LagSeconds, heard = 1.0 + soundLag;
      Assert.InRange(lampChanges - heard, -0.04, 0.04);
    });
  }

  [Fact] public void FlashQueuedBeforeAPauseDoesNotFireOnResume() {
    KnownGap.Reproduces("F-MUS-03", () => {
      double t = 0; Sink s = new Sink { Now = () => t }; LampMixer m = new LampMixer(s, () => t);
      m.Tick(Color.Red, Color.Blue, new AudioFrame(), MusicState.Normal, 0.5, 1f);
      t = 60; m.Tick(Color.Red, Color.Blue, new AudioFrame(), MusicState.Normal, double.NaN, 1f);   // the engine skips Tick while inactive
      KnownGap.Setup(s.Log.Count > 0, "the mixer sent something");
      Assert.Empty(Flashes(s.Log));
    });
  }

  [Fact] public void TickReturnsAtOnceWhenTheSinkIsSlow() {
    KnownGap.Reproduces("F-MUS-04", () => {
      LampMixer m = new LampMixer(new Sink { SleepMs = 300 }, () => 0);
      Stopwatch w = Stopwatch.StartNew();
      m.Tick(Color.Red, Color.Blue, new AudioFrame(), MusicState.Normal, double.NaN, 1f);
      Assert.True(w.ElapsedMilliseconds < 100, "Tick took " + w.ElapsedMilliseconds + " ms");
    });
  }

  // ---------- engine: the real MusicEngine loop, with a recording sink and a volume device that reads 0 ----------
  class Rig : IDisposable {
    public readonly MusicEngine E; public readonly Sink S = new Sink(); public readonly Stopwatch Clock;
    Thread t;
    // Mono cannot load the WinRT type behind the cover field, and throws once when it first compiles Stop
    static Rig() { try { new MusicEngine(Make.Hub()).Stop(); } catch (TypeLoadException) { } }
    public Rig(Hub hub) {
      E = new MusicEngine(hub); Clock = (Stopwatch)Priv.Get(E, "clock"); S.Now = () => Clock.Elapsed.TotalSeconds;
      Priv.Set(E, "vol", FormatterServices.GetUninitializedObject(typeof(SystemVolume)));
      Priv.Set(E, "mixer", new LampMixer(S, S.Now));
      Priv.Set(E, "beat", new BeatTracker(SR));
    }
    public void Run() { Priv.Set(E, "run", true); t = new Thread(() => Priv.Call(E, "Loop")) { IsBackground = true }; Priv.Set(E, "worker", t); t.Start(); }
    public void Feed(float[] s) { Priv.Call(E, "OnSamples", s, s.Length, SR); }
    // feed 20 ms blocks in real time for `sec`, continuing the stream at frame `from`
    public void Play(float[] stream, int from, double sec) {
      double start = Clock.Elapsed.TotalSeconds; float[] b = new float[Block * 2];
      for (int k = 0; k * 0.02 < sec; k++) {
        while (Clock.Elapsed.TotalSeconds < start + k * 0.02) Thread.Sleep(2);
        if (stream != null) Array.Copy(stream, (from + k * Block) * 2, b, 0, b.Length);
        Feed(b);
      }
    }
    public List<Tuple<double, int, Color, float>> Log() { lock (S.Log) return S.Log.ToList(); }
    public void Dispose() { Priv.Set(E, "vol", null); E.Stop(); }
  }

  [Fact] public void SilenceHandsBackAfter2sAndNoBeatIsFlashedAfterTheSound() {
    Hub hub = Make.Hub(); float[] music = Clicks(120, 12);
    using (Rig rig = new Rig(hub)) {
      rig.Feed(music.Take(SR * 8 * 2).ToArray());
      rig.Run(); rig.Play(music, SR * 8, 1.0);
      Assert.True(rig.E.Active); Assert.InRange(rig.E.Bpm.Value, 118, 122);
      double lastLoud = rig.Clock.Elapsed.TotalSeconds;
      rig.Play(null, 0, 2.6);   // a paused player that keeps the stream open: zeros
      Assert.False(rig.E.Active);
      var log = rig.Log();
      Assert.True(log.Max(x => x.Item1) < lastLoud + 2.1, "still sending after the hand-back");
      var late = log.Where(x => x.Item4 == 0.2f && x.Item1 > lastLoud + 0.6).ToList();   // volume reads 0, so a flash is exactly 0.2
      output.WriteLine("flashes after the sound stopped: " + string.Join(" ", late.Where(x => x.Item2 == 0).Select(x => (x.Item1 - lastLoud).ToString("0.00"))));
      KnownGap.Reproduces("F-MUS-05", () => {
        KnownGap.Setup(log.Any(x => x.Item4 == 0.2f && x.Item1 <= lastLoud), "beats flash while the music plays");
        Assert.Empty(late);
      });
    }
  }

  [Fact] public void WithoutSamplesTheTempoIsForgottenAndSingleModeMixesToMono() {
    Hub hub = Make.Hub(); hub.Single = true; hub.PingPong = true; hub.ShowA = 4; hub.ShowB = 6;
    float[] left = new float[Block * 2]; for (int i = 0; i < Block; i++) left[2 * i] = 0.2f;
    using (Rig rig = new Rig(hub)) {
      rig.Feed(Clicks(150, 8)); rig.Feed(left); rig.Run(); Thread.Sleep(150);
      var log = rig.Log();
      // left side only: the mono level is half of 0.8, and volume reads 0 (strength 0.2)
      Assert.InRange(log[0].Item4, 0.2f * (0.35f + 0.65f * 0.4f) * 0.7f - 0.001f, 0.2f * (0.35f + 0.65f * 0.4f) * 0.7f + 0.001f);
      Assert.True(log.All(x => x.Item3.ToArgb() == Lamp.Shade[4].ToArgb() && x.Item4 == log[0].Item4));
      Assert.False((bool)((LampMixer)Priv.Get(rig.E, "mixer")).PingPong);
      Thread.Sleep(600);
      Assert.Null(rig.E.Bpm); Assert.False(rig.E.HasDevice);
    }
  }

  [Fact] public void SlowBoardDoesNotHoldTheAudioThread() {
    using (Rig rig = new Rig(Make.Hub())) {
      float[] loud = Clicks(150, 0.02); rig.S.SleepMs = 400; rig.Feed(loud); rig.Run(); Thread.Sleep(100);   // now inside a send
      Stopwatch w = Stopwatch.StartNew(); rig.Feed(loud);
      Assert.True(w.ElapsedMilliseconds < 100, "the audio callback waited " + w.ElapsedMilliseconds + " ms");
      rig.S.SleepMs = 0;
    }
  }

  [Fact] public void StopEndsTheWorkerAndClearsActive() {
    Rig rig = new Rig(Make.Hub()); rig.Feed(Clicks(150, 0.02)); rig.Run(); Thread.Sleep(100);
    Assert.True(rig.E.Active);
    Thread w = (Thread)Priv.Get(rig.E, "worker");
    rig.Dispose();
    Assert.False(rig.E.Active); Assert.False(w.IsAlive);
    rig.E.Stop(); new MusicEngine(Make.Hub()).Stop();   // stopping twice, or before starting, does nothing
  }

  [Fact] public void FailedStartIsReportedAndLeavesMusicOff() {
    if (Type.GetType("Mono.Runtime") == null) return;   // needs a machine without Windows audio; on Windows the start succeeds (MT-MUS-01)
    Hub hub = Make.Hub();
    foreach (int attempt in new[] { 1, 2 }) {
      hub.Error = null; hub.SetMusic(true);
      Assert.False(hub.MusicOn, "attempt " + attempt); Assert.StartsWith("Music: ", hub.Error);
    }
  }

  // ---------- what reaches the boards ----------
  // a board on its own loopback address, so the real UDP port does not clash
  static UdpClient Board(Hub hub, out string ip) {
    ip = "127." + (100 + Process.GetCurrentProcess().Id % 100) + "." + new Random().Next(1, 255) + ".3";
    UdpClient u = new UdpClient(new IPEndPoint(IPAddress.Parse(ip), Hub.Port)); u.Client.ReceiveTimeout = 1000; u.Client.ReceiveBufferSize = 1 << 20;
    Priv.Call(hub, "Hello", "hello id=F958 v=3 drives=ab", ip);
    return u;
  }
  static string Receive(UdpClient u) { IPEndPoint from = null; return Encoding.ASCII.GetString(u.Receive(ref from)); }

  [Fact] public void SinkSendsOneLineForBothLamps() {
    Hub hub = Make.Hub(); string ip;
    using (UdpClient u = Board(hub, out ip)) {
      HubSink s = new HubSink(hub);
      s.Send(1, Color.Blue, 1f); Assert.Equal("a=7,0,0 b=6,55,0", Receive(u));
      s.Send(0, Color.Gray, 0.5f); Assert.Equal("a=7,30,0 b=6,55,0", Receive(u));
      s.Send(2, Color.Red, 1f); s.Send(-1, Color.Red, 1f); Assert.Equal(0, u.Available);
      hub.Single = true; s.Send(1, Color.Red, 1f); Assert.Equal(0, u.Available);
      s.Send(0, Color.Red, 0f); Assert.Equal("a=4,5,0 b=4,5,0", Receive(u));
    }
  }

  [Fact] public void EveryScreenColourKeepsItsButtonAndGreyIsWhite() {
    foreach (KeyValuePair<int, Color> kv in Lamp.Shade) Assert.Equal(kv.Key, HubSink.ButtonFor(kv.Value));
    for (int v = 0; v < 256; v++) Assert.Equal(Lamp.White, HubSink.ButtonFor(Color.FromArgb(v, v, v)));
  }

  // through the real engine loop, so it does not matter where a fix lives
  [Fact] public void OneLedModeSpendsTheWholeBudgetOnWhatIsSent() {
    KnownGap.Reproduces("F-MUS-07", () => {
      Hub hub = Make.Hub(); hub.Single = true; string ip;
      using (UdpClient u = Board(hub, out ip))
      using (Rig rig = new Rig(hub)) {
        LampMixer m = new LampMixer(new HubSink(hub), rig.S.Now); Priv.Set(rig.E, "mixer", m);
        Random r = new Random(5); float[] block = new float[Block * 2];
        Action feed = () => { float v = 0.25f * (float)r.NextDouble() + 0.01f; for (int i = 0; i < block.Length; i++) block[i] = v; rig.Feed(block); };
        feed(); rig.Run();
        for (int i = 0; i < 60; i++) { Thread.Sleep(20); feed(); }
        rig.Dispose();
        int lines = 0; while (u.Available > 0) { Receive(u); lines++; }
        KnownGap.Setup(lines >= 5, "lines reached the board: " + lines);
        Assert.True(lines == m.Sent, m.Sent + " commands paid for, " + lines + " sent");
      }
    });
  }

  [Fact] public void BoardSendFailureReachesTheMusicPageCounter() {
    KnownGap.Reproduces("F-MUS-08", () => {
      Hub hub = Make.Hub();
      Priv.Call(hub, "Hello", "hello id=F958 v=3 drives=ab", "not-an-address");   // every send to it throws
      double t = 0; LampMixer m = new LampMixer(new HubSink(hub), () => t);
      KnownGap.Setup(hub.Live().Count == 1, "the board joined");
      m.Tick(Color.Red, Color.Red, new AudioFrame(), MusicState.Normal, double.NaN, 1f);
      Assert.True(m.SendFailures > 0, "mixer counted " + m.SendFailures + " failures");
    });
  }

  // ---------- brightness, volume, delay line ----------
  [Fact] public void EveryPercentLandsOnItsLevelInTheFirmwareFormula() {
    string ino = Repo.Read("firmware/lamp_hub/lamp_hub.ino");
    Assert.Contains("float t = constrain((l.syncBright - 5) / 50.0f, 0.0f, 1.0f) * (steps - 1);", ino);
    Assert.Contains("if (t > l.atLevel + 0.7f) return l.atLevel + 1;", ino);
    Assert.Contains("if (t < l.atLevel - 0.7f) return l.atLevel - 1;", ino);
    for (int steps = 2; steps <= 10; steps++)
      for (int i = -10; i <= 1010; i++) {
        float b = i / 1000f; int pct = BrightnessSteps.Percent(b, steps);
        int want = (int)Math.Round(Math.Max(0, Math.Min(1, b)) * (steps - 1));
        Assert.InRange(pct, 5, 55); Assert.Equal(want, BrightnessSteps.Level(b, steps));
        float t = Math.Max(0f, Math.Min(1f, (pct - 5) / 50.0f)) * (steps - 1);
        for (int from = 0; from < steps; from++) {
          int at = from;
          for (int k = 0; k < steps; k++) { if (t > at + 0.7f) at++; else if (t < at - 0.7f) at--; }
          Assert.True(at == want, "steps " + steps + " level " + b + " from " + from + " ends at " + at + ", wanted " + want);
        }
      }
    Assert.Equal(5, BrightnessSteps.Percent(float.NaN, 5)); Assert.Equal(2, BrightnessSteps.Clamp(-3)); Assert.Equal(10, BrightnessSteps.Clamp(99)); Assert.Equal(5, BrightnessSteps.Default);
  }

  [Fact] public void VolumeCurveRisesFrom0point2To1() {
    const int N = 10000; const int Seed = 41; Random r = new Random(Seed);
    for (int n = 0; n < N; n++) {
      float a = r.Next(2) == 0 ? AnyFloat(r) : (float)(r.NextDouble() * 6 - 3), b = AnyFloat(r); if (float.IsNaN(a) || float.IsNaN(b)) { Assert.Equal(0.2f, VolumeCurve.Intensity(float.NaN)); continue; }
      float x = VolumeCurve.Intensity(Math.Min(a, b)), y = VolumeCurve.Intensity(Math.Max(a, b));
      Assert.True(x >= 0.2f && y <= 1f && x <= y, "seed " + Seed + " iteration " + n + " inputs " + a + ", " + b);
    }
    Assert.Equal(0.6f, VolumeCurve.Intensity(0.5f), 5);
  }

  [Fact] public void VolumeReadsZeroWhenThereIsNoDevice() {
    SystemVolume v = (SystemVolume)FormatterServices.GetUninitializedObject(typeof(SystemVolume));   // no enumerator: every device call throws
    Assert.Equal(0f, v.Read()); Assert.Equal(0f, v.Read());
  }

  [Fact] public void DelayLineKeepsOrderAndNeverReleasesEarlyOrLoses() {
    const int N = 20000; const int Seed = 51; Random r = new Random(Seed);
    DelayLine<int> q = new DelayLine<int>(); var held = new List<KeyValuePair<double, int>>(); double now = 0;
    for (int n = 0; n < N; n++) {
      string at = "seed " + Seed + " iteration " + n;
      if (r.Next(2) == 0) { double due = now + r.Next(-3, 10); q.Add(due, n); held.Add(new KeyValuePair<double, int>(due, n)); }
      else {
        now += r.Next(3);
        int[] want = held.Where(x => x.Key <= now).OrderBy(x => x.Key).ThenBy(x => x.Value).Select(x => x.Value).ToArray();
        Assert.True(want.SequenceEqual(q.PopDue(now)), at); held.RemoveAll(x => x.Key <= now);
      }
      Assert.True(q.Count == held.Count, at);
    }
    q.Clear(); Assert.Equal(0, q.Count);
  }

  // ---------- drop detector ----------
  [Fact] public void BuildupNeeds800msDropHolds2sAndBuildupGivesUpAfter20s() {
    Func<double, double, DropDetector> make = (bass, overall) => {
      DropDetector d = new DropDetector(); for (int i = 0; i < 600; i++) d.Update(0.8, 0.8, i * 0.05); return d;
    };
    DropDetector x = make(0, 0); double t = 30, gone = -1, build = -1;
    for (; build < 0 && t < 35; t += 0.01) { MusicState s = x.Update(0, 0.6, t); if (gone < 0) gone = t; if (s == MusicState.Buildup) build = t; }
    Assert.InRange(build - gone, 0.8, 1.3);   // the short average needs about 0.3 s to fall first
    double drop = -1, end = -1;
    for (; end < 0 && t < 45; t += 0.01) { MusicState s = x.Update(0.9, 0.9, t); if (drop < 0 && s == MusicState.Drop) drop = t; if (drop >= 0 && s == MusicState.Normal) end = t; }
    Assert.InRange(end - drop, 1.99, 2.02);
    DropDetector y = make(0, 0); double from = -1, back = -1;
    for (t = 30; back < 0 && t < 80; t += 0.01) { MusicState s = y.Update(0, 0.6, t); if (from < 0 && s == MusicState.Buildup) from = t; if (from >= 0 && s == MusicState.Normal) back = t; }
    Assert.InRange(back - from, 20.0, 20.05);
  }

  // ---------- colours ----------
  static byte[] Pixels(int w, int h, Func<int, Color> f) {
    byte[] b = new byte[w * h * 4];
    for (int i = 0; i < w * h; i++) { Color c = f(i); b[4 * i] = c.B; b[4 * i + 1] = c.G; b[4 * i + 2] = c.R; b[4 * i + 3] = 255; }
    return b;
  }

  [Fact] public void CoverColoursComeFromThePicture() {
    const int N = 3000; const int Seed = 61; Random r = new Random(Seed);
    for (int n = 0; n < N; n++) {
      int w = r.Next(-1, 20), h = r.Next(-1, 20);
      Color[] used = new Color[r.Next(1, 5)];
      for (int i = 0; i < used.Length; i++) used[i] = r.Next(4) == 0 ? Color.FromArgb(r.Next(40), r.Next(40), r.Next(40)) : AnyColor(r);
      byte[] px = w > 0 && h > 0 ? Pixels(w, h, i => used[r.Next(used.Length)]) : new byte[r.Next(50)];
      if (r.Next(5) == 0) px = px.Take(r.Next(px.Length + 1)).ToArray();   // too short
      string at = "seed " + Seed + " iteration " + n + " " + w + "x" + h + " colours " + string.Join(";", used.Select(c => c.R + "," + c.G + "," + c.B));
      Color[] p = DominantColor.Palette(px, w, h);
      if (w <= 0 || h <= 0 || px.Length < w * h * 4) { Assert.True(p == null, at); continue; }
      var lit = new List<Color>();
      for (int i = 0; i < w * h; i++) { Color c = Color.FromArgb(px[4 * i + 2], px[4 * i + 1], px[4 * i]); if (Math.Max(c.R, Math.Max(c.G, c.B)) >= 40) lit.Add(c); }
      if (lit.Count == 0) { Assert.True(p == null, at); continue; }
      Assert.True(p != null && p.Length == 2, at);
      // each answer is an average of pixels with one hue, or of the greys: inside their channel range (1 lost to rounding down)
      var groups = lit.GroupBy(c => { double hu, s, v; Lamp.Hsv(c.R, c.G, c.B, out hu, out s, out v); return s < 0.2 ? -1 : (int)(hu / 30) % 12; }).ToList();
      foreach (Color o in p)
        Assert.True(groups.Any(g => o.R >= g.Min(c => c.R) - 1 && o.R <= g.Max(c => c.R) && o.G >= g.Min(c => c.G) - 1 && o.G <= g.Max(c => c.G) && o.B >= g.Min(c => c.B) - 1 && o.B <= g.Max(c => c.B)), at + " got " + o);
    }
  }

  [Fact] public void CoverPaletteRules() {
    Color[] p = DominantColor.Palette(Pixels(10, 10, i => i < 90 ? Color.Gray : Color.Red), 10, 10);
    Assert.Equal(Color.Red.ToArgb(), p[0].ToArgb()); Assert.Equal(p[0], p[1]);   // grey loses to any colour
    p = DominantColor.Palette(Pixels(10, 10, i => i < 60 ? Color.Blue : Color.Yellow), 10, 10);
    Assert.Equal(Color.Blue.ToArgb(), p[0].ToArgb()); Assert.Equal(Color.Yellow.ToArgb(), p[1].ToArgb());
    p = DominantColor.Palette(Pixels(10, 10, i => i < 90 ? Color.Blue : Color.Yellow), 10, 10);
    Assert.Equal(p[0], p[1]);   // a second colour under a quarter of the first's weight is ignored
    p = DominantColor.Palette(Pixels(4, 4, i => Color.Gray), 4, 4);
    Assert.Equal(Color.Gray.ToArgb(), p[1].ToArgb());
    Assert.Null(DominantColor.Palette(Pixels(4, 4, i => Color.FromArgb(39, 39, 39)), 4, 4));
  }

  [Fact] public void HugePictureSizeDoesNotThrow() {
    KnownGap.Reproduces("F-MUS-09", () => Assert.Null(Record.Exception(() => DominantColor.Palette(new byte[16], 32768, 32768))));
  }

  [Fact] public void CoverIsUsedOnlyWhenAskedAndAvailable() {
    Color[] two = { Color.Blue, Color.Pink };
    foreach (Color[] none in new[] { null, new Color[0], new[] { Color.Blue } })
      Assert.Equal(new[] { Color.Red, Color.Green }, ColorChoice.Choose(true, none, Color.Red, Color.Green));
    Assert.Equal(two, ColorChoice.Choose(true, two, Color.Red, Color.Green));
    Assert.Equal(new[] { Color.Red, Color.Green }, ColorChoice.Choose(false, two, Color.Red, Color.Green));
  }

  [Fact] public void ScreenColourIsWhiteThenTheLastRealOne() {
    Hub hub = Make.Hub();
    Assert.Equal(Color.White, hub.ScreenColor(0));
    hub.ShowA = 4; Assert.Equal(Lamp.Shade[4], hub.ScreenColor(0));
    foreach (int gone in new[] { -1, -2 }) { hub.ShowA = gone; Assert.Equal(Lamp.Shade[4], hub.ScreenColor(0)); }
  }

  // ---------- delay calibration ----------
  [Fact] public void CalibratorRecoversRandomOffsets() {
    const int N = 300; const int Seed = 71, Rate = 44100; Random r = new Random(Seed); double worst = 0;
    for (int n = 0; n < N; n++) {
      double offset = 5 + 795 * r.NextDouble(), noise = 0.001 + 0.007 * r.NextDouble(), amp = 0.1 + 0.8 * r.NextDouble();
      float[] m = new float[Rate * 2];
      for (int i = 0; i < m.Length; i++) m[i] = (float)((r.NextDouble() * 2 - 1) * noise);
      int at = (int)((0.3 + offset / 1000) * Rate);
      for (int k = 0; k < 176; k++) m[at + k] += (float)(amp * Math.Sin(2 * Math.PI * 2000 * k / Rate));
      double got = DelayCalibrator.OffsetMs(m, Rate, 0.3), err = Math.Abs(got - offset);
      worst = Math.Max(worst, err);
      Assert.True(err < 1, "seed " + Seed + " iteration " + n + " offset " + offset + " noise " + noise + " amplitude " + amp + " got " + got);
    }
    output.WriteLine("worst calibrator error " + worst + " ms");
  }

  [Fact] public void CalibratorGivesNothingWithoutAClickAndSliderIsClamped() {
    float[] quiet = new float[44100 * 3]; Assert.True(double.IsNaN(DelayCalibrator.OffsetMs(quiet, 44100, 0.3)));
    quiet[(int)(2.4 * 44100)] = 0.9f; Assert.True(double.IsNaN(DelayCalibrator.OffsetMs(quiet, 44100, 0.3)));   // more than 2 s after the click
    quiet[20000] = 0.029f; Assert.True(double.IsNaN(DelayCalibrator.OffsetMs(quiet, 44100, 0.3)));   // under the 0.03 floor
    foreach (float[] m in new[] { null, new float[0] }) Assert.True(double.IsNaN(DelayCalibrator.OffsetMs(m, 44100, 0.3)));
    Assert.True(double.IsNaN(DelayCalibrator.OffsetMs(quiet, 0, 0.3)));
    Assert.Equal(-1, DelayCalibrator.ToSliderMs(double.NaN)); Assert.Equal(0, DelayCalibrator.ToSliderMs(50));
    Assert.Equal(180, DelayCalibrator.ToSliderMs(300)); Assert.Equal(500, DelayCalibrator.ToSliderMs(5000));
  }

  // ---------- settings, phone routes, tools ----------
  [Fact] public void MusicSettingsSurviveARestartAndTheDelayIsClamped() {
    Hub a = Make.Hub(); string path = (string)Priv.Get(a, "settingsPath");
    a.MusicOn = a.PingPong = a.UseCover = true; a.SoundDelayMs = 230; a.Steps = 3; a.SaveSettings();
    Hub b = Make.Hub(); Priv.Set(b, "settingsPath", path); b.LoadSettings();
    Assert.True(b.MusicOn && b.PingPong && b.UseCover); Assert.Equal(230, b.SoundDelayMs); Assert.Equal(3, b.Steps);
    foreach (var c in new[] { new[] { 900, 500 }, new[] { -40, 0 } }) { System.IO.File.WriteAllText(path, "delay=" + c[0]); b.LoadSettings(); Assert.Equal(c[1], b.SoundDelayMs); }
  }

  [Fact] public void PhoneSwitchesMusicPingPongAndCover() {
    Hub hub = Make.Hub(); AccessStore store = Make.Store(); hub.UseAccess(store);
    using (Phone p = new Phone(hub, store)) {
      string why; PairRequest q = store.Request("Phone", "10.0.0.2", DateTime.UtcNow, out why);
      string key = store.Approve(q.Id, false, DateTime.UtcNow).Token;
      foreach (string on in new[] { "1", "0" }) {
        Assert.Equal(200, p.Get("/api/pingpong?on=" + on, key).Key); Assert.Equal(on == "1", hub.PingPong);
        Assert.Equal(200, p.Get("/api/cover?on=" + on, key).Key); Assert.Equal(on == "1", hub.UseCover);
      }
      hub.MusicOn = true;
      var a = p.Get("/api/music?on=0", key); Assert.Equal(200, a.Key); Assert.False(hub.MusicOn);
      Assert.Null(Phone.Json(a.Value)["bpm"]);
    }
  }

  [Fact] public void LoopSmokeBuildsTheRealFilesAndItsClipReadsAs150Bpm() {
    string proj = Repo.Read("tools/LoopSmoke/LoopSmoke.csproj");
    string[] files = Regex.Match(proj, "Compile Include=\"([^\"]+)\"").Groups[1].Value.Split(';');
    Assert.Equal(5, files.Length);
    foreach (string f in files) Assert.NotEmpty(Repo.Read(f.Replace("..\\..\\", "").Replace('\\', '/')));
    Assert.Contains("Include=\"NAudio\" Version=\"2.2.1\"", proj);
    // the clip Program.cs plays: 14 s, 60 Hz thumps at 150 BPM, 44.1 kHz
    Assert.Contains("double per = 60.0 / 150 * R;", Repo.Read("tools/LoopSmoke/Program.cs"));
    const int R = 44100; float[] s = new float[R * 14 * 2]; double per = 60.0 / 150 * R;
    for (int i = 0; i < R * 14; i++) { double ph = i % per; s[2 * i] = s[2 * i + 1] = (float)(0.35 * Math.Sin(2 * Math.PI * 60 * ph / R) * Math.Exp(-ph / (R * 0.08))); }
    Assert.InRange(Track(s, R).Bpm.Value, 148, 152);
  }

  // ---------- capture (the pure part) ----------
  static float[] Capture(WaveFormat format, byte[] data) {
    var cap = (WasapiLoopbackCapture)FormatterServices.GetUninitializedObject(typeof(WasapiLoopbackCapture));
    typeof(WasapiCapture).GetField("waveFormat", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(cap, format);
    var src = (LoopbackSource)FormatterServices.GetUninitializedObject(typeof(LoopbackSource));
    Priv.Set(src, "buf", new float[0]);
    float[] got = null;
    src.Samples += (s, n, rate) => { got = s.Take(n).ToArray(); Assert.Equal(format.SampleRate, rate); };
    Priv.Call(src, "OnData", cap, new WaveInEventArgs(data, data.Length));
    GC.SuppressFinalize(cap);
    return got;
  }

  [Fact] public void CaptureHandsOnStereoFloatsForAnyChannelCount() {
    foreach (int ch in new[] { 1, 2, 6, 8 }) {
      byte[] f = Enumerable.Range(0, 3 * ch).SelectMany(i => BitConverter.GetBytes(i / 100f)).ToArray();
      float[] want = Enumerable.Range(0, 3).SelectMany(i => new[] { i * ch / 100f, (i * ch + Math.Min(1, ch - 1)) / 100f }).ToArray();
      Assert.Equal(want, Capture(WaveFormat.CreateIeeeFloatWaveFormat(48000, ch), f));
    }
    byte[] pcm = new short[] { 16384, -32768 }.SelectMany(v => BitConverter.GetBytes(v)).ToArray();
    Assert.Equal(new[] { 0.5f, -1f }, Capture(new WaveFormat(44100, 16, 2), pcm));
    Assert.Null(Capture(new WaveFormat(44100, 16, 2), new byte[3]));   // less than one frame: nothing
  }
}
