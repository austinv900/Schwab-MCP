# Schwab MCP Server

A self-hosted [Model Context Protocol](https://modelcontextprotocol.io) server for the
[Charles Schwab Trader API](https://developer.schwab.com), built with .NET 11 and the official MCP C# SDK and packaged as a
Docker image. It gives any MCP client account data, market data, options analysis, studies, scans, alerts, webhooks and order entry.
Several people can share one server, each signed in to their own Schwab account.

> **This server can spend real money.** Orders are sent in one call, **without a confirmation step**. Trading is off until
> you set `MAX_ORDER_COST_USD`. This is an unofficial project, not connected with Schwab, and nothing it returns is
> financial advice.

> **Not yet tested against Schwab itself.** Development used a stand-in built from the
> [schwab-py](https://github.com/alexgolec/schwab-py) source. Start with read-only access and compare the numbers with
> thinkorswim. See [What is unconfirmed](#what-is-unconfirmed).

## Quick start

```bash
cp .env.example .env
sed -i "s|^TOKEN_ENCRYPTION_KEY=.*|TOKEN_ENCRYPTION_KEY=$(openssl rand -base64 32)|" .env
docker compose up -d --build
curl http://localhost:8080/healthz
```

### Register a Schwab app

Each person needs their own app:

1. Create an account at [developer.schwab.com](https://developer.schwab.com) and add an app.
2. Choose both **Accounts and Trading Production** and **Market Data Production**.
3. Set the callback address to `https://127.0.0.1`, or to `https://your-host/schwab/callback` if your server has a public
   address.
4. Wait until the app's status is **Ready For Use**. Approval can take some days.

You then have an **app key** and an **app secret**. Enter them on this server's sign-in page, not in `.env`.

### Connect a client

Claude Code, for example:

```bash
claude mcp add --transport http schwab http://localhost:8080/mcp
```

Then run `/mcp` in Claude Code and sign in. Your browser opens this server's page, where you enter the app key and secret,
choose **read only** or **read and trade**, and may set a lower limit per order. You then sign in on Schwab's own site; this
server never sees your Schwab password.

With a `https://127.0.0.1` callback, the browser ends on a page that can't load. Copy its whole address and paste it into the
sign-in page within about 30 seconds.

**claude.ai and other hosted clients** need a public HTTPS address: set `PUBLIC_BASE_URL` and `ALLOWED_APP_KEYS`, then add
`https://your-host/mcp` as a connector. **Clients that only support stdio** can use a bridge such as `mcp-remote`.

**Schwab ends every login after 7 days**, and nothing can extend it. Your client then asks you to sign in again. Alerts pause
until you do.

## Tools

| Area | Tools |
|---|---|
| Accounts | `get_connection_status` `list_accounts` `get_balances` `get_positions` `get_transactions` `disconnect` |
| Orders | `preview_order` `place_order` `replace_order` `cancel_order` `close_position` `roll_option_position` `list_orders` `get_order` |
| Market data | `get_quotes` `get_price_history` `get_movers` `get_market_hours` `search_instruments` `get_fundamentals` |
| Options | `get_option_expirations` `get_option_chain` `analyze_option_strategy` `calculate_theoretical_price` |
| Live data | `get_market_depth` `get_news_headlines` `get_futures_chart` `get_account_activity` |
| Analysis | `list_studies` `calculate_studies` `get_volume_profile` `analyze_symbol` `get_exposure` `get_performance` |
| Watchlists | `list_watchlists` `get_watchlist` `save_watchlist` `delete_watchlist` |
| Scans | `run_scan` `list_scans` `save_scan` `delete_scan` |
| Alerts | `create_alert` `list_alerts` `delete_alert` `get_triggered_alerts` |
| Webhooks | `register_webhook` `list_webhooks` `delete_webhook` `test_webhook` |

### Compared with thinkorswim

Schwab's public API offers less than thinkorswim, so some features are rebuilt here:

| thinkorswim feature | Here |
|---|---|
| Accounts, balances, positions, transactions, orders | From Schwab |
| Quotes, option chains, price history, movers, market hours, symbol search, fundamentals | From Schwab. Price history covers stocks and ETFs only |
| Market depth, news headlines, futures charts, order activity | From Schwab's live stream |
| Studies, scans, watchlists, alerts, option analysis, profit and loss | Calculated or stored here. **Not synced with thinkorswim** |
| thinkScript, chart drawings, paperMoney, analyst ratings, earnings calendar, saved orders | Not available |

- **Studies** can differ slightly from thinkorswim, mainly because of where the calculation starts.
- **Scans** test up to 200 symbols you name, a watchlist or a list of movers, never the whole market. Study conditions cover at most 60 of them.
- **Alerts** are checked every 30 seconds and trigger once. A "crosses" condition compares with the previous candle.
- **Futures charts** start at the first request and grow while they are used, because Schwab only streams them.
- **Performance** matches sales with the oldest purchases first. It isn't a tax record.

## How trading behaves

Supported: market, limit, stop, stop-limit and trailing stop orders for stocks and ETFs; options with up to 4 legs, including
covered calls; brackets and one-cancels-other. Futures, forex and crypto can't be ordered. Trailing stops only work for sells.

- **The limit counts the worst case.** `MAX_ORDER_COST_USD` is compared with the most an order can lose, including contract
  multipliers and spread widths. If that can't be worked out, the order is refused. The limit is per order, not per day.
- **Unlimited risk is refused.** Short stock and uncovered options need `ALLOW_UNDEFINED_RISK=true`.
- **Orders are never resent automatically.** If the connection drops, the tool says the outcome is unknown and to check
  `list_orders`. Calls that repeat an `idempotency_key` don't place a second order.
- **Every attempt is recorded** in the `order_log` table of the server's database.
- **Accepted doesn't mean filled.** Check with `get_order`.

Your MCP client may still ask before each call. Keep that on for the order tools if you want a confirmation step.

## Webhooks

A bot can have events sent to it instead of asking again and again. First allow its address in `.env`, for example
`ALLOWED_WEBHOOK_HOSTS=http://my-bot:9000`. The bot then calls `register_webhook`:

```json
{
  "url": "http://my-bot:9000/schwab",
  "events": ["order.filled", "order.rejected"],
  "headers": { "Authorization": "Bearer the-bots-own-token" }
}
```

`headers` is optional. Registering the same address again replaces its events, headers and secret, so a bot can do this at
every start. `test_webhook` checks that it works.

| Event | Sent when |
|---|---|
| `order.placed` | An order was accepted, including ones placed in thinkorswim |
| `order.partially_filled` / `order.filled` | Part or all of an order was filled |
| `order.canceled` / `order.rejected` / `order.expired` / `order.replaced` | An order ended another way |
| `alert.triggered` | An alert made with `create_alert` triggered |
| `login.ending` / `login.ended` | The Schwab login ends within a day, or has ended |

`order.*` and `*` stand for several. Each event is a JSON POST:

```json
{ "id": "evt_...", "type": "order.filled", "time": "...", "text": "Order filled: buy 10 F at 9.50 (order 123, account ****2345)",
  "content": "...", "data": { "order_id": "123", "status": "FILLED" } }
```

- **Check the signature.** Calls are signed as described by [Standard Webhooks](https://www.standardwebhooks.com), which has
  ready-made libraries, with the `secret` that `register_webhook` returned.
- **Expect repeats.** Failed calls are retried 7 times over about 21 hours. An event can arrive twice, with the same
  `webhook-id`, or out of order.
- **Fills arrive with a short delay**, because orders are checked every 15 seconds. Changes during a restart or outage are sent
  afterwards. Several changes between two checks are reported as their end result.
- **Nothing is watched while the Schwab login is over.** After the next sign-in, changes from that time are sent.
- With a plain `http` address, headers and events travel unencrypted. Only use that inside your own network.

## Configuration

Settings are environment variables. A mistyped value stops the server from starting.

| Variable | Default | Purpose |
|---|---|---|
| `TOKEN_ENCRYPTION_KEY` | required | 32 bytes in base64. Encrypts stored logins; changing it signs everyone out |
| `MAX_ORDER_COST_USD` | none | Largest possible loss per order. Blank means no trading tools; `none` means no limit |
| `ALLOW_UNDEFINED_RISK` | `false` | Allows short stock and uncovered options |
| `READ_ONLY` | `false` | Removes every tool that can trade |
| `PUBLIC_BASE_URL` | `http://localhost:8080` | Public address, without `/mcp`. Must be https unless it is localhost |
| `ALLOWED_APP_KEYS` | any | Schwab app keys that may sign in. Required unless `PUBLIC_BASE_URL` is localhost |
| `ALLOWED_REDIRECTS` | claude.ai, claude.com, chatgpt.com, vscode.dev, Cursor | Where sign-in may return to. localhost always works |
| `ACCESS_TOKEN_MINUTES` / `REFRESH_TOKEN_DAYS` | `30` / `30` | Token lifetimes for MCP clients |
| `LOGIN_ATTEMPTS_PER_MINUTE` | `30` | Per IP address |
| `ALERT_INTERVAL_SECONDS` | `30` | How often alerts are checked |
| `ALLOWED_WEBHOOK_HOSTS` | none | Where webhooks may be sent: `hooks.slack.com` (https), or a full address such as `http://my-bot:9000`. Blank turns webhooks off |
| `ORDER_CHECK_SECONDS` | `15` | How often orders are checked for users with an order webhook |
| `REQUESTS_PER_MINUTE` | `120` | Per user |
| `STREAM_IDLE_SECONDS` | `300` | When an unused live stream is closed |
| `DATABASE_PATH` | `/data/schwab-mcp.db` | Keep `/data` on a volume |

## Security

- **Use HTTPS for anything beyond localhost.** People enter their app secret on the sign-in page.
- Behind a reverse proxy, set `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` so sign-in limits see each person's address. Only do
  this if nobody can reach the container directly.
- App secrets, Schwab tokens, and webhook addresses, secrets and headers are stored encrypted. Watchlists, scans, alerts, the order log and events
  waiting to be sent are not, so protect the volume, and keep `TOKEN_ENCRYPTION_KEY` somewhere else.
- People are identified by the customer ID Schwab reports, and every request signs in by itself, so one person can't reach
  another's data. Account numbers are shortened to their last 4 digits.
- `disconnect` signs out every client of that person at once.

## What is unconfirmed

- **Hosting this for other people.** Schwab's individual API access may be meant for your own account only. Read their terms or
  ask them before inviting anyone.
- **Public callback addresses** for individual apps. If Schwab refuses yours, use `https://127.0.0.1`.
- **The limit of 120 requests a minute**, which is reported by others.
- **Request and response formats**, including the names of option combinations other than verticals. Check the first ones with
  `preview_order`.

## Development

```bash
dotnet test --solution SchwabMcp.slnx   # needs the .NET 11 SDK
docker build --target test .            # or without it
```

Tests use a fake Schwab and never contact the real one. CI fails below 85% of lines overall, or 95% of branches in `Trading/`
and `Auth/`.

To try the server without a Schwab account, run the fake and point the server at it:

```bash
dotnet run --project tests/SchwabMcp.FakeSchwab 9000
SCHWAB_API_URL=http://127.0.0.1:9000 DATABASE_PATH=./data/dev.db MAX_ORDER_COST_USD=1000 PUBLIC_BASE_URL=http://localhost:8080 \
  ASPNETCORE_HTTP_PORTS=8080 TOKEN_ENCRYPTION_KEY=$(openssl rand -base64 32) dotnet run --project src/SchwabMcp.Server
```

Sign in with app key `app-alice` and secret `secret-alice`.

### Releases

| Event | Published |
|---|---|
| Pull request | Nothing; builds, tests and smoke-tests the image |
| Push to `main` | `:edge` |
| Tag `v1.2.3` | `:1.2.3`, `:1.2`, `:latest` and a GitHub release |

Images go to `ghcr.io/austinv900/schwab-mcp`. To push to Docker Hub too, add a variable `DOCKERHUB_USERNAME` and a secret
`DOCKERHUB_TOKEN` in the repository's Actions settings.
