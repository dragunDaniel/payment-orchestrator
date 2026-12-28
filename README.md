<p>
  <picture>
    <source media="(prefers-reduced-motion: reduce)" srcset="docs/cover.png">
    <img src="docs/cover.gif" width="100%" alt="Payment orchestrator. If one processor fails, the payment takes another. The card is charged once. The drawing shows a payment whose first processor, Alpha, does not answer. The orchestrator asks whether it charged, the answer is no, and the second one, Beta, approves it: one charge.">
  </picture>
</p>

An API that sends each payment to a card processor and, if that one fails, tries another **without charging the card twice**.

![.NET 11](https://img.shields.io/badge/.NET-11-14284b)
![C#](https://img.shields.io/badge/C%23-14284b)
![ASP.NET Core](https://img.shields.io/badge/ASP.NET_Core-14284b)
![Entity Framework Core](https://img.shields.io/badge/Entity_Framework_Core-14284b)
![SQL Server 2025](https://img.shields.io/badge/SQL_Server-2025-14284b)
![xUnit](https://img.shields.io/badge/xUnit-14284b)

> [!NOTE]
> The processors are simulated and the cards are test tokens. No real money or card number is involved.

## The problem

Trying a second processor is easy. Knowing when it is safe is not: if the first one does not answer, it may have charged the card anyway.

| What the first processor does | What it means | What the orchestrator does |
|---|---|---|
| Approves | Charged | Finishes |
| Declines | The bank said no | Finishes. Another processor would ask the same bank |
| Refuses the connection or answers 503 | Not charged | Tries the next processor |
| Times out, drops the connection or answers nonsense | **Unknown** | Closes the charge first |

## How a payment is settled

```mermaid
flowchart TD
    start([New payment]) --> ask[Save the attempt and ask the processor]
    ask -- did not charge --> next[Look for another processor]
    ask -- no clear answer --> close[Close the charge]
    ask -- charged --> approved([Approved])
    ask -- the bank said no --> declined([Declined])
    close -- had charged --> approved
    close -- had not --> next
    close -- no answer again --> pending([Pending])
    next -- found --> ask
    next -- none left --> failed([Failed])
    classDef result fill:#14284b,stroke:#35b3e6,color:#ffffff
    class approved,declined,pending,failed result
```

Closing a charge asks the processor for its final result. If there was no charge, the processor blocks that reference, so a request that is still on its way cannot charge later.

If closing fails too, the payment stays `Pending` and no other processor is tried. `reconcile` closes the charge again later and goes on from there.

## See it work

The demo sends one payment per case. The charges are counted at the processors, not at the API.

| Case | Alpha | Beta | Payment | Charges |
|---|---|---|---|:-:|
| The card works | Approved | | Approved | 1 |
| The bank declines it | Declined | | Declined | 0 |
| Alpha is down | Not charged | Approved | Approved | 1 |
| Alpha charges, but its answer is lost | Approved | | Approved | 1 |
| Alpha tries to charge too late | Not charged | Approved | Approved | 1 |
| Both are down | Not charged | Not charged | Failed | 0 |
| The same request is sent twice | Approved | | Approved | 1 |
| Alpha charges and stops answering | Unknown | | Pending | 1 |
| The same payment, reconciled | Approved | | Approved | 1 |

## Three projects that work together

```mermaid
flowchart LR
    panel[merchant-panel] --> api[payment-orchestrator]
    billing[subscription-billing] --> api
    api --> alpha[(Alpha)]
    api --> beta[(Beta)]
    style api fill:#14284b,stroke:#35b3e6,color:#ffffff
```

| Project | What it does |
|---|---|
| **payment-orchestrator** | Charges and refunds the cards |
| [merchant-panel](https://github.com/dragunDaniel/merchant-panel) | A website where the staff of the shop see those payments and refund them |
| [subscription-billing](https://github.com/dragunDaniel/subscription-billing) | Charges monthly subscriptions through this API |

## Run it

You need the [.NET 11 SDK](https://dotnet.microsoft.com/download) and Docker. Commands are for PowerShell.

1. Clone the repository and start the API. The first time takes longer, because it downloads SQL Server and accepts the [license](https://go.microsoft.com/fwlink/?linkid=857698) of its free Developer edition.

   ```powershell
   git clone https://github.com/dragunDaniel/payment-orchestrator
   cd payment-orchestrator
   ./scripts/start.ps1
   ```

2. When it shows the API address, wait a few seconds and run the demo in another terminal, from the same folder.

   ```powershell
   ./scripts/demo.ps1
   ```

If Windows blocks a script, run it with `powershell -ExecutionPolicy Bypass -File`, followed by its path.

`Ctrl+C` stops the API and the processors. `docker compose down` stops SQL Server and keeps its data.

| Address | What it is |
|---|---|
| `localhost:5100` | The API |
| `localhost:5101` | Alpha and Beta, the simulated processors |
| `localhost:14333` | SQL Server |

The first run creates a `.env` file with random credentials. It stays on your computer: git ignores it.

## Make a payment

With the API running, from the folder of the repository:

```powershell
$key = (Get-Content .env -Raw | ConvertFrom-StringData).API_KEY
$payment = @{ amountMinor = 150000; currency = 'ARS'; cardToken = 'tok_alpha_down' } | ConvertTo-Json
Invoke-RestMethod http://localhost:5100/payments -Method Post -Body $payment -ContentType application/json -Headers @{
    'X-Api-Key' = $key; 'Idempotency-Key' = 'order-1042'
} | ConvertTo-Json
```

Alpha is down for this card, so Beta charges it:

```json
{
  "id": "01a2be4b-8774-7971-a224-13ee6abd7e43",
  "status": "Approved",
  "amountMinor": 150000,
  "currency": "ARS",
  "createdAt": "2026-12-28T20:15:50.6448138+00:00",
  "refundId": null,
  "attempts": [
    { "processor": "alpha", "status": "NotCharged", "chargeId": null, "detail": "processor unavailable" },
    { "processor": "beta", "status": "Approved", "chargeId": "ch_280cc1dbe115462787261cfd6f28878f", "detail": null }
  ]
}
```

Send it again and you get the same payment, not another one: they share the `Idempotency-Key`.

## API

### For the shop

These requests need the `X-Api-Key` header, with the `API_KEY` value from `.env`.

| Request | What it does |
|---|---|
| `POST /payments` | Makes a payment. Needs an `Idempotency-Key` header |
| `GET /payments/{id}` | Returns a payment and its attempts |
| `POST /payments/{id}/reconcile` | Settles a pending payment |

`amountMinor` is in cents. The currency is `ARS` or `USD`.

| `POST /payments` answers | When |
|---|---|
| 201 | The payment is new. A declined one is a 201 too: read `status` |
| 200 | The request is repeated. It returns the payment that was already made |
| 202 | The result is not known yet, and `status` is `Pending` |
| 400 | The data is not valid, or there is no `Idempotency-Key` |
| 401 | The `X-Api-Key` is missing or wrong |
| 422 | The `Idempotency-Key` was already used with different data |

### For the panel

These requests need a token (JWT) signed with the `PANEL_JWT_KEY` value from `.env`, with the name and role of the user.

| Request | Role | What it does |
|---|---|---|
| `GET /panel/payments` | Operator or Admin | Lists the payments, newest first, 20 per page. Filters: `status`, `from`, `to` (not included) and `page` |
| `GET /panel/payments/{id}` | Operator or Admin | Returns a payment and its attempts |
| `POST /panel/payments/{id}/refund` | Admin | Refunds the full amount |

A refund answers 200 if it is done, 202 if the processor has not confirmed it, 403 for an operator and 409 if it was refused. After a 202, send it again: the money goes back only once.

### Test cards

| Token | What happens |
|---|---|
| `tok_approved` | It is approved |
| `tok_declined` | The bank declines it |
| `tok_alpha_down` | Alpha answers 503, and Beta approves |
| `tok_all_down` | Both answer 503 |
| `tok_alpha_timeout_charged` | Alpha charges, but its answer never arrives |
| `tok_alpha_late` | Alpha tries to charge when the API has already stopped waiting |
| `tok_alpha_lost` | Alpha charges, its answer never arrives, and it also fails the first time it is asked for the result |
| `tok_refund_timeout` | It is approved. Its refund is made, but the first answer never arrives |

## Design decisions

- **The attempt is saved before calling the processor.** If the API crashes during the call, the database shows that a charge may exist, and reconciling settles it.
- **The database prevents duplicates, not the code.** A unique index on the idempotency key and one attempt per processor hold even with several copies of the API running.
- **Each attempt has a fixed reference.** The processor charges a reference once, however many times it receives it.
- **A refund follows the same rules.** It is saved as `RefundPending` before calling the processor, which refunds a charge only once. Repeating it returns the same refund.
- **Amounts are whole cents**, so there is no rounding.

## Where to look in the code

| File | What it does |
|---|---|
| [PaymentService.cs](src/PaymentOrchestrator.Api/PaymentService.cs) | Decides when it is safe to try the next processor. Start here |
| [ProcessorClient.cs](src/PaymentOrchestrator.Api/ProcessorClient.cs) | Turns each answer, or the lack of one, into what it says about the money |
| [PaymentsDbContext.cs](src/PaymentOrchestrator.Api/PaymentsDbContext.cs) | The tables, and the rules that prevent duplicates |
| [PaymentEndpoints.cs](src/PaymentOrchestrator.Api/PaymentEndpoints.cs), [PanelEndpoints.cs](src/PaymentOrchestrator.Api/PanelEndpoints.cs) | The requests of the shop and of the panel |
| [ProcessorSimulator](src/ProcessorSimulator) | Alpha and Beta, with what each test card does |
| [PaymentTests.cs](tests/PaymentOrchestrator.Tests/PaymentTests.cs) | Crashes, repeated requests and late charges, tested |

## Tests

```powershell
dotnet test
```

They need Docker running. They use the real API, the real simulator and a temporary SQL Server.

## Limits

- Real processors do not all offer a single "close" operation. An adapter for one would combine its status query, its idempotency keys and its void operation.
- Pending payments and refunds are settled on request. Nothing retries them automatically.
- Refunds are always for the full amount.
- There is one API key for one merchant.
