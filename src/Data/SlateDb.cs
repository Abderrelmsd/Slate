using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Bedrock;

namespace Slate.Data;

public class ResourceRow : ITenantScoped
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "";
    public string Name { get; set; } = "";
    public ResourceKind Kind { get; set; }
    public string TimeZoneId { get; set; } = "UTC";
    public int Capacity { get; set; }
    public long SlotDurationTicks { get; set; }
    public long BufferBeforeTicks { get; set; }
    public long BufferAfterTicks { get; set; }
    public long MinNoticeTicks { get; set; }
    public long? MaxAdvanceTicks { get; set; }
    public long MaxDurationTicks { get; set; }
    public string? PolicyName { get; set; }
    public bool Active { get; set; }
    public string RulesJson { get; set; } = "[]";
    public string ExceptionsJson { get; set; } = "[]";
    public long Rev { get; set; }
}

public class BookingRow : ITenantScoped
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "";
    public Guid ResourceId { get; set; }
    public DateTimeOffset Start { get; set; }
    public DateTimeOffset End { get; set; }
    public BookingStatus Status { get; set; }
    public string CustomerRef { get; set; } = "";
    public string? ContactJson { get; set; }
    public int Attendees { get; set; }
    public string? Notes { get; set; }
    public string? IdempotencyKey { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public string? CancelReason { get; set; }
    public decimal FeeFraction { get; set; }
    public string RemindersSentJson { get; set; } = "[]";
    public long Rev { get; set; }
}

public sealed class SlateDb(DbContextOptions<SlateDb> options, ITenantContext tenant) : BedrockDbContext(options, tenant)
{
    public DbSet<ResourceRow> Resources => Set<ResourceRow>();
    public DbSet<BookingRow> Bookings => Set<BookingRow>();

    protected override void OnModelCreating(ModelBuilder mb)
    {
        mb.Entity<ResourceRow>(e =>
        {
            e.ToTable("slate_resources"); e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(200); e.Property(x => x.TimeZoneId).HasMaxLength(100); e.Property(x => x.PolicyName).HasMaxLength(100);
            e.Property(x => x.Kind).HasConversion<int>(); e.Property(x => x.Rev).IsConcurrencyToken();
        });
        mb.Entity<BookingRow>(e =>
        {
            e.ToTable("slate_bookings"); e.HasKey(x => x.Id);
            e.Property(x => x.CustomerRef).HasMaxLength(200); e.Property(x => x.IdempotencyKey).HasMaxLength(200);
            e.Property(x => x.Status).HasConversion<int>(); e.Property(x => x.FeeFraction).HasPrecision(5, 4); e.Property(x => x.Rev).IsConcurrencyToken();
            e.HasIndex(x => new { x.TenantId, x.ResourceId, x.Start });
            e.HasIndex(x => new { x.TenantId, x.CustomerRef, x.Start });
            e.HasIndex(x => new { x.Status, x.Start });
            e.HasIndex(x => new { x.TenantId, x.IdempotencyKey }).IsUnique().HasFilter("\"IdempotencyKey\" IS NOT NULL");
        });
        base.OnModelCreating(mb);
    }

    public string GenerateSchemaScript() => this.GenerateScript();
}

public interface ISlateDbFactory
{
    SlateDb CreateTenant();
    /// <summary>Cross-tenant, for the reminder sweep only.</summary>
    SlateDb CreateSystem();
}

internal sealed class BedrockSlateDbFactory(IBedrockDbContextFactory<SlateDb> inner, ITenantContextAccessor tenants) : ISlateDbFactory
{
    public SlateDb CreateTenant() => inner.CreateTenant();

    public SlateDb CreateSystem()
    {
        using var _ = tenants.UseSystem();
        return inner.CreateSystem();
    }
}

internal static class RowMapping
{
    public static void Fill(ResourceRow r, Resource x)
    {
        r.Id = x.Id; r.TenantId = x.TenantId; r.Name = x.Name; r.Kind = x.Kind; r.TimeZoneId = x.TimeZoneId; r.Capacity = x.Capacity;
        r.SlotDurationTicks = x.SlotDuration.Ticks; r.BufferBeforeTicks = x.BufferBefore.Ticks; r.BufferAfterTicks = x.BufferAfter.Ticks; r.MinNoticeTicks = x.MinNotice.Ticks;
        r.MaxAdvanceTicks = x.MaxAdvance?.Ticks; r.MaxDurationTicks = x.MaxDuration.Ticks; r.PolicyName = x.PolicyName; r.Active = x.Active;
        r.RulesJson = JsonSerializer.Serialize(x.Rules, SlateJson.Options); r.ExceptionsJson = JsonSerializer.Serialize(x.Exceptions, SlateJson.Options);
    }

    public static Resource ToResource(ResourceRow r) => new()
    {
        Id = r.Id, TenantId = r.TenantId, Name = r.Name, Kind = r.Kind, TimeZoneId = r.TimeZoneId, Capacity = r.Capacity, SlotDuration = TimeSpan.FromTicks(r.SlotDurationTicks),
        BufferBefore = TimeSpan.FromTicks(r.BufferBeforeTicks), BufferAfter = TimeSpan.FromTicks(r.BufferAfterTicks), MinNotice = TimeSpan.FromTicks(r.MinNoticeTicks),
        MaxAdvance = r.MaxAdvanceTicks is { } t ? TimeSpan.FromTicks(t) : null, MaxDuration = TimeSpan.FromTicks(r.MaxDurationTicks), PolicyName = r.PolicyName, Active = r.Active,
        Rules = JsonSerializer.Deserialize<List<AvailabilityRule>>(r.RulesJson, SlateJson.Options) ?? [], Exceptions = JsonSerializer.Deserialize<List<AvailabilityException>>(r.ExceptionsJson, SlateJson.Options) ?? [], Rev = r.Rev,
    };

    public static void Fill(BookingRow r, Booking b)
    {
        r.Id = b.Id; r.TenantId = b.TenantId; r.ResourceId = b.ResourceId; r.Start = b.Start; r.End = b.End; r.Status = b.Status; r.CustomerRef = b.CustomerRef;
        r.ContactJson = b.Contact is null ? null : JsonSerializer.Serialize(b.Contact, SlateJson.Options); r.Attendees = b.Attendees; r.Notes = b.Notes; r.IdempotencyKey = b.IdempotencyKey;
        r.CreatedAt = b.CreatedAt; r.UpdatedAt = b.UpdatedAt; r.CancelledAt = b.CancelledAt; r.CancelReason = b.CancelReason; r.FeeFraction = b.FeeFraction;
        r.RemindersSentJson = JsonSerializer.Serialize(b.RemindersSent, SlateJson.Options);
    }

    public static Booking ToBooking(BookingRow r) => new()
    {
        Id = r.Id, TenantId = r.TenantId, ResourceId = r.ResourceId, Start = r.Start, End = r.End, Status = r.Status, CustomerRef = r.CustomerRef,
        Contact = r.ContactJson is null ? null : JsonSerializer.Deserialize<BookingContact>(r.ContactJson, SlateJson.Options), Attendees = r.Attendees, Notes = r.Notes, IdempotencyKey = r.IdempotencyKey,
        CreatedAt = r.CreatedAt, UpdatedAt = r.UpdatedAt, CancelledAt = r.CancelledAt, CancelReason = r.CancelReason, FeeFraction = r.FeeFraction,
        RemindersSent = JsonSerializer.Deserialize<List<string>>(r.RemindersSentJson, SlateJson.Options) ?? [], Rev = r.Rev,
    };
}
