// Flash is a map that outlives a simulated restart.
#pragma once
#include "Arduino.h"
namespace fake { inline std::map<std::string, std::string> flash; }
struct Preferences {
  void begin(const char *, bool) {}
  void putString(const char *k, const String &v) { fake::flash[k] = v.std(); }
  String getString(const char *k, const char *d) { return fake::flash.count(k) ? String(fake::flash[k]) : String(d); }
  void putUShort(const char *k, uint16_t v) { fake::flash[k] = std::to_string(v); }
  void putUChar(const char *k, uint8_t v) { putUShort(k, v); }
  void putBool(const char *k, bool v) { putUShort(k, v); }
  uint16_t getUShort(const char *k, uint16_t d) { return fake::flash.count(k) ? (uint16_t)std::stoi(fake::flash[k]) : d; }
  uint8_t getUChar(const char *k, uint8_t d) { return getUShort(k, d); }
  bool getBool(const char *k, bool d) { return getUShort(k, d); }
};
