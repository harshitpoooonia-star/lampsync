// Records when each pin goes high, so the test can decode the infrared frames.
#pragma once
#include "Arduino.h"
enum gpio_num_t { GPIO_NUM_13 = 13, GPIO_NUM_27 = 27 };
enum gpio_drive_cap_t { GPIO_DRIVE_CAP_0, GPIO_DRIVE_CAP_1, GPIO_DRIVE_CAP_2, GPIO_DRIVE_CAP_3 };
const int GPIO_MODE_OUTPUT = 2;
namespace fake {
  inline std::map<int, std::vector<uint64_t>> rises, highUs;
  inline std::map<int, int> level, cap;
}
inline void gpio_reset_pin(gpio_num_t) {}
inline void gpio_set_direction(gpio_num_t, int) {}
inline void gpio_set_level(gpio_num_t p, int v) {
  if (v && !fake::level[p]) fake::rises[p].push_back(fake::us);
  if (!v && fake::level[p]) fake::highUs[p].push_back(fake::us - fake::rises[p].back());
  fake::level[p] = v;
}
inline void gpio_set_drive_capability(gpio_num_t p, gpio_drive_cap_t c) { fake::cap[p] = c; }
