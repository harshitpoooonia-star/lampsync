#pragma once
#include <cstring>
#include "WiFi.h"
struct WiFiUDP {
  struct Packet { IPAddress ip; int port; std::string data; };
  std::deque<Packet> in;
  std::vector<Packet> out;
  Packet cur, next;
  size_t pos = 0;
  bool open = false;
  // As NetworkUdp.cpp in arduino-esp32 3.x: a packet stays open until read to the end or cleared, and no other is parsed meanwhile.
  void begin(int) { open = false; }
  int parsePacket() { if (open || in.empty()) return 0; cur = in.front(); in.pop_front(); pos = 0; open = !cur.data.empty(); return cur.data.size(); }
  int read(char *buf, size_t max) {
    if (!open) return 0;
    size_t n = cur.data.size() - pos < max ? cur.data.size() - pos : max;
    memcpy(buf, cur.data.data() + pos, n); pos += n; open = pos < cur.data.size(); return n;
  }
  int available() { return open ? cur.data.size() - pos : 0; }
  int read() { char c; return read(&c, 1) ? (unsigned char)c : -1; }
  void clear() { open = false; }
  void flush() { clear(); }   // a no-op in 3.0.0, so sketches must use clear()
  IPAddress remoteIP() { return cur.ip; }
  void beginPacket(IPAddress ip, int port) { next = {ip, port, ""}; }
  void write(const uint8_t *d, size_t n) { next.data.append((const char *)d, n); }
  void endPacket() { out.push_back(next); }
};
