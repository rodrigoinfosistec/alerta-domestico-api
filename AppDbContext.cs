using Microsoft.EntityFrameworkCore;

namespace AlertaDomesticoApi;

public class Unit
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string InviteCode { get; set; } = string.Empty;
    public int EscalationSeconds { get; set; } = 30;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public bool IsActive { get; set; } = true;

    public List<Device> Devices { get; set; } = new();
    public List<UnitMember> Members { get; set; } = new();
}

public class Device
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UnitId { get; set; }
    public Unit? Unit { get; set; }
    public string MacAddress { get; set; } = string.Empty;
    public string LocationName { get; set; } = "Botão Principal";
    public DateTime? LastSeenAt { get; set; }
}

public class UnitMember
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UnitId { get; set; }
    public Unit? Unit { get; set; }
    public string Name { get; set; } = string.Empty;
    public string FcmToken { get; set; } = string.Empty;
    public int PriorityOrder { get; set; } = 1;
}

public class AlertEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UnitId { get; set; }
    public string DeviceMac { get; set; } = string.Empty;
    public string DeviceLocation { get; set; } = string.Empty;
    public DateTime TriggeredAt { get; set; } = DateTime.UtcNow;
    public DateTime? AcknowledgedAt { get; set; }
    public string? AcknowledgedBy { get; set; }
    public string Status { get; set; } = "TRIGGERED";
    public int CurrentEscalationStep { get; set; } = 1;
    public bool AllNotifiedFallback { get; set; } = false;
}

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<Unit> Units => Set<Unit>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<UnitMember> UnitMembers => Set<UnitMember>();
    public DbSet<AlertEvent> AlertEvents => Set<AlertEvent>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Device>()
            .HasIndex(d => d.MacAddress)
            .IsUnique();
    }
}
