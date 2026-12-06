-- AQUAWISE UAT evidence (PRD §9.1 metrics). Read-only: run any block in psql.
--   docker compose exec -T db psql -U aquawise -d aquawise -f - < scripts/uat-queries.sql
-- Change the :since / :until values below to the test window.
\set since '''2026-12-06 00:00:00+08'''
\set until '''2026-12-07 00:00:00+08'''

-- SC-1 publish-to-store latency (server side of the 5 s target; the browser log adds the SignalR hop)
SELECT count(*) AS readings,
       round(percentile_cont(0.95) WITHIN GROUP (ORDER BY extract(epoch FROM received_at - device_ts))::numeric, 2) AS p95_s,
       round(max(extract(epoch FROM received_at - device_ts))::numeric, 2) AS max_s
FROM sensor_readings
WHERE device_ts BETWEEN :since AND :until
  AND received_at - device_ts < interval '5 minutes';   -- leave out buffered resends (SC-8)

-- SC-2 / SC-3 alerts raised in the window, by zone, type and severity
SELECT a.alert_no, a.type, a.severity, a.status, z.name AS zone, a.started_at, a.occurrence_count
FROM alerts a LEFT JOIN zones z ON z.id = a.zone_id
WHERE a.started_at BETWEEN :since AND :until
ORDER BY a.started_at;

-- SC-4 / SC-5 accuracy tests per sensor and flow condition
SELECT c.channel_key, t.flow_condition, t.unit, t.actual_value, t.sensor_value, t.error_pct, t.result, t.tested_at
FROM accuracy_tests t JOIN sensor_channels c ON c.id = t.channel_id
ORDER BY c.channel_key, t.flow_condition, t.tested_at;

-- SC-6 pump runs (compare with the manual switch log)
SELECT started_at, stopped_at, duration_s, avg_amps
FROM pump_runs WHERE started_at BETWEEN :since AND :until ORDER BY started_at;

-- SC-7 offline detection: DEVICE_OFFLINE alerts and when the device was last seen
SELECT d.device_code, a.started_at AS offline_alert_at, d.status, d.last_seen_at
FROM alerts a JOIN devices d ON d.id = a.device_id
WHERE a.type = 'DEVICE_OFFLINE' AND a.started_at BETWEEN :since AND :until ORDER BY a.started_at;

-- SC-8 reconnect without gaps: missing sequence numbers per channel (seq restarts on reboot)
SELECT channel_id, prev_seq + 1 AS first_missing, seq - 1 AS last_missing, prev_ts, device_ts
FROM (SELECT channel_id, seq, device_ts,
             lag(seq) OVER w AS prev_seq, lag(device_ts) OVER w AS prev_ts
      FROM sensor_readings WHERE device_ts BETWEEN :since AND :until
      WINDOW w AS (PARTITION BY channel_id ORDER BY device_ts)) s
WHERE seq > prev_seq + 1
ORDER BY device_ts;

-- SC-9 assignment push delivered within 10 s (delivered_at is set when FCM accepts it)
SELECT count(*) AS assignments,
       count(*) FILTER (WHERE delivered_at - created_at <= interval '10 seconds') AS within_10s,
       round(max(extract(epoch FROM delivered_at - created_at))::numeric, 2) AS slowest_s,
       count(*) FILTER (WHERE delivered_at IS NULL) AS not_delivered
FROM notifications
WHERE type = 'WORK_ORDER_ASSIGNED' AND created_at BETWEEN :since AND :until;

-- SC-10 closed work orders without a finding, a photo or a verifier (expect 0 rows)
SELECT w.wo_no,
       EXISTS (SELECT 1 FROM work_order_updates u WHERE u.work_order_id = w.id AND u.finding <> '') AS has_finding,
       EXISTS (SELECT 1 FROM work_order_updates u JOIN media_files m ON m.work_order_update_id = u.id
               WHERE u.work_order_id = w.id AND m.kind = 'WORK_ORDER_PHOTO') AS has_photo,
       w.verified_by IS NOT NULL AS verified
FROM work_orders w
WHERE w.status = 'COMPLETED'
  AND NOT (EXISTS (SELECT 1 FROM work_order_updates u WHERE u.work_order_id = w.id AND u.finding <> '')
           AND EXISTS (SELECT 1 FROM work_order_updates u JOIN media_files m ON m.work_order_update_id = u.id
                       WHERE u.work_order_id = w.id AND m.kind = 'WORK_ORDER_PHOTO')
           AND w.verified_by IS NOT NULL);

-- SC-11 cost check: liters per zone-day with the rate in effect; compare liters/1000 × rate in a spreadsheet
SELECT z.name AS zone, d.bucket_date, d.liters,
       (SELECT w.rate_per_m3 FROM water_rates w
        WHERE w.facility_id = z.facility_id AND w.effective_from <= d.bucket_date
        ORDER BY w.effective_from DESC LIMIT 1) AS rate_per_m3
FROM consumption_daily d JOIN zones z ON z.id = d.zone_id
WHERE d.bucket_date BETWEEN (:since)::date AND (:until)::date
ORDER BY d.bucket_date, z.name;

-- Fallback test: malformed or rejected messages (NFR-7)
SELECT reason, count(*), max(received_at) AS last
FROM ingest_rejections WHERE received_at BETWEEN :since AND :until GROUP BY reason ORDER BY count(*) DESC;
