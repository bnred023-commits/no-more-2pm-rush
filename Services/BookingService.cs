using System.Data;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using NoMore2PmRush.Data;
using NoMore2PmRush.Models;

namespace NoMore2PmRush.Services;

public sealed record ServiceOutcome<T>(bool Success, string Message, T? Data = default, int StatusCode = 200);

/// <summary>
/// Core factory clubhouse booking rules:
/// - Real-time booking up to 2 days ahead (Today, +1, +2) with no 2 PM form cutoff
/// - Serializable DB transaction preventing overbooking under simultaneous clicks
/// - Automatic 30-minute No-Show seat release + Admin door Check-in & Walk-in registration
/// - Employee self-cancellation and Admin room/closure controls
/// </summary>
public sealed class BookingService
{
    private static readonly SemaphoreSlim BookingGate = new(1, 1);

    private readonly BookingDbContext _db;
    private readonly ClockService _clock;

    public BookingService(BookingDbContext db, ClockService clock)
    {
        _db = db;
        _clock = clock;
    }

    /// <summary>
    /// Automatically marks unclaimed Confirmed bookings as NoShow once 30 minutes
    /// have elapsed past the session start time, immediately freeing seats for walk-ins.
    /// </summary>
    public async Task<int> ReleaseExpiredNoShowsAsync(CancellationToken ct = default)
    {
        var now = _clock.Now;
        var settings = await _db.Settings.AsNoTracking().FirstAsync(ct);
        var grace = TimeSpan.FromMinutes(settings.CheckInGraceMinutes);

        var candidates = await _db.Bookings
            .Include(b => b.TimeSlot)
            .Where(b => b.Status == BookingStatus.Confirmed)
            .ToListAsync(ct);

        var released = 0;
        foreach (var booking in candidates)
        {
            if (booking.TimeSlot is null) continue;
            if (!TryParseSessionDateTime(booking.BookingDate, booking.TimeSlot.StartTime, out var sessionStart))
                continue;

            if (now >= sessionStart.Add(grace))
            {
                booking.Status = BookingStatus.NoShow;
                booking.ReleasedAt = now;
                booking.Note = $"Auto-released after {settings.CheckInGraceMinutes}-min check-in window";
                released++;
            }
        }

        if (released > 0)
        {
            await _db.SaveChangesAsync(ct);
        }

        return released;
    }

    public async Task<object> GetAvailabilityAsync(string bookingDate, int? currentUserId, CancellationToken ct = default)
    {
        await ReleaseExpiredNoShowsAsync(ct);

        var now = _clock.Now;
        var settings = await _db.Settings.AsNoTracking().FirstAsync(ct);
        var facilities = await _db.Facilities
            .Include(f => f.TimeSlots)
            .OrderBy(f => f.Id)
            .AsNoTracking()
            .ToListAsync(ct);

        var closures = await _db.Closures
            .Where(c => c.ClosedDate == bookingDate)
            .AsNoTracking()
            .ToDictionaryAsync(c => c.FacilityId, c => c.Reason, ct);

        var activeBookings = await _db.Bookings
            .Where(b => b.BookingDate == bookingDate &&
                        (b.Status == BookingStatus.Confirmed ||
                         b.Status == BookingStatus.CheckedIn ||
                         b.Status == BookingStatus.WalkIn))
            .AsNoTracking()
            .ToListAsync(ct);

        var dateAllowed = IsDateWithinWindow(bookingDate, now.Date, settings.AdvanceBookingDays);

        var items = facilities.Select(f =>
        {
            var closedByDate = closures.TryGetValue(f.Id, out var closureReason);
            var facilityOpen = f.IsOpen && !closedByDate;

            return new
            {
                f.Id,
                f.Name,
                f.Description,
                f.MaxCapacity,
                IsOpen = facilityOpen,
                ClosureReason = !f.IsOpen ? "Temporarily closed by Admin" : closureReason,
                Slots = f.TimeSlots.OrderBy(s => s.StartTime).Select(s =>
                {
                    var slotBookings = activeBookings.Where(b => b.TimeSlotId == s.Id).ToList();
                    var bookedCount = slotBookings.Count;
                    var remaining = Math.Max(0, f.MaxCapacity - bookedCount);
                    var myBooking = currentUserId.HasValue
                        ? slotBookings.FirstOrDefault(b => b.UserId == currentUserId.Value)
                        : null;

                    var startOk = TryParseSessionDateTime(bookingDate, s.StartTime, out var sessionStart);
                    var endOk = TryParseSessionDateTime(bookingDate, s.EndTime, out var sessionEnd);
                    var graceDeadline = startOk ? sessionStart.AddMinutes(settings.CheckInGraceMinutes) : DateTime.MaxValue;
                    var isWalkInPhase = startOk && endOk && now >= graceDeadline && now < sessionEnd;
                    var isEnded = endOk && now >= sessionEnd;

                    return new
                    {
                        s.Id,
                        s.Label,
                        s.StartTime,
                        s.EndTime,
                        BookedCount = bookedCount,
                        RemainingSeats = remaining,
                        MaxCapacity = f.MaxCapacity,
                        IsWalkInPhase = isWalkInPhase,
                        IsEnded = isEnded,
                        CanBook = dateAllowed && facilityOpen && !isEnded && remaining > 0 && myBooking is null,
                        MyBookingId = myBooking?.Id,
                        MyBookingStatus = myBooking?.Status.ToString()
                    };
                })
            };
        });

        return new
        {
            bookingDate,
            serverNow = now.ToString("yyyy-MM-dd HH:mm:ss"),
            advanceBookingDays = settings.AdvanceBookingDays,
            checkInGraceMinutes = settings.CheckInGraceMinutes,
            dateAllowed,
            facilities = items
        };
    }

    public async Task<ServiceOutcome<Booking>> BookSeatAsync(AppUser user, CreateBookingRequest req, CancellationToken ct = default)
    {
        var now = _clock.Now;
        var settings = await _db.Settings.AsNoTracking().FirstAsync(ct);

        if (!IsDateWithinWindow(req.BookingDate, now.Date, settings.AdvanceBookingDays))
        {
            return new(false, $"Bookings are open up to {settings.AdvanceBookingDays} days ahead (today through {now.Date.AddDays(settings.AdvanceBookingDays):yyyy-MM-dd}).", null, 400);
        }

        await BookingGate.WaitAsync(ct);
        try
        {
            await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);

            await ReleaseExpiredNoShowsAsync(ct);

            var facility = await _db.Facilities.FirstOrDefaultAsync(f => f.Id == req.FacilityId, ct);
            if (facility is null) return new(false, "Facility not found.", null, 404);
            if (!facility.IsOpen) return new(false, $"{facility.Name} is currently closed by Admin.", null, 409);

            var closure = await _db.Closures.FirstOrDefaultAsync(c => c.FacilityId == req.FacilityId && c.ClosedDate == req.BookingDate, ct);
            if (closure is not null)
                return new(false, $"{facility.Name} is closed on {req.BookingDate}: {closure.Reason}", null, 409);

            var slot = await _db.TimeSlots.FirstOrDefaultAsync(s => s.Id == req.TimeSlotId && s.FacilityId == req.FacilityId, ct);
            if (slot is null) return new(false, "Time slot not found.", null, 404);

            if (TryParseSessionDateTime(req.BookingDate, slot.EndTime, out var sessionEnd) && now >= sessionEnd)
                return new(false, "This session has already ended.", null, 409);

            var alreadyBooked = await _db.Bookings.AnyAsync(b =>
                b.UserId == user.Id &&
                b.TimeSlotId == req.TimeSlotId &&
                b.BookingDate == req.BookingDate &&
                (b.Status == BookingStatus.Confirmed || b.Status == BookingStatus.CheckedIn || b.Status == BookingStatus.WalkIn), ct);

            if (alreadyBooked)
                return new(false, "You already hold a seat in this session.", null, 409);

            var activeCount = await _db.Bookings.CountAsync(b =>
                b.TimeSlotId == req.TimeSlotId &&
                b.BookingDate == req.BookingDate &&
                (b.Status == BookingStatus.Confirmed || b.Status == BookingStatus.CheckedIn || b.Status == BookingStatus.WalkIn), ct);

            if (activeCount >= facility.MaxCapacity)
                return new(false, $"Slot full ({activeCount}/{facility.MaxCapacity}). No overbooking allowed.", null, 409);

            var booking = new Booking
            {
                FacilityId = facility.Id,
                TimeSlotId = slot.Id,
                UserId = user.Id,
                BookingDate = req.BookingDate,
                EmployeeCode = user.EmployeeCode,
                EmployeeName = user.DisplayName,
                Status = BookingStatus.Confirmed,
                CreatedAt = now
            };

            _db.Bookings.Add(booking);
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            return new(true, $"Confirmed! Seat #{activeCount + 1}/{facility.MaxCapacity} in {facility.Name} ({slot.StartTime}-{slot.EndTime}).", booking, 201);
        }
        finally
        {
            BookingGate.Release();
        }
    }

    public async Task<ServiceOutcome<Booking>> CancelBookingAsync(AppUser actor, int bookingId, CancellationToken ct = default)
    {
        var booking = await _db.Bookings.FirstOrDefaultAsync(b => b.Id == bookingId, ct);
        if (booking is null) return new(false, "Booking not found.", null, 404);

        if (actor.Role != UserRole.Admin && booking.UserId != actor.Id)
            return new(false, "You can only cancel your own booking.", null, 403);

        if (booking.Status != BookingStatus.Confirmed)
            return new(false, $"Cannot cancel a booking with status '{booking.Status}'.", null, 409);

        booking.Status = BookingStatus.Cancelled;
        booking.ReleasedAt = _clock.Now;
        booking.Note = actor.Role == UserRole.Admin && booking.UserId != actor.Id
            ? $"Cancelled by Admin ({actor.DisplayName})"
            : "Self-cancelled by employee";

        await _db.SaveChangesAsync(ct);
        return new(true, "Booking cancelled and seat returned to live availability.", booking, 200);
    }

    public async Task<ServiceOutcome<Booking>> CheckInAsync(int bookingId, CancellationToken ct = default)
    {
        await ReleaseExpiredNoShowsAsync(ct);

        var booking = await _db.Bookings.FirstOrDefaultAsync(b => b.Id == bookingId, ct);
        if (booking is null) return new(false, "Booking not found.", null, 404);

        if (booking.Status == BookingStatus.NoShow)
            return new(false, "Seat was already released as No-Show after the 30-min check-in window. Register as Walk-in if seats remain.", null, 409);

        if (booking.Status != BookingStatus.Confirmed)
            return new(false, $"Cannot check in booking with status '{booking.Status}'.", null, 409);

        booking.Status = BookingStatus.CheckedIn;
        booking.CheckedInAt = _clock.Now;
        await _db.SaveChangesAsync(ct);

        return new(true, $"{booking.EmployeeName} checked in.", booking, 200);
    }

    public async Task<ServiceOutcome<Booking>> RegisterWalkInAsync(WalkInRequest req, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(req.EmployeeCode) || string.IsNullOrWhiteSpace(req.EmployeeName))
            return new(false, "Employee code and name are required for walk-in registration.", null, 400);

        var now = _clock.Now;

        await BookingGate.WaitAsync(ct);
        try
        {
            await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);

            await ReleaseExpiredNoShowsAsync(ct);

            var facility = await _db.Facilities.FirstOrDefaultAsync(f => f.Id == req.FacilityId, ct);
            if (facility is null) return new(false, "Facility not found.", null, 404);
            if (!facility.IsOpen) return new(false, $"{facility.Name} is closed.", null, 409);

            var slot = await _db.TimeSlots.FirstOrDefaultAsync(s => s.Id == req.TimeSlotId && s.FacilityId == req.FacilityId, ct);
            if (slot is null) return new(false, "Time slot not found.", null, 404);

            var activeCount = await _db.Bookings.CountAsync(b =>
                b.TimeSlotId == req.TimeSlotId &&
                b.BookingDate == req.BookingDate &&
                (b.Status == BookingStatus.Confirmed || b.Status == BookingStatus.CheckedIn || b.Status == BookingStatus.WalkIn), ct);

            if (activeCount >= facility.MaxCapacity)
                return new(false, $"No open seats left ({activeCount}/{facility.MaxCapacity}).", null, 409);

            var walkIn = new Booking
            {
                FacilityId = facility.Id,
                TimeSlotId = slot.Id,
                BookingDate = req.BookingDate,
                EmployeeCode = req.EmployeeCode.Trim().ToUpperInvariant(),
                EmployeeName = req.EmployeeName.Trim(),
                Status = BookingStatus.WalkIn,
                CreatedAt = now,
                CheckedInAt = now,
                Note = "Registered at door (Walk-in)"
            };

            _db.Bookings.Add(walkIn);
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            return new(true, $"Walk-in registered ({activeCount + 1}/{facility.MaxCapacity}) for {walkIn.EmployeeName}.", walkIn, 201);
        }
        finally
        {
            BookingGate.Release();
        }
    }

    private static bool IsDateWithinWindow(string bookingDate, DateTime today, int advanceDays)
    {
        if (!DateTime.TryParseExact(bookingDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            return false;

        return parsed.Date >= today && parsed.Date <= today.AddDays(advanceDays);
    }

    private static bool TryParseSessionDateTime(string yyyyMmDd, string hhMm, out DateTime result)
    {
        return DateTime.TryParseExact(
            $"{yyyyMmDd} {hhMm}",
            "yyyy-MM-dd HH:mm",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out result);
    }
}
