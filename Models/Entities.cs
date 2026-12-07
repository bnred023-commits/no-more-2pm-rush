namespace NoMore2PmRush.Models;

public enum UserRole
{
    Employee = 0,
    Admin = 1
}

public enum BookingStatus
{
    Confirmed = 0,
    CheckedIn = 1,
    WalkIn = 2,
    Cancelled = 3,
    NoShow = 4
}

/// <summary>
/// Employee or Admin (Jimmy) authenticated via Microsoft Entra ID SSO or Local Demo mode.
/// </summary>
public sealed class AppUser
{
    public int Id { get; set; }
    public string EmployeeCode { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public UserRole Role { get; set; } = UserRole.Employee;
    public string? MicrosoftObjectId { get; set; }
}

/// <summary>
/// Shared factory clubhouse space (adapted from original clubhouse_detail table).
/// </summary>
public sealed class Facility
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public int MaxCapacity { get; set; } = 10;
    public bool IsOpen { get; set; } = true;
    public List<TimeSlot> TimeSlots { get; set; } = [];
}

/// <summary>
/// Daily session window for a facility (e.g., 06:00-07:30, 12:00-13:30, 17:30-19:00).
/// </summary>
public sealed class TimeSlot
{
    public int Id { get; set; }
    public int FacilityId { get; set; }
    public Facility? Facility { get; set; }
    public string Label { get; set; } = string.Empty;
    public string StartTime { get; set; } = "06:00"; // HH:mm (24h Asia/Bangkok)
    public string EndTime { get; set; } = "07:30";
}

/// <summary>
/// Scheduled date closure for maintenance or holidays (adapted from clubhouse_closedate).
/// </summary>
public sealed class FacilityClosure
{
    public int Id { get; set; }
    public int FacilityId { get; set; }
    public Facility? Facility { get; set; }
    public string ClosedDate { get; set; } = string.Empty; // yyyy-MM-dd
    public string Reason { get; set; } = string.Empty;
}

/// <summary>
/// Individual seat reservation or walk-in record (adapted from booking + delete_record).
/// </summary>
public sealed class Booking
{
    public int Id { get; set; }
    public int FacilityId { get; set; }
    public Facility? Facility { get; set; }
    public int TimeSlotId { get; set; }
    public TimeSlot? TimeSlot { get; set; }
    public int? UserId { get; set; }
    public AppUser? User { get; set; }

    public string BookingDate { get; set; } = string.Empty; // yyyy-MM-dd
    public string EmployeeCode { get; set; } = string.Empty;
    public string EmployeeName { get; set; } = string.Empty;
    public BookingStatus Status { get; set; } = BookingStatus.Confirmed;

    public DateTime CreatedAt { get; set; }
    public DateTime? CheckedInAt { get; set; }
    public DateTime? ReleasedAt { get; set; }
    public string? Note { get; set; }
}

/// <summary>
/// Configurable booking policies (adapted from setting table).
/// </summary>
public sealed class BookingSettings
{
    public int Id { get; set; } = 1;
    public int AdvanceBookingDays { get; set; } = 2; // Today, Tomorrow, Day +2
    public int CheckInGraceMinutes { get; set; } = 30; // Unclaimed bookings auto-release at +30 min
}

// API DTOs
public sealed record DemoLoginRequest(string EmployeeCode, string Password);
public sealed record CreateBookingRequest(int FacilityId, int TimeSlotId, string BookingDate);
public sealed record WalkInRequest(int FacilityId, int TimeSlotId, string BookingDate, string EmployeeCode, string EmployeeName);
public sealed record UpdateFacilityRequest(bool IsOpen, int MaxCapacity);
public sealed record AddClosureRequest(int FacilityId, string ClosedDate, string Reason);
public sealed record ClockOverrideRequest(string? SimulatedTime);
