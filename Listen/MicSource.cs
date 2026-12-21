using System;
using System.Collections.Generic;
using NAudio.CoreAudioApi;
using NAudio.Dmo;
using NAudio.Wave;

public class MicInfo { public string Id, Name; public bool Bluetooth, IsDefault; }

public static class Mics {
  // PKEY_Device_EnumeratorName: "BTHENUM"/"BTHHFENUM" for Bluetooth, "USB", "HDAUDIO", "MMDEVAPI"...
  static readonly PropertyKey EnumeratorName = new PropertyKey(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 24);

  public static List<MicInfo> List() {
    List<MicInfo> l = new List<MicInfo>();
    using (MMDeviceEnumerator en = new MMDeviceEnumerator()) {
      string def = "";
      try { using (MMDevice d = en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console)) def = d.ID; } catch { }
      foreach (MMDevice d in en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)) {
        try {
          string name = d.FriendlyName, enumerator = "";
          try { object v = d.Properties[EnumeratorName].Value; enumerator = v == null ? "" : v.ToString(); } catch { }
          l.Add(new MicInfo { Id = d.ID, Name = name, Bluetooth = MicRules.LooksBluetooth(enumerator, name), IsDefault = d.ID == def });
        } catch { }
        finally { d.Dispose(); }
      }
    }
    return l;
  }

  // The microphone to open: the saved choice if it is still there, else the default one, else the first. Never a Bluetooth one (null: none left).
  public static MicInfo Pick(List<MicInfo> all, string preferredId) {
    foreach (MicInfo m in all) if (!m.Bluetooth && m.Id == preferredId) return m;
    foreach (MicInfo m in all) if (!m.Bluetooth && m.IsDefault) return m;
    foreach (MicInfo m in all) if (!m.Bluetooth) return m;
    return null;
  }

  // Next non-Bluetooth microphone after the one in use (for the "Change" button).
  public static MicInfo Next(List<MicInfo> all, string currentId) {
    List<MicInfo> ok = all.FindAll(delegate (MicInfo m) { return !m.Bluetooth; });
    if (ok.Count == 0) return null;
    int i = ok.FindIndex(delegate (MicInfo m) { return m.Id == currentId; });
    return ok[(i + 1) % ok.Count];
  }
}

// One microphone, opened shared (the device's own mix format), delivered as mono floats. Dispose releases it at once.
public class MicSource : IDisposable {
  public delegate void BlockHandler(float[] mono, int count, int rate);
  public event BlockHandler Block;
  public event Action<string> Failed;
  public int Rate { get; private set; }

  readonly WasapiCapture cap;
  float[] buf = new float[0];
  bool started;

  public MicSource(string deviceId) {
    MMDevice dev;
    using (MMDeviceEnumerator en = new MMDeviceEnumerator()) dev = en.GetDevice(deviceId);
    cap = new WasapiCapture(dev);
    Rate = cap.WaveFormat.SampleRate;
    cap.DataAvailable += delegate (object s, WaveInEventArgs e) {
      try { int n = ToMono(e.Buffer, e.BytesRecorded, cap.WaveFormat, ref buf); BlockHandler h = Block; if (n > 0 && h != null) h(buf, n, Rate); }
      catch { }   // never let a bad buffer take the app down
    };
    cap.RecordingStopped += delegate (object s, StoppedEventArgs e) { Action<string> f = Failed; if (e.Exception != null && f != null) f(e.Exception.Message); };
  }

  public void Start() { cap.StartRecording(); started = true; }

  public void Dispose() {
    try { if (started) cap.StopRecording(); } catch { }
    try { cap.Dispose(); } catch { }
  }

  // Interleaved 16/24/32-bit PCM or 32-bit float -> mono floats (channels averaged). Returns the number of frames.
  public static int ToMono(byte[] data, int bytes, WaveFormat fmt, ref float[] outBuf) {
    int ch = Math.Max(1, fmt.Channels), bps = fmt.BitsPerSample / 8;
    if (bps < 2 || bps > 4) return 0;
    int frames = bytes / (ch * bps);
    if (frames <= 0) return 0;
    if (outBuf.Length < frames) outBuf = new float[frames];
    bool isFloat = bps == 4 && (fmt.Encoding == WaveFormatEncoding.IeeeFloat || (fmt is WaveFormatExtensible && ((WaveFormatExtensible)fmt).SubFormat == AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT));
    for (int f = 0; f < frames; f++) {
      double sum = 0;
      for (int c = 0; c < ch; c++) {
        int i = (f * ch + c) * bps;
        double v;
        if (bps == 2) v = BitConverter.ToInt16(data, i) / 32768.0;
        else if (bps == 3) v = ((data[i] << 8 | data[i + 1] << 16 | data[i + 2] << 24) >> 8) / 8388608.0;
        else if (isFloat) v = BitConverter.ToSingle(data, i);
        else v = BitConverter.ToInt32(data, i) / 2147483648.0;
        sum += v;
      }
      outBuf[f] = (float)(sum / ch);
    }
    return frames;
  }
}
