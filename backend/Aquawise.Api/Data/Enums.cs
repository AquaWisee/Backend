using System.Text;
using Npgsql;

namespace Aquawise.Api.Data;

// C# names are PascalCase. PostgreSQL labels and API JSON are UPPER_SNAKE
// (PRD §7.1): FacilityManager <-> 'FACILITY_MANAGER'. UpperSnakeNameTranslator
// maps them for Npgsql; JsonNamingPolicy.SnakeCaseUpper maps them for JSON.

public enum UserRole { Admin, FacilityManager, Supervisor, Technician }

public enum RecordStatus { Active, Inactive }

public enum EquipmentType { Pump, Tank, PipeSection, Fixture, Other }

public enum DeviceStatus { Online, Stale, Offline }

public enum ChannelType { Flow, TankLevel, PumpCurrent, WaterContact }

public enum ChannelHealth { Ok, Stale }

public enum TankState { Normal, Low, Critical }

public enum PumpStatus { Running, Stopped, Unknown }

// Declaration order matters: PostgreSQL orders enum values as declared (GREATEST, ORDER BY).
public enum AlertType
{
    ContinuousFlow, AfterHoursFlow, HighConsumption, LowTank, CriticalTank,
    PumpLongRun, PumpShortCycling, WaterDetected, DeviceOffline,
}

public enum AlertSeverity { Low, Medium, High }

public enum AlertStatus { Open, Acknowledged, InMaintenance, Resolved, Dismissed }

public enum RuleTarget { Zone, Equipment, Device }

public enum WorkOrderType { LeakInspection, EquipmentProblem, TankIssue, PumpIssue, SensorIssue, Other }

public enum WorkOrderPriority { Low, Medium, High }

public enum WorkOrderStatus { Reported, Assigned, Inspecting, Repairing, ForVerification, Completed, Cancelled }

public enum WorkOrderEventType
{
    Created, Assigned, Reassigned, StatusChanged, UpdateAdded, Submitted, Verified, Returned, Cancelled,
}

public enum FlowCondition { Low, Medium, High }

public enum TrialStatus { Running, Completed, Discarded }

public enum TestResult { Pass, Fail }

public enum ReportType { WaterConsumption, SuspectedLeak, TankLevel, SensorAccuracy, EstimatedCost, Maintenance }

public enum ReportFormat { Pdf, Csv }

public enum MediaKind { WorkOrderPhoto, ReportFile, QrSheet, AiSummaryPdf }

public enum DevicePlatform { Android, Ios, Web }

/// <summary>Maps C# PascalCase enum members to PostgreSQL UPPER_SNAKE labels.</summary>
public sealed class UpperSnakeNameTranslator : INpgsqlNameTranslator
{
    public static readonly UpperSnakeNameTranslator Instance = new();

    public string TranslateTypeName(string clrName) => ToSnake(clrName).ToLowerInvariant();

    public string TranslateMemberName(string clrName) => ToSnake(clrName).ToUpperInvariant();

    internal static string ToSnake(string name)
    {
        var sb = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (i > 0 && char.IsUpper(c) && !char.IsUpper(name[i - 1])) sb.Append('_');
            sb.Append(c);
        }
        return sb.ToString();
    }
}

public static class PgLabel
{
    /// <summary>The PostgreSQL label of an enum value, for raw SQL: AlertType.ContinuousFlow → "CONTINUOUS_FLOW".</summary>
    public static string Of<T>(T value) where T : struct, Enum =>
        UpperSnakeNameTranslator.Instance.TranslateMemberName(value.ToString());
}

public static class RoleNames
{
    public const string Admin = "ADMIN";
    public const string FacilityManager = "FACILITY_MANAGER";
    public const string Supervisor = "SUPERVISOR";
    public const string Technician = "TECHNICIAN";

    public static string Of(UserRole role) => role switch
    {
        UserRole.Admin => Admin,
        UserRole.FacilityManager => FacilityManager,
        UserRole.Supervisor => Supervisor,
        UserRole.Technician => Technician,
        _ => throw new ArgumentOutOfRangeException(nameof(role)),
    };
}
