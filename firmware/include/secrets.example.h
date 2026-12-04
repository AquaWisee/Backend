// Copy to secrets.h (git-ignored) and fill in. Never commit secrets.h.
#pragma once

// 2.4 GHz network on the rig (the ESP32 has no 5 GHz radio)
#define WIFI_SSID      "rig-wifi"
#define WIFI_PASSWORD  "change-me"

// Must match the broker certificate's name: the VM's DOMAIN from .env, or the
// laptop IP used with scripts/gen-dev-certs.sh
#define MQTT_HOST      "aquawise.example.com"
#define MQTT_PORT      8883

// One token per node, printed by:  scripts/mqtt-add-device.sh NODE-01
#define MQTT_TOKEN_NODE_01  "paste-token-for-NODE-01"
#define MQTT_TOKEN_NODE_02  "paste-token-for-NODE-02"
