#include "conn.h"

#include <MQTT.h>
#include <WiFi.h>
#include <WiFiClientSecure.h>
#include <time.h>

#include "ca_cert.h"
#include "config.h"

namespace {

WiFiClientSecure tls;
MQTTClient mqtt(MQTT_BUFFER_SIZE);
conn::ConfigHandler configHandler = nullptr;

bool wifiUp = false;
bool ntpStarted = false;
bool mqttUp = false;
uint32_t wifiBackoffMs = WIFI_BACKOFF_MIN_MS;
uint32_t wifiNextAttemptMs = 0;
uint32_t mqttBackoffMs = MQTT_BACKOFF_MIN_MS;
uint32_t mqttNextAttemptMs = 0;

bool due(uint32_t now, uint32_t at) { return static_cast<int32_t>(now - at) >= 0; }

// +-20% jitter so two nodes don't retry in lock-step after a router reboot.
uint32_t jitter(uint32_t ms) { return ms - ms / 5 + esp_random() % (2 * ms / 5 + 1); }

uint32_t grow(uint32_t current, uint32_t max) { return current * 2 > max ? max : current * 2; }

void onMessage(String& topic, String& payload) {
  if (topic == TOPIC_CONFIG && configHandler) configHandler(payload);
}

void startWifiAttempt(uint32_t now) {
  Serial.printf("[wifi] connecting to \"%s\" (next attempt in %lus)\n", WIFI_SSID,
                (unsigned long)(wifiBackoffMs / 1000));
  WiFi.disconnect();
  WiFi.begin(WIFI_SSID, WIFI_PASSWORD);
  wifiNextAttemptMs = now + jitter(wifiBackoffMs);
  wifiBackoffMs = grow(wifiBackoffMs, WIFI_BACKOFF_MAX_MS);
}

void tryMqttConnect(uint32_t now) {
  Serial.printf("[mqtt] connecting to %s:%d as %s\n", MQTT_HOST, MQTT_PORT, DEVICE_CODE);
  // Client id = username = device code; the broker enforces this too.
  if (mqtt.connect(DEVICE_CODE, DEVICE_CODE, MQTT_TOKEN)) {
    mqttUp = true;
    mqttBackoffMs = MQTT_BACKOFF_MIN_MS;
    mqtt.publish(TOPIC_STATUS, "online", true, 1);
    mqtt.subscribe(TOPIC_CONFIG, 1);
    Serial.println("[mqtt] connected");
    return;
  }
  char tlsErr[120] = "";
  tls.lastError(tlsErr, sizeof(tlsErr));
  Serial.printf("[mqtt] connect failed (lwmqtt err %d, return code %d%s%s); retry in ~%lus\n",
                (int)mqtt.lastError(), (int)mqtt.returnCode(), tlsErr[0] ? ", tls: " : "", tlsErr,
                (unsigned long)(mqttBackoffMs / 1000));
  mqttNextAttemptMs = now + jitter(mqttBackoffMs);
  mqttBackoffMs = grow(mqttBackoffMs, MQTT_BACKOFF_MAX_MS);
}

}  // namespace

namespace conn {

void begin(ConfigHandler onConfig) {
  configHandler = onConfig;

  WiFi.mode(WIFI_STA);
  WiFi.setHostname(DEVICE_CODE);
  WiFi.setAutoReconnect(false);   // reconnects follow our own back-off (FR-1.6)
  WiFi.setSleep(false);           // lower latency, the node is mains powered

  tls.setCACert(AQUAWISE_CA_PEM);  // verifies the broker chain and host name
  mqtt.begin(MQTT_HOST, MQTT_PORT, tls);
  mqtt.setKeepAlive(MQTT_KEEPALIVE_S);
  mqtt.setCleanSession(true);
  mqtt.setTimeout(MQTT_TIMEOUT_MS);
  mqtt.setWill(TOPIC_STATUS, "offline", true, 1);   // retained last-will (§6.2)
  mqtt.onMessage(onMessage);

  startWifiAttempt(millis());
}

bool timeSynced() { return time(nullptr) > MIN_VALID_EPOCH; }

bool mqttConnected() { return mqttUp && mqtt.connected(); }

void loop() {
  const uint32_t now = millis();

  // --- Wi-Fi -----------------------------------------------------------------
  if (WiFi.status() != WL_CONNECTED) {
    if (wifiUp) {
      Serial.println("[wifi] connection lost");
      wifiUp = false;
      mqttUp = false;
      wifiBackoffMs = WIFI_BACKOFF_MIN_MS;
      wifiNextAttemptMs = now;   // first retry straight away
    }
    if (due(now, wifiNextAttemptMs)) startWifiAttempt(now);
    return;
  }
  if (!wifiUp) {
    wifiUp = true;
    wifiBackoffMs = WIFI_BACKOFF_MIN_MS;
    mqttBackoffMs = MQTT_BACKOFF_MIN_MS;
    mqttNextAttemptMs = now;
    Serial.printf("[wifi] connected, ip %s, rssi %d dBm\n", WiFi.localIP().toString().c_str(),
                  WiFi.RSSI());
    if (!ntpStarted) {
      configTime(0, 0, NTP_SERVER_1, NTP_SERVER_2, NTP_SERVER_3);   // UTC
      ntpStarted = true;
    }
  }

  // --- Clock: TLS certificate checks and reading timestamps need real time ----
  if (!timeSynced()) return;

  // --- MQTT --------------------------------------------------------------------
  if (mqtt.connected()) {
    mqtt.loop();
    return;
  }
  if (mqttUp) {
    Serial.printf("[mqtt] connection lost (lwmqtt err %d)\n", (int)mqtt.lastError());
    mqttUp = false;
    mqttBackoffMs = MQTT_BACKOFF_MIN_MS;
    mqttNextAttemptMs = now;
  }
  if (due(now, mqttNextAttemptMs)) tryMqttConnect(now);
}

bool publish(const char* topic, const char* payload, size_t len, bool retained, int qos) {
  if (!mqttConnected()) return false;
  // QoS 1 waits for PUBACK (up to MQTT_TIMEOUT_MS) before returning true.
  return mqtt.publish(topic, payload, static_cast<int>(len), retained, qos);
}

}  // namespace conn
