// The test fills in one request, calls request(), and reads code, type, body and headers back.
#pragma once
#include <set>
#include "Arduino.h"
const int HTTP_ANY = 0, HTTP_GET = 1, HTTP_POST = 2;
struct WebServer {
  typedef std::function<void()> Fn;
  struct Route { int method; Fn fn; };
  std::map<std::string, Route> routes;
  Fn missing;
  std::set<std::string> collected;
  std::vector<std::pair<std::string, std::string>> query;
  std::map<std::string, std::string> headers, sent;
  std::string host, body, type;
  int code = 0;
  WebServer(int) {}
  void on(const char *p, Fn f) { routes[p] = {HTTP_ANY, f}; }
  void on(const char *p, int m, Fn f) { routes[p] = {m, f}; }
  void onNotFound(Fn f) { missing = f; }
  void collectHeaders(const char **h, int n) { for (int i = 0; i < n; i++) collected.insert(h[i]); }
  void begin() {}
  void handleClient() {}
  String hostHeader() { return String(host); }
  String header(const char *n) { return collected.count(n) && headers.count(n) ? String(headers[n]) : String(); }   // like the real one: only collected headers are kept
  int args() { return query.size(); }
  String argName(int i) { return String(query[i].first); }
  String arg(int i) { return String(query[i].second); }
  String arg(const char *n) { for (auto &q : query) if (q.first == n) return String(q.second); return String(); }
  bool hasArg(const char *n) { for (auto &q : query) if (q.first == n) return true; return false; }
  void sendHeader(const char *n, const char *v) { sent[n] = v; }
  void send(int c, const char *t, const String &b) { code = c; type = t; body = b.std(); }
  void send_P(int c, const char *t, const char *b) { send(c, t, String(b)); }
  void request(const std::string &path, int method) {
    code = 0; body = type = ""; sent.clear();
    auto r = routes.find(path);
    if (r != routes.end() && (r->second.method == HTTP_ANY || r->second.method == method)) r->second.fn(); else missing();
  }
};
