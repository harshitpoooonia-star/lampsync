using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading;

// Glue: loopback audio -> analysis -> LampMixer -> lamps. Ticks at 50 Hz on its own thread; a dead board,
// missing device or missing cover never stops it.
class MusicEngine : IDisposable {
  readonly Hub hub;
  readonly object gate = new object();
  readonly Stopwatch clock = Stopwatch.StartNew();
  LoopbackSource src; MediaCover cover; SystemVolume vol; LampMixer mixer; BeatTracker beat; DropDetector drops = new DropDetector();
  Thread worker; volatile bool run;
  AudioFrame frame; double lastSampleAt = -100, lastLoudAt = -100; int rate = 48000;
  volatile Color[] coverColors;
  public volatile bool Active;             // audio is flowing: the engine, not screen sync, drives the lamps
  public double? Bpm; public MusicState State; public float Volume; public int SendFailures;
  public bool HasDevice { get { return src != null && src.HasDevice; } }
  public bool HasCover { get { return coverColors != null; } }
  public Color[] CoverColors { get { return coverColors; } }

  public MusicEngine(Hub hub) { this.hub = hub; }

  public void Start() {
    if (run) return;
    run = true;
    vol = new SystemVolume();
    mixer = new LampMixer(new HubSink(hub), delegate { return clock.Elapsed.TotalSeconds; });
    beat = new BeatTracker(rate);
    src = new LoopbackSource();
    src.Samples += OnSamples;
    src.Restarted += delegate { lock (gate) { beat = new BeatTracker(rate); } };
    src.Start();
    try { cover = new MediaCover(); cover.Changed += delegate (Color[] c) { coverColors = c; }; cover.Start(); } catch { coverColors = null; }
    worker = new Thread(Loop) { IsBackground = true, Name = "MusicEngine" };
    worker.Start();
  }

  public void Stop() {
    if (!run) return;
    run = false;
    if (worker != null) worker.Join(500);
    Active = false;
    if (src != null) src.Dispose(); if (cover != null) cover.Dispose(); if (vol != null) vol.Dispose();
    src = null; cover = null; vol = null;
  }

  void OnSamples(float[] s, int count, int sampleRate) {
    lock (gate) {
      if (sampleRate != rate || beat == null) { rate = sampleRate; beat = new BeatTracker(rate); }
      frame = BandEnergy.Analyze(s, 0, count, sampleRate);
      beat.Feed(s, 0, count);
      double t = clock.Elapsed.TotalSeconds;
      lastSampleAt = t;
      if (frame.Left + frame.Right > 0.01f) lastLoudAt = t;
    }
  }

  void Loop() {
    double nextVol = 0; float v = 0; int windows = 0;
    while (run) {
      try {
        double t = clock.Elapsed.TotalSeconds;
        AudioFrame f; double toBeat;
        lock (gate) {
          bool flowing = t - lastSampleAt < 0.3;
          if (!flowing) { frame = new AudioFrame(0, 0, 0); if (t - lastSampleAt > 0.5) beat = new BeatTracker(rate); }
          f = frame; toBeat = beat.Bpm.HasValue && flowing ? beat.SecondsToNextBeat() : double.NaN; Bpm = beat.Bpm;
        }
        if (t >= nextVol) { v = vol.Read(); windows = AutoRule.WindowsState(); nextVol = t + 0.25; }
        Active = AutoRule.FollowSound(t - lastLoudAt, hub.Auto, windows);   // false hands the lamps back to screen sync
        Volume = v;
        State = drops.Update(f.Bass, (f.Left + f.Right) * 0.5, t);
        if (hub.Single) { float mono = (f.Left + f.Right) * 0.5f; f = new AudioFrame(mono, mono, f.Bass); }
        Color l = hub.ScreenColor(0), r = hub.Single ? l : hub.ScreenColor(1);
        Color[] c = ColorChoice.Choose(hub.UseCover, coverColors, l, r);
        mixer.PingPong = hub.PingPong && !hub.Single; mixer.SoundDelayMs = hub.SoundDelayMs;
        if (Active) mixer.Tick(c[0], c[1], f, State, toBeat, v);
        SendFailures = mixer.SendFailures;
      } catch { }
      Thread.Sleep(20);
    }
  }

  public void Dispose() { Stop(); }
}
