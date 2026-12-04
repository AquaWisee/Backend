-- =============================================================================
-- AQUAWISE seed: system settings + the capstone tabletop rig (PRD §6.8, §4.1)
-- 1 facility, 3 zones, 1 tank, 1 pump, 3 pipe sections, 2 nodes, 7 channels.
--
-- Rule durations use the DEMO values from §4.1 (assumption 8.2.8); the
-- production value is in the comment next to each one.
-- No user accounts are seeded: the API seeds the first ADMIN on startup so the
-- password is hashed with ASP.NET Core Identity's PasswordHasher.
-- =============================================================================


-- -----------------------------------------------------------------------------
-- System settings (§4.1 business rules)
-- -----------------------------------------------------------------------------
INSERT INTO system_settings (key, value, description) VALUES
  ('telemetry_interval_s',          '5',        'Node publish interval, 5 to 60 s'),
  ('heartbeat_interval_s',          '30',       'Node heartbeat interval'),
  ('offline_missed_heartbeats',     '2',        'Missed heartbeats before a node is OFFLINE'),
  ('channel_stale_after_s',         '60',       'Seconds without a valid reading before a channel is STALE'),
  ('rule_sweep_interval_s',         '15',       'Time-based rule and heartbeat sweep'),
  ('default_k_factor',              '450',      'YF-S201 nominal pulses per liter until calibrated'),
  ('min_detectable_flow_lpm',       '1.0',      'Flow below this is stored as 0'),
  ('ingest_max_flow_lpm',           '35',       'FR-1.8 reject above'),
  ('ingest_distance_cm',            '{"min": 20, "max": 450}', 'FR-1.8 JSN-SR04T valid range'),
  ('ingest_current_a',              '{"min": 0, "max": 5}',    'FR-1.8 ACS712-5A valid range'),
  ('ingest_max_clock_skew_s',       '60',       'Reject readings stamped further in the future than this'),
  ('ingest_max_backlog_s',          '86400',    'Reject readings older than this. Node buffer is 10 min, but the broker also queues while the API is down'),
  ('verification_window_min',       '5',        'Post-repair readings window. Production: 30'),
  ('photo_max_per_update',          '5',        'Work order photos per update'),
  ('photo_max_bytes',               '5242880',  'Per photo, JPEG or PNG'),
  ('accuracy_pass_pct',             '5',        'Flow accuracy test passes at |error| <= this %'),
  ('tank_accuracy_pass_cm',         '2',        'Tank accuracy test passes at |error| <= this cm'),
  ('reading_retention_days',        '90',       'Raw sensor_readings retention; roll-ups kept forever'),
  ('heartbeat_retention_days',      '7',        'device_heartbeats retention'),
  ('ai_summary_daily_limit',        '20',       'FR-10.7 requests per facility per day'),
  ('signed_url_ttl_s',              '3600',     'Photo/report signed URL lifetime');

-- -----------------------------------------------------------------------------
-- Facility and zones
-- -----------------------------------------------------------------------------
INSERT INTO facilities (code, name, type, address)
VALUES ('RIG', 'AQUAWISE Prototype Rig', 'prototype', 'ACLC College of Mandaue');

INSERT INTO zones (facility_id, code, name, location_description, quiet_hours_start, quiet_hours_end)
SELECT f.id, z.code, z.name, z.loc, z.qs::time, z.qe::time
FROM facilities f,
     (VALUES ('KIT', 'Kitchen',  'Rig branch line 1 (flow sensor F1)', NULL,    NULL),
             ('LAU', 'Laundry',  'Rig branch line 2 (flow sensor F2), contact sensor W2 under the joint', '22:00', '06:00'),
             ('RST', 'Restroom', 'Rig branch line 3 (flow sensor F3)', NULL,    NULL)
     ) AS z(code, name, loc, qs, qe)
WHERE f.code = 'RIG';

-- -----------------------------------------------------------------------------
-- Equipment. TANK geometry values are placeholders: measure the rig and update.
-- -----------------------------------------------------------------------------
INSERT INTO equipment (facility_id, zone_id, code, name, type, location_description,
                       tank_capacity_liters, tank_height_cm, sensor_offset_cm, pump_running_amps)
SELECT f.id, z.id, e.code, e.name, e.type::equipment_type, e.loc, e.cap, e.h, e.off, e.amps
FROM facilities f
CROSS JOIN (VALUES
  ('TNK-01',      'Rig water tank',          'TANK',         NULL,  'Tank on the rig, sensor in the lid',  20.00, 30.00, 25.00, NULL),
  ('PMP-01',      '12 V DC supply pump',     'PUMP',         NULL,  'Between reservoir and tank',           NULL,  NULL,  NULL, 0.30),
  ('KIT-PIPE-01', 'Kitchen supply pipe',     'PIPE_SECTION', 'KIT', 'Branch line 1',                        NULL,  NULL,  NULL, NULL),
  ('LAU-PIPE-01', 'Laundry supply pipe',     'PIPE_SECTION', 'LAU', 'Branch line 2, joint above W2',        NULL,  NULL,  NULL, NULL),
  ('RST-PIPE-01', 'Restroom supply pipe',    'PIPE_SECTION', 'RST', 'Branch line 3',                        NULL,  NULL,  NULL, NULL)
) AS e(code, name, type, zone_code, loc, cap, h, off, amps)
LEFT JOIN zones z ON z.facility_id = f.id AND z.code = e.zone_code
WHERE f.code = 'RIG';

-- -----------------------------------------------------------------------------
-- Devices. mqtt_password_hash stays NULL until scripts/mqtt-add-device.sh issues
-- the broker credential.
-- -----------------------------------------------------------------------------
INSERT INTO devices (facility_id, device_code, name)
SELECT f.id, d.code, d.name
FROM facilities f,
     (VALUES ('NODE-01', 'Utility node (tank, pump, W1)'),
             ('NODE-02', 'Zone node (F1-F3, W2)')) AS d(code, name)
WHERE f.code = 'RIG';

INSERT INTO sensor_channels (device_id, channel_key, type, model, zone_id, equipment_id,
                             location_description, active_k_factor)
SELECT d.id, c.ch, c.type::channel_type, c.model, z.id, e.id, c.loc, c.k
FROM (VALUES
  ('NODE-01', 'T1', 'TANK_LEVEL',    'JSN-SR04T',     NULL,  'TNK-01',      'Tank lid',              NULL),
  ('NODE-01', 'P1', 'PUMP_CURRENT',  'ACS712-5A',     NULL,  'PMP-01',      'Pump 12 V supply line', NULL),
  ('NODE-01', 'W1', 'WATER_CONTACT', 'TBD',           NULL,  'TNK-01',      'Floor by the tank',     NULL),
  ('NODE-02', 'F1', 'FLOW',          'YF-S201',       'KIT', 'KIT-PIPE-01', 'Kitchen line',          450.000),
  ('NODE-02', 'F2', 'FLOW',          'YF-S201',       'LAU', 'LAU-PIPE-01', 'Laundry line',          450.000),
  ('NODE-02', 'F3', 'FLOW',          'YF-S201',       'RST', 'RST-PIPE-01', 'Restroom line',         450.000),
  ('NODE-02', 'W2', 'WATER_CONTACT', 'TBD',           'LAU', 'LAU-PIPE-01', 'Under the Laundry joint', NULL)
) AS c(device_code, ch, type, model, zone_code, equip_code, loc, k)
JOIN devices d   ON d.device_code = c.device_code
LEFT JOIN zones z     ON z.code = c.zone_code AND z.facility_id = d.facility_id
LEFT JOIN equipment e ON e.code = c.equip_code;

-- Nominal K-factor as the first calibration history row for each flow channel
INSERT INTO calibration_factors (channel_id, k_factor, note)
SELECT id, 450.000, 'Nominal YF-S201 datasheet value (not calibrated)'
FROM sensor_channels WHERE type = 'FLOW';

-- -----------------------------------------------------------------------------
-- Monitoring rules (§4.1). params hold durations/thresholds only.
-- -----------------------------------------------------------------------------
-- Zone rules
INSERT INTO monitoring_rules (target_type, target_id, rule, enabled, params, severity)
SELECT 'ZONE', z.id, r.rule::alert_type, r.enabled, r.params::jsonb, r.sev::alert_severity
FROM zones z
CROSS JOIN (VALUES
  -- production: minutes 30
  ('CONTINUOUS_FLOW',  true,  '{"minutes": 2, "break_minutes": 2, "min_flow_lpm": 1.0}', 'MEDIUM'),
  -- production: minutes 5. Only fires for zones that have quiet hours.
  ('AFTER_HOURS_FLOW', true,  '{"minutes": 1, "min_flow_lpm": 1.0}',                     'HIGH'),
  -- uses zones.daily_limit_liters; no default limit, so off until the FM sets one
  ('HIGH_CONSUMPTION', false, '{}',                                                      'LOW')
) AS r(rule, enabled, params, sev);

-- Water contact: debounce of 2 consecutive wet readings
INSERT INTO monitoring_rules (target_type, target_id, rule, params, severity)
SELECT 'ZONE', id, 'WATER_DETECTED', '{"consecutive_wet": 2}', 'HIGH' FROM zones WHERE code = 'LAU';
INSERT INTO monitoring_rules (target_type, target_id, rule, params, severity)
SELECT 'EQUIPMENT', id, 'WATER_DETECTED', '{"consecutive_wet": 2}', 'HIGH' FROM equipment WHERE code = 'TNK-01';

-- Tank
INSERT INTO monitoring_rules (target_type, target_id, rule, params, severity)
SELECT 'EQUIPMENT', e.id, r.rule::alert_type, r.params::jsonb, r.sev::alert_severity
FROM equipment e
CROSS JOIN (VALUES
  ('LOW_TANK',      '{"level_pct": 30}', 'MEDIUM'),
  ('CRITICAL_TANK', '{"level_pct": 15}', 'HIGH')
) AS r(rule, params, sev)
WHERE e.type = 'TANK';

-- Pump
INSERT INTO monitoring_rules (target_type, target_id, rule, params, severity)
SELECT 'EQUIPMENT', e.id, r.rule::alert_type, r.params::jsonb, r.sev::alert_severity
FROM equipment e
CROSS JOIN (VALUES
  ('PUMP_LONG_RUN',      '{"minutes": 3}',                         'MEDIUM'),  -- production: 45
  ('PUMP_SHORT_CYCLING', '{"max_starts": 6, "window_minutes": 60}', 'MEDIUM')
) AS r(rule, params, sev)
WHERE e.type = 'PUMP';

-- Devices
INSERT INTO monitoring_rules (target_type, target_id, rule, params, severity)
SELECT 'DEVICE', id, 'DEVICE_OFFLINE', '{"missed_heartbeats": 2}', 'MEDIUM' FROM devices;

