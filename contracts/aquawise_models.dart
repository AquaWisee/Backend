// AQUAWISE API shared models: v1 (2026-11-30). Flutter mirror of aquawise-api.ts.
// Plain Dart, no code generation. Change both files together.
//
// JSON keys are camelCase, enums are UPPER_SNAKE strings, timestamps are ISO 8601
// UTC (DateTime.parse gives a UTC DateTime; call .toLocal() for display).

// ============================================================================
// Enums
// ============================================================================

/// Maps a Dart enum to the API's UPPER_SNAKE string and back.
mixin ApiEnum on Enum {
  String get api;
}

T _enumFrom<T extends ApiEnum>(List<T> values, Object? json) =>
    values.firstWhere((v) => v.api == json,
        orElse: () => throw FormatException('Unknown ${T.toString()} value: $json'));

T? _enumFromOrNull<T extends ApiEnum>(List<T> values, Object? json) =>
    json == null ? null : _enumFrom(values, json);

enum UserRole with ApiEnum {
  admin('ADMIN'), facilityManager('FACILITY_MANAGER'), supervisor('SUPERVISOR'), technician('TECHNICIAN');
  const UserRole(this.api);
  @override
  final String api;
  static UserRole fromJson(Object? j) => _enumFrom(values, j);
}

enum EquipmentType with ApiEnum {
  pump('PUMP'), tank('TANK'), pipeSection('PIPE_SECTION'), fixture('FIXTURE'), other('OTHER');
  const EquipmentType(this.api);
  @override
  final String api;
  static EquipmentType fromJson(Object? j) => _enumFrom(values, j);
}

enum ChannelType with ApiEnum {
  flow('FLOW'), tankLevel('TANK_LEVEL'), pumpCurrent('PUMP_CURRENT'), waterContact('WATER_CONTACT');
  const ChannelType(this.api);
  @override
  final String api;
  static ChannelType fromJson(Object? j) => _enumFrom(values, j);
}

enum AlertType with ApiEnum {
  continuousFlow('CONTINUOUS_FLOW'), afterHoursFlow('AFTER_HOURS_FLOW'), highConsumption('HIGH_CONSUMPTION'),
  lowTank('LOW_TANK'), criticalTank('CRITICAL_TANK'), pumpLongRun('PUMP_LONG_RUN'),
  pumpShortCycling('PUMP_SHORT_CYCLING'), waterDetected('WATER_DETECTED'), deviceOffline('DEVICE_OFFLINE');
  const AlertType(this.api);
  @override
  final String api;
  static AlertType fromJson(Object? j) => _enumFrom(values, j);
}

enum AlertSeverity with ApiEnum {
  low('LOW'), medium('MEDIUM'), high('HIGH');
  const AlertSeverity(this.api);
  @override
  final String api;
  static AlertSeverity fromJson(Object? j) => _enumFrom(values, j);
}

enum AlertStatus with ApiEnum {
  open('OPEN'), acknowledged('ACKNOWLEDGED'), inMaintenance('IN_MAINTENANCE'), resolved('RESOLVED'),
  dismissed('DISMISSED');
  const AlertStatus(this.api);
  @override
  final String api;
  static AlertStatus fromJson(Object? j) => _enumFrom(values, j);
}

enum WorkOrderType with ApiEnum {
  leakInspection('LEAK_INSPECTION'), equipmentProblem('EQUIPMENT_PROBLEM'), tankIssue('TANK_ISSUE'),
  pumpIssue('PUMP_ISSUE'), sensorIssue('SENSOR_ISSUE'), other('OTHER');
  const WorkOrderType(this.api);
  @override
  final String api;
  static WorkOrderType fromJson(Object? j) => _enumFrom(values, j);
}

enum WorkOrderPriority with ApiEnum {
  low('LOW'), medium('MEDIUM'), high('HIGH');
  const WorkOrderPriority(this.api);
  @override
  final String api;
  static WorkOrderPriority fromJson(Object? j) => _enumFrom(values, j);
}

enum WorkOrderStatus with ApiEnum {
  reported('REPORTED'), assigned('ASSIGNED'), inspecting('INSPECTING'), repairing('REPAIRING'),
  forVerification('FOR_VERIFICATION'), completed('COMPLETED'), cancelled('CANCELLED');
  const WorkOrderStatus(this.api);
  @override
  final String api;
  static WorkOrderStatus fromJson(Object? j) => _enumFrom(values, j);
  static WorkOrderStatus? fromJsonOrNull(Object? j) => _enumFromOrNull(values, j);
}

enum WorkOrderEventType with ApiEnum {
  created('CREATED'), assigned('ASSIGNED'), reassigned('REASSIGNED'), statusChanged('STATUS_CHANGED'),
  updateAdded('UPDATE_ADDED'), submitted('SUBMITTED'), verified('VERIFIED'), returned('RETURNED'),
  cancelled('CANCELLED');
  const WorkOrderEventType(this.api);
  @override
  final String api;
  static WorkOrderEventType fromJson(Object? j) => _enumFrom(values, j);
}

/// What the signed-in caller may do next. Show only these buttons.
enum WorkOrderAction with ApiEnum {
  startInspection('START_INSPECTION'), startRepair('START_REPAIR'), addUpdate('ADD_UPDATE'), submit('SUBMIT'),
  assign('ASSIGN'), verify('VERIFY'), returnToTechnician('RETURN'), cancel('CANCEL');
  const WorkOrderAction(this.api);
  @override
  final String api;
  static WorkOrderAction fromJson(Object? j) => _enumFrom(values, j);
}

enum DevicePlatform with ApiEnum {
  android('ANDROID'), ios('IOS'), web('WEB');
  const DevicePlatform(this.api);
  @override
  final String api;
}

enum NotificationType with ApiEnum {
  workOrderAssigned('WORK_ORDER_ASSIGNED'), workOrderReturned('WORK_ORDER_RETURNED'),
  workOrderHighPriority('WORK_ORDER_HIGH_PRIORITY'), workOrderSubmitted('WORK_ORDER_SUBMITTED'),
  workOrderCompleted('WORK_ORDER_COMPLETED'), alertRaised('ALERT_RAISED');
  const NotificationType(this.api);
  @override
  final String api;
  static NotificationType fromJson(Object? j) => _enumFrom(values, j);
}

// ============================================================================
// Helpers
// ============================================================================

DateTime _ts(Object? j) => DateTime.parse(j as String);
DateTime? _tsOrNull(Object? j) => j == null ? null : DateTime.parse(j as String);
double _num(Object? j) => (j as num).toDouble();
double? _numOrNull(Object? j) => j == null ? null : (j as num).toDouble();
Map<String, dynamic> _map(Object? j) => j as Map<String, dynamic>;
List<T> _list<T>(Object? j, T Function(Map<String, dynamic>) f) =>
    (j as List).map((e) => f(e as Map<String, dynamic>)).toList();

// ============================================================================
// Shared building blocks
// ============================================================================

class ZoneRef {
  final String id, code, name;
  final String? locationDescription;
  ZoneRef({required this.id, required this.code, required this.name, this.locationDescription});
  factory ZoneRef.fromJson(Map<String, dynamic> j) => ZoneRef(
      id: j['id'], code: j['code'], name: j['name'], locationDescription: j['locationDescription']);
}

class EquipmentRef {
  final String id, code, name;
  final EquipmentType type;
  EquipmentRef({required this.id, required this.code, required this.name, required this.type});
  factory EquipmentRef.fromJson(Map<String, dynamic> j) => EquipmentRef(
      id: j['id'], code: j['code'], name: j['name'], type: EquipmentType.fromJson(j['type']));
}

class UserRef {
  final String id, fullName;
  UserRef({required this.id, required this.fullName});
  factory UserRef.fromJson(Map<String, dynamic> j) => UserRef(id: j['id'], fullName: j['fullName']);
}

class AlertRef {
  final String id, alertNo;
  final AlertType type;
  final AlertSeverity severity;
  final AlertStatus status;
  AlertRef({required this.id, required this.alertNo, required this.type, required this.severity, required this.status});
  factory AlertRef.fromJson(Map<String, dynamic> j) => AlertRef(
      id: j['id'],
      alertNo: j['alertNo'],
      type: AlertType.fromJson(j['type']),
      severity: AlertSeverity.fromJson(j['severity']),
      status: AlertStatus.fromJson(j['status']));
}

class Paged<T> {
  final List<T> items;
  final int page, pageSize, total;
  Paged({required this.items, required this.page, required this.pageSize, required this.total});
  factory Paged.fromJson(Map<String, dynamic> j, T Function(Map<String, dynamic>) item) => Paged(
      items: _list(j['items'], item), page: j['page'], pageSize: j['pageSize'], total: j['total']);
}

/// Every error. Branch on [code], never on [title].
class ProblemDetails {
  final int status;
  final String title, code;
  final Map<String, List<String>> errors;
  ProblemDetails({required this.status, required this.title, required this.code, this.errors = const {}});
  factory ProblemDetails.fromJson(Map<String, dynamic> j) => ProblemDetails(
      status: j['status'],
      title: j['title'] ?? '',
      code: j['code'] ?? 'UNKNOWN',
      errors: (j['errors'] as Map<String, dynamic>? ?? {})
          .map((k, v) => MapEntry(k, (v as List).cast<String>())));
}

// ============================================================================
// Auth [LIVE]
// ============================================================================

class LoginRequest {
  final String email, password;
  LoginRequest(this.email, this.password);
  Map<String, dynamic> toJson() => {'email': email, 'password': password};
}

class LogoutRequest {
  final String refreshToken;
  final String? deviceToken; // [DAY 4] FCM token to unregister
  LogoutRequest(this.refreshToken, {this.deviceToken});
  Map<String, dynamic> toJson() =>
      {'refreshToken': refreshToken, if (deviceToken != null) 'deviceToken': deviceToken};
}

class Me {
  final String id, firstName, lastName, fullName, email;
  final String? employeeNo, phone;
  final UserRole role;
  final List<String> facilityIds;
  Me({required this.id, this.employeeNo, required this.firstName, required this.lastName, required this.fullName,
      required this.email, this.phone, required this.role, required this.facilityIds});
  factory Me.fromJson(Map<String, dynamic> j) => Me(
      id: j['id'],
      employeeNo: j['employeeNo'],
      firstName: j['firstName'],
      lastName: j['lastName'],
      fullName: j['fullName'],
      email: j['email'],
      phone: j['phone'],
      role: UserRole.fromJson(j['role']),
      facilityIds: (j['facilityIds'] as List).cast<String>());
}

class TokenResponse {
  final String accessToken, refreshToken;
  final DateTime accessTokenExpiresAt, refreshTokenExpiresAt;
  final Me user;
  TokenResponse({required this.accessToken, required this.accessTokenExpiresAt, required this.refreshToken,
      required this.refreshTokenExpiresAt, required this.user});
  factory TokenResponse.fromJson(Map<String, dynamic> j) => TokenResponse(
      accessToken: j['accessToken'],
      accessTokenExpiresAt: _ts(j['accessTokenExpiresAt']),
      refreshToken: j['refreshToken'],
      refreshTokenExpiresAt: _ts(j['refreshTokenExpiresAt']),
      user: Me.fromJson(_map(j['user'])));
}

// ============================================================================
// Equipment [LIVE]
// ============================================================================

class TankSpec {
  final double capacityLiters, heightCm, sensorOffsetCm;
  TankSpec({required this.capacityLiters, required this.heightCm, required this.sensorOffsetCm});
  factory TankSpec.fromJson(Map<String, dynamic> j) => TankSpec(
      capacityLiters: _num(j['capacityLiters']), heightCm: _num(j['heightCm']), sensorOffsetCm: _num(j['sensorOffsetCm']));
}

class Equipment {
  final String id, facilityId, code, name, qrPayload;
  final EquipmentType type;
  final ZoneRef? zone;
  final String? brand, model, serialNo, locationDescription, installedAt, notes;
  final TankSpec? tank;
  final double? pumpRunningAmps; // from "pump": {"runningAmps": …}
  final DateTime createdAt, updatedAt;
  Equipment({required this.id, required this.facilityId, required this.code, required this.name,
      required this.type, this.zone, this.brand, this.model, this.serialNo, this.locationDescription, this.tank,
      this.pumpRunningAmps, this.installedAt, this.notes, required this.qrPayload, required this.createdAt,
      required this.updatedAt});
  factory Equipment.fromJson(Map<String, dynamic> j) => Equipment(
      id: j['id'],
      facilityId: j['facilityId'],
      code: j['code'],
      name: j['name'],
      type: EquipmentType.fromJson(j['type']),
      zone: j['zone'] == null ? null : ZoneRef.fromJson(_map(j['zone'])),
      brand: j['brand'],
      model: j['model'],
      serialNo: j['serialNo'],
      locationDescription: j['locationDescription'],
      tank: j['tank'] == null ? null : TankSpec.fromJson(_map(j['tank'])),
      pumpRunningAmps: j['pump'] == null ? null : _num(_map(j['pump'])['runningAmps']),
      installedAt: j['installedAt'],
      notes: j['notes'],
      qrPayload: j['qrPayload'],
      createdAt: _ts(j['createdAt']),
      updatedAt: _ts(j['updatedAt']));
}

// ============================================================================
// Readings [DAY 2]
// ============================================================================

/// value/unit by channelType: FLOW L/min (+liters), TANK_LEVEL % (+volumeLiters),
/// PUMP_CURRENT A (+pumpRunning), WATER_CONTACT 1 wet / 0 dry.
class Reading {
  final String channelId, channelKey, unit;
  final ChannelType channelType;
  final String? zoneId, equipmentId;
  final DateTime deviceTs;
  final double value;
  final double? liters, volumeLiters;
  final bool? pumpRunning;
  final bool stale;
  Reading({required this.channelId, required this.channelKey, required this.channelType, this.zoneId,
      this.equipmentId, required this.deviceTs, required this.value, required this.unit, this.liters,
      this.volumeLiters, this.pumpRunning, required this.stale});
  bool get isWet => channelType == ChannelType.waterContact && value >= 1;
  factory Reading.fromJson(Map<String, dynamic> j) => Reading(
      channelId: j['channelId'],
      channelKey: j['channelKey'],
      channelType: ChannelType.fromJson(j['channelType']),
      zoneId: j['zoneId'],
      equipmentId: j['equipmentId'],
      deviceTs: _ts(j['deviceTs']),
      value: _num(j['value']),
      unit: j['unit'],
      liters: _numOrNull(j['liters']),
      volumeLiters: _numOrNull(j['volumeLiters']),
      pumpRunning: j['pumpRunning'],
      stale: j['stale']);
}

class LatestReadings {
  final List<Reading> readings;
  final DateTime asOf;
  LatestReadings({required this.readings, required this.asOf});
  factory LatestReadings.fromJson(Map<String, dynamic> j) =>
      LatestReadings(readings: _list(j['readings'], Reading.fromJson), asOf: _ts(j['asOf']));
}

class FlowPoint {
  final DateTime t;
  final double liters, avgFlowLpm, maxFlowLpm;
  FlowPoint({required this.t, required this.liters, required this.avgFlowLpm, required this.maxFlowLpm});
  factory FlowPoint.fromJson(Map<String, dynamic> j) => FlowPoint(
      t: _ts(j['t']), liters: _num(j['liters']), avgFlowLpm: _num(j['avgFlowLpm']), maxFlowLpm: _num(j['maxFlowLpm']));
}

class FlowSeries {
  final String zoneId, bucket;
  final DateTime from, to;
  final List<FlowPoint> points;
  FlowSeries({required this.zoneId, required this.from, required this.to, required this.bucket, required this.points});
  factory FlowSeries.fromJson(Map<String, dynamic> j) => FlowSeries(
      zoneId: j['zoneId'], from: _ts(j['from']), to: _ts(j['to']), bucket: j['bucket'],
      points: _list(j['points'], FlowPoint.fromJson));
}

// ============================================================================
// Work orders [DAY 4]
// ============================================================================

class Photo {
  final String id, url, mimeType;
  final int sizeBytes;
  Photo({required this.id, required this.url, required this.mimeType, required this.sizeBytes});
  factory Photo.fromJson(Map<String, dynamic> j) =>
      Photo(id: j['id'], url: j['url'], mimeType: j['mimeType'], sizeBytes: j['sizeBytes']);
}

class WorkOrderUpdate {
  final String id, finding;
  final UserRef technician;
  final bool problemFound;
  final ZoneRef? confirmedZone;
  final EquipmentRef? confirmedEquipment;
  final String? confirmedLocationText, actionTaken;
  final List<Photo> photos;
  final DateTime createdAt;
  WorkOrderUpdate({required this.id, required this.technician, required this.problemFound, required this.finding,
      this.confirmedZone, this.confirmedEquipment, this.confirmedLocationText, this.actionTaken,
      required this.photos, required this.createdAt});
  factory WorkOrderUpdate.fromJson(Map<String, dynamic> j) => WorkOrderUpdate(
      id: j['id'],
      technician: UserRef.fromJson(_map(j['technician'])),
      problemFound: j['problemFound'],
      finding: j['finding'],
      confirmedZone: j['confirmedZone'] == null ? null : ZoneRef.fromJson(_map(j['confirmedZone'])),
      confirmedEquipment:
          j['confirmedEquipment'] == null ? null : EquipmentRef.fromJson(_map(j['confirmedEquipment'])),
      confirmedLocationText: j['confirmedLocationText'],
      actionTaken: j['actionTaken'],
      photos: _list(j['photos'], Photo.fromJson),
      createdAt: _ts(j['createdAt']));
}

class WorkOrderEvent {
  final int id;
  final WorkOrderEventType type;
  final WorkOrderStatus? fromStatus, toStatus;
  final UserRef actor;
  final String? note;
  final DateTime occurredAt;
  WorkOrderEvent({required this.id, required this.type, this.fromStatus, this.toStatus, required this.actor,
      this.note, required this.occurredAt});
  factory WorkOrderEvent.fromJson(Map<String, dynamic> j) => WorkOrderEvent(
      id: j['id'],
      type: WorkOrderEventType.fromJson(j['type']),
      fromStatus: WorkOrderStatus.fromJsonOrNull(j['fromStatus']),
      toStatus: WorkOrderStatus.fromJsonOrNull(j['toStatus']),
      actor: UserRef.fromJson(_map(j['actor'])),
      note: j['note'],
      occurredAt: _ts(j['occurredAt']));
}

class WorkOrderSummary {
  final String id, woNo, title;
  final WorkOrderType type;
  final WorkOrderPriority priority;
  final WorkOrderStatus status;
  final ZoneRef? zone;
  final EquipmentRef? equipment;
  final AlertRef? alert;
  final UserRef? assignedTo;
  final String? targetDate;
  final DateTime createdAt, updatedAt;
  WorkOrderSummary({required this.id, required this.woNo, required this.type, required this.title,
      required this.priority, required this.status, this.zone, this.equipment, this.alert, this.assignedTo,
      this.targetDate, required this.createdAt, required this.updatedAt});
  factory WorkOrderSummary.fromJson(Map<String, dynamic> j) => WorkOrderSummary(
      id: j['id'],
      woNo: j['woNo'],
      type: WorkOrderType.fromJson(j['type']),
      title: j['title'],
      priority: WorkOrderPriority.fromJson(j['priority']),
      status: WorkOrderStatus.fromJson(j['status']),
      zone: j['zone'] == null ? null : ZoneRef.fromJson(_map(j['zone'])),
      equipment: j['equipment'] == null ? null : EquipmentRef.fromJson(_map(j['equipment'])),
      alert: j['alert'] == null ? null : AlertRef.fromJson(_map(j['alert'])),
      assignedTo: j['assignedTo'] == null ? null : UserRef.fromJson(_map(j['assignedTo'])),
      targetDate: j['targetDate'],
      createdAt: _ts(j['createdAt']),
      updatedAt: _ts(j['updatedAt']));
}

class WorkOrder {
  final WorkOrderSummary summary;
  final String? instructions, cancelReason;
  final UserRef createdBy;
  final UserRef? verifiedBy;
  final DateTime? assignedAt, submittedAt, verifiedAt, closedAt;
  final WorkOrderUpdate? latestUpdate;
  final List<WorkOrderUpdate> updates;
  final List<WorkOrderEvent> timeline;
  final Set<WorkOrderAction> allowedActions;
  WorkOrder({required this.summary, this.instructions, required this.createdBy, this.assignedAt, this.submittedAt,
      this.verifiedBy, this.verifiedAt, this.closedAt, this.cancelReason, this.latestUpdate, required this.updates,
      required this.timeline, required this.allowedActions});
  bool can(WorkOrderAction a) => allowedActions.contains(a);
  factory WorkOrder.fromJson(Map<String, dynamic> j) => WorkOrder(
      summary: WorkOrderSummary.fromJson(j),
      instructions: j['instructions'],
      createdBy: UserRef.fromJson(_map(j['createdBy'])),
      assignedAt: _tsOrNull(j['assignedAt']),
      submittedAt: _tsOrNull(j['submittedAt']),
      verifiedBy: j['verifiedBy'] == null ? null : UserRef.fromJson(_map(j['verifiedBy'])),
      verifiedAt: _tsOrNull(j['verifiedAt']),
      closedAt: _tsOrNull(j['closedAt']),
      cancelReason: j['cancelReason'],
      latestUpdate: j['latestUpdate'] == null ? null : WorkOrderUpdate.fromJson(_map(j['latestUpdate'])),
      updates: _list(j['updates'], WorkOrderUpdate.fromJson),
      timeline: _list(j['timeline'], WorkOrderEvent.fromJson),
      allowedActions: (j['allowedActions'] as List).map(WorkOrderAction.fromJson).toSet());
}

/// POST /api/work-orders/{id}/status
class ChangeStatusRequest {
  final WorkOrderStatus status; // inspecting or repairing only
  final String? note;
  ChangeStatusRequest(this.status, {this.note})
      : assert(status == WorkOrderStatus.inspecting || status == WorkOrderStatus.repairing);
  Map<String, dynamic> toJson() => {'status': status.api, if (note != null) 'note': note};
}

/// Text fields of the multipart POST /api/work-orders/{id}/updates.
/// Add photos as repeated "photos" file parts (0..5, JPEG/PNG, <= 5 MB) and send
/// an Idempotency-Key header (one uuid per form, reused on retry).
class WorkOrderUpdateFields {
  final bool problemFound;
  final String finding;
  final String? confirmedZoneId, confirmedEquipmentId, confirmedLocationText, actionTaken;
  WorkOrderUpdateFields({required this.problemFound, required this.finding, this.confirmedZoneId,
      this.confirmedEquipmentId, this.confirmedLocationText, this.actionTaken});
  Map<String, String> toFields() => {
        'problemFound': problemFound.toString(),
        'finding': finding,
        if (confirmedZoneId != null) 'confirmedZoneId': confirmedZoneId!,
        if (confirmedEquipmentId != null) 'confirmedEquipmentId': confirmedEquipmentId!,
        if (confirmedLocationText != null) 'confirmedLocationText': confirmedLocationText!,
        if (actionTaken != null) 'actionTaken': actionTaken!,
      };
}

// ============================================================================
// Notifications [DAY 4]
// ============================================================================

class AppNotification {
  final String id, title;
  final NotificationType type;
  final String? body, workOrderId, alertId;
  final DateTime createdAt;
  final DateTime? readAt;
  AppNotification({required this.id, required this.type, required this.title, this.body, this.workOrderId,
      this.alertId, required this.createdAt, this.readAt});
  bool get isUnread => readAt == null;
  factory AppNotification.fromJson(Map<String, dynamic> j) => AppNotification(
      id: j['id'],
      type: NotificationType.fromJson(j['type']),
      title: j['title'],
      body: j['body'],
      workOrderId: j['workOrderId'],
      alertId: j['alertId'],
      createdAt: _ts(j['createdAt']),
      readAt: _tsOrNull(j['readAt']));

  /// From an FCM data message (all values are strings).
  static ({NotificationType type, String notificationId, String? workOrderId, String? alertId}) pushData(
          Map<String, dynamic> data) =>
      (
        type: NotificationType.fromJson(data['type']),
        notificationId: data['notificationId'] as String,
        workOrderId: data['workOrderId'] as String?,
        alertId: data['alertId'] as String?,
      );
}

class NotificationList {
  final Paged<AppNotification> page;
  final int unreadCount;
  NotificationList({required this.page, required this.unreadCount});
  factory NotificationList.fromJson(Map<String, dynamic> j) =>
      NotificationList(page: Paged.fromJson(j, AppNotification.fromJson), unreadCount: j['unreadCount']);
}

class RegisterDeviceTokenRequest {
  final String token;
  final DevicePlatform platform;
  RegisterDeviceTokenRequest(this.token, this.platform);
  Map<String, dynamic> toJson() => {'token': token, 'platform': platform.api};
}
