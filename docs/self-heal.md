# Self-heal watchdog

Restarts Deployments the Kubernetes deployment controller has stopped acting on, and tells
somebody when it had to.

## Why it exists

On 2026-11-30, `flow-sql-activity` and `flow-data-store-activity` (namespace `flow`) sat at
0 pods for six hours. KEDA had set `spec.replicas` above zero, but after a
controller-manager failover the deployment controller never acted on the change:
`status.observedGeneration` stayed behind `metadata.generation`. The RabbitMQ queues
`activity.sql.execute` and `activity.datastore.execute` held messages with no consumers.
`kubectl rollout restart` fixed both at once. No alert fired and nobody was told.

Scale-to-zero stays. `minReplicaCount: 1` would have hidden the problem for these two
workloads and left it in place for every other one.

## Runbook

### The symptom

- A Deployment wants replicas and has no pods, or fewer up-to-date pods than it wants, and
  nothing is changing.
- `kubectl get deploy <name> -n <ns> -o yaml` shows `metadata.generation` greater than
  `status.observedGeneration`.
- For a queue worker: messages ready on its queue and zero consumers.
- Alerts: `DeploymentGenerationMismatch`, `DeploymentReplicasUnavailable`,
  `RabbitMQQueueNoConsumers`.

### What happens automatically

The watchdog looks at the cluster every 30 seconds. For each Deployment it watches:

1. If it has looked stuck for more than **3 minutes**, the watchdog restarts it — the same
   pod-template annotation `kubectl rollout restart` sets
   (`kubectl.kubernetes.io/restartedAt`).
2. It records an Event on the Deployment (`SelfHealRestart`) and counts the restart in
   `entkube_selfheal_restarts_total{namespace,deployment}`. The `SelfHealRestart` alert
   (warning) fires from that count.
3. If the Deployment is **still stuck 5 minutes after the restart**, the watchdog stops,
   records a `SelfHealGaveUp` Event, and does not try again until the Deployment has been
   healthy. From there the critical alerts bring a person.
4. A Deployment is restarted at most **once per 15 minutes**.

"Stuck" is any of:

| Sign | Meaning |
| --- | --- |
| `metadata.generation > status.observedGeneration` | The controller has not looked at the latest change. |
| `spec.replicas > 0` and `status.replicas == 0` | Pods are wanted and none exist. |
| `status.updatedReplicas < spec.replicas`, every existing pod is available, and the count is not moving | The rollout stopped with nothing left to wait for. |

A rollout that is waiting on a pod that is slow to start, or cannot start, is **not**
restarted: the controller did its part, and a restart would only discard the progress.
Paused Deployments are left alone.

### What to do by hand

```bash
kubectl rollout restart deployment/<name> -n <ns>
```

If that does not bring pods within a minute, the controller is not running at all, and no
restart will help:

```bash
kubectl get lease kube-controller-manager -n kube-system -o yaml   # who leads, since when, how many transitions
kubectl get events -n <ns> --sort-by=.lastTimestamp | tail -20
kubectl describe deploy <name> -n <ns>                              # the watchdog's Events are here
```

On a hosted control plane (a Gardener shoot), the controller-manager itself is the
provider's: open a ticket with them, quoting the lease's `leaseTransitions` and
`renewTime`.

To see what the watchdog thinks of a Deployment:

```bash
kubectl get deploy <name> -n <ns> -o jsonpath='{.metadata.annotations}' | tr ',' '\n' | grep self-heal
# entkube.io/self-heal-restarted-at   when it last restarted this Deployment
# entkube.io/self-heal-state          "restarted" (waiting to see) or "gave-up"; absent when healthy
kubectl logs deploy/entkube-selfheal -n entkube-system
```

## Which Deployments it watches

- Every Deployment a KEDA `ScaledObject` scales.
- Any Deployment labelled `entkube.io/self-heal: "true"`.
- **Not** a Deployment labelled `entkube.io/self-heal: "false"`, even when KEDA scales it.

## Alerts

Shipped with kube-prometheus-stack as the `entkube-platform` entry of
`additionalPrometheusRulesMap`, and rewritten from the catalog on every apply of the stack.
Rules of your own go in another entry of that map.

| Alert | Fires when | Severity |
| --- | --- | --- |
| `DeploymentGenerationMismatch` | `kube_deployment_metadata_generation != kube_deployment_status_observed_generation` for 5m | critical |
| `DeploymentReplicasUnavailable` | `kube_deployment_spec_replicas > 0` and `kube_deployment_status_replicas_available == 0` for 5m | critical |
| `RabbitMQQueueNoConsumers` | Messages ready and no consumers for 5m on a queue matching `activity.*` in vhost `/flow` | critical |
| `SelfHealRestart` | `increase(entkube_selfheal_restarts_total[10m]) > 0` | warning |
| `ControllerManagerLeaderFlapping` | More than 3 changes of the kube-controller-manager leader in 15m | warning |

`RabbitMQQueueNoConsumers` reads per-queue metrics (`rabbitmq_detailed_queue_messages_ready`,
`rabbitmq_detailed_queue_consumers`). EntKube's RabbitMQ scrape monitor asks each broker for
them at `/metrics/detailed?family=queue_coarse_metrics&family=queue_consumer_count`; the
monitor is updated the next time scrape monitors are applied for the cluster.

`ControllerManagerLeaderFlapping` reads `entkube_selfheal_controller_manager_leader_transitions`,
which the watchdog publishes from the lease `kube-system/kube-controller-manager`. Where that
lease cannot be read the metric is absent and the alert never fires.

### Who is told

EntKube reads each cluster's Alertmanager every two minutes and sends new alerts to the
tenant's notification channels, following its alert routing rules. In addition, **every
critical alert is e-mailed to whoever the on-call roster has at that moment**, whatever
the channels and rules say — including when no channel is configured at all.
The incidents EntKube raises itself, from telemetry alert rules, synthetic checks and
objectives, are told the same way: through the routing rules, and to whoever is on call when
they are critical.

That only works if somebody is on the roster and the tenant can send mail. If a critical
alert reaches nobody, EntKube logs an error saying so. Check, per tenant:

- the on-call schedule: enabled, with a shift covering now, and an e-mail address on it;
- the tenant's SMTP notification provider: configured and enabled.

## What it is allowed to do

The watchdog runs as the ServiceAccount `entkube-selfheal` in `entkube-system`:

| Resource | Verbs | Why |
| --- | --- | --- |
| `deployments` (apps), cluster-wide | get, list, patch | Read status; the restart and its own marks |
| `scaledobjects` (keda.sh), cluster-wide | list | Learn which Deployments KEDA scales |
| `events`, cluster-wide | create | The note it leaves on a Deployment |
| lease `kube-controller-manager` in `kube-system` | get | Count leader changes |

It reads no Secrets. Note that `patch` on Deployments is a broad permission: it is what a
restart needs, and it is also enough to change any Deployment's pod template.

## Installing and upgrading

The watchdog is the catalog component **Self-heal watchdog** (`entkube-selfheal`), part of
the production baseline for new clusters. On an existing cluster, add it from the
Components tab. Its restart counter is scraped once scrape monitors are applied.

Its image is `entit.azurecr.io/entkube-selfheal:<version>`, and the version lives in the
catalog entry. To ship a new one: bump the tag in the entry, merge, then tag the commit with
the same number:

```bash
git tag selfheal-v0.1.1 && git push origin selfheal-v0.1.1
```

The workflow **Release self-heal watchdog** (`.github/workflows/release-selfheal.yml`) runs the
watchdog's tests, then builds and pushes the image. It refuses a tag whose number is not the
catalog's. It can also be run by hand from the Actions tab, with a dry run that builds without
publishing. The same release from a laptop is `scripts/release.sh selfheal --push`.

Then apply the component on each cluster. The manifest always comes from the catalog, so
an apply after an EntKube upgrade installs the current watchdog.

## Reproducing it in a test cluster

What can be shown is that the watchdog notices, restarts, records and gives up, and that
the alerts fire. On a cluster whose control plane you can reach (kind, k3d, kubeadm):

```bash
# 1. A KEDA-scaled Deployment at zero, in a test namespace, with the watchdog installed.
# 2. Stop the deployment controller.
docker exec <control-plane-node> mv /etc/kubernetes/manifests/kube-controller-manager.yaml /tmp/
# 3. Ask for a replica, as KEDA would.
kubectl scale deploy/<name> -n <test-ns> --replicas=1
# 4. Watch: generation moves, observedGeneration does not, no pod appears.
kubectl get deploy/<name> -n <test-ns> -o jsonpath='{.metadata.generation} {.status.observedGeneration}{"\n"}' -w
```

Expected:

- after 3 minutes: a `SelfHealRestart` Event on the Deployment,
  `entkube_selfheal_restarts_total` goes to 1, and `SelfHealRestart` fires;
- after 5 minutes: `DeploymentGenerationMismatch` and `DeploymentReplicasUnavailable` fire;
- 5 minutes after the restart: a `SelfHealGaveUp` Event, and no further restarts.

Then put the manifest back and the Deployment recovers.

Two limits of this reproduction, stated plainly:

- With the controller stopped entirely, no restart can help — which is why step three ends
  in "gave up". The incident was a controller that was *running* and had lost track of two
  Deployments; there a restart is a new change that makes it look again. That state cannot
  be produced on demand, so the evidence that a restart cures it is the incident itself.
- Pausing a Deployment (`spec.paused: true`) does not reproduce it. A paused Deployment is
  still scaled by the controller, and the watchdog deliberately ignores paused Deployments.
