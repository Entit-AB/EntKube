# EntKube MCP server

`entkube-mcp` exposes an EntKube tenant to any Model Context Protocol client —
Claude Desktop, Claude Code, or any MCP-capable agent — so a model can answer
questions about the fleet and, optionally, act on it.

It is an ordinary API client. It holds a scoped API token and talks to the same
public `/api/v1` surface any other integration would use; it has no privileged
path into EntKube. Whatever the token cannot do, the model cannot do.

## Setup

1. In EntKube, open the tenant → **API tokens** → **New token**.
2. Grant only the scopes the assistant needs. The read scopes (`fleet:read`,
   `apps:read`, `ops:read`, `logs:read`, `config:read`) cover every read tool; add a
   write scope only if you intend to let the model act.
3. Copy the token — it is shown once.
4. Build the server (`scripts/release.sh mcp`) or use a published binary.
5. Point your MCP client at it:

```json
{
  "mcpServers": {
    "entkube": {
      "command": "/usr/local/bin/entkube-mcp",
      "env": {
        "ENTKUBE_URL": "https://entkube.example.com",
        "ENTKUBE_TOKEN": "ekp_..."
      }
    }
  }
}
```

The token is passed by environment variable rather than as an argument so it does
not appear in the process list.

### Or connect to the server EntKube hosts

EntKube also runs the same server itself, so a client that speaks MCP over HTTP needs
no binary at all — only a URL and the token:

```json
{
  "mcpServers": {
    "entkube": {
      "type": "http",
      "url": "https://entkube.example.com/mcp",
      "headers": { "Authorization": "Bearer ekp_..." }
    }
  }
}
```

With Claude Code: `claude mcp add --transport http entkube https://entkube.example.com/mcp --header "Authorization: Bearer ekp_..."`.

The tier is part of the address, as the flags are for the binary:

| Address | Tier |
|---|---|
| `/mcp` | read |
| `/mcp/write` | write |
| `/mcp/destructive` | destructive (and write) |

It is the same server — the same tools, tiers and confirmations — reached over the
MCP Streamable HTTP transport and answered with plain JSON. Every tool call goes back
through EntKube's own `/api/v1` carrying the caller's token, so the token's scopes,
the tenant it is bound to and the audit trail work exactly as for any other API
client. The tools are built from the OpenAPI document this EntKube build serves.

- Authentication is the `Authorization: Bearer` header and nothing else: a signed-in
  browser session does not open it, and a request whose `Origin` names another site
  is refused.
- It keeps no session and pushes nothing, so `GET` and `DELETE` answer 405.
- Clients that can connect only through OAuth (claude.ai connectors, for one) cannot
  use it yet: it takes an API token, not an OAuth login.

## Two independent gates

The token's scopes are the real authority and are enforced server-side by EntKube.

On top of that, the MCP server shows a model only the tools at or below the tier it
was started with. A tool above that tier is not merely refused — it is absent from
`tools/list`, so a model never plans around a capability it does not have.

| Tier | Binary started with | Hosted address | What it covers |
|---|---|---|---|
| read | (default) | `/mcp` | Answers questions; changes nothing |
| write | `--allow-write` | `/mcp/write` | Changes that can be changed back: syncs, restarts, VM power actions, secret delivery, acknowledging findings |
| destructive | `--allow-destructive` (implies write) | `/mcp/destructive` | Loses data or changes what a customer is invoiced: deletes, price-sheet changes |

A destructive call must also carry a `confirm` argument that repeats its target — the
value of the route's last path parameter, such as the `clusterId` whose price sheet is
being deleted. A call without it, or with a different value, is refused before
anything is sent. MCP clients also see `readOnlyHint` and `destructiveHint`
annotations on each tool and use them to decide when to ask the user.

This is deliberate defence in depth: the caller is a language model rather than a
script whose behaviour someone reviewed, so handing the server a broadly-scoped
token should not by itself let a model change a cluster.

```json
"args": ["--allow-write"]
```

## Tools

**The tools are not written by hand. They are built from the API's OpenAPI
document**, so every API operation is a tool unless the API keeps it from agents:

- **Name** — `entkube_` plus the operationId in snake case: `ListClusters` →
  `entkube_list_clusters`, `SyncDeployment` → `entkube_sync_deployment`.
- **Description** — the operation's summary and description. Where a description
  names another operation (`` `GetCostHistory` ``), the tool sees the tool's name.
- **Arguments** — the operation's path and query parameters; a JSON request body
  becomes a `body` argument with its schema inlined.
- **Tier** — the operation's `x-entkube-agent-tier`. An operation without one is
  left out rather than guessed.

At startup the server fetches `/api/v1/openapi.json` from the EntKube it is connected
to, so its tools match that server exactly. If the document cannot be read, or the
server predates agent tiers, it uses the document it was built with
(`docs/openapi/v1.json`). stderr says which.

### Adding a tool

Add the API endpoint. That is all: give it `.WithSummary(...)` and
`.WithDescription(...)` (what a model reads to choose it), and it is a tool at the
tier its HTTP method implies — `GET` is read, `DELETE` is destructive, anything else
is a write. Declare a different tier with `.ForAgents(AgentExposure.Destructive, "why")`,
or keep it from agents entirely with `.NotForAgents("why")`. `AgentExposureDocumentTests`
fails if an operation has no summary, if a state-changing operation is labelled read,
or if an exclusion has no reason.

The same document drives the CLI's `entkube api <OperationId>` (see `docs/cli.md`), so
a new endpoint is reachable from both clients without either being edited.

### Kept from agents

- **Tickets** — they carry customers' correspondence, which here includes patient
  data. Passing it to a language model needs a DPA (§17) and the customer's approval
  (§18). Lifting this is a decision for whoever signs the agreement.
- **SCIM** — `scim:provision` reaches every user account across tenants; a tool that
  disables people's accounts is not one a model should hold.

### Renamed tools

The generated names replaced the hand-written ones. Prompts or allow-lists that named
the old tools need the new names:

| Old | New |
|---|---|
| `entkube_whoami` | `entkube_get_whoami` |
| `entkube_advisor_findings` | `entkube_list_advisor_findings` |
| `entkube_error_budgets` | `entkube_list_error_budgets` |
| `entkube_upgrades` | `entkube_list_upgrades` |
| `entkube_drift` | `entkube_list_drift` |
| `entkube_supply_chain` | `entkube_list_supply_chain_findings` |
| `entkube_cost` | `entkube_get_cost_report` |
| `entkube_cost_history` | `entkube_get_cost_history` |
| `entkube_cost_months` | `entkube_list_cost_months` |
| `entkube_cost_rate` | `entkube_get_cost_rate` |
| `entkube_rollouts` | `entkube_list_rollouts` |
| `entkube_disaster_recovery` | `entkube_get_disaster_recovery_posture` |
| `entkube_acknowledge_finding` | `entkube_acknowledge_advisor_finding` |
| `entkube_restart_workload` | `entkube_restart_deployment` |

Newly reachable: `entkube_sync_app_secrets` (write), `entkube_set_cost_rate` and
`entkube_delete_cost_rate` (destructive).

`entkube_get_cost_report` and `entkube_get_cost_history` are deliberately separate,
because they answer different questions and a model that conflates them gives a
confidently wrong answer. The first is a projection of the present; the second is the
ledger, and its figures carry a **completeness** fraction — anything below 1 makes the
total a floor rather than the amount.

## Notes on behaviour

- **`503` is not an error.** `entkube_list_drift` and `entkube_list_supply_chain_findings` return 503
  when no background sweep has completed. That means *unknown*, not *clean*, and
  the tool descriptions say so — the model is told to ask again later rather than
  to report all-clear.
- **An unscanned image is not a clean image.** The supply-chain tool description
  states this explicitly, because it is the most dangerous available misreading.
- **Argument mistakes come back as tool errors, not protocol errors**, so the model
  can read the message and retry rather than losing the turn.
- **Diagnostics go to stderr, never stdout.** stdout carries the JSON-RPC stream;
  anything else written there corrupts it and the client drops the connection.

## Protocol

MCP revisions `2025-06-18`, `2025-03-26` and `2024-11-05`; a client asking for one of
them is answered in it. The binary uses the stdio transport: newline-delimited
JSON-RPC 2.0, one message per line. The hosted server uses Streamable HTTP: one
`POST` per message (or batch), answered with `application/json`, a notification with
`202`. Only the `tools` capability is advertised — the server exposes
no resources or prompts, and claiming capabilities it does not implement would make
clients call methods that fail.
