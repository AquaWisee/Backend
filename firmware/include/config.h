// Node configuration: pins, channel map and timing. PRD §4.1, §6.2, §6.8.
// Detection rules, K-factors and tank geometry live in the backend, not here
// (decision D4): changing them never needs a reflash.
#pragma once

#if !__has_include("secrets.h")
#error "Missing include/secrets.h: copy include/secrets.example.h and fill it in"
#endif
#if !__has_include("ca_cert.h")
#error "Missing include/ca_cert.h: run tools/gen_ca_header.sh"
#endif
#include "secrets.h"

#ifndef DEVICE_CODE
#error "DEVICE_CODE must come from platformio.ini build_flags"
#endif
#ifndef FW_VERSION
#define FW_VERSION "0.0.0-dev"
#endif

// ---------------------------------------------------------------------------
// Channel map per node role. Channel keys must match sensor_channels.channel_key.
// 5 V sensor outputs (YF-S201 signal, JSN-SR04T echo, ACS712 out) go through
// voltage dividers to these 3.3 V pins (PRD §6.8, §10.2).
// ADC2 pins cannot be read while Wi-Fi is on, so the analog input uses ADC1 (GPIO 34).
// ---------------------------------------------------------------------------
struct PinChannel {
  const char* key;
  uint8_t pin;
};

#if defined(NODE_ROLE_ZONE)              // NODE-02
  #define FLOW_CHANNEL_COUNT    3
  #define FLOW_CHANNELS         { {"F1", 25}, {"F2", 26}, {"F3", 27} }
  #define CONTACT_CHANNEL_COUNT 1
  #define CONTACT_CHANNELS      { {"W2", 33} }
  #define HAS_TANK              0
  #define HAS_PUMP              0
  #define MQTT_TOKEN            MQTT_TOKEN_NODE_02

#elif defined(NODE_ROLE_UTILITY)         // NODE-01
  #define FLOW_CHANNEL_COUNT    0
  #define CONTACT_CHANNEL_COUNT 1
  #define CONTACT_CHANNELS      { {"W1", 32} }
  #define HAS_TANK              1
  #define TANK_CHANNEL          "T1"
  #define TANK_TRIG_PIN         4
  #define TANK_ECHO_PIN         18
  #define HAS_PUMP              1
  #define PUMP_CHANNEL          "P1"
  #define PUMP_ADC_PIN          34
  #define MQTT_TOKEN            MQTT_TOKEN_NODE_01

#else
  #error "Build with -DNODE_ROLE_ZONE or -DNODE_ROLE_UTILITY (see platformio.ini)"
#endif

// ---------------------------------------------------------------------------
// Sensors
// ---------------------------------------------------------------------------
// YF-S201: ~7.5 Hz per L/min, so 30 L/min is ~225 Hz (4.4 ms between pulses).
// Edges closer than 1 ms are electrical noise.
#define FLOW_MIN_PULSE_GAP_US   1000

// JSN-SR04T: median of 5 pings per interval (FR-1.2)
#define TANK_PINGS              5
#define TANK_MIN_VALID_PINGS    3
#define TANK_PING_GAP_MS        60
#define TANK_ECHO_TIMEOUT_US    30000     // ~5 m round trip
#define TANK_US_PER_CM          58.3f     // round trip at ~20 C

// ACS712-5A: 185 mV/A, output centred on Vcc/2 at 0 A.
// ACS712_ZERO_MV: sensor output at 0 A, in mV at the sensor (before the divider).
// Read it from the serial log at boot with the pump OFF and update it here.
#define ACS712_MV_PER_A         185.0f
#define ACS712_ZERO_MV          2500.0f
#define PUMP_DIVIDER_RATIO      0.6667f   // R2 / (R1 + R2), e.g. 20k / (10k + 20k)
#define PUMP_SAMPLES            400
#define PUMP_SAMPLE_GAP_US      100

// Water-contact module digital output level when WET. Most comparator boards pull
// DO LOW when water bridges the probe. Check the chosen module (PRD §10.4 Q2).
#define CONTACT_WET_LEVEL       LOW

// ---------------------------------------------------------------------------
// Timing (§4.1). The backend can change the telemetry interval over the
// retained aquawise/{deviceCode}/config topic.
// ---------------------------------------------------------------------------
#define DEFAULT_TELEMETRY_INTERVAL_S 5
#define MIN_TELEMETRY_INTERVAL_S     5
#define MAX_TELEMETRY_INTERVAL_S     60
#define HEARTBEAT_INTERVAL_MS        30000

// FR-1.6: exponential back-off up to 60 s, with +-20% jitter
#define WIFI_BACKOFF_MIN_MS          5000     // a Wi-Fi join itself takes a few seconds
#define WIFI_BACKOFF_MAX_MS          60000
#define MQTT_BACKOFF_MIN_MS          1000
#define MQTT_BACKOFF_MAX_MS          60000

// FR-1.7: buffer 120 messages (10 min at 5 s); oldest dropped first when full
#define OUTBOX_CAPACITY              120
#define OUTBOX_SLOT_BYTES            384
#define OUTBOX_MAX_SENDS_PER_LOOP    10       // keep sampling on time while draining

// ---------------------------------------------------------------------------
// MQTT (§6.2)
// ---------------------------------------------------------------------------
// Broker LWT fires after 1.5 x keep-alive = 30 s, inside the 60 s offline target (O6)
#define MQTT_KEEPALIVE_S             20
#define MQTT_TIMEOUT_MS              5000     // wait for CONNACK / PUBACK
#define MQTT_BUFFER_SIZE             512

#define TOPIC_PREFIX     "aquawise/" DEVICE_CODE
#define TOPIC_TELEMETRY  TOPIC_PREFIX "/telemetry"   // QoS 1, not retained
#define TOPIC_HEARTBEAT  TOPIC_PREFIX "/heartbeat"   // QoS 0, not retained
#define TOPIC_STATUS     TOPIC_PREFIX "/status"      // QoS 1, retained; LWT "offline"
#define TOPIC_CONFIG     TOPIC_PREFIX "/config"      // QoS 1, retained; backend -> node

#define NTP_SERVER_1     "pool.ntp.org"
#define NTP_SERVER_2     "time.google.com"
#define NTP_SERVER_3     "time.cloudflare.com"
// Anything before 2025-01-01 means the clock has not been set by NTP yet
#define MIN_VALID_EPOCH  1735689600
