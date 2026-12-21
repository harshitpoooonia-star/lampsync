using System.Collections.Generic;
using System.Net;

// Which addresses to probe when looking for boards: the private subnet each interface of this laptop is on.
public static class Subnet {
  public static bool IsPrivate(byte[] a) {
    if (a.Length != 4) return false;
    return a[0] == 10 || (a[0] == 172 && a[1] >= 16 && a[1] <= 31) || (a[0] == 192 && a[1] == 168);
  }

  // Who may even talk to the phone-control server: this laptop, the home network, and Tailscale-style 100.64/10 addresses.
  public static bool IsLocal(IPAddress ip) {
    if (IPAddress.IsLoopback(ip)) return true;
    byte[] a = ip.GetAddressBytes();
    if (a.Length == 16 && ip.IsIPv4MappedToIPv6) { a = new[] { a[12], a[13], a[14], a[15] }; }
    return a.Length == 4 && (IsPrivate(a) || (a[0] == 100 && a[1] >= 64 && a[1] <= 127));
  }

  // shortcut: one /24 per interface (the one the laptop is in); a wider mask (/16) is not swept in full. A narrower mask (/25..) is respected.
  public static List<string> Candidates(IList<IPAddress> addrs, IList<IPAddress> masks) {
    List<string> hosts = new List<string>();
    for (int i = 0; i < addrs.Count && i < masks.Count; i++) {
      byte[] a = addrs[i].GetAddressBytes(), m = masks[i].GetAddressBytes();
      if (a.Length != 4 || m.Length != 4 || !IsPrivate(a)) continue;
      int net = a[3] & m[3], bcast = net | (~m[3] & 255);
      for (int h = net + 1; h < bcast; h++) {
        if (h == a[3]) continue;
        string ip = a[0] + "." + a[1] + "." + a[2] + "." + h;
        if (!hosts.Contains(ip)) hosts.Add(ip);
      }
    }
    return hosts;
  }
}
