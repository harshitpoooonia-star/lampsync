using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;

// Finds boards when their hello broadcasts don't arrive (Windows firewall, a different Wi-Fi band, a router that drops
// broadcasts): asks every address on this laptop's own subnet for /state, which only a lamp board answers.
static class BoardFinder {
  public static List<string> Candidates() {
    List<IPAddress> addrs = new List<IPAddress>(), masks = new List<IPAddress>();
    try {
      foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces()) {
        if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
        foreach (UnicastIPAddressInformation u in n.GetIPProperties().UnicastAddresses)
          if (u.Address.AddressFamily == AddressFamily.InterNetwork && u.IPv4Mask != null) { addrs.Add(u.Address); masks.Add(u.IPv4Mask); }
      }
    } catch { }
    return Subnet.Candidates(addrs, masks);
  }

  // ip -> its /state, for every address that answered like a lamp board. Takes a few seconds; call from a background thread.
  public static Dictionary<string, Dictionary<string, object>> Sweep(Func<string, string> authQuery, Func<bool> keepGoing) {
    Dictionary<string, Dictionary<string, object>> found = new Dictionary<string, Dictionary<string, object>>();
    Queue<string> todo = new Queue<string>(Candidates());
    Thread[] workers = new Thread[24];
    for (int i = 0; i < workers.Length; i++) {
      workers[i] = new Thread(delegate () {
        while (keepGoing()) {
          string ip;
          lock (todo) { if (todo.Count == 0) return; ip = todo.Dequeue(); }
          try {
            Dictionary<string, object> d = J.Parse(J.Http("http://" + ip + "/state" + authQuery(""), null, 500));
            if (d != null && d.ContainsKey("id") && d.ContainsKey("v")) lock (found) found[ip] = d;
          } catch { }
        }
      }) { IsBackground = true };
      workers[i].Start();
    }
    foreach (Thread t in workers) t.Join();
    return found;
  }
}
