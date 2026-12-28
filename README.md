# Payment orchestrator

An API that sends each payment to a card processor and, if that one fails, tries another **without charging the card twice**.
Built with C#, ASP.NET Core, Entity Framework Core and SQL Server on .NET 11.

The processors are simulated and the cards are test tokens. No real money or card number is involved.

The shop's staff see and refund the payments in [merchant-panel](https://github.com/dragunDaniel/merchant-panel), a website that uses this API.

## The problem

Trying a second processor is easy. Knowing when it is safe is not: if the first one does not answer, it may have charged the card anyway.

| What the first processor does | What it means | What the orchestrator does |
|---|---|---|
| Approves | Charged | Finishes |
| Declines | The bank said no | Finishes. Another processor would ask the same bank |
| Refuses the connection or answers 503 | Not charged | Tries the next processor |
| Times out, drops the connection or answers nonsense | **Unknown** | Closes the charge first |

Closing a charge asks the processor for its final result. If there was no charge, the processor blocks that reference, so a request that is still on its way cannot charge later.
If closing fails too, the payment stays `Pending` and no other processor is tried until `reconcile` settles it.

## Demo

```text
Case                            Amount Status   Attempts                          Charges
----                            ------ ------   --------                          -------
Approved                          1000 Approved alpha:Approved                          1
Declined by the bank              2000 Declined alpha:Declined                          0
Alpha is down                     3000 Approved alpha:NotCharged, beta:Approved         1
Alpha charges, answer is lost     4000 Approved alpha:Approved                          1
Alpha tries to charge too late    5000 Approved alpha:NotCharged, beta:Approved         1
Both are down                     6000 Failed   alpha:NotCharged, beta:NotCharged       0
Same request sent twice           7000 Approved alpha:Approved                          1
Alpha stops answering             8000 Pending  alpha:Unknown                           1
  the same one, reconciled        8000 Approved alpha:Approved                          1
Its refund will lose the answer   9000 Approved alpha:Approved                          1
```

`Charges` is counted at the processors, not at the API. The last payment is there to try a refund from the panel.

## Run it

You need the [.NET 11 SDK](https://dotnet.microsoft.com/download) and Docker. Commands are for PowerShell.

```powershell
./scripts/start.ps1
```

The first run downloads the SQL Server image, accepting the [license](https://go.microsoft.com/fwlink/?linkid=857698) of its free Developer edition, and creates a `.env` file with random credentials. When it shows the API address, wait a few seconds and open another terminal:

```powershell
./scripts/demo.ps1
```

If Windows blocks the scripts, run them with `powershell -ExecutionPolicy Bypass -File scripts/start.ps1`.

`Ctrl+C` stops the API and the simulator. `docker compose down` stops SQL Server and keeps its data.

## API

### For the shop

These requests need the `X-Api-Key` header, with the `API_KEY` value from `.env`.

| Request | What it does |
|---|---|
| `POST /payments` | Makes a payment. Needs an `Idempotency-Key` header |
| `GET /payments/{id}` | Returns a payment and its attempts |
| `POST /payments/{id}/reconcile` | Settles a pending payment |

```json
{ "amountMinor": 150000, "currency": "ARS", "cardToken": "tok_approved" }
```

`amountMinor` is in cents. The currency is `ARS` or `USD`. The test tokens are in [`ProcessorSimulator/Program.cs`](src/ProcessorSimulator/Program.cs).

`POST /payments` answers 201 for a new payment, 200 for a repeated one, 202 if it is pending, 400 for invalid data and 422 if the key was used with different data. A declined payment is still a 201: read `status`.

### For the panel

These requests need a token (JWT) signed with the `PANEL_JWT_KEY` value from `.env`, with the name and role of the user.

| Request | Role | What it does |
|---|---|---|
| `GET /panel/payments` | Operator or Admin | Lists the payments, newest first, 20 per page. Filters: `status`, `from`, `to` (not included) and `page` |
| `GET /panel/payments/{id}` | Operator or Admin | Returns a payment and its attempts |
| `POST /panel/payments/{id}/refund` | Admin | Refunds the full amount |

A refund answers 200 if it is done, 202 if the processor has not confirmed it, 403 for an operator and 409 if it was refused. After a 202, send it again: the money goes back only once.

## Tests

```powershell
dotnet test
```

They need Docker running. They use the real API, the real simulator and a temporary SQL Server.

## Design decisions

- **The attempt is saved before calling the processor.** If the API crashes during the call, the database shows that a charge may exist, and reconciling settles it.
- **The database prevents duplicates, not the code.** A unique index on the idempotency key and one attempt per processor hold even with several copies of the API running.
- **Each attempt has a fixed reference.** The processor charges a reference once, however many times it receives it.
- **A refund follows the same rules.** It is saved as `RefundPending` before calling the processor, which refunds a charge only once. Repeating it returns the same refund.
- **Amounts are whole cents**, so there is no rounding.

## Limits

- Real processors do not all offer a single "close" operation. An adapter for one would combine its status query, its idempotency keys and its void operation.
- Pending payments and refunds are settled on request. Nothing retries them automatically.
- Refunds are always for the full amount.
- There is one API key for one merchant.
