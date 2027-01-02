# EntKube CLI

`entkube` is a command-line client for the public API. It talks to the same
`/api/v1` surface as every other client, carrying an ordinary scoped API token —
there is no privileged path, so it can do exactly what the token permits and
nothing more.

## Setup

1. In EntKube, open the tenant → **API tokens** → **New token**, granting only the
   scopes the automation needs.
2. Build (`scripts/release.sh cli`) or use a published binary.
3. Point it at your instance:

```bash
export ENTKUBE_URL=https://entkube.example.com
export ENTKUBE_TOKEN=ekp_...
entkube whoami
```

Both can also be given as `--url` and `--token`. The environment form is preferred
in CI so the token does not appear in the process list or in build logs.

## Commands

```
whoami               Show the tenant and scopes this token has
clusters list        List registered clusters
components list      List components on a cluster (--cluster <id>)
apps list            List applications
deployments list     List deployments (optionally --app <id>)
deployments sync     Apply a deployment's manifests (--id <id>)
deployments restart  Restart one workload (--id <id> --workload <name>)
advisor              Operations Advisor findings
incidents            Alert incidents (--open for unresolved only)
feedback             In-app feedback (--status New|Triaged|Resolved|Dismissed)
logs query           Run a log query (--cluster <id> --query <text> [--minutes <n>])
synthetics           Synthetic checks and their uptime over 24 hours
errors               Error issues (--status Open|Resolved|Ignored)
slos                 Service level objectives and their error budgets
upgrades             Components behind their published chart versions
drift                Deployments changed outside EntKube
supply-chain         Running images joined to their vulnerability scans
cost                 Cost run rate by namespace
cost history         Cost actually incurred over a period (--from, --to, --group-by)
rollouts             Recent release watches and their verdicts
dr                   Backup and restore posture per cluster
vms list             KubeVirt virtual machines on a cluster (--cluster <id>)
vms start            Start a stopped VM (--cluster <id> --namespace <ns> --name <vm>)
vms stop             Stop a VM; the guest is shut down
vms restart          Restart a running VM
vms pause            Freeze a running VM in memory
vms unpause          Resume a paused VM where it was
vms migrate          Live-migrate a running VM to another node
tickets list         Open support tickets, worst first ([--view open|unassigned|reminders|escalated])
tickets search       Search all tickets, open and closed (--query 'tag:vpn status:open')
tickets show         One ticket with its links and history (--ticket <number>)
tickets tag          Add a tag (--ticket <number> --tag <tag>)
tickets untag        Remove a tag (--ticket <number> --tag <tag>)
tickets link         Link to another ticket (--ticket <number> --to <number> [--role related|parent|child])
tickets unlink       Remove a link (--ticket <number> --link <link-id>)
tickets merge        Merge a duplicate (--ticket <duplicate> --into <original> [--exclude-from-sla --reason <why>])
tickets reminder set    Set a reminder (--ticket <number> --at <UTC time> [--note <text>])
tickets reminder clear  Clear it (--ticket <number>)
tickets note         Add a note; internal unless --customer-visible (--ticket <number> --text <text>)
```

These commands change something; everything else is read-only:

| Commands | Scope |
|---|---|
| `deployments sync`, `deployments restart`, `secrets sync` | `apps:write` |
| `api SetComponentValues`, `api ApplyComponent` | `components:write` |
| `api InstallComponent`, `api UninstallComponent`, `api ApplyBreakingComponentChange` | `components:manage` |
| `vms start`, `stop`, `restart`, `pause`, `unpause`, `migrate` | `vms:write` |
| `advisor ack` | `ops:write` |
| `cost rates clear` | `config:write` |
| `tickets tag`, `untag`, `link`, `unlink`, `merge`, `reminder set`, `reminder clear`, `note` | `tickets:write` |

`tickets list`, `tickets search` and `tickets show` need `tickets:read`. **A ticket carries what customers wrote**,
which for the support agreement includes patient data, so a token with `tickets:read` is a
token that can read it. The MCP server has no ticket tools for that reason.

A read-only token cannot invoke any of them, even by accident. There is no `vms delete`:
deleting a VM destroys the disks it imported, so it stays in the UI, which also refuses it
while the VM has published ports.

## Any operation: `entkube api`

The commands above print tables for the questions asked most often. `entkube api`
reaches **every** operation under `/api/v1`, by its own name, without a command
having been written for it. It reads the operations from the API's OpenAPI document
(the connected server's own, or the one built into the binary), so a new endpoint is
reachable the moment the server has it.

```bash
entkube api list                                   # every operation, its route and tier
entkube api GetCostHistory --help                  # what one does and the options it takes
entkube api ListClusterComponents --cluster-id 3f2...
entkube api ListDeployments --app-id 9c1... --json
entkube api SetCostRate --cluster-id 3f2... --body @rates.json --confirm 3f2...
```

- **Name** — the operationId, in any case or in kebab case (`list-clusters`).
- **Options** — each path and query parameter, in kebab case (`--cluster-id`) or its
  own spelling (`--clusterId`).
- **Body** — `--body` takes JSON inline, or `@path` to read it from a file.
- **Destructive operations** (deletes, and changes to what a customer is invoiced)
  need `--confirm` repeating their target, such as the cluster id whose price sheet
  is being deleted. Without it nothing is sent and the command exits 2.
- **Output, exit codes, `--json` and `--fail-on-results`** behave as for every other
  command.

Rolling out a new chart version, for example, is three calls — look, change, apply:

```bash
entkube api GetDeployment --deployment-id 7a4... --json | jq .helm
entkube api SetDeploymentChart --deployment-id 7a4... --body '{"version":"1.3.0"}'
entkube api SyncDeployment --deployment-id 7a4...
```

A change to a deployment's chart, Helm values, Git source or manifests is stored, not
applied: nothing reaches the cluster until `SyncDeployment` (or, for a Git deployment
with auto-sync, the Git sync loop). Each answers with the value it replaced, so the
same call with `previous` undoes it.

Cluster blueprints are reached this way — there is no table command for them:

```bash
entkube api ListBlueprints
entkube api GetBlueprint --blueprint-id 7a0...           # steps, parameters (passwords withheld), variables
entkube api AddBlueprintStep --blueprint-id 7a0... \
    --body '{"type":"component","key":"cert-manager"}'
entkube api PreviewBlueprintVariables --blueprint-id 7a0... --cluster-id 3f2...
entkube api BootstrapCluster --cluster-id 3f2... --body '{"blueprintId":"7a0..."}'
entkube api GetBootstrapRun --cluster-id 3f2... --run-id 51c...
entkube api StartBlueprintRollout --blueprint-id 7a0... \
    --body '{"clusterIds":["3f2...","8d4..."],"autoAdvance":false}'
```

A step's passwords are never shown; `UpdateBlueprintStep` keeps a withheld one it is
not sent. Bootstrapping and rolling out queue runs that execute in the background:
follow them with `GetBootstrapRun` and `ListBlueprintRollouts`.

Kyverno policies and autoscalers have no command of their own; they are reached this way.
A token needs `kyverno:write` to switch built-in policies and apply them, `kyverno:manage`
for custom YAML policies, and `autoscaling:write` for autoscalers:

```bash
entkube api SetKyvernoPolicy --environment-id 7a4... --policy-type RestrictImageRegistries \
    --body '{"mode":"Enforce","values":["registry.example.com"]}'
entkube api ApplyKyvernoPolicies --environment-id 7a4...
entkube api GetKyvernoPolicyResults --environment-id 7a4... --json
entkube api CreateAutoscaler --app-id 9c1... --environment-id 7a4... \
    --body '{"kind":"Hpa","name":"web","targetName":"web","minReplicas":2,"maxReplicas":8,"targetCpuUtilization":70}'
entkube api ApplyAutoscalers --app-id 9c1... --environment-id 7a4...
```

A custom policy must be a validating one — a `NamespacedValidatingPolicy`,
`NamespacedImageValidatingPolicy`, or a legacy `Policy` whose rules only validate —
because applying puts it into every app namespace of the environment.

An app's vault has no command of its own either. A token needs `secrets:read` to list an
app's secrets as metadata, `secrets:write` to store, rotate, re-scope, roll back and point them
at a cluster, and `secrets:manage` to delete them. **No operation returns a value**: revealing
one is done on the app's Vault tab, by a person.

```bash
entkube api ListAppSecrets --app-id 9c1... --environment-id 7a4... --json
entkube api SetAppSecret --app-id 9c1... --body '{"name":"DB_PASSWORD","value":"...","environmentId":"7a4..."}'
entkube api ConfigureAppSecretSync --app-id 9c1... --secret-id 52e... \
    --body '{"enabled":true,"clusterId":"0d8...","secretName":"shop-db"}'
entkube api SyncAppSecrets --app-id 9c1...
```

Postgres clusters (CloudNativePG) are reached the same way. A token needs `databases:read` to
list them and their databases, `databases:write` for the everyday work — growing storage,
restarting, re-applying, adding and importing databases, rotating passwords, delivering
credentials and binding a database to a deployment — and `databases:manage` to create, import,
delete or unregister a cluster and to delete a database. **No operation returns a password**:
credentials go from the vault into Secrets, and only the Secrets' names come back.

```bash
entkube api CreatePostgresCluster \
    --body '{"kubernetesClusterId":"0d8...","name":"orders","namespace":"databases","storageLinkId":"5b1..."}'
entkube api GetPostgresCluster --postgres-cluster-id 2e7... --json
entkube api CreatePostgresDatabase --postgres-cluster-id 2e7... --body '{"name":"orders"}'
entkube api AddPostgresBinding --deployment-id 61f... \
    --body '{"databaseId":"c40...","secretName":"shop-db"}'
```

A cluster EntKube has no way into is not deleted: `DeletePostgresCluster` refuses rather than
forget a cluster that would keep running. An adopted one is let go with `UnregisterPostgresCluster`.

Backups are read from the cluster itself, so listing them needs a way in: when EntKube has
none the answer is a refusal, never an empty list. Taking a backup, setting the schedule and
limits, and a rolling upgrade within the cluster's major version are `databases:write`;
restoring into a new cluster and cleaning up old backups are `databases:manage`.

```bash
entkube api ListPostgresBackups --postgres-cluster-id 2e7... --json
entkube api BackUpPostgresCluster --postgres-cluster-id 2e7...
entkube api SetPostgresBackupSettings --postgres-cluster-id 2e7... \
    --body '{"schedule":"0 0 2 * * *","retentionDays":14,"maxBackups":10}'
entkube api RestorePostgresCluster --postgres-cluster-id 2e7... \
    --body '{"name":"orders-copy","backupId":"20261201T020000"}'
entkube api UpgradePostgresCluster --postgres-cluster-id 2e7... --body '{"version":"18.1"}'
```

A major upgrade and a restore over the running cluster take the cluster offline, and are
`databases:manage`. Agents get both only from the destructive tier.

- **`MajorUpgradePostgresCluster`** runs pg_upgrade on the cluster's own volumes (CloudNativePG
  1.26 or later). It needs a completed backup from the last 24 hours to go back to; send
  `"withoutRecentBackup": true` to go ahead without one, if the data can be lost. Backups then go
  to a new folder in the bucket.
- **`RestorePostgresClusterInPlace`** deletes the cluster and recovers it under its own name, so
  applications keep their connection strings. Name either a `targetTime` or the `backupId` of a
  completed backup. Everything written after that moment is gone.

```bash
entkube api MajorUpgradePostgresCluster --postgres-cluster-id 2e7... --body '{"version":"18"}'
entkube api RestorePostgresClusterInPlace --postgres-cluster-id 2e7... \
    --body '{"targetTime":"2026-12-01T14:30:00Z"}'
```

Each refuses before it changes anything when it cannot go through. Before a restore in place
deletes the cluster, the running cluster commits and archives its latest changes, so the recovery
can find the moment; a cluster that cannot is not deleted, and `RestorePostgresCluster` into a new
cluster is the way to restore it. Once it has started changing
the cluster, it runs to its end even if the caller gives up, so a timed-out call is not a stopped
one: read the cluster's `status` with `GetPostgresCluster`. A restore in place answers once the
old volumes are gone and the recovery is written, which can take minutes. If it fails after the
delete, the cluster is `Failed` and its backups are untouched; restoring again carries on.

MongoDB clusters (the MongoDB Community Operator) take the same scopes. `databases:read` lists
them, their databases, their live members and their backups; `databases:write` restarts and resizes a cluster,
creates databases, records the ones already on an adopted cluster, rotates passwords, delivers
credentials, binds a database to a deployment, backs a cluster up and sets its backup schedule;
`databases:manage` creates, adopts, deletes and unregisters a cluster, deletes or unregisters a
database, and cleans up old backups. As with Postgres, **no operation returns a password**, and
an adopted cluster's connection string never comes back either.

```bash
entkube api CreateMongoCluster \
    --body '{"kubernetesClusterId":"0d8...","name":"catalog","namespace":"databases","members":3}'
entkube api GetMongoCluster --mongo-cluster-id 4a2... --json
entkube api CreateMongoDatabase --mongo-cluster-id 4a2... --body '{"name":"shop"}'
entkube api ResizeMongoCluster --mongo-cluster-id 4a2... --body '{"memoryLimit":"2Gi"}'
entkube api AddMongoBinding --deployment-id 61f... \
    --body '{"databaseId":"d93...","secretName":"shop-mongo"}'
```

A cluster EntKube created is deleted; one it adopted is unregistered, and EntKube does not
rewrite an adopted cluster's spec, so `ResizeMongoCluster` refuses it. Databases follow the same
split: `CreateMongoDatabase` and `DeleteMongoDatabase` on a cluster EntKube created,
`RegisterMongoDatabase` and `UnregisterMongoDatabase` on an adopted one. Deleting a database drops
its owner on the server, so the application can no longer log in; when MongoDB refuses, the
database is kept and the refusal comes back in MongoDB's words.

`RotateMongoDatabasePassword` changes the owner's password in place, so the owner keeps its login
and its roles. When MongoDB refuses, the old password still works and stays in the vault. The new
one is delivered to the cluster's namespace and every bound deployment; if that delivery fails,
the answer says so, and `SyncMongoDatabaseCredentials` delivers it again. It is refused on an
adopted cluster, where EntKube has no admin login.

A MongoDB backup is a Job that dumps the cluster and uploads the archive to its backup storage.
`BackUpMongoCluster` starts one and answers it `Running`; `ListMongoBackups` reads the cluster's
backup Jobs and shows how each ended, and says why when it cannot read them, rather than answering
with an empty list. `GetMongoBackupSchedule` checks the scheduled-backup CronJob on the cluster:
a stored schedule only means EntKube intends one, and its `problem` says what is wrong.
`SetMongoBackupSettings` takes a cron of five fields; a schedule needs backup storage.
`CleanUpMongoBackups` deletes the oldest completed backups beyond `maxBackups`, after which the
portal cannot restore from them, though their archives stay in the bucket. Agents get it only
from the destructive tier.

```bash
entkube api BackUpMongoCluster --mongo-cluster-id 4a2...
entkube api ListMongoBackups --mongo-cluster-id 4a2... --json
entkube api SetMongoBackupSettings --mongo-cluster-id 4a2... --body '{"schedule":"0 2 * * *","maxBackups":14}'
```

Restores, upgrades, migrations and Atlas imports of MongoDB clusters are not in the API yet: each
stays on the page until it has been tried on a live cluster and found safe.

Redis clusters (the OT-Container-Kit Redis Operator) take scopes of their own, as the Cache tab
has its own permission. `caches:read` lists them, the apps bound to each, and their live leaders,
followers and pods; `caches:write` binds a Redis to a deployment, unbinds and syncs it, changes the
keys an app may use, and switches an older Redis to per-app users; `caches:manage` creates and
deletes a Redis. **No operation returns a password**: the admin password and each app's own go
from the vault into Secrets, and an answer names the Secret and the user an app connects as.

```bash
entkube api CreateRedisCluster \
    --body '{"kubernetesClusterId":"0d8...","name":"cache","namespace":"caching"}'
entkube api GetRedisCluster --redis-cluster-id 7c1... --json
entkube api AddRedisBinding --deployment-id 61f... \
    --body '{"redisClusterId":"7c1...","secretName":"shop-redis","keyPrefix":"shop"}'
entkube api SetRedisKeyPrefix --deployment-id 61f... --binding-id b40... --body '{"keyPrefix":"shop-v2"}'
```

A binding gives the app a Redis user of its own, confined to its key prefix, and writes `REDIS_HOST`,
`REDIS_PORT`, `REDIS_USERNAME`, `REDIS_PASSWORD`, `REDIS_URL` and `REDIS_KEY_PREFIX` into the
Secret named; other keys in that Secret are left alone. Without `keyPrefix` the prefix is made from
the app's and deployment's names, as on the page; every key is only given with `allKeys: true`.
A binding whose first delivery fails is not kept. Unbinding revokes the user first, and keeps the
binding when it cannot, so an app is never shown unbound while its password still works.

`SwitchRedisToPerAppUsers` moves every app bound to a Redis 7 made before per-app users onto a user
of its own; its pods restart one at a time, and apps keep working on the admin password until
each is moved. Apps bound before the switch still know that password. A Redis 6 cannot be
switched. `DeleteRedisCluster` destroys everything cached in it; apps bound to it keep their
`REDIS_*` keys, which then open nothing.

RabbitMQ brokers take the Messaging tab's permission: `messaging:read` lists them, the apps bound to
each, and whether each is serving; `messaging:write` binds a broker to a deployment, unbinds and
syncs it; `messaging:manage` creates and deletes a broker. **No operation returns a password**: the
broker's admin password and each app's own stay in the vault and in Secrets, and an answer names
the Secret and the user an app connects as.

```bash
entkube api CreateRabbitMQCluster \
    --body '{"kubernetesClusterId":"0d8...","name":"events"}'
entkube api GetRabbitMQCluster --rabbitmq-cluster-id 5e2... --json
entkube api AddRabbitMQBinding --deployment-id 61f... \
    --body '{"rabbitMQClusterId":"5e2...","vhost":"/shop","queue":"orders","secretName":"shop-amqp"}'
```

A binding gives the app a user of its own with full rights on one vhost (`/` when none is sent; it
must already exist on the broker), and writes `RABBITMQ_HOST`, `RABBITMQ_PORT`, `RABBITMQ_VHOST`,
`RABBITMQ_USERNAME`, `RABBITMQ_PASSWORD` and `RABBITMQ_URL`, with `RABBITMQ_QUEUE` and
`RABBITMQ_EXCHANGE` when given, into the Secret named; other keys in it are left alone, but two
bindings of one deployment may not share it. A binding whose first sync fails is not kept.
Unbinding takes the app's user off the broker first, and keeps the binding when it cannot.

A broker adopted from a Helm chart is read and bound to like any other, but `DeleteRabbitMQCluster`
only makes EntKube forget it (`brokerDeleted: false`), and refuses while apps are bound to it. For a
broker EntKube made it destroys every message in it. Changing a broker's version, replicas or
storage, its vhosts, queues, exchanges, users and permissions, and its backups are not in the API yet.

Elasticsearch clusters (ECK) take the Databases scopes, as the Search tab sits under Databases:
`databases:read` lists clusters, their users and the apps bound to them; `databases:write` makes
users, changes and re-applies their access, deletes them, and binds, unbinds and syncs an app;
`databases:manage` creates and deletes a cluster. **No operation returns a password**: a user's
goes into the Secret `es-user-{username}` in the cluster's namespace, and an app's binding into
the app's own Secret.

```bash
entkube api CreateElasticsearchCluster \
    --body '{"kubernetesClusterId":"0d8...","name":"logs","hot":{"count":3,"storage":"200Gi"}}'
entkube api GetElasticsearchCluster --elasticsearch-cluster-id 9b4... --json
entkube api CreateElasticsearchUser --elasticsearch-cluster-id 9b4... \
    --body '{"username":"shop","indexPattern":"shop-*","access":"Writer","kibanaAccess":"Read"}'
entkube api AddElasticsearchBinding --deployment-id 61f... \
    --body '{"elasticsearchClusterId":"9b4...","userId":"a07...","secretName":"shop-search"}'
```

A new cluster gets what the page gives it unless told otherwise: namespace `search`, version
9.5.0 (8.x or 9.x), three masters (500m, 2Gi, 5Gi), two hot nodes (1 CPU, 4Gi, 100Gi), no warm,
cold or ingest tier, and one Kibana (500m, 1Gi); a tier left out, or a field of one, keeps its
default. Each tier takes `count`, `cpu`, `memory` and `storage`, and `kibana` takes `enabled`,
`count`, `cpu` and `memory`; `storageClass`, `allowMmap` (true when not sent) and `zoneAware` are
optional. The name starts with a letter and is at most 36 characters. Masters must be odd, a
cluster with no data tier is exactly one node that does everything, and every node has at least
1Gi. The Kubernetes cluster must run the eck-operator component. When it has not the room for
the topology the create is refused, listing what does not fit; send `"acknowledgeCapacity": true`
only when the cluster is about to grow.

A user is a username of lower-case letters, digits and `-` (at most 63), an `indexPattern`
(`shop-*`), an `access` of `Viewer`, `Writer` or `Manager`, and a `kibanaAccess` of `None` (when
not sent), `Read` or `All`, optionally in one `kibanaSpaceId`. Elasticsearch's built-in users and
EntKube's own exporter user are refused. A user Elasticsearch did not take is kept with its
`lastError`, and `ApplyElasticsearchUser` tries again. `SetElasticsearchUserAccess` sends the
whole access, as the form does; when Elasticsearch refuses it, the old access stays.
`DeleteElasticsearchUser` refuses a user apps are bound as, and keeps one Elasticsearch could not
take off.

A binding writes `ELASTICSEARCH_URL`, `ELASTICSEARCH_USERNAME`, `ELASTICSEARCH_PASSWORD` and
`ELASTICSEARCH_CA_CRT` into the Secret named (`elasticsearch` when none is sent); other keys in it
are left alone, but two Elasticsearch bindings of one deployment may not share it. Unbinding takes
those keys out first, and keeps the binding when it cannot; the user stays on the cluster.

`DeleteElasticsearchCluster` destroys every index in it. Its bindings go with it, and their keys
are taken out of each app where EntKube can reach the app's cluster; it is refused when EntKube has
no kubeconfig for the cluster it runs on. ILM policies, data views, ingest pipelines, Kibana
spaces, remote clusters, monitoring, snapshots and restores, version upgrades, password resets and
changing a cluster's topology are not in the API yet.

Storage links take the Storage scopes: `storage:read` lists links, the apps bound to each, and a
Cleura, CubeFS or MinIO link's buckets, CORS rules and policy as the object store reports them now;
`storage:write` replaces a bucket's CORS rules and policy, rotates a Cleura link's keys, and binds,
unbinds and syncs an app; `storage:manage` registers an AWS S3 or Azure Storage bucket, makes a
Cleura or CubeFS bucket, and deletes a link or a Cleura bucket. **No operation returns a key**: a
link's access key and secret key go into the vault, and reach an app only as the Secret a binding
names.

```bash
entkube api ListStorageLinks --json
entkube api CreateCleuraBucket \
    --body '{"environmentId":"3c1...","openStackConnectionId":"7e2...","bucketName":"shop-media"}'
entkube api SetStorageCors --storage-link-id 5d9... \
    --body '{"rules":[{"allowedOrigins":["https://shop.example.com"]}]}'
entkube api AddStorageBinding --deployment-id 61f... --body '{"storageLinkId":"5d9..."}'
entkube api SyncStorageBinding --deployment-id 61f... --binding-id b20...
```

`CreateStorageLink` registers a bucket in AWS (`AwsS3`) or Azure (`AzureStorage`) with the keys to
use for it, and checks nothing in that cloud. A Cleura bucket is made through one of the tenant's
OpenStack connections with `CreateCleuraBucket`, keys and all, and recorded only once it exists. A
CubeFS bucket is made with `CreateCubeFsBucket` on an installed CubeFS, through its object
gateway's Service in the CubeFS's namespace, as the CubeFS user whose keys are sent; the link is
recorded before the gateway is asked, and stays when the gateway refuses. MinIO is retired and is
not registered here. Bucket names follow S3's rules.

A CORS rule needs `allowedOrigins` (`*` or `scheme://host[:port]`); what it leaves out is the
page's default: methods GET, PUT, POST and DELETE (HEAD is the only other), headers `*`, and an
hour. The rules sent replace all of them, and an empty list removes them. A policy is the JSON
document as a string, and `null` removes it. Only Cleura, CubeFS and MinIO buckets are managed
here; an AWS or Azure link's are refused. `RotateStorageCredentials` makes new keys for a Cleura
link and the old ones stop working; bound apps get the new ones on their next sync.

A binding writes `STORAGE_ENDPOINT`, `STORAGE_BUCKET`, `STORAGE_REGION`, `STORAGE_ACCESS_KEY` and
`STORAGE_SECRET_KEY` into the Secret named (`storage` when none is sent) when it is synced. One
deployment may not bind a link twice, nor have two storage bindings write one Secret.
`DeleteStorageLink` forgets a link and its keys but leaves the bucket; `DeleteCleuraBucket` deletes
a Cleura bucket with every object in it. Both are refused while anything is bound to the link.
Changing a link, registering MinIO, and the zero-touch CubeFS backup target are not in the API yet.

Incidents take the Incidents scopes, at the Incidents page's levels: `incidents:read` opens one
incident with its labels, notes and where it was sent, and lists the open incidents grouped by
cause; `incidents:write` acknowledges, resolves, assigns, writes a note on, and re-sends one, and
acknowledges or resolves many at once. Maintenance windows and a cluster's Alertmanager take the
Alerting scopes: `alerts:read` lists windows, and a cluster's alerts and silences as Alertmanager
holds them now; `alerts:write` schedules and deletes windows, and adds and ends silences. The analytics
tab's figures (`GetIncidentStats`) are `ops:read`, beside `ListIncidents`. **No operation returns a
notification channel's configuration**: a delivery is told by the channel's name and type, and
anything from its webhook address, tokens or signing secret that turns up in an error is replaced
by `[redacted]`.

```bash
entkube api ListIncidentGroups --json
entkube api GetIncident --incident-id 9b3...
entkube api AcknowledgeIncident --incident-id 9b3...
entkube api AcknowledgeIncidents --body '{"ids":["9b3...","4e1..."]}'
entkube api AddIncidentNote --incident-id 9b3... --body '{"content":"Rolled back to 4.2.1"}'
entkube api CreateMaintenanceWindow \
    --body '{"title":"Node upgrades","clusterId":"7f0...","startsAt":"2027-01-10T20:00:00Z","endsAt":"2027-01-10T22:00:00Z"}'
entkube api CreateSilence --cluster-id 7f0... \
    --body '{"matchers":[{"name":"alertname","value":"ApiDown"}],"durationHours":2,"comment":"Deploying the fix"}'
entkube api ExpireSilence --cluster-id 7f0... --silence-id 3c2... --confirm 3c2...
```

What the token does is recorded as `api-token:<token name>`: who acknowledged, who wrote a note,
who made a window or a silence. A write that would change nothing is refused (409) rather than
answered as done: acknowledging an incident that is not firing, resolving one already resolved.
`AcknowledgeIncidents` and `ResolveIncidents` take 1 to 1000 ids and refuse the whole list (404,
naming none) when any of them is not the tenant's; otherwise they answer which changed and which
were already as asked. `ReNotifyIncident` pages people: it answers how many channels the incident
really went to, 0 when none is switched on, their filters skip it, or the send failed.

A maintenance window needs a title, a start and an end after it, in UTC (a time without an offset
is read as UTC); `kind` is `Planned` (the default, which owes the agreement's notice) or
`Emergency`. A window on a cluster that is not the tenant's is not found. Deleting a past window
counts its downtime against the agreement again, so it is a destructive tool to an agent. A silence
takes 1 to 10 exact `label=value` matchers (no regular expressions or not-equals, as on the page),
1 to 168 hours (2 when not given) and a comment saying why. `ExpireSilence` ends one now, by the
`id` `ListSilences` gives it, and its alerts come through again at once, so like every delete it is
a destructive tool that repeats the silence's id in `--confirm`. One that has already ended is
refused (409) rather than answered as ended, and one Alertmanager no longer holds is not found.
A cluster with no kube-prometheus-stack has no Alertmanager to ask (409).

Alert routing rules and telemetry alert rules take the Alerting scopes too: `alerts:read` lists
and shows them and asks which routing rule would catch an alert (`MatchAlertRoutingRule`, which
sends and changes nothing); `alerts:write` adds, replaces and deletes them and switches a
telemetry rule on or off.

```bash
entkube api ListAlertRoutingRules --json
entkube api CreateAlertRoutingRule \
    --body '{"name":"payments to their pager","channelId":"c41...","matchLabelKey":"team","matchLabelValue":"payments"}'
entkube api MatchAlertRoutingRule --alert-name ApiDown --severity critical --labels team=payments,pod=api-0
entkube api CreateTelemetryAlertRule \
    --body '{"name":"billing errors","kind":"LogErrorRate","namespace":"billing","threshold":5,"windowMinutes":5}'
entkube api SetTelemetryAlertRuleEnabled --rule-id 2a7... --body '{"enabled":false}'
```

A routing rule's first match decides: the alert goes to that rule's channel only, or a
`suppressIncident` rule drops it before it becomes an incident; an alert no rule catches goes to
every switched-on channel. A rule's channel must be one of the tenant's own — a channel a customer
keeps in the portal is not found, like a stranger's. A label condition is never met by an alert
whose labels cannot be read. Replacing a rule replaces all of it. A telemetry rule raises an
incident when what it watches crosses `threshold` over `windowMinutes`; a RUM rule needs a RUM site
with a cluster linked, and its incident is filed on that cluster. Rules a synthetic check or an
objective owns are listed with `managedBy` and refused (409) here: they are changed on that check's
or objective's page. Switching a rule off, saving it switched off or deleting it resolves the incidents it has open, and
moving it to one cluster resolves those it has open on any other: nothing would look at them again.

Notification channels take the Alerting scopes at the Notification Channels page's levels:
`alerts:read` lists and shows them with their latest deliveries, `alerts:write` switches one on or
off and sends a test through it (`TestNotificationChannel`), and `alerts:manage` adds and deletes
them.

```bash
entkube api ListNotificationChannels --json
entkube api CreateNotificationChannel \
    --body '{"name":"payments pager","type":"Webhook","webhookUrl":"https://pager.example.com/hook","bearerToken":"...","severityFilter":"CriticalOnly"}'
entkube api TestNotificationChannel --channel-id 5be...
entkube api DeleteNotificationChannel --channel-id 5be...
```

A channel is answered by what it is and how it sends (`transport`: SlackWebhook, TeamsWebhook,
TeamsGraph, Email or Webhook), never by where: its webhook address, bearer token, signing secret and
e-mail recipient are given when it is added and never read back — `hasBearerToken` and
`hasSigningSecret` say only whether a webhook has them, and a delivery's error has the configuration
taken out of it. A Teams channel is an incoming webhook (`webhookUrl`) or is posted through the
tenant's Microsoft Graph registration (`teamId` and `teamsChannelId`, refused with 409 when none is
switched on). The tenant's channels keep a name each (409). A test is a real message to whoever
reads the channel; `delivered` false is an answer, and `problem` says why — what the receiver
answered, why the destination was refused, or that no mail server is set up. Deleting a channel
deletes the routing rules that send to it, and the answer names them; what they caught goes to the
next rule that matches, or to every switched-on channel. Channels a customer keeps in the portal are
theirs and are not found here.

The tenant's notification providers — its own mail server and the Microsoft Graph registration
Teams channels post through — take the Alerting scopes at the Notification Providers page's levels:
`alerts:read` reads both (`GetNotificationProviders`), `alerts:write` saves and tests either, and
`alerts:manage` removes them.

```bash
entkube api GetNotificationProviders --json
entkube api SaveSmtpProvider --body @smtp.json
entkube api TestSmtpProvider --body '{"host":"smtp.example.com","port":587,"username":"alerts","recipient":"ops@example.com"}'
entkube api DeleteSmtpProvider
```

Neither the mail password nor the client secret is ever answered: `hasPassword` and
`hasClientSecret` say only that one is saved. Left out of a save or a test, the saved one is used,
but only while the host, port, username and SSL setting (or the directory and client id) are those
it was saved for; otherwise it has to be given again (400). A mail server on a loopback, link-local
or private address is refused (400) before anything is stored or dialled, unless it is the
installation's own relay or the installation allows private targets (see [webhooks](webhooks.md)). A
test sends one real e-mail, or asks Entra ID for a token; `succeeded` false is an answer, and
`problem` is what the server or Entra ID said. Removing the mail server answers
`fallsBackToInstallation`: whether e-mail now goes out through the installation's mail server, from
its address, or stops.

The on-call rota takes the Incidents scopes at the On-Call page's levels: `incidents:read` lists
the schedules with their shifts and says who is on call now (`GetOnCallNow`), `incidents:write`
writes a shift's handover note, and `incidents:manage` adds, renames, takes out of service and
deletes schedules, and puts people on the rota or takes them off.

```bash
entkube api GetOnCallNow --json
entkube api AddOnCallShift --schedule-id 3fa... \
    --body '{"assigneeName":"Alice Smith","assigneePhone":"+46 70 123 45 67","startsAt":"2027-01-04T07:00:00Z","endsAt":"2027-01-04T16:00:00Z"}'
entkube api UpdateOnCallSchedule --schedule-id 3fa... --body '{"isEnabled":false}'
```

A shift carries how to reach whoever is on it — `assigneeEmail`, `assigneePhone`,
`assigneeTeamsHandle` — and its times are UTC. A schedule out of service (`isEnabled` false) is
passed over when the platform asks who is on call, so nobody on it is paged. Somebody covering who
is not our own staff (`affiliation` Subconsultant or Partner) is named from the tenant's §18
register in `subconsultantId`; without one, or with one not in the register, the shift is 400, and
when §18 does not yet allow that person into the customer's environments it is 409. The tenant's
schedules keep a name each, whatever the case (409).

Escalation policies are not in the API yet.
Escalation is not a per-tenant setting: it is the installation's `Escalation:` configuration.

A value passed in `--body` is on the command line, and so in the shell's history and the process
list; read it from a file with `--body @secret.json` instead.

`list` and `--help` work without a URL or token; they then describe the operations
this binary was built with. SCIM is not reachable here: it is a directory connector's
surface, with a scope of its own.

## Output

Aligned tables by default, because the common use is a person reading terminal
output. `--json` prints the raw API response for piping into `jq`:

```bash
entkube upgrades --json | jq '.components[] | select(.lag == "Major")'
```

## Exit codes

| Code | Meaning |
|---|---|
| 0 | Success |
| 1 | The request failed, or the token lacks the required scope |
| 2 | The command was invoked wrongly |
| 3 | `--fail-on-results` was given and rows came back |

`--fail-on-results` is the CI gate: it makes a command exit non-zero when it
returns anything, so a pipeline can fail on a condition without parsing output.

```bash
# Fail the build if anything has drifted from its manifest.
entkube drift --fail-on-results

# Fail if any running image has a critical or high vulnerability.
entkube supply-chain --fail-on-results
```

Note what that means for the sweep-backed commands: `drift`, `supply-chain`, `cost`,
`cost history` and `dr` return **503** when no background sweep has completed yet —
for `cost history`, when the ledger has never recorded anything at all. That is not the
same as "nothing is wrong", and the CLI exits 1 rather than 0 so a pipeline cannot
mistake an unmeasured fleet for a clean one.
