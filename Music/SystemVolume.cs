using System;
using NAudio.CoreAudioApi;

// Master volume of the default output (laptop speakers or the Bluetooth speaker), 0..1; 0 when muted or no device.
public class SystemVolume : IDisposable {
  readonly MMDeviceEnumerator en = new MMDeviceEnumerator();
  MMDevice dev; DateTime opened = DateTime.MinValue;

  public float Read() {
    try {
      if (dev == null || (DateTime.Now - opened).TotalSeconds > 2) { Close(); dev = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia); opened = DateTime.Now; }
      AudioEndpointVolume v = dev.AudioEndpointVolume;
      return v.Mute ? 0f : Math.Max(0f, Math.Min(1f, v.MasterVolumeLevelScalar));
    } catch { Close(); return 0f; }   // no device: 0, retried on the next call
  }

  void Close() { if (dev != null) { try { dev.Dispose(); } catch { } dev = null; } }
  public void Dispose() { Close(); en.Dispose(); }
}
