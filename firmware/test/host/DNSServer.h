#pragma once
#include "WiFi.h"
struct DNSServer {
  int port = 0;
  std::string domain;
  void start(int p, const char *d, IPAddress) { port = p; domain = d; }
  void processNextRequest() {}
};
