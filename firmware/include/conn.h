// Wi-Fi, NTP and MQTT-over-TLS connection management (FR-1.5, FR-1.6).
#pragma once

#include <Arduino.h>

namespace conn {

using ConfigHandler = void (*)(const String& payload);

// Start Wi-Fi and prepare the MQTT client (TLS, credentials, last-will).
void begin(ConfigHandler onConfig);

// Call on every loop(). Keeps Wi-Fi, the clock and the broker session up, with
// exponential back-off between attempts. Never blocks for long except during the
// TLS handshake.
void loop();

bool timeSynced();
bool mqttConnected();

bool publish(const char* topic, const char* payload, size_t len, bool retained, int qos);

}  // namespace conn
