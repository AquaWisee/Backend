// Fixed-size FIFO of serialized telemetry messages (FR-1.7).
// Every reading goes through the outbox, online or not, so the reconnect path is
// the same code as the normal path and buffered readings keep their original "ts".
#pragma once

#include <stddef.h>
#include <stdint.h>
#include <string.h>

template <size_t Capacity, size_t SlotBytes>
class Outbox {
 public:
  // Returns false if the message can never fit a slot. When full, the oldest
  // message is dropped (the seq gap shows the backend what was lost).
  bool push(const char* msg, size_t len) {
    if (len >= SlotBytes) return false;
    if (count_ == Capacity) {
      head_ = (head_ + 1) % Capacity;
      count_--;
      dropped_++;
    }
    const size_t tail = (head_ + count_) % Capacity;
    memcpy(slots_[tail], msg, len);
    slots_[tail][len] = '\0';
    lens_[tail] = static_cast<uint16_t>(len);
    count_++;
    return true;
  }

  bool empty() const { return count_ == 0; }
  size_t size() const { return count_; }
  uint32_t dropped() const { return dropped_; }
  const char* front() const { return slots_[head_]; }
  size_t frontLen() const { return lens_[head_]; }

  void pop() {
    if (count_ == 0) return;
    head_ = (head_ + 1) % Capacity;
    count_--;
  }

 private:
  char slots_[Capacity][SlotBytes];
  uint16_t lens_[Capacity] = {};
  size_t head_ = 0;
  size_t count_ = 0;
  uint32_t dropped_ = 0;
};
