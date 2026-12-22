#pragma once
#include <cstdint>
const int ESP_MAC_WIFI_STA = 0;
inline void esp_read_mac(uint8_t *m, int) { const uint8_t x[6] = {2, 0, 0, 0, 0xAB, 0xCD}; for (int i = 0; i < 6; i++) m[i] = x[i]; }
