using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using NoMore2PmRush.Models;

namespace NoMore2PmRush.Data;

public sealed class BookingDbContext : DbContext
{
    public BookingDbContext(DbContextOptions<BookingDbContext> options) : base(options) { }

    public DbSet<AppUser> Users => Set<AppUser>();
    public DbSet<Facility> Facilities => Set<Facility>();
    public DbSet<TimeSlot> TimeSlots => Set<TimeSlot>();
    public DbSet<FacilityClosure> Closures => Set<FacilityClosure>();
    public DbSet<Booking> Bookings => Set<Booking>();
    public DbSet<BookingSettings> Settings => Set<BookingSettings>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AppUser>(e =>
        {
            e.HasIndex(u => u.EmployeeCode).IsUnique();
            e.HasIndex(u => u.Email).IsUnique();
        });

        modelBuilder.Entity<FacilityClosure>(e =>
        {
            e.HasIndex(c => new { c.FacilityId, c.ClosedDate }).IsUnique();
        });

        modelBuilder.Entity<Booking>(e =>
        {
            e.HasIndex(b => new { b.FacilityId, b.TimeSlotId, b.BookingDate, b.Status });
        });
    }

    /// <summary>
    /// Creates the SQLite demo database on first launch and seeds the 3 factory
    /// clubhouse facilities (Fitness, Badminton, Japanese Restaurant), time slots,
    /// and demo accounts (Admin Jimmy + sample employees).
    /// </summary>
    public static void InitializeAndSeed(BookingDbContext db, DateTime bangkokNow)
    {
        db.Database.EnsureCreated();

        if (!db.Settings.Any())
        {
            db.Settings.Add(new BookingSettings
            {
                Id = 1,
                AdvanceBookingDays = 2,
                CheckInGraceMinutes = 30
            });
            db.SaveChanges();
        }

        if (!db.Users.Any())
        {
            var hasher = new PasswordHasher<AppUser>();
            var users = new[]
            {
                new AppUser { EmployeeCode = "ADMIN01", DisplayName = "Jimmy (Admin)", Email = "jimmy@factory.local", Role = UserRole.Admin },
                new AppUser { EmployeeCode = "EMP101",  DisplayName = "Somchai K.",    Email = "somchai@factory.local", Role = UserRole.Employee },
                new AppUser { EmployeeCode = "EMP102",  DisplayName = "Suda P.",       Email = "suda@factory.local", Role = UserRole.Employee },
                new AppUser { EmployeeCode = "EMP103",  DisplayName = "Anan T.",       Email = "anan@factory.local", Role = UserRole.Employee },
            };

            foreach (var u in users)
            {
                u.PasswordHash = hasher.HashPassword(u, "demo1234");
            }

            db.Users.AddRange(users);
            db.SaveChanges();
        }

        if (!db.Facilities.Any())
        {
            var fitness = new Facility
            {
                Name = "Fitness",
                Description = "On-site gym & cardio room (first-come, 30-min check-in window).",
                MaxCapacity = 10,
                IsOpen = true,
                TimeSlots =
                [
                    new TimeSlot { Label = "Morning", StartTime = "06:00", EndTime = "07:30" },
                    new TimeSlot { Label = "Evening", StartTime = "17:30", EndTime = "19:00" },
                ]
            };

            var badminton = new Facility
            {
                Name = "Badminton",
                Description = "Indoor badminton courts (2 courts, 4 players per court).",
                MaxCapacity = 8,
                IsOpen = true,
                TimeSlots =
                [
                    new TimeSlot { Label = "Morning", StartTime = "06:00", EndTime = "07:30" },
                    new TimeSlot { Label = "Evening", StartTime = "17:30", EndTime = "19:00" },
                ]
            };

            var japaneseRest = new Facility
            {
                Name = "Japanese Restaurant",
                Description = "Factory clubhouse Japanese dining room.",
                MaxCapacity = 12,
                IsOpen = true,
                TimeSlots =
                [
                    new TimeSlot { Label = "Lunch",  StartTime = "11:30", EndTime = "13:00" },
                    new TimeSlot { Label = "Dinner", StartTime = "17:30", EndTime = "19:00" },
                ]
            };

            db.Facilities.AddRange(fitness, badminton, japaneseRest);
            db.SaveChanges();

            // Seed 2 realistic bookings for today's Fitness Morning slot so demo visitors
            // immediately see live seat counts and can test the 30-minute No-Show release!
            var today = bangkokNow.ToString("yyyy-MM-dd");
            var morningFitness = fitness.TimeSlots[0];
            var emp101 = db.Users.First(u => u.EmployeeCode == "EMP101");
            var emp102 = db.Users.First(u => u.EmployeeCode == "EMP102");

            db.Bookings.AddRange(
                new Booking
                {
                    FacilityId = fitness.Id,
                    TimeSlotId = morningFitness.Id,
                    UserId = emp101.Id,
                    BookingDate = today,
                    EmployeeCode = emp101.EmployeeCode,
                    EmployeeName = emp101.DisplayName,
                    Status = BookingStatus.CheckedIn,
                    CreatedAt = bangkokNow.AddHours(-3),
                    CheckedInAt = bangkokNow
                },
                new Booking
                {
                    FacilityId = fitness.Id,
                    TimeSlotId = morningFitness.Id,
                    UserId = emp102.Id,
                    BookingDate = today,
                    EmployeeCode = emp102.EmployeeCode,
                    EmployeeName = emp102.DisplayName,
                    Status = BookingStatus.Confirmed,
                    CreatedAt = bangkokNow.AddHours(-2),
                    Note = "Demo booking — switch clock past 06:30 to see 30-min No-Show release"
                }
            );
            db.SaveChanges();
        }
    }
}
