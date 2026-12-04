#pragma once

#include <ArduinoJson.h>

namespace sensors {

// Configure pins and attach the flow-pulse interrupts.
void begin();

// Print raw values useful for wiring checks and ACS712 zero calibration.
void logStartupInfo();

// Take one sample of every channel and add the §6.2 arrays to `doc`:
//   flow:    [{"ch":"F1","pulses":112}]   pulses since the previous call
//   tank:    [{"ch":"T1","cm":61.4}]      omitted when the echo is not valid
//   pump:    [{"ch":"P1","amps":1.12}]    RMS current
//   contact: [{"ch":"W1","wet":false}]
// Raw values only: liters, level % and alerts are computed by the backend.
void appendReadings(JsonDocument& doc);

}  // namespace sensors
