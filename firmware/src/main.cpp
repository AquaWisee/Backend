// AQUAWISE monitoring node (PRD F1).
//
// Every telemetry interval: sample all channels -> one JSON message -> outbox.
// Whenever the broker is reachable: drain the outbox in order with QoS 1.
// Every 30 s while connected: heartbeat with firmware, IP, RSSI, uptime, free heap.
//
// The node sends raw values only (pulses, cm, A, wet). Conversion, calibration and
// detection rules run in the backend (decision D4).

#include <Arduino.h>
#include <ArduinoJson.h>
#include <Preferences.h>
#include <WiFi.h>
#include <esp_timer.h>
#include <time.h>

#include "config.h"
#include "conn.h"
#include "outbox.h"
#include "sensors.h"

namespace {

Outbox<OUTBOX_CAPACITY, OUTBOX_SLOT_BYTES> outbox;

uint32_t bootCount = 0;   // persisted; makes (boot, seq) unique across reboots (schema review D-3)
uint32_t seq = 0;
uint32_t telemetryIntervalMs = DEFAULT_TELEMETRY_INTERVAL_S * 1000UL;
uint32_t lastSampleMs = 0;
uint32_t lastHeartbeatMs = 0;
bool heartbeatSentThisSession = false;

uint32_t loadAndBumpBootCount() {
  Preferences prefs;
  prefs.begin("aquawise", false);
  const uint32_t n = prefs.getUInt("boot", 0) + 1;
  prefs.putUInt("boot", n);
  prefs.end();
  return n;
}

void isoUtcNow(char* out, size_t size) {
  const time_t t = time(nullptr);
  struct tm tm;
  gmtime_r(&t, &tm);
  strftime(out, size, "%Y-%m-%dT%H:%M:%SZ", &tm);
}

// §6.2 telemetry message, e.g.
// {"seq":10452,"boot":7,"ts":"2026-12-02T06:15:05Z","interval_s":5.003,
//  "flow":[{"ch":"F1","pulses":112},...],"contact":[{"ch":"W2","wet":false}]}
void sampleAndQueue(uint32_t nowMs) {
  // Real elapsed time, not the nominal interval: the first sample after boot also
  // covers the pulses counted while waiting for Wi-Fi and NTP.
  const float intervalS = (nowMs - lastSampleMs) / 1000.0f;
  lastSampleMs = nowMs;

  char ts[24];
  isoUtcNow(ts, sizeof(ts));

  JsonDocument doc;
  doc["seq"] = ++seq;
  doc["boot"] = bootCount;
  doc["ts"] = ts;
  doc["interval_s"] = serialized(String(intervalS, 3));
  sensors::appendReadings(doc);

  char buf[OUTBOX_SLOT_BYTES];
  const size_t need = measureJson(doc);
  if (need >= sizeof(buf)) {
    Serial.printf("[telemetry] seq %lu is %u bytes, larger than a slot; dropped\n",
                  (unsigned long)seq, (unsigned)need);
    return;
  }
  const size_t len = serializeJson(doc, buf, sizeof(buf));
  outbox.push(buf, len);
}

void drainOutbox() {
  for (int sent = 0; sent < OUTBOX_MAX_SENDS_PER_LOOP && !outbox.empty(); sent++) {
    if (!conn::publish(TOPIC_TELEMETRY, outbox.front(), outbox.frontLen(), false, 1)) {
      return;   // keep the message; the connection will be re-established
    }
    outbox.pop();
  }
}

void publishHeartbeat() {
  char ts[24];
  isoUtcNow(ts, sizeof(ts));

  JsonDocument doc;
  doc["ts"] = ts;
  doc["boot"] = bootCount;
  doc["fw"] = FW_VERSION;
  doc["ip"] = WiFi.localIP().toString();
  doc["rssi"] = WiFi.RSSI();
  doc["uptime_s"] = static_cast<uint32_t>(esp_timer_get_time() / 1000000ULL);
  doc["free_heap"] = ESP.getFreeHeap();
  doc["buffered"] = outbox.size();
  doc["dropped"] = outbox.dropped();

  char buf[256];
  const size_t len = serializeJson(doc, buf, sizeof(buf));
  conn::publish(TOPIC_HEARTBEAT, buf, len, false, 0);
}

// Retained message on aquawise/{deviceCode}/config, e.g. {"interval_s": 10}
void onConfig(const String& payload) {
  JsonDocument doc;
  if (deserializeJson(doc, payload)) {
    Serial.printf("[config] ignored, not JSON: %s\n", payload.c_str());
    return;
  }
  if (doc["interval_s"].is<int>()) {
    const int s = constrain(doc["interval_s"].as<int>(), MIN_TELEMETRY_INTERVAL_S,
                            MAX_TELEMETRY_INTERVAL_S);
    telemetryIntervalMs = s * 1000UL;
    Serial.printf("[config] telemetry interval = %d s\n", s);
  }
}

}  // namespace

void setup() {
  Serial.begin(115200);
  delay(200);
  bootCount = loadAndBumpBootCount();
  Serial.printf("\n[boot] AQUAWISE %s firmware %s, boot #%lu\n", DEVICE_CODE, FW_VERSION,
                (unsigned long)bootCount);

  sensors::begin();
  sensors::logStartupInfo();
  conn::begin(onConfig);

  lastSampleMs = millis();
}

void loop() {
  conn::loop();
  const uint32_t now = millis();

  // Sample only once the clock is real, so every stored reading has a true device
  // timestamp. Flow pulses keep counting in the meantime and are not lost.
  if (conn::timeSynced() && now - lastSampleMs >= telemetryIntervalMs) {
    sampleAndQueue(now);
  }

  if (conn::mqttConnected()) {
    drainOutbox();
    if (!heartbeatSentThisSession || now - lastHeartbeatMs >= HEARTBEAT_INTERVAL_MS) {
      publishHeartbeat();
      lastHeartbeatMs = now;
      heartbeatSentThisSession = true;
    }
  } else {
    heartbeatSentThisSession = false;
  }

  delay(10);
}
