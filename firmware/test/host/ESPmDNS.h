#pragma once
#include "Arduino.h"
struct MDNSClass {
  std::string name;
  void begin(const char *h) { name = h; }
  void end() { name = ""; }
  void addService(const char *, const char *, int) {}
};
inline MDNSClass MDNS;
