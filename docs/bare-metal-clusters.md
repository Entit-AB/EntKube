# Clusters on bare metal

**Status: phase 1 is being built; phases 2 to 5 are design.** The section "What is built" says
what exists. The section "What a test cluster showed" records what was run.

EntKube can register a cluster somebody else built, and it has a path that builds one on OpenStack.
This document is about the third case: machines the customer owns, in a rack or a server room, with
no cloud API in front of them.

Two bases are proposed, under one model:

| Base | For | How EntKube reaches a machine |
| --- | --- | --- |
| **Talos Linux** (first) | Machines EntKube may install an operating system on | The Talos API, port 50000, mutual TLS |
| **kubeadm over SSH** (second) | Machines whose operating system must stay | SSH |

Both end in the state every other cluster is in: a registered cluster whose kubeconfig is in the
vault, ready for a blueprint.

## What is built

Phase 1, for Talos:

- **New cluster › Build on your own machines** takes a name, the API address, the size of the
  control plane and the address of one machine that is waiting for a configuration. EntKube creates
  the cluster's secrets, keeps them in the vault, configures that machine as the first control
  plane, starts etcd on it and registers the cluster.
- **Cluster › Nodes › Machines** lists the cluster's machines, shows who holds a seat in etcd and
  whether each answers, and adds or removes a machine. Both writes need Clusters: Manage.
- **The rules** (`ControlPlaneRules`) are asked before a control plane is added or removed, and a
  per-cluster mark makes control-plane changes run one at a time. A mark left by a run that died
  stops counting after 30 minutes.
- **A snapshot before every control-plane change** (rule 6). The cluster is given a storage link
  for snapshots on the Machines panel. Before a control plane is added or removed, EntKube takes a
  copy of etcd from a healthy control plane, seals it and stores it there; if that fails, the
  change does not begin. An operator can tick "go on without a snapshot", and has to each time.
  "Take a snapshot now" does the same on request.
- **Snapshots are sealed with a key of the cluster's own**, kept in the vault (`SnapshotSeal`:
  AES-256-GCM in pieces, a derived key per file). A file that was cut short, changed, reordered or
  sealed with another key is refused when opened.
- **A snapshot every hour** for every cluster that has a storage link for them, taken by a
  background schedule. A snapshot is kept for a week, and the three newest are kept however old.
  The advisor warns about a cluster with nowhere to keep snapshots, and reports one whose newest
  snapshot is missing or stale.
- **Restore.** "Restore the control plane from a snapshot" on the Machines panel rebuilds a lost
  control plane on one machine. It is refused while etcd still works, and the snapshot is fetched
  and opened before any machine is wiped. Every other known control plane is wiped; the others are
  then added again in the normal way.
- **A removed machine's node is deleted from Kubernetes**, through the cluster change gate. If that
  fails the removal still stands and the outcome says the node is left.
- **Take this cluster down** stores a last snapshot and wipes every machine, workers first. The
  cluster stays listed until it is unregistered.
- **Registry mirrors** can be given in the wizard, one `registry=address` per line, and are kept
  with the cluster so that every later machine gets the same.
- **The machine configuration is never stored.** It is produced from the secrets with `talosctl`
  into an owner-only folder for the length of one operation.
- **The public discovery service is switched off** in every configuration.

Code: `Services/BareMetal/` (`ControlPlaneRules`, `TalosCommands`, `TalosClusterService`,
`SnapshotSeal`, `SnapshotStore`, `EtcdSnapshotSchedule`), `Data/BareMetalCluster.cs`, `BareMetalMachinesPanel.razor`.

Not built yet: a setting for the snapshot interval and retention (they are fixed at one hour and
one week), Talos and Kubernetes upgrades, enrolment at boot, autoscaling, and kubeadm over SSH.

## Why Talos first

- **There is no SSH and nothing to patch by hand.** A Talos machine has no shell and a read-only
  root. Its whole state is one machine configuration, applied over an API. An upgrade replaces the
  image. The work of keeping a general-purpose Linux hardened and in step across a fleet does not
  exist.
- **Talos operates etcd itself.** Joining, promoting and removing members is Talos's job, and the
  test below shows it doing that conservatively. On kubeadm that logic would be ours.
- **It is upstream Kubernetes.** Talos runs the upstream kubelet, API server and etcd images. It is
  not a distribution in the k3s sense.
- **It fits an air gap.** A machine configuration names registry mirrors, so nodes can pull through
  the image cache that runs beside EntKube.

Talos is MPL-2.0. Omni, Sidero's management service, is under a source-available licence and is
what this design replaces. The older open alternative, Sidero Metal, is no longer developed.

## What Omni does, and what EntKube would do instead

| Omni's job | In EntKube |
| --- | --- |
| Hold each cluster's secrets and produce machine configurations | The cluster's secrets bundle lives in the vault. Configurations are generated from it on demand and never stored rendered. |
| Enrol machines | Phase 1: the operator boots a machine from the Talos image and adds it by address. Phase 3: the machine fetches its own configuration from EntKube at boot. |
| Drive the lifecycle | Bootstrap, upgrade, replace, reset and etcd snapshot through the Talos API. |
| Reach machines behind a firewall (SideroLink, a WireGuard tunnel the machine opens) | Not replaced at first. EntKube must be able to reach port 50000 on every machine and 6443 on the control plane. |

**Use `talosctl`, do not write the configuration by hand.** Talos 1.14 splits the machine
configuration into more than a dozen documents (`KubeletConfig`, `HostnameConfig`,
`DiscoveryServiceConfig` and so on), and the layout moves between releases: on the test cluster a
kubelet setting written the older way, under `machine.kubelet`, was refused outright. EntKube already shells out to `helm`,
`kubectl` and `clusterctl`. `talosctl gen secrets`, `gen config`, `apply-config`, `bootstrap`,
`etcd` and `upgrade` join them, with the binary pinned in the image to the Talos version the
catalog supports.

## What a test cluster showed

Run on 2026-12-04 with Talos 1.14.7 (Kubernetes 1.37.1, etcd 3.7.4), as containers on the build
box: three control planes and one worker. Container mode has no disks to install to, so anything
about installing, wiping or upgrading a machine is **not** covered here.

| Question | What happened |
| --- | --- |
| Two control planes started at the same moment with the same configuration | Talos added them **one at a time**, each as a non-voting learner first, then promoted it. Three voting members after 25 seconds. No command was needed for the joiners; only the first node is bootstrapped. |
| One control plane destroyed, disks included, and a replacement started while the dead member was still listed | The replacement was **refused**: `error adding member: etcdserver: unhealthy cluster`. It kept waiting and retrying. The cluster stayed writable on two of three. |
| The dead member removed (`etcd remove-member`) | The waiting replacement joined by itself within 12 seconds. |
| One member stopped, then removal of a *healthy* member attempted (would leave one of two alive) | **Refused** by etcd: `unhealthy cluster`. |
| The same, asked as a graceful leave (`etcd leave`) | Not carried out, but not refused either: the command hung until it timed out. |
| A stopped member started again with its own disk | Rejoined and caught up without help. |
| Two of three destroyed | etcd reported `no leader` and the API server stopped answering. Removing the dead members was refused: `no leader`. This is the state that cannot be repaired from inside. |
| Restore over the survivor's data | **Refused**: `etcd data directory is not empty`. Talos will not overwrite a data directory with a snapshot. |
| Every control-plane disk gone; one empty node started and bootstrapped with `--recover-from` the snapshot | The API answered after 35 seconds. What was written before the snapshot was there; what was written after it was not. The worker, never touched, was still a member. |
| Two fresh control planes started against the restored one | Three voting members after 36 seconds. |

A second run, on 2026-12-05, drove EntKube's own service (`TalosClusterLiveTests`) against four
machines that had no configuration, with the public discovery service switched off:

| Question | What happened |
| --- | --- |
| A machine started with no configuration | It waits in maintenance mode, also as a container, and prints a fingerprint. `apply-config` with a wrong fingerprint was refused. |
| Create on one machine, then two more control planes and a worker, discovery off | All joined. Three healthy voting members; the whole run took under four minutes. |
| A healthy control plane removed with a graceful `reset` alone | The machine stopped etcd and shut down **with its seat still held**: a healthy member became a dead one. Its reset ran two phases, stop and shut down, and no step that left etcd. |
| The same, asking the machine to `etcd leave` first | The seat was gone when EntKube looked; the machine was then wiped. Two healthy members remained. |
| `talosctl reset` left to wait for the machine | It waits for the machine to come back, for up to thirty minutes. A machine that is not restarted never does. |

So EntKube never relies on a reset to free a seat. It asks the control plane to leave, looks until
the seat is gone, and only then wipes the machine; and it tells `talosctl` not to wait for the
restart. Whether a graceful reset leaves etcd on a machine with real disks was not tested.

Two things the restore left behind that EntKube would have to clean up: the Node objects of
machines that no longer exist come back with the snapshot, and so does anything else recorded in
it that has since changed.

One finding outside etcd: the generated configuration registers every node with Sidero's public
discovery service (`https://discovery.talos.dev/`). The data is encrypted, but a closed site cannot
reach it and others will not want it. EntKube switches it off in every configuration; the second
run above confirmed that machines still join without it.

## Keeping etcd recoverable

Clusters are rarely lost to corruption. They are lost to an operation carried out at the wrong
moment, or to having no copy when two machines die. etcd and Talos refuse some of those operations,
as the test shows, but they refuse late and sometimes by hanging. EntKube decides first, and says
why.

**Rules EntKube enforces before it touches a control plane:**

1. **One control-plane change at a time per cluster.** Add, remove, replace, upgrade and restore are
   exclusive. A second request waits or is refused; it never runs beside the first.
2. **Every member healthy before a change begins.** The only exception is removing a member that is
   already dead, which is how health is regained.
3. **Remove the dead member first, then add its replacement.** The other order is refused by etcd
   and leaves the replacement waiting.
4. **Three or five control planes.** One is allowed for a cluster labelled non-production. Two and
   four are passed through only on the way to three or five.
5. **A removal that would leave fewer than a majority alive is refused**, with the arithmetic in the
   message.
6. **A snapshot is taken before every control-plane change** and the change does not start unless it
   was stored.

**Snapshots:**

- Scheduled, by default every hour, kept for a configurable number of days.
- **Stored outside the cluster they describe.** The destination is a storage link, or the object
  store bundled with the management plane. A snapshot kept on the cluster's own storage is gone in
  exactly the case it is needed.
- **Encrypted before upload.** A snapshot holds every Secret in the cluster.
- The advisor reports a cluster whose newest snapshot is older than two intervals.

**Restore** is one guided operation, not a list of commands: choose a snapshot, confirm what will be
lost (everything written since), wipe or replace every control plane, bootstrap one from the
snapshot, join the rest, delete the Node objects of machines that are gone. All members come from
one snapshot; restoring some members and keeping others is how real inconsistency is made, and
EntKube never offers it.

**Watched continuously,** as advisor findings and alerts: member count against the intended count,
a member that is not voting, no leader, database size against its quota, disk commit latency, time
out of sync between machines, and certificate expiry.

## The API address

A control plane needs one address that outlives any single machine. Three ways, chosen per cluster:

- **A shared address announced by the control planes themselves.** Talos has this built in for
  machines on one layer-2 network. No extra component.
- **A DNS name** with every control plane behind it. Works across networks; a dead machine stays in
  the answer until the record changes.
- **A load balancer the site already has.**

Inside the cluster, Talos nodes do not depend on that address: each runs a local balancer over the
control planes (KubePrism).

This is separate from handing out load-balancer addresses to Services, which EntKube does not do.

## Adding machines

**Phase 1, by address.** The operator boots a machine from the Talos image (USB, virtual media or
PXE; EntKube shows which image to use). The machine waits in maintenance mode. The operator enters
its address and role. EntKube reads its disks and network cards, generates the configuration and
applies it. Maintenance mode accepts a configuration from anyone who can reach the machine, so this
step belongs on a trusted network and EntKube pins the machine's identity once it has joined.

**Phase 3, at boot.** The Talos image is built with a `talos.config` address that points at EntKube
and carries the machine's serial number, UUID and MAC. A machine that boots appears in EntKube as
*waiting*. Nothing is handed to it until an operator accepts it into a cluster and a role; an
unknown machine gets no configuration, because a configuration contains the cluster's join secrets.

## Scaling a cluster by itself

Talos makes joining cheap: a worker is a machine that booted with a worker configuration. It does
not make machines appear. On bare metal there are two honest sources:

- **A standby pool.** Machines that are enrolled and powered off. Scaling up powers one on, through
  its management controller (Redfish or IPMI), and hands it a worker configuration. Scaling down
  drains the node, resets the machine and powers it off.
- **Virtual machines** running Talos on OpenStack or KubeVirt, where a machine can be created.

The decision when to scale stays with the upstream cluster autoscaler. It has an external provider
mode in which it calls a gRPC service for "which groups exist", "grow this group by N" and "delete
these nodes". EntKube would be that service, so the scaling logic is not rewritten. **The exact
interface must be read from the autoscaler's current `externalgrpc.proto` before this is built.**

## kubeadm over SSH

For machines that keep their operating system. Planned second, because everything Talos does by
construction has to be done and kept true here:

- Supported distributions named explicitly, checked before anything is changed.
- containerd, kubeadm and the kubelet installed from pinned packages or from the image cache.
- Stacked etcd, joined as learners, under the same six rules as above.
- Secrets encrypted at rest, audit logging on, anonymous access off, the kubelet's read-only port
  closed, certificates renewed before they expire.
- Operating-system patching and drift become findings EntKube reports. Whether EntKube also applies
  patches is an open question.

The installer's `SshExecutor` is the starting point for the transport.

## Phases

1. **A Talos cluster from machines added by address.** Secrets in the vault, configuration
   generation, apply, bootstrap, registration, the six rules, add and remove a worker.
2. **Day two.** Scheduled and pre-change snapshots, guided restore, replace a control plane, Talos
   and Kubernetes upgrades one machine at a time, advisor findings.
3. **Enrolment at boot** and the pool of waiting machines.
4. **Autoscaling**: the provider service, then the standby pool, then virtual machines.
5. **kubeadm over SSH.**

## Not verified

- Installing Talos to a disk, wiping a disk and upgrading a machine. Container mode cannot show
  these; they need virtual machines (the build box has KVM, but the build user is not
  in the `kvm` group) or real hardware.
- The pages themselves: the wizard path and the Machines panel compile and their permission checks
  are covered, but nobody has clicked through them.
- The built-in shared API address.
- Whether Talos refuses to shrink a healthy three-member control plane to one by repeated graceful
  leaves. Rule 4 does not depend on the answer.
- Everything about power control and the autoscaler interface.

## Open decisions

- Is a shared API address announced by the control planes acceptable as the default?
- Is powering machines on and off in scope, or is the standby pool operated by hand at first?
- May EntKube require a route to port 50000 on every machine, or is a tunnel opened from the
  machine's side needed from the start?
- Where do snapshots go by default on a site with no storage link: the management plane's own
  object store?
