#pragma once
#include "Arduino.h"

struct IPAddress {
  uint8_t a[4] = {0, 0, 0, 0};
  IPAddress() {}
  IPAddress(int w, int x, int y, int z) : a{(uint8_t)w, (uint8_t)x, (uint8_t)y, (uint8_t)z} {}
  String toString() const { return String(a[0]) + "." + String(a[1]) + "." + String(a[2]) + "." + String(a[3]); }
};

const int WL_CONNECTED = 3, WL_DISCONNECTED = 6, WIFI_STA = 1, WIFI_AP_STA = 3, WIFI_AUTH_OPEN = 0, WIFI_SCAN_RUNNING = -1, WIFI_SCAN_FAILED = -2;

// known = networks in range and their passwords: begin() connects at once when both match.
struct WiFiClass {
  struct Net { std::string ssid; int rssi, enc; };
  std::map<std::string, std::string> known;
  std::vector<Net> nets;
  std::vector<std::string> begun;   // every network name asked for
  int st = WL_DISCONNECTED, scan = WIFI_SCAN_FAILED, stations = 0, reconnects = 0, modeNow = 0;
  bool autoReconnect = true;
  std::string cur, apName, apPass;
  int status() { return st; }
  void mode(int m) { modeNow = m; }
  void setSleep(bool) {}
  void setAutoReconnect(bool v) { autoReconnect = v; }
  void begin(const char *s, const char *p) {
    begun.push_back(s);
    auto k = known.find(s);
    if (k != known.end() && k->second == p) { st = WL_CONNECTED; cur = s; }
  }
  void disconnect() { st = WL_DISCONNECTED; }
  void reconnect() { reconnects++; }
  void softAP(const char *n, const char *p) { apName = n; apPass = p; }
  IPAddress softAPIP() { return IPAddress(192, 168, 4, 1); }
  int softAPgetStationNum() { return stations; }
  IPAddress localIP() { return IPAddress(192, 168, 1, 50); }
  String SSID() { return String(cur); }
  String SSID(int i) { return String(nets.at(i).ssid); }
  int RSSI() { return -40; }
  int RSSI(int i) { return nets.at(i).rssi; }
  int encryptionType(int i) { return nets.at(i).enc; }
  int scanNetworks(bool async = false) { scan = nets.size(); return async ? WIFI_SCAN_RUNNING : scan; }
  int scanComplete() { return scan; }
  void scanDelete() { scan = WIFI_SCAN_FAILED; }
};
inline WiFiClass WiFi;
