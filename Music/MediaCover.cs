using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using Windows.Media.Control;
using Windows.Storage.Streams;

// The now-playing cover (Spotify, YouTube in a browser, ...) from Windows' media session. Changed fires with the
// cover's two dominant colours, or null when there is no session, no cover, or the image can't be read.
public class MediaCover : IDisposable {
  public event Action<Color[]> Changed;
  GlobalSystemMediaTransportControlsSessionManager mgr;
  GlobalSystemMediaTransportControlsSession cur;
  int gen;

  public async void Start() {
    try {
      mgr = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
      mgr.CurrentSessionChanged += delegate { Refresh(); };
      Refresh();
    } catch { Raise(null); }   // older Windows / no media service
  }

  async void Refresh() {
    int my = ++gen;
    try {
      if (cur != null) { cur.MediaPropertiesChanged -= OnProps; cur = null; }
      GlobalSystemMediaTransportControlsSession s = mgr.GetCurrentSession();
      if (s == null) { Raise(null); return; }
      cur = s; s.MediaPropertiesChanged += OnProps;
      GlobalSystemMediaTransportControlsSessionMediaProperties p = await s.TryGetMediaPropertiesAsync();
      if (p == null || p.Thumbnail == null) { if (my == gen) Raise(null); return; }
      using (IRandomAccessStreamWithContentType rs = await p.Thumbnail.OpenReadAsync())
      using (Stream st = WindowsRuntimeStreamExtensions.AsStreamForRead(rs))
      using (Bitmap src = new Bitmap(st))
      using (Bitmap small = new Bitmap(48, 48, PixelFormat.Format32bppArgb)) {
        using (Graphics g = Graphics.FromImage(small)) g.DrawImage(src, 0, 0, 48, 48);
        BitmapData d = small.LockBits(new Rectangle(0, 0, 48, 48), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        byte[] px = new byte[d.Stride * 48]; Marshal.Copy(d.Scan0, px, 0, px.Length); small.UnlockBits(d);
        if (my == gen) Raise(DominantColor.Palette(px, 48, 48));   // stride is w*4 for 48 px ARGB
      }
    } catch { if (my == gen) Raise(null); }
  }

  void OnProps(GlobalSystemMediaTransportControlsSession s, MediaPropertiesChangedEventArgs e) { Refresh(); }
  void Raise(Color[] c) { Action<Color[]> h = Changed; if (h != null) h(c); }
  public void Dispose() { gen++; if (cur != null) { try { cur.MediaPropertiesChanged -= OnProps; } catch { } } }
}
