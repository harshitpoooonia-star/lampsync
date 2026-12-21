// g++ -std=c++17 -I. -Ihost -I../lamp_hub access_test.cpp -o access_test && ./access_test
#include "Arduino.h"
#include "access.h"
#include <cstdio>
#include <cstdlib>
#define CHECK(c) do { if (!(c)) { printf("FAIL line %d: %s\n", __LINE__, #c); exit(1); } } while (0)

static const String A = "0123456789abcdef0123456789abcdef", B = "fedcba9876543210fedcba9876543210", C = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

// the lock protocol's known answers; keys and tokens here are fake
static void knownAnswers() {
  const String salt = "0f1e2d3c4b5a69788796a5b4c3d2e1f0", K = "9976e325c27172d1c6f60e353400b114", N = "a0a1a2a3a4a5a6a7a8a9aaabacadaeaf";
  const String proof = "f23f573cb8f549472483693b6f687481b9ac7120cdf5bcb9ff02d655c93224b6", read = "33b1dcbdf38a352decc8e894a5ecebd70cd4e44a2002ad126f1f68ad06a41d27";
  const String token = "22222222222222222222222222222222", hash = "0d6ba19b62531ccb0deb8804313eca283c69560f66f1b7b8a2c1592ae8c35c6b";
  CHECK(Access::sha256("abc") == "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
  CHECK(Access::sha256("abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq") == "248d6a61d20638b8e5c026930c3e6039a33ce45964ff2167f6ecedd419db06c1");
  CHECK(Access::hmac("Jefe", "what do ya want for nothing?") == "5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843");
  CHECK(Access::hmac("00112233445566778899aabbccddeeff", "F958|" + salt).substring(0, 32) == K);
  CHECK(Access::hmac("0000000000000000000000000000000000000000000000000000000000000000x", "m") == "");   // 65 characters
  CHECK(Access::sha256(token) == hash); CHECK(Access::stored(token) == hash); CHECK(Access::stored(hash) == hash);
  CHECK(Access::stored("") == ""); CHECK(Access::stored("nope") == ""); CHECK(Access::stored(hash.substring(0, 63)) == "");
  CHECK(!Access::sameMac("", "")); CHECK(!Access::sameMac("abcd", "abcd")); CHECK(Access::sameMac(hash, hash));

  Access a;
  CHECK(a.proof(N, "192.168.1.17") == ""); CHECK(!a.mayRead(N, read));   // nothing to prove on an open board
  CHECK(!a.claim(K, "short")); CHECK(!a.claim(K, "0F1E2D3C4B5A69788796A5B4C3D2E1F0")); CHECK(!a.locked());
  CHECK(a.claim(K, salt)); CHECK(a.salt == salt);
  CHECK(a.proof(N, "192.168.1.17") == proof); CHECK(a.proof("short", "192.168.1.17") == "");
  CHECK(a.mayRead(N, read)); CHECK(!a.mayRead(N, proof)); CHECK(!a.mayRead(N, "")); CHECK(!a.mayRead("", read)); CHECK(!a.mayRead(N, read.substring(0, 63)));
  CHECK(!a.allows(read)); CHECK(!a.allows(N));
  CHECK(a.add(hash) == 0); CHECK(a.isUser(token)); CHECK(!a.allows(hash));   // the hash in flash opens nothing
  a.unlock(); CHECK(a.salt == "");
}

int main() {
  knownAnswers();
  Access a;
  const String hB = Access::sha256(B), hC = Access::sha256(C);
  CHECK(!a.locked()); CHECK(a.allows("")); CHECK(a.allows("anything")); CHECK(a.udpAllowed("a=4,50,0 b=4,50,0"));   // an unclaimed board stays open
  CHECK(!a.isAdmin(A));                                      // "" is not an admin on an open board either

  CHECK(!a.claim("short")); CHECK(!a.claim("0123456789ABCDEF0123456789ABCDEF")); CHECK(!a.claim("0123456789abcdef0123456789abcdeg"));
  CHECK(!a.locked());
  CHECK(a.claim(A)); CHECK(a.locked()); CHECK(!a.claim(B)); CHECK(a.isAdmin(A));   // a second claim can't take over

  CHECK(!a.allows("")); CHECK(!a.allows(B)); CHECK(!a.allows("0123456789abcdef"));   // strangers, empty, a prefix of the admin key
  CHECK(a.allows(A)); CHECK(!a.isUser(A));

  CHECK(a.add(hB) == 0); CHECK(a.add(hB) == 0); CHECK(a.isUser(B)); CHECK(a.allows(B)); CHECK(!a.isAdmin(B));   // adding twice uses one slot
  CHECK(a.add("nope") == 1); CHECK(a.add(B) == 1);           // only a hash is taken, never a raw token
  const String listed = "{\"tokens\":[\"" + hB.substring(0, 8) + "\"]}";
  CHECK(a.listJson() == listed);

  CHECK(a.udpAllowed("k=" + B + " a=4,50,0")); CHECK(a.udpAllowed("k=" + A + " lamp=a power=1"));
  CHECK(!a.udpAllowed("a=4,50,0 b=4,50,0")); CHECK(!a.udpAllowed("k=" + C + " a=4,50,0")); CHECK(!a.udpAllowed("k=")); CHECK(!a.udpAllowed("hello"));
  CHECK(!a.udpAllowed("x k=" + B + " a=4,50,0"));            // the key must be the first word

  CHECK(a.del(hB.substring(0, 7)) == 0); CHECK(a.isUser(B));  // a prefix under 8 characters removes nothing
  CHECK(a.del(hB.substring(0, 8)) == 1); CHECK(!a.isUser(B)); CHECK(!a.allows(B)); CHECK(a.listJson() == "{\"tokens\":[]}");

  for (int i = 0; i < MAXTOK; i++) { String t = "000000000000000000000000000000000000000000000000000000000000000"; t += String(i); CHECK(a.add(t) == 0); }
  CHECK(a.add(hC) == 2);                                     // full
  CHECK(a.del("00000000") == MAXTOK); CHECK(a.add(hC) == 0);

  a.unlock(); CHECK(!a.locked()); CHECK(a.allows("")); CHECK(!a.isUser(C)); CHECK(a.claim(B)); CHECK(a.isAdmin(B));   // unlock forgets everything
  printf("access ok\n");
  return 0;
}
