// Just enough of Arduino's String to compile lamp_hub/access.h on a PC.
#pragma once
#include <string>
class String {
  std::string s;
 public:
  String() {}
  String(const char *c) : s(c) {}
  String(const std::string &x) : s(x) {}
  String(int v) : s(std::to_string(v)) {}
  unsigned length() const { return s.size(); }
  const char *c_str() const { return s.c_str(); }
  char operator[](unsigned i) const { return s[i]; }
  String substring(unsigned a) const { return String(s.substr(a)); }
  String substring(unsigned a, unsigned b) const { return String(s.substr(a, b - a)); }
  int indexOf(char c) const { size_t p = s.find(c); return p == std::string::npos ? -1 : (int)p; }
  bool startsWith(const String &o) const { return s.rfind(o.s, 0) == 0; }
  bool operator==(const String &o) const { return s == o.s; }
  bool operator!=(const String &o) const { return s != o.s; }
  String &operator+=(const String &o) { s += o.s; return *this; }
};
inline String operator+(String a, const String &b) { a += b; return a; }
inline String operator+(const char *a, const String &b) { String r(a); r += b; return r; }
