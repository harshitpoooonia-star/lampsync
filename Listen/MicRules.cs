using System;

// Which microphones Lamp Sync may open. Opening the microphone of a Bluetooth speaker or headset makes Windows switch it
// to the hands-free profile: mono, telephone quality and much quieter. So Bluetooth microphones are never used.
public static class MicRules {
  // enumerator: the device's PKEY_Device_EnumeratorName ("BTHENUM"/"BTHHFENUM" for Bluetooth, "USB", "HDAUDIO", "MMDEVAPI"...).
  public static bool LooksBluetooth(string enumerator, string friendlyName) {
    string e = (enumerator ?? "").ToUpperInvariant(), n = (friendlyName ?? "").ToLowerInvariant();
    if (e.StartsWith("BTH")) return true;
    return n.Contains("bluetooth") || n.Contains("hands-free") || n.Contains("handsfree") || n.Contains("hfp") || n.Contains("airpods");
  }
}
