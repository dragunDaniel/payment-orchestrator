namespace PaymentOrchestrator.Api;

public enum PaymentStatus
{
    /// <summary>The result is not known yet. Reconciling the payment settles it.</summary>
    Pending,
    Approved,
    Declined,

    /// <summary>No processor could take the payment, and none of them charged it.</summary>
    Failed,

    /// <summary>The processor has not confirmed the refund yet. Asking for it again settles it.</summary>
    RefundPending,
    Refunded,
}

public enum AttemptStatus
{
    /// <summary>Saved before calling the processor, so a crash leaves a trace of the call.</summary>
    Started,
    Approved,
    Declined,
    NotCharged,
    Unknown,
}

public class Payment
{
    public Guid Id { get; init; }
    public required string IdempotencyKey { get; init; }
    public long AmountMinor { get; init; }
    public required string Currency { get; init; }
    public required string CardToken { get; init; }
    public PaymentStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public string? RefundId { get; set; }
    public List<PaymentAttempt> Attempts { get; } = [];

    /// <summary>SQL Server rowversion: two requests cannot both settle the same payment.</summary>
    public byte[] Version { get; private set; } = [];
}

public class PaymentAttempt
{
    public Guid PaymentId { get; init; }
    public required string Processor { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public AttemptStatus Status { get; set; }
    public string? ChargeId { get; set; }
    public string? Detail { get; set; }

    /// <summary>Identifies this charge at the processor. The same attempt always has the same reference.</summary>
    public string Reference => $"{PaymentId:N}-{Processor}";
}
