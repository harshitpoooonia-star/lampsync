using System;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

// Everything the default output plays, as interleaved stereo floats. Follows the default device: when it changes
// (Bluetooth speaker unplugged / reconnected) capture restarts. With no device it stays silent and keeps retrying.
public class LoopbackSource : IDisposable, IMMNotificationClient {
  public delegate void SamplesHandler(float[] interleaved, int count, int sampleRate);
  public event SamplesHandler Samples;
  public event Action Restarted;
  public bool HasDevice { get { return cap != null; } }

  readonly object gate = new object();
  readonly MMDeviceEnumerator en = new MMDeviceEnumerator();
  readonly Timer retry;
  WasapiLoopbackCapture cap;
  float[] buf = new float[0];
  bool disposed;

  public LoopbackSource() { retry = new Timer(delegate { if (cap == null) Reopen(); }, null, Timeout.Infinite, Timeout.Infinite); }

  public void Start() {
    try { en.RegisterEndpointNotificationCallback(this); } catch { }
    Reopen();
    retry.Change(2000, 2000);
  }

  void Reopen() {
    lock (gate) {
      if (disposed) return;
      Close();
      try {
        WasapiLoopbackCapture c = new WasapiLoopbackCapture();
        c.DataAvailable += OnData;
        c.RecordingStopped += delegate (object s, StoppedEventArgs e) { if (s == cap) { lock (gate) { if (s == cap) { cap = null; } } } };  // device gone: the retry timer reopens
        c.StartRecording();
        cap = c;
      } catch { cap = null; }   // no output device right now
    }
    Action r = Restarted; if (r != null) r();
  }

  void Close() {
    WasapiLoopbackCapture c = cap; cap = null;
    if (c == null) return;
    try { c.StopRecording(); } catch { }
    try { c.Dispose(); } catch { }
  }

  void OnData(object sender, WaveInEventArgs e) {
    WaveFormat f = ((WasapiLoopbackCapture)sender).WaveFormat;
    int ch = Math.Max(1, f.Channels), bytes = f.BitsPerSample / 8;
    bool isFloat = f.BitsPerSample == 32;   // loopback mix format is 32-bit float; 16-bit is PCM
    int frames = e.BytesRecorded / (ch * bytes);
    if (frames <= 0) return;
    if (buf.Length < frames * 2) buf = new float[frames * 2];
    for (int i = 0; i < frames; i++) {
      for (int c = 0; c < 2; c++) {
        int idx = i * ch * bytes + Math.Min(c, ch - 1) * bytes;
        buf[2 * i + c] = isFloat ? BitConverter.ToSingle(e.Buffer, idx) : BitConverter.ToInt16(e.Buffer, idx) / 32768f;
      }
    }
    SamplesHandler h = Samples; if (h != null) h(buf, frames * 2, f.SampleRate);
  }

  // follow the default output
  public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId) { if (flow == DataFlow.Render && role == Role.Multimedia) ThreadPool.QueueUserWorkItem(delegate { Thread.Sleep(300); Reopen(); }); }
  public void OnDeviceStateChanged(string deviceId, DeviceState newState) { ThreadPool.QueueUserWorkItem(delegate { Thread.Sleep(500); if (cap == null) Reopen(); }); }
  public void OnDeviceAdded(string pwstrDeviceId) { }
  public void OnDeviceRemoved(string deviceId) { }
  public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

  public void Dispose() {
    lock (gate) { disposed = true; retry.Dispose(); try { en.UnregisterEndpointNotificationCallback(this); } catch { } Close(); }
    en.Dispose();
  }
}
