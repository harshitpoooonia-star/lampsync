#pragma once
#include "Arduino.h"
struct OTAClass {
  std::string host, pass;   // never print pass: it may be the owner's own
  int begun = 0;
  void setHostname(const char *h) { host = h; }
  void setPassword(const char *p) { pass = p; }
  void setMdnsEnabled(bool) {}
  void begin() { begun++; }
  void handle() {}
};
inline OTAClass ArduinoOTA;
