using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace ProcessorSimulator;

public record ChargeRequest(string Reference, long AmountMinor, string Currency, string CardToken);

public record ChargeResult(string Status, string? ChargeId, string? Reason);

public record RefundResult(string Status, string? RefundId = null, string? Reason = null);

public record LedgerEntry(
    string Processor, string Reference, long AmountMinor, string Currency, string ChargeId, string? RefundId);

/// <summary>What each simulated processor remembers. It has a database of its own.</summary>
public class ChargeLedger(LedgerDbContext db)
{
    /// <summary>Charges once per reference. A repeated or closed reference returns its stored result.</summary>
    public Task<ChargeResult> ChargeAsync(string processor, ChargeRequest request, bool failNextClose = false) =>
        RecordAsync(new ChargeRecord
        {
            Processor = processor,
            Reference = request.Reference,
            Status = "approved",
            ChargeId = $"ch_{Guid.NewGuid():N}",
            AmountMinor = request.AmountMinor,
            Currency = request.Currency,
            CardToken = request.CardToken,
            FailNextClose = failNextClose,
        });

    public Task<ChargeResult> DeclineAsync(string processor, string reference, string reason) =>
        RecordAsync(new ChargeRecord
        {
            Processor = processor,
            Reference = reference,
            Status = "declined",
            Reason = reason,
        });

    /// <summary>
    /// Returns the final result of a reference. If it was never charged, the reference is blocked,
    /// so a charge that is still on its way cannot go through later. Null simulates an outage.
    /// </summary>
    public async Task<ChargeResult?> CloseAsync(string processor, string reference)
    {
        if (await db.Charges.FindAsync(processor, reference) is { FailNextClose: true } charge)
        {
            charge.FailNextClose = false;
            await db.SaveChangesAsync();
            return null;
        }

        return await RecordAsync(new ChargeRecord
        {
            Processor = processor,
            Reference = reference,
            Status = "not_charged",
            Reason = "closed",
        });
    }

    /// <summary>Refunds a charge in full, once. A repeated request finds the refund already made.</summary>
    /// <returns>The refunded charge, or null if there is none, and whether this call refunded it.</returns>
    public async Task<(ChargeRecord? Charge, bool IsNew)> RefundAsync(string processor, string reference)
    {
        var charge = db.Charges.Where(
            c => c.Processor == processor && c.Reference == reference && c.Status == "approved");

        // One conditional update, so that two requests at once cannot both refund.
        var refundId = $"re_{Guid.NewGuid():N}";
        var updated = await charge.Where(c => c.RefundId == null)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.RefundId, refundId));

        return (await charge.AsNoTracking().SingleOrDefaultAsync(), updated == 1);
    }

    public Task<LedgerEntry[]> ChargesForAsync(string referencePrefix) =>
        db.Charges
            .Where(c => c.Status == "approved" && c.Reference.StartsWith(referencePrefix))
            .Select(c => new LedgerEntry(
                c.Processor, c.Reference, c.AmountMinor, c.Currency!, c.ChargeId!, c.RefundId))
            .ToArrayAsync();

    /// <summary>The first result saved for a reference is final. Later ones are ignored.</summary>
    private async Task<ChargeResult> RecordAsync(ChargeRecord record)
    {
        var stored = await db.Charges.FindAsync(record.Processor, record.Reference);
        if (stored is null)
        {
            db.Charges.Add(record);
            try
            {
                await db.SaveChangesAsync();
                stored = record;
            }
            catch (DbUpdateException e) when (e.InnerException is SqlException { Number: 2627 })
            {
                // Another request saved its result first.
                db.ChangeTracker.Clear();
                stored = (await db.Charges.FindAsync(record.Processor, record.Reference))!;
            }
        }

        return new(stored.Status, stored.ChargeId, stored.Reason);
    }
}
