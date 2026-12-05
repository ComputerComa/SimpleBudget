# SimpleBudget

A self-hosted, paycheck-first budgeting app. ASP.NET Core 10, Blazor interactive server, Radzen, EF Core, ASP.NET Identity and PostgreSQL. Hangfire runs durable background work; Plaid supplies balances and incremental transactions. An authenticated Streamable HTTP MCP server lets an AI assistant inspect and update your plan.

## The budgeting model

```
safe to spend = available cash
              − unpaid bills due before next payday (including overdue bills)
              − manually paid bills not yet matched to posted transactions
              − savings reserve
```

The current paycheck starts on a payday and ends immediately before the next payday. A bill due on payday belongs to the new period. Configure a known payday and an interval in days; weekly and biweekly paychecks are supported. Twice-monthly and variable paycheck schedules are not implemented. Income is not projected into available funds before it arrives.

Only included **depository accounts in USD** contribute cash. Credit account balances are displayed as liabilities, never cash. Accounts without an available balance contribute no positive cash (a negative current balance still reduces cash). Balances over 24 hours old, absent available balances, missing cash accounts, or bank sync errors flag the estimate as needing attention. Banking data is a snapshot, not a guarantee of funds.

Savings reserve is a fixed amount protected inside included cash accounts. Exclude dedicated savings accounts if you do not intend to spend them; do not also reserve that excluded balance. Manual account balances must be kept current by you.

Recurring bills generate individual dated occurrences. Monthly/quarterly/yearly recurrence stays anchored to the original date; January 31 becomes February's last day and then March 31. Amount changes update unpaid occurrences due today or later. Paid and overdue amounts are preserved. Pausing removes future unpaid occurrences, while existing overdue bills stay due. Resuming regenerates occurrences from the original start date, including gaps, so review any catch-up bills.

**Mark paid never sends money.** Without a posted bank match, the payment remains reserved so paying a bill cannot inflate safe-to-spend before the bank balance catches up. Match an equal-amount posted cash-account outflow to reconcile it. Reopen reverses a mistaken payment record. Suggestions compare amount and a seven-day date window; the user confirms the merchant and match. One transaction can pay only one bill. Split/partial payments, credit-card bill matching and manual transaction entry are not implemented.

## Run locally

Install .NET SDK 10 and PostgreSQL (18 was used for verification). Create an empty database owned by a dedicated app role. Configure secrets outside source control:

```powershell
dotnet user-secrets set 'ConnectionStrings:DefaultConnection' 'Host=localhost;Database=simplebudget;Username=simplebudget;Password=YOUR_PASSWORD'
dotnet user-secrets set 'Bootstrap:Email' 'you@example.com'
dotnet user-secrets set 'Bootstrap:Password' 'YOUR_UNIQUE_LONG_PASSWORD'
dotnet restore SimpleBudget.slnx
dotnet run --project SimpleBudget.csproj -- --migrate
dotnet run --project SimpleBudget.csproj --urls http://localhost:5230
```

Use the operator-provisioned login. Public registration is disabled. Once the user exists, remove the bootstrap credentials:

```powershell
dotnet user-secrets remove 'Bootstrap:Email'
dotnet user-secrets remove 'Bootstrap:Password'
```

Bootstrap creates a missing user and never changes an existing password. Repeat provisioning with a different email to create another isolated user. Enable `Identity:AllowRegistration` only if you intentionally want public signup. Identity includes password changes, authenticator 2FA, recovery codes and passkeys. Passkeys require a secure browser context. Email delivery is not configured; do not rely on the template email recovery/change flows. To recover a login, set Bootstrap email/password temporarily and execute `dotnet run --project SimpleBudget.csproj -- --reset-password`. This also clears lockout and revokes that user's MCP tokens. Remove those secrets afterwards.

## Plaid

Set `Plaid:ClientId`, `Plaid:Secret`, `Plaid:Environment` (`sandbox` or `production`), `Plaid:WebhookUrl` and optionally `Plaid:RedirectUri`. The webhook URL must be the public HTTPS URL ending in `/webhooks/plaid`; the OAuth redirect URL must end in `/accounts` and be registered with Plaid. Configure sandbox first, then use production credentials and the required product/institution approvals for live banking.

Connect through **Accounts → Connect a bank**. Link runs in the browser, and the public token is exchanged on the server. Access tokens are protected with ASP.NET Data Protection. Link resumes OAuth redirects in the same browser session. **Repair login** uses Link update mode for an existing Item. **Sync now** enqueues a job; **Refresh view** reloads the current stored balances.

Every six hours, Hangfire enqueues sync jobs and generates upcoming bill occurrences. Webhooks validate the ES256 signature, verification key status, five-minute `iat` age and SHA-256 of the exact request body before durably queuing a sync. Replayed deliveries are safe: per-user PostgreSQL advisory locks serialize writes and the transaction cursor and data commit atomically. Pagination mutation failures roll back and retry from the persisted cursor. Removed or changed matched payments reopen their bill. Webhooks also trigger a sync for Item changes so login errors appear on Accounts. The Hangfire dashboard is intentionally not exposed because its job data spans users.

The current integration retains bank connections until the operator removes the Item through Plaid; a disconnect UI is not implemented. For account deletion, disconnect the Item with Plaid before deleting the local user.

Implementation references: [Plaid transaction sync](https://plaid.com/docs/api/products/transactions/), [signed webhook verification](https://plaid.com/docs/api/webhooks/webhook-verification/), [MCP C# HTTP transport](https://csharp.sdk.modelcontextprotocol.io/v1/concepts/transports/transports.html).

## MCP

Create a named token under **Settings & AI access**, copy it once, then connect an MCP client supporting custom bearer headers:

```json
{
  "url": "https://budget.example.com/mcp",
  "headers": { "Authorization": "Bearer sb_YOUR_TOKEN" }
}
```

This is the connection information; each client has its own configuration envelope. Browser cookies cannot authenticate MCP. Tokens are SHA-256 hashed in the database, expire after 90 days, can be revoked immediately and default to read-only. OAuth discovery/authorization-server endpoints are not provided; clients must support a pre-provisioned bearer token. Allowed browser origins are restricted to `PublicUrl`.

| Tool | Purpose | Write token |
|---|---|---|
| `get_recurring` | Recurrence rules and IDs | No |
| `add_recurring` | Name, amount, startDate (`yyyy-MM-dd`), frequency | Yes |
| `update_recurring` | Recurring ID, amount, active flag | Yes |
| `mark_bill_paid` | Bill ID, optional posted transaction ID | Yes |
| `get_safe_to_spend` | Calculation, freshness flag, current bills and account balances | No |
| `get_accounts` | Account balances and refresh times | No |
| `get_transactions` | Latest 200 transactions | No |

Money uses decimal values with two fractional digits. A positive transaction amount means an outflow. Mutating tools write an audit record. Each request is scoped to its token owner. Repeated `mark_bill_paid` requests are idempotent; `add_recurring` creates a new rule each time.

## Linux deployment: systemd + Nginx Proxy Manager

1. Install the ASP.NET Core 10 runtime and PostgreSQL. Create a `simplebudget` database and role with ownership of that database; Hangfire creates its own `hangfire` schema in the same database. Keep PostgreSQL private.
2. Publish with `dotnet publish SimpleBudget.csproj -c Release -o artifacts/publish` and copy the published directory to `/opt/simplebudget` on the server.
3. Create a service account and configuration directories:

   ```bash
   sudo useradd --system --home /var/lib/simplebudget --shell /usr/sbin/nologin simplebudget
   sudo install -d -o simplebudget -g simplebudget -m 700 /var/lib/simplebudget/keys
   sudo install -d -m 750 /etc/simplebudget
   sudo install -m 600 deploy/simplebudget.env.example /etc/simplebudget/simplebudget.env
   sudo install -m 644 deploy/simplebudget.service /etc/systemd/system/simplebudget.service
   ```

4. Edit `/etc/simplebudget/simplebudget.env` with the database password, public domain, actual proxy source IP, Plaid configuration and bootstrap login. The service listens on loopback port 5230 by default. If NPM runs in a container or another host, choose a private bind address reachable by that proxy and restrict the port to the proxy using your firewall. Never trust all forwarded-header sources. Set `ReverseProxy__KnownProxies__0` to the source address the app actually sees (often the container bridge gateway).
5. Run migrations as the service account with the same environment and key directory. `systemd-run` reads the root-owned environment file without putting secrets in the command line:

   ```bash
   sudo systemd-run --wait --collect --pipe --unit=simplebudget-migrate \
     --property=User=simplebudget --property=Group=simplebudget \
     --property=WorkingDirectory=/opt/simplebudget \
     --property=EnvironmentFile=/etc/simplebudget/simplebudget.env \
     --setenv=ASPNETCORE_ENVIRONMENT=Production \
     --setenv=DataProtection__KeyPath=/var/lib/simplebudget/keys \
     /usr/bin/dotnet /opt/simplebudget/SimpleBudget.dll --migrate
   sudo systemctl daemon-reload
   sudo systemctl enable --now simplebudget
   sudo journalctl -u simplebudget -f
   ```

6. In NPM, forward `budget.example.com` to the app's private HTTP address/port, enable **Websockets Support**, select your SSL certificate and enable **Force SSL**. Apply `deploy/npm-advanced.conf` to disable buffering and extend streaming timeouts. Pass `X-Forwarded-Proto: https` and the client address; the app trusts these only from configured proxies. `AllowedHosts` must contain your public hostname. Do not place a separate proxy login in front of `/webhooks/plaid` or `/mcp`; these endpoints have their own authentication. The webhook must be reachable by Plaid.
7. Sign in, enable 2FA, remove the bootstrap environment variables, and restart the service. Verify `/health`, the Blazor connection, Plaid Link/OAuth, a sandbox webhook and an authenticated MCP call through the public HTTPS proxy before switching Plaid to production.

For upgrades: back up first, stop the service, replace the published files, run `--migrate` with the service configuration, then restart. Back up **both PostgreSQL and `/var/lib/simplebudget/keys`**. Losing the keys prevents existing Plaid tokens from decrypting and invalidates login cookies. The key directory contains sensitive key material; the service uses restricted filesystem permissions. Keep environment files root-readable only. For a different Linux architecture, publish for the matching runtime, or use this portable framework-dependent output with the matching ASP.NET runtime installed.

## Verification

Unit tests cover payday boundaries and month-end/leap-year recurrence. Integration tests create and destroy random databases on a supplied PostgreSQL instance. Use a dedicated local/test cluster and a role allowed to create databases:

```powershell
$env:BUDGET_TEST_POSTGRES='Host=127.0.0.1;Port=5432;Database=postgres;Username=budget_test;Password=YOUR_TEST_PASSWORD'
dotnet test tests/SimpleBudget.Tests/SimpleBudget.Tests.csproj
```

Tests exercise actual EF migrations, conservative safe-to-spend arithmetic, concurrent/idempotent payment recording, tenant isolation, pause/amount changes, Identity login, CSRF rejection, MCP authentication and token revocation, signed webhook checks, encrypted Plaid tokens and sync replay/removal. Plaid HTTP responses are simulated; live Plaid credentials, real bank Link and the target NPM/systemd deployment require environment-specific verification.
