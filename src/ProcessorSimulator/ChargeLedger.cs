namespace ProcessorSimulator;

public record ChargeRequest(string Reference, long AmountMinor, string Currency, string CardToken);

public record ChargeResult(string Status, string? ChargeId = null, string? Reason = null);

public record LedgerEntry(string Processor, string Reference, long AmountMinor, string Currency, string ChargeId);

/// <summary>What each simulated processor remembers. It lives in memory and is lost on restart.</summary>
public class ChargeLedger
{
    private readonly Lock _lock = new();
    private readonly Dictionary<(string Processor, string Reference), ChargeResult> _results = [];
    private readonly HashSet<(string Processor, string Reference)> _failNextClose = [];
    private readonly List<LedgerEntry> _charges = [];

    /// <summary>Charges once per reference. A repeated or closed reference returns its stored result.</summary>
    public ChargeResult Charge(string processor, ChargeRequest request)
    {
        lock (_lock)
        {
            if (_results.TryGetValue((processor, request.Reference), out var stored))
            {
                return stored;
            }

            var result = new ChargeResult("approved", $"ch_{Guid.NewGuid():N}");
            _results[(processor, request.Reference)] = result;
            _charges.Add(new(processor, request.Reference, request.AmountMinor, request.Currency, result.ChargeId!));
            return result;
        }
    }

    public ChargeResult Decline(string processor, string reference, string reason)
    {
        lock (_lock)
        {
            if (!_results.TryGetValue((processor, reference), out var result))
            {
                _results[(processor, reference)] = result = new ChargeResult("declined", Reason: reason);
            }

            return result;
        }
    }

    /// <summary>
    /// Returns the final result of a reference. If it was never charged, the reference is blocked,
    /// so a charge that is still on its way cannot go through later. Null simulates an outage.
    /// </summary>
    public ChargeResult? Close(string processor, string reference)
    {
        lock (_lock)
        {
            if (_failNextClose.Remove((processor, reference)))
            {
                return null;
            }

            if (!_results.TryGetValue((processor, reference), out var result))
            {
                _results[(processor, reference)] = result = new ChargeResult("not_charged", Reason: "closed");
            }

            return result;
        }
    }

    public void FailNextClose(string processor, string reference)
    {
        lock (_lock)
        {
            _failNextClose.Add((processor, reference));
        }
    }

    public LedgerEntry[] ChargesFor(string referencePrefix)
    {
        lock (_lock)
        {
            return [.. _charges.Where(c => c.Reference.StartsWith(referencePrefix, StringComparison.Ordinal))];
        }
    }
}
