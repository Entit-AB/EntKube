# Role permissions

Every member of a tenant holds one role there, and the role grants each **permission** at a
**level**: None, View, Edit or Manage. A global administrator holds everything in every tenant.
Roles are edited under **Admin → Roles**, which shows each permission's levels in plain words and
how far each is checked yet.

The code: `Services/TenantPermissions.cs` (the catalog, `EffectivePermissions`),
`TenantRoleService.PermissionsForAsync`, and `Components/Pages/Shared/PermissionGuard.cs` — the
check every guarded write makes before it writes.

## How far each area is checked

| Area | Pages | Changes |
|---|---|---|
| Support (`/support/{tenant}`) | checked | checked — see [helpdesk.md](helpdesk.md#where-it-lives-and-who-may-do-what) |
| Customers (`/customers/{tenant}`) | checked | checked |
| Platform (the tenant page) | checked | being checked area by area; the roles page marks a row "changes not checked yet" until its area is done |

## The platform

The tenant page offers only the sections the role opens, and refuses a section, an app or a
cluster opened by its address. Opening a section needs **View**; what changes inside it needs
Edit or Manage of the same permission. Which permission opens which section is one table,
`Components/Pages/Tenants/TenantSections.cs`, and a test holds every section the page routes to
having an entry.

| Permission | Sections |
|---|---|
| Environments | environments; "+ Add environment" needs Manage |
| Clusters | clusters, a cluster's page, cloud connections; the new-cluster wizard needs Manage |
| Apps | an app's page |
| Deployments | workloads, and deploying inside an app |
| Groups | groups |
| Databases | databases, search |
| Storage, Cache, Container registry | their sections |
| Messaging | RabbitMQ, Kafka |
| Identity, directory & mail | identity (Keycloak), LDAP, mail |
| VPN | the VPN mesh |
| Monitoring | overview, logs, log analytics, errors, traces, synthetics, SLOs, metrics, infrastructure, dashboards, RUM, analytics, telemetry storage, routes & ingress, priorities |
| Secrets & certificates | vault, certificates, secret expiry |
| Alerting | alerts, alert rules, telemetry alerts, routing, notifications, providers, maintenance |
| Cost | cost & chargeback |
| Backups & restore | backups & restore |
| Lifecycle | blueprints, upgrades, drift, rollouts, supply chain |
| Governance & policies | namespaces, quotas, RBAC, network and Kyverno policies, mTLS |
| Virtual machines | virtual machines, and their console (Edit) |
| API tokens | API tokens |
| JIT cluster access | JIT access (Manage approves) |
| Audit Log | none yet — the roles page says "not checked yet" |

A cluster's page and an app's page open with Clusters: View and Apps: View, but their **tabs**
belong to their own subjects, and ask for those: a cluster's VPN and networking tabs need VPN, its
workloads Deployments, its logs and monitoring Monitoring, its policies Governance; an app's Vault
tab needs Secrets & certificates, its Databases tab Databases, and so on
(`TenantSections.ClusterTabs`, `TenantSections.AppTabs`). Showing a database password on an app's
page needs Secrets & certificates: View. The Environments section asks Clusters: View before it
shows a cluster's page or its CA trust, and Governance: View before its policies. In the customer
portal, which renders an app's page for the customer's own people, the portal's own roles decide.

Beyond the page:

- **API tokens** carry no more than their minter holds. Each scope needs the permission that does
  the same on the page: `fleet:read` Clusters: View and Virtual machines: View (it lists VMs), `components:write` Clusters: Edit,
  `components:manage` Clusters: Manage (installing, uninstalling, and an apply across a major chart version
  or with downtime — the page's top level),
  `blueprints:read` Lifecycle: View and Clusters: View (runs are on clusters), `blueprints:write` Lifecycle: Edit,
  `blueprints:manage` Lifecycle: Manage and Clusters: View (capturing a cluster reads it), `blueprints:bootstrap`
  Clusters: Manage, `blueprints:runs` (resume or cancel a run) Clusters: Edit, `blueprints:rollout` (start or
  promote a rollout) Lifecycle: Manage and Clusters: Manage; cancelling a rollout is `blueprints:write`, as the
  page's Lifecycle: Edit. `apps:read` Apps: View, `apps:write`
  Deployments: Edit, `kyverno:read`/`kyverno:write`/`kyverno:manage` Governance: View/Edit/Manage (custom
  YAML policies are Manage, as on the tab), `autoscaling:read` Deployments: View and `autoscaling:write`
  Deployments: Edit (their own scopes, not `apps:write`), `secrets:read`/`secrets:write`/`secrets:manage`
  Secrets: View/Edit/Manage (an app's vault; no scope reads a value back), `databases:read`/`databases:write`/`databases:manage`
  Databases: View/Edit/Manage (Postgres clusters; creating, importing, deleting or unregistering one, and deleting a database,
  are Manage, as on the tab; binding a database to a deployment is Edit, as on the app's page; Elasticsearch clusters
  too, as the Search tab sits under Databases: creating and deleting one are Manage, its users and an app's binding
  Edit; no scope reads a password),
  `caches:read`/`caches:write`/`caches:manage` Cache: View/Edit/Manage (Redis clusters; creating and deleting one are
  Manage, as on the tab; binding, unbinding, syncing, a key prefix and the switch to per-app users are Edit; no scope
  reads a password),
  `messaging:read`/`messaging:write`/`messaging:manage` Messaging: View/Edit/Manage (RabbitMQ brokers; creating and
  deleting one are Manage, as on the tab; binding, unbinding and syncing an app are Edit; no scope reads a password),
  `storage:read`/`storage:write`/`storage:manage` Storage: View/Edit/Manage (storage links; registering an AWS or
  Azure bucket, making a Cleura or CubeFS bucket, and deleting a link or a Cleura bucket are Manage, as on the tab;
  a bucket's CORS and policy, rotating a Cleura link's keys, and binding, unbinding and syncing an app are Edit;
  no scope reads a key),
  `incidents:read`/`incidents:write`/`incidents:manage` Incidents: View/Edit/Manage (opening an incident, the open
  ones grouped by cause, the on-call schedules and who is on call now are View; acknowledging, resolving, assigning,
  a note and re-sending one, and a shift's handover note, are Edit, as on the Incidents page, the fleet advisor, the
  Alerts tab and the On-Call page; adding, changing, taking out of service and deleting on-call schedules, and
  putting people on the rota or taking them off, are Manage, as on the On-Call page; no scope reads a notification
  channel's configuration),
  `alerts:read`/`alerts:write`/`alerts:manage` Alerting: View/Edit/Manage (maintenance windows, a cluster's
  Alertmanager alerts and silences, alert routing rules, telemetry alert rules, notification channels and
  the tenant's mail server and Graph registration;
  scheduling and deleting a window, adding a silence, adding, changing and deleting a rule, and switching a
  channel on or off or testing it are Edit, as on the tab; adding and deleting a channel are Manage, as on the
  Notification Channels page; saving and testing a notification provider are Edit and removing one is
  Manage, as on the Notification Providers page; asking which routing rule would catch an alert is View;
  no scope reads a channel's address, token or signing secret, or a provider's password or client secret,
  back; the incident figures are `ops:read`),
  `vms:write` Virtual machines: Edit, `ops:read`/`logs:read` Monitoring: View,
  `ops:write` Monitoring: Edit, `config:read` Cost: View, `config:write` Cost: Manage, the ticket
  scopes as in helpdesk.md. `scim:provision` is installation-wide and asks no tenant role.
- **The VM console** websocket needs Virtual machines: Edit, not only membership.
- **The fleet advisor** acknowledges and dismisses findings with Monitoring: Edit in the finding's
  tenant, and incidents with Incidents: Edit.
- **Alerts:** silencing needs Alerting: Edit; a remediation acts on the cluster and needs Clusters: Edit.

## Upgrades: nobody loses anything

Roles are versioned (`TenantRole.PermissionSchema`). A role older than the rules this build
enforces is carried across once — at startup, and straight after a backup is restored — so that its
members can do everything they could before; administrators tighten afterwards.

| Schema | What changed | What older roles get |
|---|---|---|
| 1 | support and customer permissions enforced | the most on every new support and customer permission |
| 2 | knowledge-base categories and deleting moved to Manage | Knowledge base: Edit raised to Manage |
| 3 | the platform's sections enforced | the most on every platform permission but JIT access, which is raised to at least View (approving stays Manage) |

A new tenant starts with three roles: **Administrator** (everything), **Member** (works the
platform, support and customers; Cost: View; no API tokens, portal access or JIT approval) and
**Viewer** (views, including the JIT queue; no secrets, API tokens or support tools).
