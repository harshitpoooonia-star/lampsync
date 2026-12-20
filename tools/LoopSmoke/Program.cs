using System; using System.Threading; using NAudio.Wave;
class P { static void Main() {
  BeatTracker bt = null; int rate = 0; float maxL = 0; long n = 0;
  SystemVolume sv = new SystemVolume();
  LoopbackSource src = new LoopbackSource();
  src.Samples += (s, c, r) => { if (bt == null || r != rate) { rate = r; bt = new BeatTracker(r); } bt.Feed(s, 0, c); var f = BandEnergy.Analyze(s, 0, c, r); maxL = Math.Max(maxL, f.Left); n++; };
  src.Start();
  Console.WriteLine("device: " + src.HasDevice + " volume: " + sv.Read());
  int R = 44100; var prov = new BufferedWaveProvider(new WaveFormat(R, 16, 1)) { BufferDuration = TimeSpan.FromSeconds(20) };
  byte[] clip = new byte[R * 14 * 2]; double per = 60.0 / 150 * R;
  for (int i = 0; i < R * 14; i++) { double ph = i % per; double v = 0.35 * Math.Sin(2 * Math.PI * 60 * ph / R) * Math.Exp(-ph / (R * 0.08)); short q = (short)(v * 32767); clip[2 * i] = (byte)(q & 255); clip[2 * i + 1] = (byte)(q >> 8); }
  prov.AddSamples(clip, 0, clip.Length);
  var o = new WaveOutEvent(); o.Init(prov); o.Play();
  Thread.Sleep(13000);
  Console.WriteLine("packets: " + n + " maxLeft: " + maxL + " bpm: " + (bt != null && bt.Bpm.HasValue ? bt.Bpm.Value.ToString("0.0") : "none") + " toNext: " + (bt != null ? bt.SecondsToNextBeat().ToString("0.000") : "-"));
  o.Dispose(); src.Dispose();
}}
