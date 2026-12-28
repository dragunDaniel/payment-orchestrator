using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace PaymentOrchestrator.Api;

public enum SubmitOutcome
{
    Created,
    Replayed,
    KeyReusedWithDifferentData,
}

/// <param name="processors">In the order they are tried.</param>
public class PaymentService(
    PaymentsDbContext db, IReadOnlyList<ProcessorClient> processors, ILogger<PaymentService> logger)
{
    public async Task<(SubmitOutcome Outcome, Payment Payment)> SubmitAsync(string idempotencyKey, PaymentRequest request)
    {
        if (await FindByKeyAsync(idempotencyKey) is { } existing)
        {
            return Replay(existing, request);
        }

        var payment = new Payment
        {
            Id = Guid.CreateVersion7(),
            IdempotencyKey = idempotencyKey,
            AmountMinor = request.AmountMinor,
            Currency = request.Currency,
            CardToken = request.CardToken,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.Payments.Add(payment);
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException e) when (IsDuplicateKey(e))
        {
            // The same request arrived twice at once and the other one was saved first.
            db.ChangeTracker.Clear();
            return Replay((await FindByKeyAsync(idempotencyKey))!, request);
        }

        return (SubmitOutcome.Created, await SettleAsync(payment));
    }

    public Task<Payment?> FindAsync(Guid id) =>
        db.Payments.Include(p => p.Attempts).SingleOrDefaultAsync(p => p.Id == id);

    /// <summary>Settles a payment whose result was left unknown, by a processor or by a crash.</summary>
    public async Task<Payment?> ReconcileAsync(Guid id)
    {
        var payment = await FindAsync(id);
        return payment is { Status: PaymentStatus.Pending } ? await SettleAsync(payment) : payment;
    }

    /// <summary>
    /// Refunds an approved payment in full, through the processor that charged it. The status of the
    /// returned payment tells the result. A payment that cannot be refunded comes back unchanged.
    /// </summary>
    public async Task<Payment?> RefundAsync(Guid id, string? requestedBy)
    {
        var payment = await FindAsync(id);
        if (payment is not { Status: PaymentStatus.Approved or PaymentStatus.RefundPending })
        {
            return payment;
        }

        var attempt = payment.Attempts.Single(a => a.Status == AttemptStatus.Approved);
        try
        {
            if (payment.Status == PaymentStatus.Approved)
            {
                // Saved before the call, like an attempt, so a crash leaves a trace of the refund.
                payment.Status = PaymentStatus.RefundPending;
                await db.SaveChangesAsync();
            }

            var result = await processors.Single(p => p.Name == attempt.Processor).RefundAsync(attempt.Reference);
            logger.LogInformation("{Reference}: refund requested by {User}: {Status} {Detail}",
                attempt.Reference, requestedBy, result.Status, result.Detail);
            payment.RefundId = result.RefundId;
            payment.Status = result.Status switch
            {
                RefundStatus.Refunded => PaymentStatus.Refunded,
                RefundStatus.Rejected => PaymentStatus.Approved,
                _ => PaymentStatus.RefundPending,
            };
            await db.SaveChangesAsync();
            return payment;
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another request is refunding this payment. Its result is the valid one.
            db.ChangeTracker.Clear();
            return await FindAsync(id);
        }
    }

    /// <summary>One page of payments, newest first.</summary>
    /// <param name="from">Included.</param>
    /// <param name="to">Not included.</param>
    public async Task<(List<Payment> Payments, int Total)> ListAsync(
        PaymentStatus? status, DateTimeOffset? from, DateTimeOffset? to, int page, int pageSize)
    {
        var payments = db.Payments.AsNoTracking().Where(p =>
            (status == null || p.Status == status)
            && (from == null || p.CreatedAt >= from)
            && (to == null || p.CreatedAt < to));
        var total = await payments.CountAsync();
        var items = await payments
            .OrderByDescending(p => p.CreatedAt).ThenBy(p => p.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Include(p => p.Attempts)
            .ToListAsync();
        return (items, total);
    }

    private async Task<Payment> SettleAsync(Payment payment)
    {
        try
        {
            await TryProcessorsAsync(payment);
            return payment;
        }
        catch (DbUpdateException e) when (e is DbUpdateConcurrencyException || IsDuplicateKey(e))
        {
            // Another request is settling this payment. Its result is the valid one.
            logger.LogInformation("Payment {PaymentId} is being settled by another request", payment.Id);
            db.ChangeTracker.Clear();
            return (await FindAsync(payment.Id))!;
        }
    }

    /// <summary>
    /// Moves to the next processor only when the previous one is known not to have charged.
    /// </summary>
    private async Task TryProcessorsAsync(Payment payment)
    {
        foreach (var processor in processors)
        {
            var attempt = payment.Attempts.SingleOrDefault(a => a.Processor == processor.Name);
            if (attempt?.Status == AttemptStatus.NotCharged)
            {
                continue;
            }

            ProcessorResult result;
            if (attempt is null)
            {
                attempt = new PaymentAttempt
                {
                    PaymentId = payment.Id,
                    Processor = processor.Name,
                    StartedAt = DateTimeOffset.UtcNow,
                };
                db.Attempts.Add(attempt);
                await db.SaveChangesAsync();

                result = await processor.ChargeAsync(attempt.Reference, payment);
                if (result.Status == AttemptStatus.Unknown)
                {
                    logger.LogWarning("{Reference}: no clear answer ({Detail})", attempt.Reference, result.Detail);
                    result = await processor.CloseAsync(attempt.Reference);
                }
            }
            else
            {
                result = await processor.CloseAsync(attempt.Reference);
            }

            logger.LogInformation("{Reference}: {Status}", attempt.Reference, result.Status);
            (attempt.Status, attempt.ChargeId, attempt.Detail) = (result.Status, result.ChargeId, result.Detail);
            payment.Status = result.Status switch
            {
                AttemptStatus.Approved => PaymentStatus.Approved,
                AttemptStatus.Declined => PaymentStatus.Declined,
                _ => PaymentStatus.Pending,
            };
            await db.SaveChangesAsync();

            if (result.Status != AttemptStatus.NotCharged)
            {
                return;
            }
        }

        payment.Status = PaymentStatus.Failed;
        await db.SaveChangesAsync();
    }

    private Task<Payment?> FindByKeyAsync(string key) =>
        db.Payments.Include(p => p.Attempts).SingleOrDefaultAsync(p => p.IdempotencyKey == key);

    private static (SubmitOutcome, Payment) Replay(Payment stored, PaymentRequest request)
    {
        var isSameRequest = stored.AmountMinor == request.AmountMinor
            && stored.Currency == request.Currency
            && stored.CardToken == request.CardToken;
        return (isSameRequest ? SubmitOutcome.Replayed : SubmitOutcome.KeyReusedWithDifferentData, stored);
    }

    private static bool IsDuplicateKey(DbUpdateException e) =>
        e.InnerException is SqlException { Number: 2601 or 2627 };
}
