using Microsoft.EntityFrameworkCore;

namespace ProcessorSimulator;

/// <summary>The final result of one reference at one processor.</summary>
public class ChargeRecord
{
    public required string Processor { get; init; }
    public required string Reference { get; init; }

    /// <summary>approved, declined or not_charged.</summary>
    public required string Status { get; init; }
    public string? ChargeId { get; init; }
    public string? Reason { get; init; }
    public long AmountMinor { get; init; }
    public string? Currency { get; init; }
    public string? CardToken { get; init; }
    public bool FailNextClose { get; set; }
    public string? RefundId { get; set; }
}

public class LedgerDbContext(DbContextOptions<LedgerDbContext> options) : DbContext(options)
{
    public DbSet<ChargeRecord> Charges => Set<ChargeRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<ChargeRecord>(charge =>
        {
            charge.HasKey(c => new { c.Processor, c.Reference });
            charge.Property(c => c.Processor).HasMaxLength(20);
            charge.Property(c => c.Reference).HasMaxLength(100);
        });
}
