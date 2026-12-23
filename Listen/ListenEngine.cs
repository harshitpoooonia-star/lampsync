using System;
using System.Collections.Generic;
using System.Linq;
using System.Speech.AudioFormat;
using System.Speech.Recognition;
using System.Threading;

// Voice control and loud-sound reaction. One microphone, opened only while one of them is on and never a Bluetooth one
// (Windows would switch a Bluetooth speaker to quiet call mode). Every callback is wrapped so a bad audio buffer or a
// speech-engine hiccup can't take the app down. Hub.VoiceOn / LoudOn say what is wanted; Apply() makes it so.
class ListenEngine : IDisposable {
  readonly Hub hub;
  readonly object gate = new object();   // serialises Apply(); never taken on the microphone thread
  readonly LoudDetector loud = new LoudDetector();
  readonly Random rnd = new Random();
  MicSource mic;
  volatile SpeechRecognitionEngine sre;
  volatile PcmPipe pipe;
  Resampler16k resampler = new Resampler16k();
  short[] pcm = new short[8000];
  DateTime lastVoice = DateTime.MinValue;
  int lastColour = -1;
  volatile bool disposed;
  string openId = "";

  public volatile string Status = "Off", MicName = "", Heard = "";
  public volatile float Level;     // 0..1, smoothed, for the meter
  public bool MicOpen { get { return mic != null; } }
  public string OpenId { get { return openId; } }

  public ListenEngine(Hub hub) { this.hub = hub; }

  // Slow (the speech engine takes a second to start), so it runs on a pool thread.
  public void Apply() {
    ThreadPool.QueueUserWorkItem(delegate {
      lock (gate) { try { if (!disposed) ApplyNow(); } catch (Exception ex) { Status = "Problem: " + ex.Message; } }
    });
  }

  void ApplyNow() {
    bool voice = hub.VoiceOn, sound = hub.LoudOn;
    if (!voice) StopVoice();
    if (!voice && !sound) { StopMic(); Status = "Off"; Level = 0; return; }
    if (mic != null && hub.MicId.Length > 0 && hub.MicId != openId) { StopVoice(); StopMic(); }   // another microphone was picked
    if (mic == null && !StartMic()) return;
    if (voice && sre == null && !StartVoice()) { if (!sound) StopMic(); return; }
    Status = voice && sound ? "Listening for commands and loud sounds" : voice ? "Listening for commands" : "Listening for loud sounds";
  }

  bool StartMic() {
    List<MicInfo> all;
    try { all = Mics.List(); } catch (Exception ex) { Status = "Couldn't list microphones: " + ex.Message; return false; }
    MicInfo m = Mics.Pick(all, hub.MicId);
    if (m == null) {
      Status = all.Count == 0 ? "No microphone found."
        : "Only a Bluetooth microphone is available. Lamp Sync won't open it: Windows would switch your Bluetooth speaker to quiet call mode.";
      return false;
    }
    try {
      MicSource s = new MicSource(m.Id);
      s.Block += OnBlock;
      s.Failed += delegate (string why) { Status = "Microphone stopped: " + why; ThreadPool.QueueUserWorkItem(delegate { lock (gate) { if (mic == s) { StopVoice(); StopMic(); } } }); };
      s.Start();
      mic = s; MicName = m.Name; openId = m.Id;
      return true;
    } catch (UnauthorizedAccessException) {
      Status = "Windows is blocking the microphone. Open Settings > Privacy & security > Microphone and let desktop apps use it.";
    } catch (Exception ex) { Status = "Couldn't open the microphone: " + ex.Message; }
    return false;
  }

  void StopMic() {
    MicSource s = mic; mic = null; MicName = ""; openId = "";
    if (s != null) { s.Block -= OnBlock; s.Dispose(); }
  }

  bool StartVoice() {
    RecognizerInfo ri = null;
    try { ri = SpeechRecognitionEngine.InstalledRecognizers().FirstOrDefault(delegate (RecognizerInfo r) { return r.Culture.TwoLetterISOLanguageName == "en"; }); } catch { }
    if (ri == null) { Status = "Windows has no English speech recogniser. Add one in Settings > Time & language > Speech."; hub.VoiceOn = false; hub.SaveSettings(); return false; }
    PcmPipe p = new PcmPipe(16000 * 2 * 10);
    SpeechRecognitionEngine e = null;
    try {
      e = new SpeechRecognitionEngine(ri);
      e.LoadGrammar(new Grammar(new GrammarBuilder(new Choices(VoiceCommands.Phrases())) { Culture = ri.Culture }) { Name = "lamps" });
      e.SpeechRecognized += OnRecognized;
      e.SetInputToAudioStream(p, new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
      resampler = new Resampler16k();
      pipe = p; sre = e;
      e.RecognizeAsync(RecognizeMode.Multiple);
      return true;
    } catch (Exception ex) {
      pipe = null; sre = null; p.Close();
      if (e != null) try { e.Dispose(); } catch { }
      Status = "Voice control couldn't start: " + ex.Message; hub.VoiceOn = false; hub.SaveSettings();
      return false;
    }
  }

  void StopVoice() {
    SpeechRecognitionEngine e = sre; PcmPipe p = pipe; sre = null; pipe = null;
    if (p != null) p.Close();   // the recogniser is blocked reading it: this wakes it
    if (e != null) {
      Thread t = new Thread(delegate () { try { e.RecognizeAsyncCancel(); } catch { } try { e.Dispose(); } catch { } }) { IsBackground = true };
      t.Start(); t.Join(2000);   // the speech engine can hang on shutdown: give up on it after 2 s
    }
  }

  // microphone thread
  void OnBlock(float[] mono, int n, int rate) {
    try {
      if (disposed || n <= 0 || rate <= 0) return;
      double sum = 0;
      for (int i = 0; i < n; i++) sum += mono[i] * mono[i];
      float rms = (float)Math.Sqrt(sum / n);
      Level = Level * 0.7f + Math.Min(1f, rms * 5f) * 0.3f;
      if (hub.LoudOn) {
        loud.MarginDb = LoudDetector.MarginFor(hub.LoudSens);
        if (loud.Feed(rms, n / (double)rate)) ThreadPool.QueueUserWorkItem(delegate { try { OnLoud(); } catch { } });
      }
      PcmPipe p = pipe;
      if (p != null) {
        if (pcm.Length < n * 2 + 16) pcm = new short[n * 2 + 16];
        int m = resampler.Feed(mono, n, rate, pcm);
        p.Write(pcm, m);
      }
    } catch { }
  }

  // speech thread
  void OnRecognized(object sender, SpeechRecognizedEventArgs e) {
    try {
      RecognitionResult r = e.Result;
      if (r == null || r.Confidence < 0.82f) return;   // below this it is mostly TV or chat
      VoiceCommand c = VoiceCommands.Parse(r.Text, hub.Names());
      if (c == null) return;
      lastVoice = DateTime.Now;
      Heard = "Heard \"" + r.Text + "\"";
      if (c.Query != null) { hub.Cmd(c.Query); return; }
      Dictionary<string, object> st = hub.AnyState();
      if (st == null) { Heard += ": no board answered"; return; }
      if (J.Str(st, "mode") == "sync") { Heard += ": brightness follows the screen in Screen mode"; return; }
      int steps = Math.Max(2, J.Int(st, "steps"));
      for (int i = 0; i < 2; i++) {
        if (c.Lamp != 2 && c.Lamp != i) continue;
        int lv = Math.Max(0, Math.Min(steps - 1, J.Int(J.Lamp(st, i), "level") + c.LevelDelta));
        hub.Cmd("lamp=" + "ab"[i] + "&lvl=" + lv);
      }
    } catch { }
  }

  void OnLoud() {
    if ((DateTime.Now - lastVoice).TotalSeconds < 2) return;   // somebody spoke a command: not a bang
    if (hub.LoudToggle) {
      Dictionary<string, object> st = hub.AnyState();
      bool anyOn = false;
      for (int i = 0; i < 2; i++) { Dictionary<string, object> l = J.Lamp(st, i); if (l != null && J.Bool(l, "power")) anyOn = true; }
      hub.Cmd("lamp=both&power=" + (anyOn ? 0 : 1));
      Heard = "Loud sound: lights " + (anyOn ? "off" : "on");
    } else {
      int b;
      do { b = Lamp.HueButtons[rnd.Next(Lamp.HueButtons.Length)]; } while (b == lastColour);
      lastColour = b;
      hub.Cmd("lamp=both&c=" + b);
      Heard = "Loud sound: " + Lamp.NameOf(b);
    }
  }

  public void Dispose() {
    disposed = true;
    lock (gate) { StopVoice(); StopMic(); }
  }
}
