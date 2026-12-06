-- =============================================================================
-- 0003: Day 4 work order updates
-- Idempotency-Key (contract §5.4, FR-7.11): a technician's retry after a dropped
-- connection returns the update that was already saved instead of saving it twice.
-- =============================================================================

ALTER TABLE work_order_updates ADD COLUMN idempotency_key uuid;

CREATE UNIQUE INDEX ux_wo_updates_idempotency ON work_order_updates (work_order_id, idempotency_key)
  WHERE idempotency_key IS NOT NULL;

