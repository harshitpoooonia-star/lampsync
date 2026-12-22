// PC stand-in for the Arduino core, just enough to compile lamp_hub.ino. The clock is fake: only delays and the test move it.
#pragma once
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cctype>
#include <deque>
#include <functional>
#include <map>
#include <random>
#include <string>
#include <vector>

class String {
  std::string s;
 public:
  String() {}
  String(const char *c) : s(c) {}
  String(const std::string &x) : s(x) {}
  String(char c) : s(1, c) {}
  String(int v) : s(std::to_string(v)) {}
  String(unsigned v) : s(std::to_string(v)) {}
  String(long v) : s(std::to_string(v)) {}
  String(unsigned long v) : s(std::to_string(v)) {}
  const std::string &std() const { return s; }
  unsigned length() const { return s.size(); }
  const char *c_str() const { return s.c_str(); }
  char operator[](unsigned i) const { return i < s.size() ? s[i] : 0; }
  String substring(unsigned a) const { return substring(a, s.size()); }
  String substring(unsigned a, unsigned b) const {
    if (a > b) { unsigned t = a; a = b; b = t; }
    if (a >= s.size()) return String();
    return String(s.substr(a, b - a));
  }
  int indexOf(char c, unsigned from = 0) const { size_t p = s.find(c, from); return p == std::string::npos ? -1 : (int)p; }
  int indexOf(const char *c) const { size_t p = s.find(c); return p == std::string::npos ? -1 : (int)p; }
  bool startsWith(const String &o) const { return s.rfind(o.s, 0) == 0; }
  long toInt() const { return (int32_t)atol(s.c_str()); }
  void trim() {
    size_t a = 0, b = s.size();
    while (a < b && isspace((unsigned char)s[a])) a++;
    while (b > a && isspace((unsigned char)s[b - 1])) b--;
    s = s.substr(a, b - a);
  }
  void toLowerCase() { for (auto &c : s) c = tolower((unsigned char)c); }
  bool operator==(const String &o) const { return s == o.s; }
  bool operator!=(const String &o) const { return s != o.s; }
  String &operator+=(const String &o) { s += o.s; return *this; }
};
inline String operator+(String a, const String &b) { a += b; return a; }
inline String operator+(const char *a, const String &b) { String r(a); r += b; return r; }

namespace fake {
  inline uint64_t us = 0;
  inline std::mt19937 rng(1);
  inline std::map<int, int> pins;
  inline int restarts = 0;
}
inline uint32_t micros() { return (uint32_t)fake::us; }
inline uint32_t millis() { return (uint32_t)(fake::us / 1000); }
inline void delayMicroseconds(uint32_t n) { fake::us += n; }
inline long random(long n) { return fake::rng() % n; }
#define constrain(a, lo, hi) ((a) < (lo) ? (lo) : ((a) > (hi) ? (hi) : (a)))
#define PROGMEM
const int LOW = 0, HIGH = 1, OUTPUT = 1;
inline void pinMode(int, int) {}
inline void digitalWrite(int p, int v) { fake::pins[p] = v; }
inline int digitalRead(int p) { return fake::pins[p]; }

struct SerialPort {
  std::deque<char> in;
  std::string out;
  void begin(int) {}
  int available() { return in.size(); }
  int read() { char c = in.front(); in.pop_front(); return c; }
  void println(const String &s) { out += s.std() + "\n"; }
};
inline SerialPort Serial;
struct EspClass { void restart() { fake::restarts++; } };
inline EspClass ESP;
