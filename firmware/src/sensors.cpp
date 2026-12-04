#include "sensors.h"

#include <Arduino.h>
#include <algorithm>
#include <math.h>

#include "config.h"

namespace {

#if FLOW_CHANNEL_COUNT > 0
const PinChannel kFlow[FLOW_CHANNEL_COUNT] = FLOW_CHANNELS;

struct FlowCounter {
  volatile uint32_t pulses;
  volatile uint32_t lastUs;
};
FlowCounter flowCounters[FLOW_CHANNEL_COUNT] = {};
portMUX_TYPE flowMux = portMUX_INITIALIZER_UNLOCKED;

// FR-1.1: hardware interrupt per YF-S201, with a short glitch filter.
void IRAM_ATTR onFlowPulse(void* arg) {
  FlowCounter* c = static_cast<FlowCounter*>(arg);
  const uint32_t now = micros();
  portENTER_CRITICAL_ISR(&flowMux);
  if (now - c->lastUs >= FLOW_MIN_PULSE_GAP_US) {
    c->pulses = c->pulses + 1;
    c->lastUs = now;
  }
  portEXIT_CRITICAL_ISR(&flowMux);
}
#endif

#if CONTACT_CHANNEL_COUNT > 0
const PinChannel kContact[CONTACT_CHANNEL_COUNT] = CONTACT_CHANNELS;
#endif

#if HAS_TANK
// FR-1.2: median of TANK_PINGS pings. Returns NAN when too few echoes came back.
float readTankCm() {
  float v[TANK_PINGS];
  int n = 0;
  for (int i = 0; i < TANK_PINGS; i++) {
    digitalWrite(TANK_TRIG_PIN, LOW);
    delayMicroseconds(5);
    digitalWrite(TANK_TRIG_PIN, HIGH);
    delayMicroseconds(20);
    digitalWrite(TANK_TRIG_PIN, LOW);
    const unsigned long us = pulseIn(TANK_ECHO_PIN, HIGH, TANK_ECHO_TIMEOUT_US);
    if (us > 0) v[n++] = us / TANK_US_PER_CM;
    delay(TANK_PING_GAP_MS);
  }
  if (n < TANK_MIN_VALID_PINGS) return NAN;
  std::sort(v, v + n);
  return (n % 2) ? v[n / 2] : (v[n / 2 - 1] + v[n / 2]) / 2.0f;
}
#endif

#if HAS_PUMP
// Sensor output in mV (undoing the divider), averaged over a few samples.
float readAcsMilliVolts() {
  uint32_t sum = 0;
  for (int i = 0; i < 64; i++) sum += analogReadMilliVolts(PUMP_ADC_PIN);
  return (sum / 64.0f) / PUMP_DIVIDER_RATIO;
}

// FR-1.3: RMS current. Works for the DC pump and for either wiring direction.
float readPumpAmps() {
  double sumSq = 0;
  for (int i = 0; i < PUMP_SAMPLES; i++) {
    const float sensorMv = analogReadMilliVolts(PUMP_ADC_PIN) / PUMP_DIVIDER_RATIO;
    const float amps = (sensorMv - ACS712_ZERO_MV) / ACS712_MV_PER_A;
    sumSq += static_cast<double>(amps) * amps;
    delayMicroseconds(PUMP_SAMPLE_GAP_US);
  }
  return static_cast<float>(sqrt(sumSq / PUMP_SAMPLES));
}
#endif

}  // namespace

namespace sensors {

void begin() {
#if FLOW_CHANNEL_COUNT > 0
  for (int i = 0; i < FLOW_CHANNEL_COUNT; i++) {
    pinMode(kFlow[i].pin, INPUT);   // level set by the external divider
    attachInterruptArg(digitalPinToInterrupt(kFlow[i].pin), onFlowPulse, &flowCounters[i], FALLING);
  }
#endif
#if CONTACT_CHANNEL_COUNT > 0
  for (int i = 0; i < CONTACT_CHANNEL_COUNT; i++) pinMode(kContact[i].pin, INPUT_PULLUP);
#endif
#if HAS_TANK
  pinMode(TANK_TRIG_PIN, OUTPUT);
  digitalWrite(TANK_TRIG_PIN, LOW);
  pinMode(TANK_ECHO_PIN, INPUT);
#endif
#if HAS_PUMP
  pinMode(PUMP_ADC_PIN, INPUT);
#endif
}

void logStartupInfo() {
#if FLOW_CHANNEL_COUNT > 0
  for (int i = 0; i < FLOW_CHANNEL_COUNT; i++)
    Serial.printf("[sensor] flow %s on GPIO %u\n", kFlow[i].key, kFlow[i].pin);
#endif
#if CONTACT_CHANNEL_COUNT > 0
  for (int i = 0; i < CONTACT_CHANNEL_COUNT; i++)
    Serial.printf("[sensor] contact %s on GPIO %u: %s\n", kContact[i].key, kContact[i].pin,
                  digitalRead(kContact[i].pin) == CONTACT_WET_LEVEL ? "WET" : "dry");
#endif
#if HAS_TANK
  Serial.printf("[sensor] tank %s: %.1f cm\n", TANK_CHANNEL, readTankCm());
#endif
#if HAS_PUMP
  Serial.printf("[sensor] pump %s: ACS712 output %.0f mV (with the pump OFF this is "
                "ACS712_ZERO_MV; configured %.0f), %.2f A\n",
                PUMP_CHANNEL, readAcsMilliVolts(), ACS712_ZERO_MV, readPumpAmps());
#endif
}

void appendReadings(JsonDocument& doc) {
#if FLOW_CHANNEL_COUNT > 0
  uint32_t pulses[FLOW_CHANNEL_COUNT];
  portENTER_CRITICAL(&flowMux);
  for (int i = 0; i < FLOW_CHANNEL_COUNT; i++) {
    pulses[i] = flowCounters[i].pulses;
    flowCounters[i].pulses = 0;
  }
  portEXIT_CRITICAL(&flowMux);

  JsonArray flow = doc["flow"].to<JsonArray>();
  for (int i = 0; i < FLOW_CHANNEL_COUNT; i++) {
    JsonObject o = flow.add<JsonObject>();
    o["ch"] = kFlow[i].key;
    o["pulses"] = pulses[i];
  }
#endif

#if HAS_TANK
  JsonArray tank = doc["tank"].to<JsonArray>();
  const float cm = readTankCm();
  if (!isnan(cm)) {
    JsonObject o = tank.add<JsonObject>();
    o["ch"] = TANK_CHANNEL;
    o["cm"] = serialized(String(cm, 1));
  } else {
    Serial.println("[sensor] tank: no valid echo, channel skipped this interval");
  }
#endif

#if HAS_PUMP
  JsonArray pump = doc["pump"].to<JsonArray>();
  JsonObject p = pump.add<JsonObject>();
  p["ch"] = PUMP_CHANNEL;
  p["amps"] = serialized(String(readPumpAmps(), 2));
#endif

#if CONTACT_CHANNEL_COUNT > 0
  JsonArray contact = doc["contact"].to<JsonArray>();
  for (int i = 0; i < CONTACT_CHANNEL_COUNT; i++) {
    JsonObject o = contact.add<JsonObject>();
    o["ch"] = kContact[i].key;
    o["wet"] = digitalRead(kContact[i].pin) == CONTACT_WET_LEVEL;
  }
#endif
}

}  // namespace sensors
