// g++ -std=c++17 -I. -I../lamp_hub access_test.cpp -o access_test && ./access_test
#include "Arduino.h"
#include "access.h"
#include <cstdio>
#include <cstdlib>
#define CHECK(c) do { if (!(c)) { printf("FAIL line %d: %s\n", __LINE__, #c); exit(1); } } while (0)

static const String A = "0123456789abcdef0123456789abcdef", B = "fedcba9876543210fedcba9876543210", C = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

int main() {
  Access a;
  CHECK(!a.locked()); CHECK(a.allows("")); CHECK(a.allows("anything")); CHECK(a.udpAllowed("a=4,50,0 b=4,50,0"));   // an unclaimed board stays open
  CHECK(!a.isAdmin(A));                                      // "" is not an admin on an open board either

  CHECK(!a.claim("short")); CHECK(!a.claim("0123456789ABCDEF0123456789ABCDEF")); CHECK(!a.claim("0123456789abcdef0123456789abcdeg"));
  CHECK(!a.locked());
  CHECK(a.claim(A)); CHECK(a.locked()); CHECK(!a.claim(B)); CHECK(a.isAdmin(A));   // a second claim can't take over

  CHECK(!a.allows("")); CHECK(!a.allows(B)); CHECK(!a.allows("0123456789abcdef"));   // strangers, empty, a prefix of the admin key
  CHECK(a.allows(A)); CHECK(!a.isUser(A));

  CHECK(a.add(B) == 0); CHECK(a.add(B) == 0); CHECK(a.isUser(B)); CHECK(a.allows(B)); CHECK(!a.isAdmin(B));   // adding twice uses one slot
  CHECK(a.add("nope") == 1); CHECK(a.add(A) == 1);           // not a token / the admin key is not a user token
  CHECK(a.listJson() == "{\"tokens\":[\"fedcba98\"]}");

  CHECK(a.udpAllowed("k=" + B + " a=4,50,0")); CHECK(a.udpAllowed("k=" + A + " lamp=a power=1"));
  CHECK(!a.udpAllowed("a=4,50,0 b=4,50,0")); CHECK(!a.udpAllowed("k=" + C + " a=4,50,0")); CHECK(!a.udpAllowed("k=")); CHECK(!a.udpAllowed("hello"));
  CHECK(!a.udpAllowed("x k=" + B + " a=4,50,0"));            // the key must be the first word

  CHECK(a.del("fedcba9") == 0); CHECK(a.isUser(B));          // a prefix under 8 characters removes nothing
  CHECK(a.del("fedcba98") == 1); CHECK(!a.isUser(B)); CHECK(!a.allows(B)); CHECK(a.listJson() == "{\"tokens\":[]}");

  for (int i = 0; i < MAXTOK; i++) { String t = "0000000000000000000000000000000"; t += String(i); CHECK(a.add(t) == 0); }
  CHECK(a.add(C) == 2);                                      // full
  CHECK(a.del("00000000") == MAXTOK); CHECK(a.add(C) == 0);

  a.unlock(); CHECK(!a.locked()); CHECK(a.allows("")); CHECK(!a.isUser(C)); CHECK(a.claim(B)); CHECK(a.isAdmin(B));   // unlock forgets everything
  printf("access ok\n");
  return 0;
}
