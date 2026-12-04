// AQUAWISE API shared models: v1 (2026-11-30)
// Source of truth for the web app (Vue + TypeScript). The Flutter app mirrors this
// file in aquawise_models.dart. Change both together, and the backend DTOs with them.
//
// Conventions
//   - JSON property names are camelCase.
//   - Every id is a UUID string. Timestamps are ISO 8601 UTC ("2026-12-02T06:15:05Z").
//     Show them in Asia/Manila.
//   - Date-only fields are "YYYY-MM-DD" in the facility's local date.
//   - Enums are UPPER_SNAKE strings, the same in JSON, in query strings and in the database.
//   - Numbers are plain JSON numbers: liters, L/min, %, cm, A.
//   - Every request except login/refresh sends: Authorization: Bearer <accessToken>
//
// Status per section: [LIVE] runs today, [DAY n] lands on that sprint day (PRD §11.1).

// =============================================================================
// Enums
// =============================================================================

export type UserRole = 'ADMIN' | 'FACILITY_MANAGER' | 'SUPERVISOR' | 'TECHNICIAN';
export type RecordStatus = 'ACTIVE' | 'INACTIVE';
export type EquipmentType = 'PUMP' | 'TANK' | 'PIPE_SECTION' | 'FIXTURE' | 'OTHER';
export type ChannelType = 'FLOW' | 'TANK_LEVEL' | 'PUMP_CURRENT' | 'WATER_CONTACT';
export type AlertType =
  | 'CONTINUOUS_FLOW' | 'AFTER_HOURS_FLOW' | 'HIGH_CONSUMPTION' | 'LOW_TANK' | 'CRITICAL_TANK'
  | 'PUMP_LONG_RUN' | 'PUMP_SHORT_CYCLING' | 'WATER_DETECTED' | 'DEVICE_OFFLINE';
export type AlertSeverity = 'LOW' | 'MEDIUM' | 'HIGH';
export type AlertStatus = 'OPEN' | 'ACKNOWLEDGED' | 'IN_MAINTENANCE' | 'RESOLVED' | 'DISMISSED';

export type WorkOrderType =
  | 'LEAK_INSPECTION' | 'EQUIPMENT_PROBLEM' | 'TANK_ISSUE' | 'PUMP_ISSUE' | 'SENSOR_ISSUE' | 'OTHER';
export type WorkOrderPriority = 'LOW' | 'MEDIUM' | 'HIGH';
export type WorkOrderStatus =
  | 'REPORTED' | 'ASSIGNED' | 'INSPECTING' | 'REPAIRING' | 'FOR_VERIFICATION' | 'COMPLETED' | 'CANCELLED';
export type WorkOrderEventType =
  | 'CREATED' | 'ASSIGNED' | 'REASSIGNED' | 'STATUS_CHANGED' | 'UPDATE_ADDED'
  | 'SUBMITTED' | 'VERIFIED' | 'RETURNED' | 'CANCELLED';

/** What the signed-in caller may do next. The server works this out; show only these buttons. */
export type WorkOrderAction =
  | 'START_INSPECTION'   // technician: ASSIGNED -> INSPECTING
  | 'START_REPAIR'       // technician: INSPECTING -> REPAIRING
  | 'ADD_UPDATE'         // technician: while INSPECTING or REPAIRING
  | 'SUBMIT'             // technician: INSPECTING/REPAIRING -> FOR_VERIFICATION
  | 'ASSIGN'             // supervisor: REPORTED -> ASSIGNED, or reassign
  | 'VERIFY'             // supervisor: FOR_VERIFICATION -> COMPLETED
  | 'RETURN'             // supervisor: FOR_VERIFICATION -> ASSIGNED
  | 'CANCEL';            // supervisor: any open status -> CANCELLED

export type ReadingBucket = 'RAW' | 'MINUTE' | 'HOUR' | 'DAY';
export type DevicePlatform = 'ANDROID' | 'IOS' | 'WEB';
export type NotificationType =
  | 'WORK_ORDER_ASSIGNED'      // technician: a new order for you
  | 'WORK_ORDER_RETURNED'      // technician: supervisor sent it back, see the note
  | 'WORK_ORDER_HIGH_PRIORITY' // technician: one of your orders was raised to HIGH
  | 'WORK_ORDER_SUBMITTED'     // supervisor: ready for verification
  | 'WORK_ORDER_COMPLETED'     // technician: your order was verified and closed
  | 'ALERT_RAISED';            // manager/supervisor: a HIGH alert opened

// =============================================================================
// Shared building blocks
// =============================================================================

export interface ZoneRef { id: string; code: string; name: string; locationDescription: string | null }
export interface EquipmentRef { id: string; code: string; name: string; type: EquipmentType }
export interface UserRef { id: string; fullName: string }
export interface AlertRef { id: string; alertNo: string; type: AlertType; severity: AlertSeverity; status: AlertStatus }

/** Every list endpoint. Query: ?page=1&pageSize=25&sort=-createdAt&q=text */
export interface Paged<T> { items: T[]; page: number; pageSize: number; total: number }

/**
 * Every error (RFC 7807). Branch on `code`, never on `title`.
 * `errors` is present only for VALIDATION_FAILED: field name -> messages.
 */
export interface ProblemDetails {
  status: number;
  title: string;
  code: string;
  errors?: Record<string, string[]>;
  traceId?: string;
}

// =============================================================================
// Auth [LIVE]
// =============================================================================

/** POST /api/auth/login */
export interface LoginRequest { email: string; password: string }

/** POST /api/auth/refresh. The old refresh token stops working; store the new one. */
export interface RefreshRequest { refreshToken: string }

/**
 * POST /api/auth/logout -> 204
 * deviceToken [DAY 4]: the phone's FCM token, so the server stops pushing to this device.
 */
export interface LogoutRequest { refreshToken: string; deviceToken?: string }

/** 200 from login and refresh */
export interface TokenResponse {
  accessToken: string;            // send as Bearer; valid 15 minutes
  accessTokenExpiresAt: string;
  refreshToken: string;           // valid 7 days; one use only
  refreshTokenExpiresAt: string;
  user: Me;
}

/** GET /api/me (also inside TokenResponse) */
export interface Me {
  id: string;
  employeeNo: string | null;
  firstName: string;
  lastName: string;
  fullName: string;
  email: string;
  phone: string | null;
  role: UserRole;
  facilityIds: string[];          // facilities this user can see (Admins see all)
}

// =============================================================================
// Equipment [LIVE]. History [DAY 4]
// =============================================================================

export interface TankSpec { capacityLiters: number; heightCm: number; sensorOffsetCm: number }
export interface PumpSpec { runningAmps: number }

/** GET /api/equipment (Paged), GET /api/equipment/{id}, GET /api/equipment/by-qr/{code} */
export interface Equipment {
  id: string;
  facilityId: string;
  code: string;                   // e.g. "LAU-PIPE-01"
  name: string;
  type: EquipmentType;
  zone: ZoneRef | null;
  brand: string | null;
  model: string | null;
  serialNo: string | null;
  locationDescription: string | null;
  tank: TankSpec | null;          // set only when type = TANK
  pump: PumpSpec | null;          // set only when type = PUMP
  installedAt: string | null;     // YYYY-MM-DD
  notes: string | null;
  qrPayload: string;              // "aquawise:equipment:<id>", what the printed label encodes
  createdAt: string;
  updatedAt: string;
}

/** POST /api/equipment, PUT /api/equipment/{id} (Admin) */
export interface EquipmentRequest {
  facilityId: string;
  zoneId: string | null;
  code: string;
  name: string;
  type: EquipmentType;
  brand?: string | null;
  model?: string | null;
  serialNo?: string | null;
  locationDescription?: string | null;
  tank?: TankSpec | null;         // required when type = TANK
  pump?: PumpSpec | null;         // optional for PUMP; runningAmps defaults to 0.30
  installedAt?: string | null;
  notes?: string | null;
}

// GET /api/equipment/{id}/qr -> image/png (printable label). ?size=4..40 pixels per module
// GET /api/equipment/{id}/history [DAY 4] -> Paged<WorkOrderSummary>, newest first

// =============================================================================
// Readings [DAY 2]
// =============================================================================

/**
 * One reading, as shown on a tile. Also the payload of SignalR "reading.received".
 * `value` and `unit` depend on channelType:
 *   FLOW          value = flow rate,  unit "L/min"; liters = volume in that interval
 *   TANK_LEVEL    value = level,      unit "%";     volumeLiters = water in the tank
 *   PUMP_CURRENT  value = current,    unit "A";     pumpRunning = value >= pump.runningAmps
 *   WATER_CONTACT value = 1 wet / 0 dry, unit "wet"
 */
export interface Reading {
  channelId: string;
  channelKey: string;             // "F1", "T1", "P1", "W2"
  channelType: ChannelType;
  zoneId: string | null;
  equipmentId: string | null;
  deviceTs: string;               // when the node measured it
  value: number;
  unit: 'L/min' | '%' | 'A' | 'wet';
  liters: number | null;
  volumeLiters: number | null;
  pumpRunning: boolean | null;
  stale: boolean;                 // true when older than 60 s: show the STALE badge (FR-2.3)
}

/** GET /api/zones/{id}/readings/latest, GET /api/equipment/{id}/readings/latest */
export interface LatestReadings {
  readings: Reading[];            // one per channel mapped to that zone/equipment
  asOf: string;                   // server time of the answer
}

/**
 * GET /api/zones/{id}/readings?from=&to=&bucket=
 * from/to: ISO timestamps, at most 90 days apart. bucket is optional; the server
 * picks one by range (<= 6 h MINUTE, <= 14 d HOUR, else DAY).
 * RAW allowed up to 6 h, MINUTE up to 48 h. A larger range gives 400 RANGE_TOO_LARGE.
 */
export interface FlowSeries {
  zoneId: string;
  from: string;
  to: string;
  bucket: ReadingBucket;
  points: FlowPoint[];            // oldest first; buckets with no data are omitted
}
export interface FlowPoint {
  t: string;                      // bucket start (or reading time for RAW)
  liters: number;                 // used in the bucket
  avgFlowLpm: number;
  maxFlowLpm: number;
}

/** GET /api/equipment/{id}/readings?from=&to=&bucket= (TANK or PUMP equipment) */
export interface EquipmentSeries {
  equipmentId: string;
  equipmentType: 'TANK' | 'PUMP';
  from: string;
  to: string;
  bucket: ReadingBucket;
  points: TankPoint[] | PumpPoint[];
}
export interface TankPoint { t: string; levelPct: number; volumeLiters: number }
export interface PumpPoint { t: string; avgAmps: number; runningSeconds: number }

/**
 * GET /api/zones/{id}/consumption?period=TODAY|WEEK|MONTH
 * Periods follow the facility's local calendar (Asia/Manila).
 */
export interface ZoneConsumption {
  zoneId: string;
  period: 'TODAY' | 'WEEK' | 'MONTH';
  from: string;
  to: string;
  liters: number;
  cubicMeters: number;
  estimatedCostPhp: number | null; // null when no water rate is set (label it "estimate", FR-9.3)
  currentFlowLpm: number;
  lastReadingAt: string | null;
}

// =============================================================================
// Work orders [DAY 4]
// =============================================================================

/** Board cards, "My Work Orders" list, history lists */
export interface WorkOrderSummary {
  id: string;
  woNo: string;                   // "WO-2026-000031"
  type: WorkOrderType;
  title: string;
  priority: WorkOrderPriority;
  status: WorkOrderStatus;
  zone: ZoneRef | null;
  equipment: EquipmentRef | null;
  alert: AlertRef | null;
  assignedTo: UserRef | null;
  targetDate: string | null;      // YYYY-MM-DD
  createdAt: string;
  updatedAt: string;
}

/** GET /api/work-orders/{id}. Returned by every work order action too. */
export interface WorkOrder extends WorkOrderSummary {
  instructions: string | null;
  createdBy: UserRef;
  assignedAt: string | null;
  submittedAt: string | null;
  verifiedBy: UserRef | null;
  verifiedAt: string | null;
  closedAt: string | null;
  cancelReason: string | null;
  latestUpdate: WorkOrderUpdate | null;
  updates: WorkOrderUpdate[];     // newest first
  timeline: WorkOrderEvent[];     // oldest first
  allowedActions: WorkOrderAction[];
}

export interface WorkOrderUpdate {
  id: string;
  technician: UserRef;
  problemFound: boolean;
  finding: string;
  confirmedZone: ZoneRef | null;
  confirmedEquipment: EquipmentRef | null;
  confirmedLocationText: string | null;
  actionTaken: string | null;
  photos: Photo[];
  createdAt: string;
}

export interface Photo {
  id: string;
  url: string;                    // signed, valid 1 hour: re-fetch the work order for fresh URLs
  mimeType: 'image/jpeg' | 'image/png';
  sizeBytes: number;
}

export interface WorkOrderEvent {
  id: number;
  type: WorkOrderEventType;
  fromStatus: WorkOrderStatus | null;
  toStatus: WorkOrderStatus | null;
  actor: UserRef;
  note: string | null;
  occurredAt: string;
}

/**
 * POST /api/work-orders/{id}/status (technician) -> 200 WorkOrder
 * Only these two moves go through this endpoint; submit, verify, return and
 * cancel have their own.
 */
export interface ChangeStatusRequest {
  status: 'INSPECTING' | 'REPAIRING';
  note?: string | null;
}

/**
 * POST /api/work-orders/{id}/updates (technician) -> 201 WorkOrderUpdate
 * Content-Type: multipart/form-data with these text fields:
 *   problemFound          "true" | "false"            required
 *   finding               text                        required
 *   confirmedZoneId       uuid                        optional
 *   confirmedEquipmentId  uuid                        optional
 *   confirmedLocationText text                        optional
 *   actionTaken           text                        optional
 *   photos                file, repeat 0..5 times     JPEG/PNG, <= 5 MB each
 * Header Idempotency-Key: <uuid made once per form>. Retrying after a dropped
 * connection with the same key returns the first result and never saves twice (FR-7.11).
 */
export interface WorkOrderUpdateFields {
  problemFound: boolean;
  finding: string;
  confirmedZoneId?: string | null;
  confirmedEquipmentId?: string | null;
  confirmedLocationText?: string | null;
  actionTaken?: string | null;
}

/**
 * POST /api/work-orders/{id}/submit (technician) -> 200 WorkOrder, status FOR_VERIFICATION
 * Needs at least one update with a finding and at least one photo across all
 * updates (FR-7.9), otherwise 422 FINDING_REQUIRED / PHOTO_REQUIRED.
 */
export interface SubmitRequest { note?: string | null }

/** Supervisor actions. Each returns 200 WorkOrder. */
export interface AssignRequest { technicianId: string; note?: string | null }     // POST …/assign
export interface VerifyRequest { note?: string | null }                           // POST …/verify
export interface ReturnRequest { note: string }                                   // POST …/return (note required)
export interface CancelRequest { reason: string }                                 // POST …/cancel (reason required)

/** POST /api/work-orders (manual report), POST /api/alerts/{id}/work-order (pre-filled from alert) */
export interface CreateWorkOrderRequest {
  type: WorkOrderType;
  title: string;
  priority: WorkOrderPriority;
  zoneId: string | null;
  equipmentId: string | null;
  instructions?: string | null;
  targetDate?: string | null;
  technicianId?: string | null;   // assign straight away (status ASSIGNED), or leave REPORTED
}

// GET /api/work-orders?status=&priority=&technicianId=&zoneId=&from=&to= -> Paged<WorkOrderSummary>
//   status may repeat: ?status=ASSIGNED&status=INSPECTING
// GET /api/work-orders/mine -> WorkOrderSummary[] (technician; open orders, HIGH first, then oldest)
//   ?includeClosed=true adds COMPLETED and CANCELLED from the last 30 days

/** GET /api/work-orders/{id}/verification-readings: the FR-6.7 chart */
export interface VerificationReadings {
  series: FlowSeries;             // zone flow from 2 h before the alert to the end of the window
  alertStartedAt: string | null;
  submittedAt: string | null;
  windowEndsAt: string | null;    // submittedAt + verification window (demo 5 min)
}

// =============================================================================
// Notifications [DAY 4]
// =============================================================================

/** GET /api/notifications?unread=true&page=&pageSize= */
export interface NotificationList extends Paged<AppNotification> {
  unreadCount: number;            // for the bell badge, regardless of the filter
}

export interface AppNotification {
  id: string;
  type: NotificationType;
  title: string;                  // "New work order WO-2026-000031"
  body: string | null;            // "Laundry: possible continuous flow. Priority HIGH."
  workOrderId: string | null;     // tap opens the work order...
  alertId: string | null;         // ...or the alert
  createdAt: string;
  readAt: string | null;
}

// POST /api/notifications/{id}/read -> 204
// POST /api/notifications/read-all  -> 204

/** POST /api/device-tokens -> 204. Call after login and whenever FCM rotates the token. */
export interface RegisterDeviceTokenRequest { token: string; platform: DevicePlatform }

/**
 * FCM push (mobile, app in background). All values are strings (FCM rule).
 *   notification: { title, body }  same text as AppNotification
 *   data: { type: NotificationType, notificationId, workOrderId?, alertId? }
 */
export interface PushData {
  type: NotificationType;
  notificationId: string;
  workOrderId?: string;
  alertId?: string;
}

// =============================================================================
// Real-time (SignalR hub /hubs/live) [DAY 2-4]
// Connect with ?access_token=<accessToken>. The server puts you in your
// facilities' groups and your own user group.
// =============================================================================

export interface LiveEvents {
  'reading.received': Reading;
  'workOrder.created': WorkOrderSummary;
  'workOrder.statusChanged': { workOrder: WorkOrderSummary; fromStatus: WorkOrderStatus | null };
  'workOrder.assigned': { workOrder: WorkOrderSummary; note: string | null };
  'workOrder.returned': { workOrder: WorkOrderSummary; note: string };
  'notification.created': AppNotification;
}
