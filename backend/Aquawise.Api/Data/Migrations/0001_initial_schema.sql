-- =============================================================================
-- AQUAWISE schema v1  (PostgreSQL 16+)
-- Source: PRD §7 (31 tables in 9 groups).
-- Lines tagged "REVIEW Rn" differ from the PRD starter DDL; each one is
-- explained in docs/schema-review.md.
--
-- Applied by the API on startup (Data/SqlMigrator.cs) inside one transaction,
-- recorded in schema_migrations with a checksum. NEVER edit an applied migration:
-- add 0003_xxx.sql instead.
-- =============================================================================


-- gen_random_uuid() is built into PostgreSQL 13+, so pgcrypto is not needed. -- REVIEW R1
CREATE EXTENSION IF NOT EXISTS citext;

-- -----------------------------------------------------------------------------
-- Enumerations (PRD §7.2) -- REVIEW R2: the starter DDL only created 9 of these
-- -----------------------------------------------------------------------------
CREATE TYPE user_role             AS ENUM ('ADMIN','FACILITY_MANAGER','SUPERVISOR','TECHNICIAN');
CREATE TYPE record_status         AS ENUM ('ACTIVE','INACTIVE');
CREATE TYPE equipment_type        AS ENUM ('PUMP','TANK','PIPE_SECTION','FIXTURE','OTHER');
CREATE TYPE device_status         AS ENUM ('ONLINE','STALE','OFFLINE');
CREATE TYPE channel_type          AS ENUM ('FLOW','TANK_LEVEL','PUMP_CURRENT','WATER_CONTACT');
CREATE TYPE channel_health        AS ENUM ('OK','STALE');
CREATE TYPE tank_state            AS ENUM ('NORMAL','LOW','CRITICAL');
CREATE TYPE pump_status           AS ENUM ('RUNNING','STOPPED','UNKNOWN');
CREATE TYPE alert_type            AS ENUM ('CONTINUOUS_FLOW','AFTER_HOURS_FLOW','HIGH_CONSUMPTION',
                                           'LOW_TANK','CRITICAL_TANK','PUMP_LONG_RUN',
                                           'PUMP_SHORT_CYCLING','WATER_DETECTED','DEVICE_OFFLINE');
CREATE TYPE alert_severity        AS ENUM ('LOW','MEDIUM','HIGH');
CREATE TYPE alert_status          AS ENUM ('OPEN','ACKNOWLEDGED','IN_MAINTENANCE','RESOLVED','DISMISSED');
CREATE TYPE work_order_type       AS ENUM ('LEAK_INSPECTION','EQUIPMENT_PROBLEM','TANK_ISSUE',
                                           'PUMP_ISSUE','SENSOR_ISSUE','OTHER');
CREATE TYPE work_order_priority   AS ENUM ('LOW','MEDIUM','HIGH');
CREATE TYPE work_order_status     AS ENUM ('REPORTED','ASSIGNED','INSPECTING','REPAIRING',
                                           'FOR_VERIFICATION','COMPLETED','CANCELLED');
CREATE TYPE work_order_event_type AS ENUM ('CREATED','ASSIGNED','REASSIGNED','STATUS_CHANGED',
                                           'UPDATE_ADDED','SUBMITTED','VERIFIED','RETURNED','CANCELLED');
CREATE TYPE flow_condition        AS ENUM ('LOW','MEDIUM','HIGH');
CREATE TYPE trial_status          AS ENUM ('RUNNING','COMPLETED','DISCARDED');
CREATE TYPE test_result           AS ENUM ('PASS','FAIL');
CREATE TYPE report_type           AS ENUM ('WATER_CONSUMPTION','SUSPECTED_LEAK','TANK_LEVEL',
                                           'SENSOR_ACCURACY','ESTIMATED_COST','MAINTENANCE');
CREATE TYPE report_format         AS ENUM ('PDF','CSV');
CREATE TYPE media_kind            AS ENUM ('WORK_ORDER_PHOTO','REPORT_FILE','QR_SHEET','AI_SUMMARY_PDF');
-- REVIEW R3: the PRD names these value sets but never declares them as types
CREATE TYPE device_platform       AS ENUM ('ANDROID','IOS','WEB');
CREATE TYPE rule_target           AS ENUM ('ZONE','EQUIPMENT','DEVICE');

-- -----------------------------------------------------------------------------
-- Shared trigger functions
-- -----------------------------------------------------------------------------
CREATE FUNCTION set_updated_at() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  NEW.updated_at := now();
  RETURN NEW;
END $$;

-- REVIEW R4: NFR-12 says work order history is append-only; enforce it in the database
CREATE FUNCTION reject_mutation() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  RAISE EXCEPTION '% is append-only (% not allowed)', TG_TABLE_NAME, TG_OP
    USING ERRCODE = 'restrict_violation';
END $$;

-- REVIEW R5: human-readable numbers come from sequences, so concurrent inserts never collide
CREATE SEQUENCE alert_no_seq;
CREATE SEQUENCE wo_no_seq;

-- =============================================================================
-- 1. People and access  (4 tables)
-- =============================================================================
CREATE TABLE users (
  id             uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  employee_no    varchar(30),
  first_name     varchar(80)  NOT NULL,
  last_name      varchar(80)  NOT NULL,
  email          citext       NOT NULL,
  phone          varchar(20),
  password_hash  text         NOT NULL,     -- ASP.NET Core Identity PasswordHasher format
  role           user_role    NOT NULL,
  status         record_status NOT NULL DEFAULT 'ACTIVE',
  last_login_at  timestamptz,
  created_at     timestamptz  NOT NULL DEFAULT now(),
  updated_at     timestamptz  NOT NULL DEFAULT now(),
  deleted_at     timestamptz
);
-- REVIEW R6: soft-deleted rows must not block re-using an email/code
CREATE UNIQUE INDEX ux_users_email       ON users (email)       WHERE deleted_at IS NULL;
CREATE UNIQUE INDEX ux_users_employee_no ON users (employee_no) WHERE deleted_at IS NULL AND employee_no IS NOT NULL;

CREATE TABLE refresh_tokens (
  id              uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  user_id         uuid        NOT NULL REFERENCES users(id),
  token_hash      text        NOT NULL UNIQUE,   -- SHA-256 of the token; never store the token
  expires_at      timestamptz NOT NULL,
  revoked_at      timestamptz,
  replaced_by_id  uuid REFERENCES refresh_tokens(id),  -- REVIEW R7: rotation + reuse detection
  created_at      timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX ix_refresh_tokens_user ON refresh_tokens (user_id) WHERE revoked_at IS NULL;

CREATE TABLE device_tokens (            -- FCM registration tokens
  id            uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  user_id       uuid            NOT NULL REFERENCES users(id),
  platform      device_platform NOT NULL,
  token         text            NOT NULL UNIQUE,
  last_seen_at  timestamptz     NOT NULL DEFAULT now(),
  created_at    timestamptz     NOT NULL DEFAULT now()
);
CREATE INDEX ix_device_tokens_user ON device_tokens (user_id);

-- user_facilities is created after facilities (below)

-- =============================================================================
-- 2. Places  (2 tables + user_facilities)
-- =============================================================================
CREATE TABLE facilities (
  id          uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  code        varchar(20)  NOT NULL,
  name        varchar(120) NOT NULL,
  type        varchar(40),
  address     text,
  time_zone   varchar(40)  NOT NULL DEFAULT 'Asia/Manila',
  status      record_status NOT NULL DEFAULT 'ACTIVE',
  created_at  timestamptz  NOT NULL DEFAULT now(),
  updated_at  timestamptz  NOT NULL DEFAULT now(),
  deleted_at  timestamptz
);
CREATE UNIQUE INDEX ux_facilities_code ON facilities (code) WHERE deleted_at IS NULL;

CREATE TABLE user_facilities (
  user_id      uuid NOT NULL REFERENCES users(id),
  facility_id  uuid NOT NULL REFERENCES facilities(id),
  PRIMARY KEY (user_id, facility_id)
);
CREATE INDEX ix_user_facilities_facility ON user_facilities (facility_id);

CREATE TABLE zones (
  id                    uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  facility_id           uuid NOT NULL REFERENCES facilities(id),
  code                  varchar(20) NOT NULL,
  name                  varchar(80) NOT NULL,
  location_description  text,
  -- Local time in the facility's time zone. start > end means the window crosses
  -- midnight (e.g. 22:00 -> 06:00).
  quiet_hours_start     time,
  quiet_hours_end       time,
  daily_limit_liters    numeric(12,2),
  status                record_status NOT NULL DEFAULT 'ACTIVE',
  created_at            timestamptz NOT NULL DEFAULT now(),
  updated_at            timestamptz NOT NULL DEFAULT now(),
  deleted_at            timestamptz,
  -- REVIEW R8: half-set quiet hours or a zero/negative limit would break the rules engine
  CONSTRAINT ck_zones_quiet_hours CHECK ((quiet_hours_start IS NULL) = (quiet_hours_end IS NULL)
                                         AND (quiet_hours_start IS NULL OR quiet_hours_start <> quiet_hours_end)),
  CONSTRAINT ck_zones_daily_limit CHECK (daily_limit_liters IS NULL OR daily_limit_liters > 0)
);
CREATE UNIQUE INDEX ux_zones_facility_code ON zones (facility_id, code) WHERE deleted_at IS NULL;

-- =============================================================================
-- 3. Equipment and devices  (4 tables)
-- =============================================================================
CREATE TABLE equipment (
  id                    uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  facility_id           uuid NOT NULL REFERENCES facilities(id),
  zone_id               uuid REFERENCES zones(id),
  code                  varchar(30)  NOT NULL,
  name                  varchar(120) NOT NULL,
  type                  equipment_type NOT NULL,
  brand                 varchar(80),
  model                 varchar(80),
  serial_no             varchar(80),
  location_description  text,
  -- TANK only. sensor_offset_cm = distance from the ultrasonic sensor face down to
  -- the 100% (full) water line. level% = (tank_height_cm - (distance_cm - sensor_offset_cm)) / tank_height_cm * 100
  tank_capacity_liters  numeric(10,2),
  tank_height_cm        numeric(7,2),
  sensor_offset_cm      numeric(7,2),
  -- PUMP only. Current at or above this means RUNNING.
  pump_running_amps     numeric(5,2),
  installed_at          date,
  notes                 text,
  created_at            timestamptz NOT NULL DEFAULT now(),
  updated_at            timestamptz NOT NULL DEFAULT now(),
  deleted_at            timestamptz,
  -- REVIEW R9: FR-4.1 cannot compute a level without the tank geometry
  CONSTRAINT ck_equipment_tank CHECK (type <> 'TANK' OR (tank_capacity_liters > 0 AND tank_height_cm > 0 AND sensor_offset_cm >= 0)),
  CONSTRAINT ck_equipment_pump CHECK (type <> 'PUMP' OR pump_running_amps > 0)
);
CREATE UNIQUE INDEX ux_equipment_code ON equipment (code) WHERE deleted_at IS NULL;
CREATE INDEX ix_equipment_facility ON equipment (facility_id);
CREATE INDEX ix_equipment_zone     ON equipment (zone_id);

CREATE TABLE devices (
  id                  uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  facility_id         uuid NOT NULL REFERENCES facilities(id),
  device_code         varchar(30) NOT NULL,     -- also the MQTT username and client id
  name                varchar(80) NOT NULL,
  -- REVIEW R10: nullable. The broker (Mosquitto) is the authority for device
  -- credentials; this column records a hash of the issued token for audit/rotation.
  mqtt_password_hash  text,
  firmware_version    varchar(20),
  ip_address          varchar(45),
  rssi                smallint,
  last_seen_at        timestamptz,
  last_heartbeat_at   timestamptz,
  status              device_status NOT NULL DEFAULT 'OFFLINE',
  created_at          timestamptz NOT NULL DEFAULT now(),
  updated_at          timestamptz NOT NULL DEFAULT now(),
  deleted_at          timestamptz,
  CONSTRAINT ck_devices_code CHECK (device_code ~ '^[A-Z0-9-]{3,30}$')   -- uppercase per §7.1
);
CREATE UNIQUE INDEX ux_devices_code ON devices (device_code) WHERE deleted_at IS NULL;
CREATE INDEX ix_devices_facility ON devices (facility_id);

CREATE TABLE sensor_channels (
  id                    uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  device_id             uuid NOT NULL REFERENCES devices(id),
  channel_key           varchar(8)  NOT NULL,      -- F1, T1, P1, W1 ... (the "ch" in telemetry)
  type                  channel_type NOT NULL,
  model                 varchar(40),
  zone_id               uuid REFERENCES zones(id),
  equipment_id          uuid REFERENCES equipment(id),  -- REVIEW R11: FK was a comment in the starter DDL
  location_description  text,
  -- Cache of the latest calibration_factors row; updated in the same transaction.
  active_k_factor       numeric(8,3),
  health                channel_health NOT NULL DEFAULT 'STALE',  -- REVIEW R12: missing from starter DDL
  last_reading_at       timestamptz,
  status                record_status NOT NULL DEFAULT 'ACTIVE',
  created_at            timestamptz NOT NULL DEFAULT now(),
  updated_at            timestamptz NOT NULL DEFAULT now(),
  deleted_at            timestamptz,                        -- REVIEW R12: §7.1 soft delete
  CONSTRAINT ck_channels_key  CHECK (channel_key ~ '^[A-Z][0-9]{1,3}$'),
  CONSTRAINT ck_channels_flow CHECK (type <> 'FLOW' OR (zone_id IS NOT NULL AND active_k_factor > 0)),
  -- REVIEW R13: tank level needs tank geometry and pump status needs a pump
  CONSTRAINT ck_channels_equipment CHECK (type NOT IN ('TANK_LEVEL','PUMP_CURRENT') OR equipment_id IS NOT NULL)
);
CREATE UNIQUE INDEX ux_channels_device_key ON sensor_channels (device_id, channel_key) WHERE deleted_at IS NULL;
CREATE INDEX ix_channels_zone      ON sensor_channels (zone_id);
CREATE INDEX ix_channels_equipment ON sensor_channels (equipment_id);

CREATE TABLE device_heartbeats (        -- keep 7 days
  id                bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  device_id         uuid        NOT NULL REFERENCES devices(id),
  received_at       timestamptz NOT NULL DEFAULT now(),
  rssi              smallint,
  uptime_s          integer,
  free_heap         integer,
  firmware_version  varchar(20),
  ip_address        varchar(45)
);
CREATE INDEX ix_heartbeats_device_time ON device_heartbeats (device_id, received_at DESC);

-- =============================================================================
-- 4. Readings  (6 tables)
-- =============================================================================
CREATE TABLE sensor_readings (          -- keep 90 days
  id             bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  channel_id     uuid        NOT NULL REFERENCES sensor_channels(id),
  -- Denormalised at insert time: history stays with the zone/equipment the
  -- channel belonged to when the reading was taken.
  zone_id        uuid REFERENCES zones(id),
  equipment_id   uuid REFERENCES equipment(id),
  seq            integer     NOT NULL,
  device_ts      timestamptz NOT NULL,
  received_at    timestamptz NOT NULL DEFAULT now(),
  raw_value      numeric(12,3) NOT NULL,   -- pulses | cm | A | 0/1
  value          numeric(12,3) NOT NULL,   -- liters in interval | level % | A | 0/1
  flow_lpm       numeric(8,3),             -- FLOW only
  volume_liters  numeric(12,2),            -- TANK_LEVEL only
  k_factor_used  numeric(8,3),             -- FLOW only
  -- NFR-6: no reading stored twice. The firmware never publishes before NTP sync,
  -- so device_ts is a real time.
  CONSTRAINT ux_readings_channel_ts UNIQUE (channel_id, device_ts)
);
CREATE INDEX ix_readings_zone_time      ON sensor_readings (zone_id, device_ts DESC);
CREATE INDEX ix_readings_equipment_time ON sensor_readings (equipment_id, device_ts DESC) WHERE equipment_id IS NOT NULL;
-- REVIEW R14: cheap index for the nightly 90-day retention delete
CREATE INDEX ix_readings_device_ts_brin ON sensor_readings USING brin (device_ts);

CREATE TABLE ingest_rejections (
  id           bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  device_code  varchar(30),
  channel_key  varchar(8),
  topic        varchar(120),
  -- REVIEW R15: text, not jsonb. Malformed JSON (NFR-7) cannot be stored as jsonb.
  payload      text,
  reason       varchar(60) NOT NULL,
  received_at  timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX ix_rejections_time ON ingest_rejections (received_at DESC);

-- REVIEW R16: liters keep 3 decimals (same as sensor_readings.value) so roll-up totals
-- equal the sum of stored readings (US-02) and cost checks match (O9 / SC-11).
-- flow_seconds instead of flow_minutes: a 5 s interval cannot be counted in whole minutes.
CREATE TABLE consumption_hourly (
  zone_id       uuid        NOT NULL REFERENCES zones(id),
  bucket_start  timestamptz NOT NULL,          -- start of the UTC hour
  liters        numeric(14,3) NOT NULL DEFAULT 0,
  max_flow_lpm  numeric(8,3)  NOT NULL DEFAULT 0,
  flow_seconds  integer       NOT NULL DEFAULT 0,
  PRIMARY KEY (zone_id, bucket_start)
);

CREATE TABLE consumption_daily (
  zone_id       uuid NOT NULL REFERENCES zones(id),
  -- REVIEW R17: the facility's LOCAL date (Asia/Manila), not the UTC date, so
  -- "today" and HIGH_CONSUMPTION reset at local midnight.
  bucket_date   date NOT NULL,
  liters        numeric(14,3) NOT NULL DEFAULT 0,
  max_flow_lpm  numeric(8,3)  NOT NULL DEFAULT 0,
  flow_seconds  integer       NOT NULL DEFAULT 0,
  PRIMARY KEY (zone_id, bucket_date)
);

CREATE TABLE pump_runs (
  id            uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  equipment_id  uuid        NOT NULL REFERENCES equipment(id),
  started_at    timestamptz NOT NULL,
  stopped_at    timestamptz,
  duration_s    integer,
  avg_amps      numeric(5,2),
  CONSTRAINT ck_pump_runs_order CHECK (stopped_at IS NULL OR stopped_at >= started_at)
);
-- REVIEW R18: a pump has at most one open run
CREATE UNIQUE INDEX ux_pump_runs_open ON pump_runs (equipment_id) WHERE stopped_at IS NULL;
CREATE INDEX ix_pump_runs_equipment_time ON pump_runs (equipment_id, started_at DESC);

CREATE TABLE rule_states (
  target_type  rule_target NOT NULL,
  target_id    uuid        NOT NULL,       -- polymorphic: zones / equipment / devices
  rule         alert_type  NOT NULL,
  state        jsonb       NOT NULL DEFAULT '{}',
  updated_at   timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (target_type, target_id, rule)
);

-- =============================================================================
-- 5. Monitoring configuration and cost  (2 tables)
-- =============================================================================
CREATE TABLE monitoring_rules (
  id           uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  target_type  rule_target    NOT NULL,
  target_id    uuid           NOT NULL,
  rule         alert_type     NOT NULL,
  enabled      boolean        NOT NULL DEFAULT true,
  -- Durations and thresholds only. Quiet hours and the daily limit live on zones
  -- (single source of truth, FR-11.3). -- REVIEW R19
  params       jsonb          NOT NULL DEFAULT '{}',
  severity     alert_severity NOT NULL,
  updated_by   uuid REFERENCES users(id),     -- null for seeded defaults
  created_at   timestamptz    NOT NULL DEFAULT now(),
  updated_at   timestamptz    NOT NULL DEFAULT now(),
  CONSTRAINT ux_monitoring_rules UNIQUE (target_type, target_id, rule)
);

CREATE TABLE water_rates (
  id              uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  facility_id     uuid          NOT NULL REFERENCES facilities(id),
  rate_per_m3     numeric(10,4) NOT NULL CHECK (rate_per_m3 > 0),
  effective_from  date          NOT NULL,     -- facility local date
  note            text,
  created_by      uuid          NOT NULL REFERENCES users(id),
  created_at      timestamptz   NOT NULL DEFAULT now(),
  CONSTRAINT ux_water_rates UNIQUE (facility_id, effective_from)
);

-- =============================================================================
-- 6. Calibration and accuracy  (3 tables)
-- =============================================================================
CREATE TABLE calibration_trials (
  id                uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  channel_id        uuid           NOT NULL REFERENCES sensor_channels(id),
  status            trial_status   NOT NULL DEFAULT 'RUNNING',
  started_at        timestamptz    NOT NULL DEFAULT now(),
  stopped_at        timestamptz,
  pulses            integer,
  reference_liters  numeric(8,3),
  flow_condition    flow_condition,
  computed_k        numeric(8,3),
  tester_user_id    uuid           NOT NULL REFERENCES users(id),
  notes             text,
  CONSTRAINT ck_trials_completed CHECK (status <> 'COMPLETED'
    OR (stopped_at IS NOT NULL AND pulses > 0 AND reference_liters > 0 AND computed_k > 0))
);
-- REVIEW R20: only one running trial per channel, or pulse counting is ambiguous
CREATE UNIQUE INDEX ux_trials_one_running ON calibration_trials (channel_id) WHERE status = 'RUNNING';

CREATE TABLE calibration_factors (
  id              uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  channel_id      uuid         NOT NULL REFERENCES sensor_channels(id),
  k_factor        numeric(8,3) NOT NULL CHECK (k_factor > 0),
  trial_ids       uuid[]       NOT NULL DEFAULT '{}',
  effective_from  timestamptz  NOT NULL DEFAULT now(),
  applied_by      uuid REFERENCES users(id),   -- null for the seeded nominal 450
  note            text,
  created_at      timestamptz  NOT NULL DEFAULT now(),
  CONSTRAINT ux_calibration_factors UNIQUE (channel_id, effective_from)
);

CREATE TABLE accuracy_tests (
  id              uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  channel_id      uuid          NOT NULL REFERENCES sensor_channels(id),
  actual_value    numeric(10,3) NOT NULL CHECK (actual_value > 0),
  sensor_value    numeric(10,3) NOT NULL,
  unit            varchar(2)    NOT NULL CHECK (unit IN ('L','cm')),
  -- REVIEW R21: computed by the database so a stored test can never disagree with
  -- its inputs. Tank tests pass on error_abs (+-2 cm, O5); flow tests on error_pct (+-5%, O4).
  error_abs       numeric(10,3) GENERATED ALWAYS AS (sensor_value - actual_value) STORED,
  error_pct       numeric(8,2)  GENERATED ALWAYS AS (round((sensor_value - actual_value) / actual_value * 100, 2)) STORED,
  flow_condition  flow_condition,
  result          test_result   NOT NULL,      -- set by the API from the pass mark in system_settings
  tested_by       uuid          NOT NULL REFERENCES users(id),
  tested_at       timestamptz   NOT NULL DEFAULT now(),
  notes           text,
  created_at      timestamptz   NOT NULL DEFAULT now()
);
CREATE INDEX ix_accuracy_tests_channel ON accuracy_tests (channel_id, tested_at DESC);

-- =============================================================================
-- 7. Alerts  (1 table)
-- =============================================================================
CREATE TABLE alerts (
  id                   uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  alert_no             varchar(20) NOT NULL UNIQUE
                       DEFAULT 'AL-' || to_char(now() AT TIME ZONE 'Asia/Manila', 'YYYY') || '-'
                               || lpad(nextval('alert_no_seq')::text, 6, '0'),
  facility_id          uuid           NOT NULL REFERENCES facilities(id),
  type                 alert_type     NOT NULL,
  severity             alert_severity NOT NULL,
  status               alert_status   NOT NULL DEFAULT 'OPEN',
  zone_id              uuid REFERENCES zones(id),
  equipment_id         uuid REFERENCES equipment(id),
  device_id            uuid REFERENCES devices(id),
  channel_id           uuid REFERENCES sensor_channels(id),
  title                varchar(150) NOT NULL,
  details              jsonb        NOT NULL DEFAULT '{}',
  started_at           timestamptz  NOT NULL,
  last_seen_at         timestamptz  NOT NULL,
  occurrence_count     integer      NOT NULL DEFAULT 1 CHECK (occurrence_count >= 1),
  liters_during_alert  numeric(12,2),
  acknowledged_by      uuid REFERENCES users(id),
  acknowledged_at      timestamptz,
  closed_by            uuid REFERENCES users(id),
  closed_at            timestamptz,
  close_reason         text,
  work_order_id        uuid,         -- FK added after work_orders (circular reference)
  created_at           timestamptz  NOT NULL DEFAULT now(),
  updated_at           timestamptz  NOT NULL DEFAULT now(),
  CONSTRAINT ck_alerts_dismiss_reason CHECK (status <> 'DISMISSED' OR close_reason IS NOT NULL),
  -- REVIEW R22: an alert must point at something, or de-duplication collapses unrelated alerts
  CONSTRAINT ck_alerts_target CHECK (zone_id IS NOT NULL OR equipment_id IS NOT NULL OR device_id IS NOT NULL),
  CONSTRAINT ck_alerts_closed CHECK (status NOT IN ('RESOLVED','DISMISSED') OR closed_at IS NOT NULL)
);
-- FR-5.8: one open alert per target and type
CREATE UNIQUE INDEX ux_alerts_one_open ON alerts (type,
  COALESCE(zone_id,      '00000000-0000-0000-0000-000000000000'::uuid),
  COALESCE(equipment_id, '00000000-0000-0000-0000-000000000000'::uuid),
  COALESCE(device_id,    '00000000-0000-0000-0000-000000000000'::uuid))
  WHERE status IN ('OPEN','ACKNOWLEDGED','IN_MAINTENANCE');
CREATE INDEX ix_alerts_facility_status ON alerts (facility_id, status, started_at DESC);
CREATE INDEX ix_alerts_zone_time       ON alerts (zone_id, started_at DESC);
CREATE INDEX ix_alerts_equipment_time  ON alerts (equipment_id, started_at DESC) WHERE equipment_id IS NOT NULL;

-- =============================================================================
-- 8. Maintenance  (4 tables)
-- =============================================================================
CREATE TABLE work_orders (
  id             uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  wo_no          varchar(20) NOT NULL UNIQUE
                 DEFAULT 'WO-' || to_char(now() AT TIME ZONE 'Asia/Manila', 'YYYY') || '-'
                         || lpad(nextval('wo_no_seq')::text, 6, '0'),
  facility_id    uuid NOT NULL REFERENCES facilities(id),
  alert_id       uuid REFERENCES alerts(id),
  type           work_order_type     NOT NULL,          -- REVIEW R2: was varchar(30)
  title          varchar(150)        NOT NULL,
  priority       work_order_priority NOT NULL DEFAULT 'MEDIUM',
  status         work_order_status   NOT NULL DEFAULT 'REPORTED',
  zone_id        uuid REFERENCES zones(id),
  equipment_id   uuid REFERENCES equipment(id),
  instructions   text,
  target_date    date,
  created_by     uuid NOT NULL REFERENCES users(id),
  assigned_to    uuid REFERENCES users(id),
  assigned_at    timestamptz,
  submitted_at   timestamptz,
  verified_by    uuid REFERENCES users(id),
  verified_at    timestamptz,
  closed_at      timestamptz,
  cancel_reason  text,
  created_at     timestamptz NOT NULL DEFAULT now(),
  updated_at     timestamptz NOT NULL DEFAULT now(),
  CONSTRAINT ck_wo_assigned  CHECK (status IN ('REPORTED','CANCELLED') OR assigned_to IS NOT NULL),
  CONSTRAINT ck_wo_completed CHECK (status <> 'COMPLETED' OR (verified_by IS NOT NULL AND verified_at IS NOT NULL AND closed_at IS NOT NULL)),
  CONSTRAINT ck_wo_cancelled CHECK (status <> 'CANCELLED' OR cancel_reason IS NOT NULL)   -- FR-6.4
);
CREATE INDEX ix_work_orders_assignee ON work_orders (assigned_to, status);
CREATE INDEX ix_work_orders_facility ON work_orders (facility_id, status, created_at DESC);
CREATE INDEX ix_work_orders_zone     ON work_orders (zone_id, created_at DESC);
CREATE INDEX ix_work_orders_equip    ON work_orders (equipment_id, created_at DESC) WHERE equipment_id IS NOT NULL;
-- REVIEW R23: §7.4 "an alert has at most one open work order"
CREATE UNIQUE INDEX ux_work_orders_one_active_per_alert ON work_orders (alert_id)
  WHERE alert_id IS NOT NULL AND status NOT IN ('COMPLETED','CANCELLED');

-- alerts.work_order_id = the alert's CURRENT work order; work_orders.alert_id = the
-- alert a work order came from. A cancelled order leaves the old row pointing at the alert.
ALTER TABLE alerts ADD CONSTRAINT fk_alerts_work_order
  FOREIGN KEY (work_order_id) REFERENCES work_orders(id);

CREATE TABLE work_order_events (        -- append-only
  id             bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  work_order_id  uuid NOT NULL REFERENCES work_orders(id),
  type           work_order_event_type NOT NULL,
  from_status    work_order_status,
  to_status      work_order_status,
  actor_user_id  uuid NOT NULL REFERENCES users(id),
  note           text,
  occurred_at    timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX ix_wo_events_wo ON work_order_events (work_order_id, occurred_at);
CREATE TRIGGER trg_wo_events_append_only BEFORE UPDATE OR DELETE ON work_order_events
  FOR EACH ROW EXECUTE FUNCTION reject_mutation();

CREATE TABLE work_order_updates (
  id                      uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  work_order_id           uuid    NOT NULL REFERENCES work_orders(id),
  technician_id           uuid    NOT NULL REFERENCES users(id),
  problem_found           boolean NOT NULL,
  finding                 text    NOT NULL,
  confirmed_zone_id       uuid REFERENCES zones(id),
  confirmed_equipment_id  uuid REFERENCES equipment(id),
  confirmed_location_text text,
  action_taken            text,
  created_at              timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX ix_wo_updates_wo ON work_order_updates (work_order_id, created_at DESC);

CREATE TABLE media_files (
  id                    uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  kind                  media_kind  NOT NULL,
  work_order_update_id  uuid REFERENCES work_order_updates(id),
  storage_path          text        NOT NULL UNIQUE,     -- Supabase private bucket key
  mime_type             varchar(100) NOT NULL,
  size_bytes            integer     NOT NULL CHECK (size_bytes > 0),
  sha256                char(64)    NOT NULL,
  uploaded_by           uuid REFERENCES users(id),
  created_at            timestamptz NOT NULL DEFAULT now(),
  -- REVIEW R24: §4.1 photo rules enforced at the edge of the data, not only in the API
  CONSTRAINT ck_media_photo CHECK (kind <> 'WORK_ORDER_PHOTO' OR (
    work_order_update_id IS NOT NULL
    AND mime_type IN ('image/jpeg','image/png')
    AND size_bytes <= 5242880))
);
CREATE INDEX ix_media_wo_update ON media_files (work_order_update_id) WHERE work_order_update_id IS NOT NULL;

CREATE FUNCTION enforce_photo_limit() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  IF NEW.kind = 'WORK_ORDER_PHOTO' AND
     (SELECT count(*) FROM media_files
       WHERE work_order_update_id = NEW.work_order_update_id
         AND kind = 'WORK_ORDER_PHOTO') >= 5 THEN
    RAISE EXCEPTION 'A work order update can have at most 5 photos'
      USING ERRCODE = 'check_violation';
  END IF;
  RETURN NEW;
END $$;
CREATE TRIGGER trg_media_photo_limit BEFORE INSERT ON media_files
  FOR EACH ROW EXECUTE FUNCTION enforce_photo_limit();

-- =============================================================================
-- 9. Decision support and system  (5 tables)
-- =============================================================================
CREATE TABLE reports (
  id            uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  type          report_type   NOT NULL,
  format        report_format NOT NULL,
  facility_id   uuid NOT NULL REFERENCES facilities(id),
  period_from   date NOT NULL,     -- facility local dates, inclusive
  period_to     date NOT NULL,
  file_id       uuid REFERENCES media_files(id),   -- null while generating
  requested_by  uuid NOT NULL REFERENCES users(id),
  created_at    timestamptz NOT NULL DEFAULT now(),
  CONSTRAINT ck_reports_period CHECK (period_to >= period_from)
);
CREATE INDEX ix_reports_facility ON reports (facility_id, created_at DESC);

CREATE TABLE ai_summaries (
  id            uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  facility_id   uuid NOT NULL REFERENCES facilities(id),
  period_from   date NOT NULL,
  period_to     date NOT NULL,
  provider      varchar(40) NOT NULL,
  model         varchar(60) NOT NULL,
  digest        jsonb NOT NULL,        -- FR-10.3: every figure in the summary comes from here
  summary       jsonb NOT NULL,        -- sections
  requested_by  uuid NOT NULL REFERENCES users(id),
  created_at    timestamptz NOT NULL DEFAULT now(),
  tokens_used   integer,
  CONSTRAINT ck_ai_period CHECK (period_to >= period_from)
);
-- FR-10.7 rate limit (20 per facility per day) counts rows with this index
CREATE INDEX ix_ai_summaries_facility ON ai_summaries (facility_id, created_at DESC);

CREATE TABLE notifications (
  id                 uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  recipient_user_id  uuid NOT NULL REFERENCES users(id),
  type               varchar(40)  NOT NULL,
  title              varchar(150) NOT NULL,
  body               text,
  payload            jsonb NOT NULL DEFAULT '{}',
  work_order_id      uuid REFERENCES work_orders(id),
  alert_id           uuid REFERENCES alerts(id),
  created_at         timestamptz NOT NULL DEFAULT now(),
  delivered_at       timestamptz,      -- SC-9 compares this with created_at
  read_at            timestamptz
);
CREATE INDEX ix_notifications_recipient ON notifications (recipient_user_id, created_at DESC);
CREATE INDEX ix_notifications_unread    ON notifications (recipient_user_id) WHERE read_at IS NULL;

CREATE TABLE audit_log (                -- append-only
  id             bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  actor_user_id  uuid REFERENCES users(id),
  action         varchar(60) NOT NULL,
  entity_type    varchar(60) NOT NULL,
  -- REVIEW R25: text, not uuid. system_settings rows are keyed by a string.
  entity_id      text,
  before         jsonb,
  after          jsonb,
  ip_address     varchar(45),
  created_at     timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX ix_audit_entity ON audit_log (entity_type, entity_id, created_at DESC);
CREATE INDEX ix_audit_time   ON audit_log (created_at DESC);
CREATE TRIGGER trg_audit_append_only BEFORE UPDATE OR DELETE ON audit_log
  FOR EACH ROW EXECUTE FUNCTION reject_mutation();

CREATE TABLE system_settings (
  key          varchar(60) PRIMARY KEY,
  value        jsonb NOT NULL,
  description  text,
  updated_by   uuid REFERENCES users(id),
  updated_at   timestamptz NOT NULL DEFAULT now()
);

-- -----------------------------------------------------------------------------
-- updated_at triggers on every mutable table that has the column
-- -----------------------------------------------------------------------------
DO $$
DECLARE t text;
BEGIN
  FOREACH t IN ARRAY ARRAY['users','facilities','zones','equipment','devices','sensor_channels',
                           'monitoring_rules','alerts','work_orders','system_settings']
  LOOP
    EXECUTE format('CREATE TRIGGER trg_%1$s_updated_at BEFORE UPDATE ON %1$I
                    FOR EACH ROW EXECUTE FUNCTION set_updated_at()', t);
  END LOOP;
END $$;

