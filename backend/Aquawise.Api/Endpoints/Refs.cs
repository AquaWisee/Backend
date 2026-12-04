using Aquawise.Api.Data;

namespace Aquawise.Api.Endpoints;

// Small embedded objects shared by many responses (docs/api-contract, "Shared references").
// Clients mirror them in contracts/aquawise-api.ts and contracts/aquawise_models.dart.

public sealed record ZoneRef(Guid Id, string Code, string Name, string? LocationDescription);

public sealed record EquipmentRef(Guid Id, string Code, string Name, EquipmentType Type);

public sealed record UserRef(Guid Id, string FullName);

/// <summary>TANK geometry. sensorOffsetCm = sensor face down to the full-water line.</summary>
public sealed record TankSpec(decimal CapacityLiters, decimal HeightCm, decimal SensorOffsetCm);

/// <summary>PUMP: current at or above runningAmps means RUNNING.</summary>
public sealed record PumpSpec(decimal RunningAmps);
