using Microsoft.EntityFrameworkCore;

namespace PaymentOrchestrator.Api;

public class PaymentsDbContext(DbContextOptions<PaymentsDbContext> options) : DbContext(options)
{
    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<PaymentAttempt> Attempts => Set<PaymentAttempt>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Payment>(payment =>
        {
            payment.Property(p => p.Id).ValueGeneratedNever();
            // Binary collation: the SQL Server default would treat "abc" and "ABC" as the same key.
            payment.Property(p => p.IdempotencyKey).HasMaxLength(64).IsUnicode(false)
                .UseCollation("Latin1_General_100_BIN2");
            payment.HasIndex(p => p.IdempotencyKey).IsUnique();
            payment.Property(p => p.Currency).HasMaxLength(3).IsUnicode(false).IsFixedLength();
            payment.Property(p => p.CardToken).HasMaxLength(64).IsUnicode(false);
            payment.Property(p => p.Status).HasConversion<string>().HasMaxLength(20).IsUnicode(false);
            payment.Property(p => p.RefundId).HasMaxLength(100);
            payment.HasIndex(p => p.CreatedAt);
            payment.Property(p => p.Version).IsRowVersion();
            payment.HasMany(p => p.Attempts).WithOne().HasForeignKey(a => a.PaymentId);
        });

        modelBuilder.Entity<PaymentAttempt>(attempt =>
        {
            // One attempt per processor: a second request cannot start the same charge again.
            attempt.HasKey(a => new { a.PaymentId, a.Processor });
            attempt.Property(a => a.Processor).HasMaxLength(20).IsUnicode(false);
            attempt.Property(a => a.Status).HasConversion<string>().HasMaxLength(20).IsUnicode(false);
            attempt.Property(a => a.ChargeId).HasMaxLength(100);
            attempt.Property(a => a.Detail).HasMaxLength(200);
            attempt.Ignore(a => a.Reference);
        });
    }
}
