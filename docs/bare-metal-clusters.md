# Clusters on bare metal

**Status: Talos clusters, kubeadm clusters and the basics that make either usable are built, and
so are enrolment at boot for Talos workers and scaling a Talos cluster by itself out of the
machines that wait; switching machines on and off for it is design.** The section "What is built" says what
exists. The sections "What a test cluster showed", "What the kubeadm machines showed" and "What
asking once showed" record what was run.

EntKube can register a cluster somebody else built, and it has a path that builds one on OpenStack.
This document is about the third case: machines the customer owns, in a rack or a server room, with
no cloud API in front of them.

There are two bases, under one model:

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
  Both are the operator's to change for each cluster on the Machines panel: between 1 and 168
  hours from one snapshot to the next, and between 1 and 365 days kept (`SnapshotPlan`). A
  choice that keeps snapshots for no longer than the time between two of them is refused. A
  shorter keeping time takes effect the next time the schedule runs, within five minutes, and the
  answer says so.
  The advisor warns about a cluster with nowhere to keep snapshots, and reports one whose newest
  snapshot is missing or stale: older than two of the cluster's own intervals, and never before
  two days.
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
- **EntKube's own kubeconfig is renewed before it runs out.** Talos renews its machines'
  certificates itself, but the kubeconfig it hands out carries a certificate that lasts a year,
  and EntKube fetched one the day the cluster was made. The day it runs out the cluster runs on,
  but EntKube can no longer see or change anything in it. Once a day EntKube reads the day off the
  kubeconfig in the vault. When sixty days are left it fetches a new one from the first control
  plane that answers and puts it in the vault; nothing on the machines changes. A kubeconfig is
  replaced only by one that runs out later. One that somebody put in by hand and that carries no
  certificate is left alone. The advisor speaks up at thirty days, and an operator can renew at
  any time from the Machines panel. EntKube's way to the machines themselves (the Talos API) does
  not run out: its credentials are made anew from the cluster's secrets for every operation.

- **Machines that have run for almost a year without a restart are pointed out.** The certificate
  a machine's kubelet answers with lasts a year, and Talos has a new one made only when the
  machine starts again. Once a day EntKube reads the day off every machine. The Machines panel
  shows it per machine ("Restart before"), and when thirty days are left the advisor names the
  machines to restart. EntKube restarts nothing by itself: a person decides when. A machine
  somebody was told about is looked at every hour, so the warning goes away soon after a restart
  done elsewhere. See "What the kubelet's yearly restart on Talos is about" for why this is a
  warning and not an alarm.

- **A Talos machine can be restarted from the Machines panel.** Each machine has a restart button.
  EntKube tells the machine to restart and stays until it has seen it back: started anew, running,
  and for a control plane with its etcd answering again. Then it reads the kubelet's new
  certificate, so the advisor's warning about that machine goes away at once. A control plane is
  restarted only when the others can agree without it for those minutes: with three, never while
  another is down or still joining. A control plane of one or two cannot spare a machine; the
  restart is allowed, and the operator is told before confirming that the cluster's API is away
  until the machine is back. Nothing else can change the cluster's machines during a restart, and
  a restart does not begin while something else is changing them. A machine that does not answer
  is not told anything; EntKube says so, and it has to be restarted by its power switch.
  See "What restarting a Talos machine showed".

- **What runs on the machine is moved to other machines before it restarts.** Left to itself a
  Talos machine ends its pods as it goes down, and Kubernetes starts replacements elsewhere
  afterwards, whether or not a workload had said it may be interrupted. So EntKube first has
  Kubernetes close the machine's node to new work and move what runs on it while the machine is
  still up (`kubectl drain`: each pod gets the time to stop that it asked for,
  pods that belong to every machine stay, scratch directories go with their pods). Then the
  machine restarts, and when it is back the node is opened again. Nothing moves back by itself;
  Kubernetes places new work there as it comes. If something may not be interrupted (a
  disruption budget, or a pod nobody would start again), nothing more is moved after five
  minutes, the node is opened again, the machine is **not** restarted, and the operator reads
  what stopped it. The operator can untick "Move what runs on it to other machines first" and
  restart anyway; then the machine ends what runs on it as it goes down, whatever a disruption
  budget says. A node that
  somebody had already closed is emptied and left closed. A cluster of one machine has nowhere
  to move anything, so nothing is moved there. See "What moving the work before a restart showed".

- **All machines of a Talos cluster can be restarted with one button, one at a time.** "Restart
  all machines" on the Machines panel puts every settled machine in line and returns at once. A
  background task then takes one machine at a time, workers first and control planes last, each
  by address, and restarts it exactly as the button for one machine does: the same rules for a
  control plane, the same moving of work (or not, as chosen when asking), the same waiting until
  the machine is back. The next machine is not touched before that. **The first machine that
  cannot be restarted ends the run**: the machines after it are left alone, and the panel says
  where it stopped, why, and which machines were not restarted. It goes on when the page is
  closed and when EntKube is restarted, because the line is kept in the database. While another
  change to the cluster's machines is going on, the run waits; it does not end. A machine an
  operator restarts by its own button meanwhile leaves the line. "Stop" ends a run after the
  machine that is restarting right now. Machines that join during a run are not added to it.
  A run that fails outright at a machine, for instance because the cluster's keys are gone from
  the vault, ends there too, with the failure as its reason. The same line and the same
  background task serve kubeadm clusters. See "What restarting all machines showed".

- **Talos on a machine can be upgraded, one machine or all of them one at a time.** EntKube
  upgrades to one release only: the one its own `talosctl` belongs to (`BareMetalPlan.TalosVersion`,
  v1.14.7 now). The Machines panel shows which release each machine says it runs, asked of the
  machines when the control plane is checked, and offers an upgrade button on a machine that is
  behind. An upgrade is a restart with one more thing in it, and takes the same steps: the same
  rules for a control plane, one change at a time, the work moved to other machines first (or
  not, as chosen), the same waiting until the machine is back. Before anything is touched the
  machine is asked which release it runs. **Refused**: a machine already on the release (to
  restart it there is the restart button), a machine on a newer release, a machine more than one
  minor release behind (Talos is upgraded one minor at a time; the answer names the release to
  go to first), and a machine that does not say. The image is the stock one from
  `factory.talos.dev` for a cluster with no installer image of its own; for a cluster that has
  one, it is the same image name with the new release as its tag, and when that name does not
  end in a release, or names a digest, the upgrade is refused with the reason. `talosctl
  upgrade` is run with `--drain=false`, because EntKube has moved the work already and Talos
  would otherwise open a node again that somebody had closed on purpose. **Afterwards the
  machine is asked again which release it runs**: Talos keeps the old release beside the new one
  and starts the old one when the new one does not come up, so "it is back" does not mean "it is
  upgraded", and such a machine is reported as not upgraded. After a successful upgrade a cluster
  with an installer image of its own remembers the new tag, so machines added later are
  installed with the new release. "Upgrade Talos on all" uses the line and the background task
  of "Restart all machines": same order, same stop at the first machine that cannot be done;
  a machine that already runs the release has had its turn and is not restarted. Kubernetes
  itself is not upgraded by any of this. kubeadm machines are not upgraded from here: their
  Linux belongs to whoever looks after them. See "What upgrading Talos showed".

- **Kubernetes can be upgraded, on both kinds of cluster.** The Machines panel shows the release
  the cluster runs; an operator types a newer one and EntKube takes the cluster to it in the
  background. **Refused before anything is touched**: a release that is not written like
  `1.37.4`, the release the cluster already runs, an older one (Kubernetes is not taken back), and
  one more than a minor release ahead (1.35 goes to 1.37 through 1.36). It does not begin while
  the machines are being restarted or upgraded one at a time, and the other way round. The
  request is kept in the database, so the upgrade goes on when the page is closed and when
  EntKube is restarted. It ends at the first thing that goes wrong, with the reason in a note
  on the panel, and "Stop" ends it after what is being done right now. Machines that are
  already on the new release stay on it. **Asking again goes on from where it stopped**, because
  what is left is read off the machines and not off a list. Only when every machine is on the
  new release does the cluster's record say so; machines added after that get the new release.
  No machine is restarted. The pod network and the other add-ons are not upgraded by this.
  - **On Talos** it is one order to one control plane, `talosctl upgrade-k8s --to`. Talos fetches
    the new images onto every machine, takes the API server, controller manager and scheduler of
    one control plane at a time, and then every kubelet. When asked, EntKube first runs the same
    order with `--dry-run`: each Talos release installs a certain range of Kubernetes releases,
    and a step it cannot take is refused with what `talosctl` said. The work on the machines is
    not moved.
  - **On kubeadm** it is one machine at a time over SSH: control planes first, then workers,
    each by address, because a kubelet may be older than the API server but never newer. No
    machine is skipped: when the next one does not answer, nothing after it is touched. A
    machine's turn has two halves. First the package source is pointed at the new minor release
    and the new `kubeadm` is installed; on a control plane it then asks the cluster which
    release it has been upgraded to, and runs `kubeadm upgrade apply` when that is not yet the
    new one (so the first control plane does it, once) and `kubeadm upgrade node` otherwise, as
    every worker does. A control plane is only taken when the others can agree without it, by
    the same rule as for a restart, and its etcd must answer again before anything goes on.
    Then the work on the machine is moved to other machines (or not, as chosen when asking), the
    new `kubelet` and `kubectl` are installed, the kubelet is started again, and EntKube waits
    until Kubernetes says the node is ready and has reported in with the new kubelet. A node
    EntKube closed is opened again, however it went. See "What upgrading Kubernetes showed".

- **A Talos worker can announce itself when it starts, and joins once a person has accepted it.**
  "Let machines announce themselves" on the Machines panel makes a key and shows, once, a line for
  the kernel command line of the image the machines start from:
  `talos.config=https://<EntKube>/enrol/<key>?uuid=${uuid}&serial=${serial}&mac=${mac}`. Talos
  fills in the three names itself. A machine that starts with the line asks that address for its
  configuration. EntKube answers "nothing yet" and puts the machine on a list under the cluster,
  with what it said about itself and the address it asked from. It is handed nothing: a
  configuration holds the cluster's join secrets. When a person accepts it, it is handed the worker
  configuration the next time it asks (every second or two when it has just started, about once a
  minute after it has waited a while), and from there it is
  followed like any machine that is joining, until it answers as one of the cluster's or twenty
  minutes have passed.

  The address is open to whoever holds the key, so these are the rules it keeps. EntKube stores
  the key's fingerprint, not the key; making a new key or closing makes every image with the old
  one useless. The configuration is handed out only to a question from the address the machine
  had when it was accepted. It is handed out once per machine, with one exception: a machine
  that asks again from that address within two minutes of the hand-out is handed it once more,
  because a machine that has just started throws away the answers to its first questions, and a
  configuration handed out in that moment never arrives. After the two minutes nobody gets
  another copy. An acceptance lasts fifteen minutes. At most a hundred machines wait at one cluster, and what a machine says about itself
  is cut to 64 characters. What remains: somebody who has the key, knows an accepted machine's
  UUID, and can ask from that machine's address before the machine does, gets the configuration
  in its place. The key belongs in the image and nowhere else, and the address should be
  reachable from the machines' network only.

  This is for workers. A control plane takes a seat in etcd, with rules and a snapshot of its
  own, and is added by its address as before. See "What a machine that announces itself showed"
  for why the machine fetches its configuration and is not sent it.

- **A Talos cluster can grow and shrink by itself, out of the machines that announce themselves.**
  The decision when is not EntKube's: it is the upstream Kubernetes cluster autoscaler's, installed
  in the cluster from its own chart, which asks an outside provider three things over gRPC: which
  groups of machines there are, "make this one larger by N", and "take these nodes out". EntKube
  is that provider (`externalgrpc.proto`, copied from the autoscaler and compiled as it is).

  There is one group per cluster: **the workers that announced themselves**. It grows by accepting
  machines from the list of those that wait, the ones that have waited longest first, and each is
  then handed its configuration when it asks, exactly as when a person accepts it. It shrinks by
  wiping the machine the autoscaler names, after which the machine starts anew, announces itself
  and waits again. So the pool is the machines that are switched on and waiting; EntKube does
  not switch machines on or off. The autoscaler is told a largest size of "what is there plus
  what waits", capped by what a person allowed, so it never asks for a machine that does not
  exist. Machines added by their address, and all control planes, are never mentioned to the
  autoscaler, so it cannot take them out.

  A node is told apart by a name the kubelet writes on it when it registers
  (`spec.providerID`, `entkube://<id>`), which cannot be added to a node afterwards. So every
  worker that announces itself gets it in its configuration, whether or not the cluster scales
  by itself that day.

  **Who may call.** The autoscaler's interface has one way to say who is calling: a certificate.
  "Let the cluster scale by itself" on the Machines panel makes a certificate for that cluster's
  autoscaler and shows, once, what to install in the cluster: a Secret with the certificate, its
  key, EntKube's address and the certificate to know EntKube by, and the `helm` command that
  points the upstream chart at it. EntKube keeps the certificate's fingerprint and nothing else.
  Every call is looked up by the fingerprint of the certificate it came with, so a call can only
  be about the caller's own cluster; a certificate nobody was given, or one that has run out
  (they last two years), is turned away at every call. Making a new certificate, or turning it
  off, makes the old one useless at once.

  **Where it calls.** A listener of its own, on a port of its own, that answers nothing but this
  interface; the web application's port does not. It is off unless whoever runs EntKube sets it
  up, under `Autoscaling` in the configuration: `Port`, `Address` (the name and port the clusters
  reach it by), `CertificatePath` and `KeyPath` (PEM files; the certificate's name must be the
  one in `Address`), and `AuthorityPath` when somebody else signed that certificate. The files
  are read again when they change. The port has to be reachable from the clusters and must not
  pass through anything that ends TLS, because the caller's certificate is the only thing that
  says who they are.

  **What changes when it is on.** Without it, no machine is handed a configuration that a
  person has not accepted. With it, a machine that announces itself with the cluster's key is
  accepted whenever the autoscaler asks for one more. The key in the image is then enough to
  get a worker into the cluster, for whoever can start a machine on a network that reaches
  EntKube. The panel says so before it is turned on.

  Taking a machine out takes minutes and the autoscaler waits five seconds for its answer, so
  the machines are marked and the background task wipes them, one per cluster every fifteen
  seconds at most, and not while the cluster is being changed in another way. A request is
  refused whole if it names a machine that is not in the group or would leave fewer machines
  than the smallest size. See "What a cluster that scales by itself showed".

- **A Talos cluster's machines can be switched on and off through their management
  controllers, and a cluster that scales by itself grows by the machines that are off.** A
  server has a small computer of its own that can switch it on and off (iDRAC, iLO, XClarity
  and others). EntKube speaks Redfish to it, the language those share, over HTTPS. IPMI is not
  spoken: it sends its password in a way that can be recorded and guessed offline.

  **Adding one.** "Switching machines on and off" on the Machines panel takes a name for the
  machine, the controller's address, a user name and a password. EntKube asks the controller
  about its machine before anything is kept: an address where nothing answers, a password that
  is not taken, or a controller that looks after several machines without being told which one
  is meant, is refused there and nothing is stored. A hundred controllers per cluster at most.
  What is kept is the address, which of the controller's machines it is, whether the machine is
  on, and the UUID and serial number the controller says the machine has. The user name and
  password go to the vault, as a secret of the cluster, and are deleted from it when the
  controller is forgotten.

  **Whom EntKube speaks to.** Controllers almost always show a certificate they made
  themselves, which no authority vouches for. So the certificate is not checked against
  authorities. The first time, whatever the controller shows is written down, and the person
  is shown its fingerprint to compare with the controller's own page. From then on only that
  certificate is spoken to: to anything else nothing is sent, not the password either, and the
  person is told that the certificate changed and to add the controller again if that was
  meant. Only `https://` addresses are taken. A controller that answers "go there instead" is
  not followed. The paths a controller names for its machine and for where orders go are only
  used when they are plain paths on the controller itself, so a controller cannot send
  EntKube, with a password in hand, somewhere else. Fifteen seconds is waited for an answer,
  and no answer longer than a megabyte is read. EntKube goes to the controller straight from
  where it runs, not through the proxy it may have been given for other things: the
  controllers' network has to be reachable from EntKube, and those networks are usually
  closed off on purpose.

  **By hand.** Each controller on the list has Check, Switch on, Switch off and Forget. A
  machine that is already as wanted is not sent an order. Switching off is at once, the way
  holding the button does it, and asks the machine nothing. So it takes a second press, and it
  is refused for a machine EntKube knows to be part of the cluster: that one is removed from
  the cluster first, which moves its work and wipes it.

  **Which machine is which.** The controller says a UUID and so does a machine that announces
  itself. When they are the same, that machine is the controller's. Some boards write the
  first three groups of the UUID backwards in one of the two places, and that reading is
  taken for the same machine too. What the controller said first is kept: a controller that
  names another machine later is not believed. A controller that says no UUID can be switched
  by hand, and the cluster does not grow by its machine.

  **For a cluster that scales by itself.** A machine that is off, whose controller answered
  the last time and said which machine it is, counts as one the cluster can grow by: the
  autoscaler is told a largest size that includes them. When it asks for more machines, the
  ones that wait are accepted first, as before. For the rest, machines are switched on, the
  one that was added first to begin with; one whose controller does not do as told is passed
  over for the next. A machine that was switched on is listed to the autoscaler as on its way
  from that moment. When it has started and announced itself, the background task accepts it,
  as a person would, and from there it is a machine on its way in like any other. The machine
  has to start from an image with the cluster's line in it for this; EntKube switches it on
  and does not decide what it starts from. One that has not announced itself after ten
  minutes is switched off again, the reason is left on its row, and it is set aside: the
  cluster does not try it again until a person has checked or switched it. When the
  autoscaler gives up on a machine that was switched on and has not come, it is switched off
  again too. And a machine the autoscaler had taken out of the cluster is switched off once
  it has been wiped and has announced itself again, or ten minutes after the wipe was asked
  for if it never does; it is then off the list of machines that wait, and counts again as
  one the cluster can grow by. A machine a person removes from the cluster is not switched
  off. For a cluster that scales by itself, each controller is asked again how its machine is
  when the last answer is older than five minutes, five controllers per pass at most.

  See "What switching machines on and off showed".

Code: `Services/BareMetal/` (`ControlPlaneRules`, `TalosCommands`, `TalosClusterService`,
`SnapshotSeal`, `SnapshotStore`, `EtcdSnapshotSchedule`, `TalosKubeconfigSchedule`,
`TalosKubeletCertificateWatch`, `RollingRestart`, `TalosUpgradeRules`, `KubernetesUpgrade`,
`KubernetesUpgradeRules`, `TalosEnrolment` with `EnrolmentRules`, `EnrolmentEndpoint`,
`TalosEnrolmentFollowUp`, `BareMetalAutoscaling` with `AutoscalingRules`, `AutoscalerListener`
with `AutoscalerProvider`, `BareMetalPower` with `PowerRules`, `RedfishClient` with
`RedfishRules` and `RedfishHttp`),
`Data/BareMetalCluster.cs`, `BareMetalMachinesPanel.razor`.

For Talos, two choices in the wizard decide what the cluster can be used for later:

- **Control planes also run workloads.** For a cluster with no machines to spare. Talos keeps the
  control-plane taint and the "not behind a load balancer" label in a `KubeNodeConfig` document, so
  the patch removes them there; the older `cluster.allowSchedulingOnControlPlanes` setting is
  refused by Talos 1.14 when given as a patch.
- **An installer image of the operator's own**, for machines that need Talos system extensions
  (replicated volumes need `iscsi-tools` and `util-linux-tools`).

### What makes a cluster usable

A cluster on its own machines has no cloud to hand it a load-balancer address or a volume. Three
catalog components fill that in. The aim is that it feels like a cluster from a provider: the
operator is asked once, and it is there.

**Asked once, when the cluster is created.** The wizard has two questions for both bases:

- **Addresses for your Services**: a range on the machines' own network. This is the one thing
  nobody can guess, so it is the one thing asked. Left empty, no load balancer is installed.
- **Volumes**, with a choice made for the operator: copied across machines (Longhorn) for a
  cluster meant to have three control planes or more, on the machine (local-path) for a cluster of
  one. The operator can choose the other, or none.

The choice is kept with the cluster (`ServiceAddresses`, `Volumes`) and checked before the first
machine is touched: a range that includes that machine or the API address is refused.

**Installed without being asked again** (`BareMetalEssentialsInstaller.InstallPlannedAsync`), the
first time a machine that runs workloads has joined: at once on a cluster whose control planes run
workloads, otherwise when the first worker joins. It happens once (`EssentialsStartedAt`); after
that the components are changed like any other. If it cannot start, the answer to "add machine"
says why, and the next machine to join tries again. Only the load balancer and the volumes are
installed this way; ingress, monitoring and self-healing stay a choice on the Machines panel.

**Talos machines get what replicated volumes need** without the operator knowing what that is.
Stock Talos has no iSCSI and no package manager. When volumes are to be copied across machines and
no installer image was given, the machines are installed from the image factory's image with the
`iscsi-tools` and `util-linux-tools` extensions (`BareMetalPlan.TalosImageForReplicatedVolumes`),
and the directory the copies are kept in is mounted into the kubelet on every machine. A site that
cannot reach `factory.talos.dev` gives its own image with the same two extensions. kubeadm
machines get `open-iscsi` when they are prepared, whatever was chosen.

The same components can be installed or re-run by hand: **Cluster › Nodes › Machines › Load
balancer, volumes and the basics** installs them in one go as a blueprint
(`BareMetalEssentialsInstaller`, `BareMetalBaseline`):

- **MetalLB** in layer-2 mode, and **an address pool**: a range on the machines' own network,
  given as `first-last` or as a CIDR. The range is refused when it contains one of the cluster's
  machines or its API address. On a cluster whose control planes run workloads, the speakers are
  told to announce from control planes too.
- **Volumes**: either the local-path provisioner (a volume lives on the disk of the machine its pod
  runs on; simple, and lost with that machine) or Longhorn (copies on several machines; needs iSCSI
  on the hosts). The one chosen becomes the default storage class. Replicated volumes are refused
  on a Talos cluster installed from the stock image, with the reason.
- Optionally cert-manager and Traefik, the monitoring stack, and self-healing.

It is refused when nothing in the cluster can run workloads: no worker has joined and the control
planes are kept for the control plane.

Two things the first live run found, both fixed in the install path for every component:

- Talos enforces the *baseline* pod security level outside `kube-system`. A component that needs
  the host's network or disks declares `PodSecurity = "privileged"` in the catalog, and its
  namespace is labelled before the chart is installed.
- A chart's admission webhook is not listening for a few seconds after its pod reports ready. An
  apply that fails with "failed calling webhook … connection refused" is retried for up to two minutes.

### kubeadm over SSH

For machines that keep their operating system: Ubuntu 22.04 or 24.04, Debian 12 or 13.

- **New cluster › Build on your own machines › Ubuntu or Debian, with kubeadm** takes what the
  Talos path takes, and instead of a disk an SSH user, a port and a private key. The key is kept in
  the vault under the cluster and is used only to sign in; it is never written into a script.
- **The machine is looked at before anything is written down or installed**: can EntKube sign in
  and become root, is the distribution one of the four, is the address the machine's own, does it
  already belong to a cluster, does it use cgroup v2, and for a control plane does it have two
  processors and 1700 MB.
- **The host key a machine shows the first time is pinned** and must be shown every time after. An
  operator who knows the fingerprint can give it, and then the first time is checked too.
- **Preparing a machine** turns swap off, sets the kernel settings, installs containerd from
  Docker's repository and the kubelet, kubeadm and kubectl of exactly the cluster's version from
  `pkgs.k8s.io`, held so that a system update does not move them, and writes the registry mirrors.
- **The control plane is hardened the way the plan said**: Secrets encrypted at rest with a key of
  the cluster's own (secretbox), an audit log, anonymous requests answered only on the health
  endpoints and on the one document a joining machine reads, profiling off, the kubelet's read-only
  port closed and its kernel settings protected.
- **Every control plane gets the same three files** before it joins (the encryption key, the audit
  policy, the rule for anonymous requests). Without them its API server does not start.
- **Cilium is installed as the pod network** from the catalog, as a component of the cluster. If
  that fails the cluster is still created and the outcome says what to install.
- **Adding, removing, snapshots, restore and taking a cluster down** follow the same six rules,
  through the same `ControlPlaneRules`, with the same sealed snapshots on the same schedule. The
  Machines panel and the schedule go through one class (`BareMetalClusters`) that hands each
  request to the Talos or the kubeadm service.
- **A control plane's seat is always taken away by another control plane**, then waited for, and
  only then is the machine wiped (`kubeadm reset`). The packages stay; the machine is the customer's.
- **A control plane whose own address is the cluster's API address cannot be removed.** A cluster
  whose control planes share the address (see "The API address") has no such machine.
- **Restore rebuilds the same cluster**: the certificate authorities and the encryption key come
  back from the vault, etcd's data is restored from the snapshot with `etcdutl` run from etcd's own
  image, and kubeadm starts a control plane on that data. Workers and kubeconfigs keep working.
- **Certificates are renewed before they run out.** kubeadm gives a control plane certificates
  that last a year, and nothing on the machine renews them; the day they run out the control
  planes stop trusting each other and the API stops. Once a day EntKube asks every control plane
  when its certificates run out. When sixty days are left it renews them, one control plane at a
  time: `kubeadm certs renew all`, then the API server, etcd, the controller manager, the
  scheduler and kube-vip are stopped so the kubelet starts them again with the new certificates,
  and the next machine is not touched until this one answers. A control plane that answered before
  and does not answer after stops the round. Workers need nothing: a kubelet renews its own
  certificate. An operator can renew at any time from the Machines panel.
- **EntKube's own kubeconfig is renewed with them.** It carries a certificate of the same kind, so
  it is fetched again after every renewal, and also when it alone is about to run out (a cluster
  whose every control plane was replaced since). The day it runs out is written on it, so the
  advisor's warning about credentials covers it.
- **The advisor speaks up at thirty days.** By then the schedule has tried every hour for a month.
  For a cluster EntKube has never managed to look at, the day is a year after it was made.
- **A machine can be restarted from the Machines panel**, by the same button and the same steps
  as a Talos machine: the rules for a control plane are asked first, nothing else changes the
  cluster's machines meanwhile, what runs on the machine is moved to other machines first unless
  the operator unticks that, and a machine whose work may not be moved is not restarted. The
  order to restart is left with the machine's own service manager, to carry out three seconds
  later (`systemd-run … systemctl reboot`), so that the answer still reaches EntKube; a machine
  that went down in the middle of the connection would look like one that could not be reached.
  EntKube then stays until it has seen the machine back: another start than before
  (`/proc/sys/kernel/random/boot_id`), its kubelet running, for a control plane its own API
  server and its seat in etcd answering, and its node ready in Kubernetes. Then the node is
  opened again. See "What restarting a kubeadm machine showed".
- **All machines can be restarted with one button, one at a time**, as on Talos and through the
  same line and the same background task (`RollingRestart`): workers first, then control planes,
  each by address, each restarted exactly as its own button does it over SSH. The first machine
  that cannot be restarted ends the run, a run waits while something else is changing the
  cluster's machines, and "Stop" ends it after the machine that is restarting right now. The
  usual reason on a general-purpose Linux is a new kernel waiting on every machine. Every
  machine is restarted, whether it asks for a restart or not: the operator decides.
  See "What restarting all machines of a kubeadm cluster showed".
- **Operating-system patches are reported, and nothing more.** A kubeadm machine is ordinary
  Linux, and its packages are its owner's to look after. Once a day EntKube asks each machine
  that is a member which updates wait: apt rehearses a full upgrade (`apt-get -s dist-upgrade`,
  which installs nothing and takes no lock), and the machine counts what would be installed and
  how much of it comes from a security source. The kubelet, kubeadm and kubectl are held, so they
  are not counted. A machine waits for a restart when a package left `/var/run/reboot-required`
  or when a newer kernel is installed than the one that runs. The package lists are not
  refreshed: the answer is as new as the machine's own last look, and the machine says when
  that was. What each machine said is kept on its row (`OsPatchesWaiting`,
  `OsSecurityPatchesWaiting`, `OsRestartNeeded`, `OsPackageListsFrom`, `OsPatchesCheckedAt`), so
  the Machines panel shows it without connecting to anything, with a line underneath when the
  machine has not answered for two days or its lists are more than a week old. "Ask the
  machines again" asks all of them at once. The advisor warns, once per cluster, about machines
  with security patches waiting or waiting for a restart, and such a machine is asked every hour
  until it no longer does. Ordinary updates that wait are shown and nobody is told. EntKube
  installs no patch and restarts no machine by itself: the restart button on the machine's row
  does the restart, moving the work first. Talos machines are not part of this; they have no
  packages. See "What asking the machines about their patches showed".
- **Scripts travel on the SSH connection's input**, never on a command line, wrapped in one shell
  function whose own input is closed. Every value written into one is checked first.

Code: `KubeadmScripts` (the scripts, as text, and the reading of their answers),
`KubeadmClusterService`, `KubeadmCertificateSchedule` (with `CertificateWatch`, the rules about
dates), `OsPatchWatch` (the rules about patches) and `KubeadmOsPatchWatch` (which goes round the
clusters), `MachineShell` (SSH), `BareMetalClusters`, `RollingRestart`. Moving the work before a
restart goes through the same two functions as for Talos (`NodeEmptier`, `NodeReopener`).

Not built yet: Talos upgrades to any release but EntKube's own, upgrading the pod network and the
other add-ons along with Kubernetes, enrolment at boot for control planes, and for a cluster
that scales by itself: virtual machines as a source of machines, growing a group that has no
machine yet, and scaling a kubeadm cluster. Switching machines on and off is built for Talos
clusters only, speaks Redfish only, and does not tell a machine what to start from. For kubeadm also:
SSH keys with a passphrase, installing operating-system patches (they are reported, and that is
all), reporting drift of a machine's configuration from what EntKube set up, machines that do
not use apt, and replacing the three certificate authorities, which last ten years.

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
| Enrol machines | The operator boots a machine from the Talos image and adds it by address. A worker can also start from an image with the cluster's enrolment key and fetch its own configuration from EntKube, once a person has accepted it. |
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

## What the kubeadm machines showed

Run on 2026-12-08 and 2026-12-09 on four Ubuntu 24.04 virtual machines (KVM, two processors and
3 GB each) on the build box, reached over SSH as a user with passwordless sudo: Kubernetes 1.37.3
from `pkgs.k8s.io`, containerd 2.4.2, etcd 3.7.0, Cilium from the catalog. First by hand, to learn
what the scripts must do; then through EntKube's own service (`KubeadmLiveTests`). Ubuntu 22.04
and Debian were **not** run.

By hand:

| Question | What happened |
| --- | --- |
| A machine prepared from the packages alone | `crictl` is not installed with the kubelet; without `cri-tools` and `/etc/crictl.yaml` nothing can look at etcd. Both are part of preparing a machine. |
| `kubeadm init` with encrypted Secrets, the audit log, the anonymous-request rule and the protected kubelet settings | A control plane after 33 seconds. The kernel settings the kubelet protects must be set before, or the kubelet does not start. |
| A second control plane joined with the usual join command | **Failed**: its API server restarted in a loop. It reads the same three files as the first (encryption key, audit policy, anonymous-request rule) and they were not there. Written first, the join worked. |
| A script sent on the SSH connection's input that runs `ctr run` | The script **ended silently** halfway: the command read the rest of the script as its own input. Hence the function whose input is closed. |
| `kubeadm reset`, then straight on | containerd restarted itself and refused connections for some seconds. The scripts wait for it. |
| Every control plane wiped; one rebuilt from a snapshot with the certificate authorities and the encryption key put back | The API answered with the state of the snapshot, the encrypted Secret could be read, and the worker, never touched, became Ready again by itself. |
| Control planes built by kubeadm 1.37 | They no longer carry the label that keeps them out of external load balancers. |

Through EntKube's service, on machines that belonged to no cluster:

| Question | What happened |
| --- | --- |
| Create on one machine, then two more control planes and a worker | All joined; four Ready nodes, so the pod network works on each. The host key each machine showed was pinned. |
| A machine added at an address nothing answers on | Refused, and nothing was written down about it. |
| A healthy control plane removed | Its seat was taken away by another control plane first, then the machine was wiped. Two members remained. |
| One of the two control planes lost by `kubeadm reset` | **Not a loss**: the reset gives up the etcd seat first and leaves a healthy etcd of one. EntKube refused to restore, correctly. |
| The same, lost as a power cut would lose it (containers stopped, nothing told) | etcd could no longer agree. Restore rebuilt the control plane on the first machine: what was written before the snapshot was there, what was written after was not, the Secret read, the worker was Ready again. |
| The cluster taken down | Off every machine; each was left as it was found. |

The whole second run took under five minutes with the packages already installed, and about
twelve the first time.

## What asking once showed

Run on 2026-12-10 through `BareMetalSeamlessLiveTests`, the same story on both kinds of machine:
four virtual machines on the build box (KVM, two processors and 4 GB each), one control plane that
keeps workloads off and three workers. The cluster was created with a range of ten addresses for
Services and replicated volumes, and nothing about either was said again.

| Step | Ubuntu 24.04, kubeadm (Kubernetes 1.37.3) | Talos 1.14.7 (Kubernetes 1.37.1) |
| --- | --- | --- |
| The machines | Prepared over SSH; `open-iscsi` comes with that | Booted from the **stock** ISO with an empty disk (UEFI), waiting for a configuration. EntKube named the installer image; nobody else did |
| Created, no worker yet | Nothing installed; the answer says it waits for the first worker | The same |
| First worker joined | MetalLB, its address pool and Longhorn queued, in that order | The same, with Longhorn told to keep its copies in `/var/mnt/longhorn` |
| A Service of type LoadBalancer | Given an address from the range, and it answered from outside the cluster | The same |
| A claim with no storage class named | Bound, and the pod started on it | The same: the volume attached, so the image had iSCSI and the kubelet could see the directory |
| One worker, three copies asked for | The volume worked and reported `degraded` | The same |
| Two more workers joined | Nothing was installed a second time; the volume became `healthy` by itself | The same |
| Taken down | Off all four machines | All four wiped their disks and came back waiting for a configuration |
| Time | 18 minutes | 9 minutes |

Two things this run was needed to learn about Talos 1.14:

- The usual recipe for Longhorn on Talos, `machine.kubelet.extraMounts`, is **refused**: "kubelet
  config is already set in v1alpha1 config". The kubelet's settings are a document of their own
  now, and that document has no field for mounts. A user volume of the directory kind
  (`UserVolumeConfig`, `volumeType: directory`) gives a directory under `/var/mnt` that the kubelet
  can see, and Longhorn is pointed at it.
- The image factory's name for "stock Talos plus iscsi-tools and util-linux-tools" is derived from
  that list and does not change, so it is written into EntKube and no machine has to ask for it.

This is also the first time EntKube installed Talos to a disk and wiped one. Upgrading a machine is
still not built.

## What sharing the API address showed

Run 2026-12-10 through the wizard's own door on four virtual machines of each kind (three control
planes and a worker), with `BareMetalSharedApiAddressLiveTests`. The address was free, on the
machines' network, and given once at creation.

| | Ubuntu 24.04, kubeadm 1.37.3, kube-vip 1.3.2 | Talos 1.14.7 |
| --- | --- | --- |
| API answers at the shared address with one control plane | yes | yes |
| Two more control planes and a worker join through it | yes | yes |
| A second cluster asked for at the same address | refused, nothing touched | same |
| Power cut on the machine holding the address | another control plane answered there after 20 s | after 62 s |
| The lost control plane removed afterwards, through that address | yes | yes |
| Address free again after the cluster was taken down | yes | yes |
| Whole run | 10 min | 6 min |

The difference in takeover time is the two mechanisms' own patience: kube-vip's lease runs out in
seconds, Talos waits for etcd to give the dead member up. Neither was tuned.

## What renewing certificates showed

First by hand on one Ubuntu 24.04 machine with kubeadm 1.37.3, to learn what the scripts could rely
on, then on 2026-12-10 through `KubeadmCertificateRenewalLiveTests` on four virtual machines: three
control planes that share the API address (kube-vip 1.3.2) and a worker.

By hand:

- `kubeadm certs renew all` gave every certificate a new year, and also worked **with the API
  server stopped**: it then says it falls back to its default configuration and renews from the
  authorities' keys on the machine. So a control plane whose API is down can still be renewed.
- The API server and etcd **serve** their new certificates at once, without a restart. The
  certificates they sign in to each other with are only read at start, which is why kubeadm says to
  restart, and why EntKube does.
- kubeadm's documented way to restart is to move the pod descriptions out of
  `/etc/kubernetes/manifests` and back. EntKube stops the containers instead (`crictl stop`) and the
  kubelet starts them again. A connection that drops halfway then leaves nothing undone; with the
  other way it would leave a machine without a control plane.
- The API server does not finish by itself when asked to stop; it is ended when its patience runs
  out. Stopped one after the other with thirty seconds each, the four parts took 38 seconds.
  Stopped together with twenty seconds each: 21 seconds, and that single machine answered again 58
  seconds after the first stop. With three control planes each took about half a minute.

On the four machines:

| Step | What happened |
| --- | --- |
| The schedule, on the day the cluster was built | Looked at all three control planes, wrote down a day a year off, restarted nothing |
| The schedule, told it was 320 days later | Renewed all three, one at a time; the whole pass took about a minute and a half (1:29 to 1:33 in three runs) |
| The cluster's shared address while that ran, asked once a second | Answered most of the time. Of about 65 questions, 10 to 14 went unanswered, and the longest silence was 13, 13 and 17 seconds in the three runs: the moments when the control plane holding the address was itself restarting |
| Afterwards on each control plane | New certificates (other serial numbers), and every part of the control plane, kube-vip included, had been started again |
| EntKube's own kubeconfig | Replaced in the vault; the new one opened the cluster at the shared address |
| etcd | Three members, all answering |
| The schedule the next day, by the real calendar | Looked, and left the new certificates alone |
| A worker added after the renewal | Joined; four nodes |
| Renewed again by hand | All three renewed again; four nodes listed afterwards |

The first run of this test also taught something about testing it: on the pretend day,
certificates the machines had just written by the real clock still looked due, so a second pass
on that day renewed them again. That is the test's doing and cannot happen on a real calendar, but
it is why the last steps go back to the real date. The second run stopped at the worker for a
reason of the rig's (package sources left on that machine by the experiments by hand); the third
passed from start to finish in seven minutes.

## What renewing a Talos cluster's kubeconfig showed

On 2026-12-10, on three Talos 1.14.7 machines run as containers (Kubernetes 1.37.1), first by hand
and then through `TalosKubeconfigRenewalLiveTests`.

By hand, on one control plane:

- The kubeconfig Talos hands out carries a certificate that runs out **one year** after it was
  fetched. Every fetch makes a new certificate.
- To see one run out without waiting a year, the lifetime was cut to ninety seconds
  (`cluster.adminKubeconfig.certLifetime` in the machine configuration). A kubeconfig fetched
  then listed the nodes at once and was answered **401 Unauthorized** a hundred seconds later.
  That is what EntKube would have met on a cluster's first birthday.
- The kubeconfig fetched before, with a year to run, went on working, and one fetched after
  worked. Fetching cancels nothing.
- The credentials for the Talos API that `talosctl gen config` writes also last a year. EntKube
  never keeps those: it makes them from the cluster's secrets for each operation, so they are
  always new.

Through the service, on three control planes:

| Step | What happened |
| --- | --- |
| The kubeconfig from creation | Ran out a year off, and the day was written on the vault entry |
| The schedule on the day the cluster was built | Read the day, wrote it on the cluster, fetched nothing |
| The schedule told it was 320 days later | Fetched a new kubeconfig and put it in the vault; it listed the three nodes |
| The kubeconfig from before | Still listed the nodes |
| The schedule the next day, by the real calendar | Looked, and left the new kubeconfig alone |
| The first control plane destroyed, then renewed by hand | The new kubeconfig came from the second control plane, and the cluster accepted it at that machine's own address |

The whole test took three minutes, most of it building the cluster. Its first run failed at
the "next day" step for a reason of the test's own: the pretend pass had written a day of
looking ten months ahead, so the next pass thought it had just looked. The test now looks once
by the real date in between, as the kubeadm test does.

## What the kubelet's yearly restart on Talos is about

Talos' documentation says: "the kubelet needs to be restarted at least once a year in order for
the certificates to be rotated. Any upgrade/reboot of the node will suffice." Looked into on
2026-12-10, by hand, on a control plane and a worker (Talos 1.14.7 as containers, Kubernetes
1.37.1), and in Talos' source.

Which certificate it is:

| On the machine | Lasts | Who renews it |
| --- | --- | --- |
| The kubelet's certificate for signing in to the API server | 1 year | The kubelet itself, while it runs (`rotateCertificates: true`) |
| **The kubelet's certificate for answering on port 10250** (`kubelet.crt`) | 1 year | Nobody while the kubelet runs. It is self-signed and made when the kubelet starts without one |
| The API server's own certificates | 1 year | Talos, by its documentation (not watched happening here) |
| etcd's certificate | 10 years | |

So the sentence is about `kubelet.crt`. Talos removes the file when its own kubelet controller
starts the kubelet, which makes the kubelet write a new one.

What was seen:

- **`talosctl service kubelet restart` did not renew it.** Same certificate before and after. That
  restart does not go through the controller that removes the file.
- **Starting the machine again did.** (The container was restarted, standing in for a reboot;
  `talosctl reboot` is refused in container mode.)
- **A certificate that had run out did no harm.** A certificate dated to have run out in February
  2025 was put on the worker and its kubelet restarted. The kubelet served it. The node stayed
  Ready, and a pod's logs, the node's stats and the kubelet's metrics all still came back through
  the API server. The API server Talos sets up does not check the kubelet's certificate (it has no
  `--kubelet-certificate-authority`), and that includes its dates.

What that means: on a cluster EntKube builds, a machine that runs for more than a year without a
restart ends up with a serving certificate past its date, and nothing that goes through the API
server notices. Something that talks to a kubelet directly and checks its certificate would be
refused, but it would be refused from the first day too: the certificate is signed by a
certificate authority the machine makes up for itself.

What EntKube does about it: it watches and tells, and restarts nothing by itself
(`TalosKubeletCertificateWatch`). The restart is a button a person presses; see "What restarting
a Talos machine showed". The day is read off each machine with `talosctl read` of the
certificate file; the key beside it is never read. Through `TalosKubeletCertificateLiveTests`, on a
control plane and a worker:

| Step | What happened |
| --- | --- |
| The watch on the day the cluster was built | Wrote a day a year off on each machine; nobody was to be told |
| The same days, asked about 340 days later | Both machines were named for a restart |
| The worker started again | Five seconds later EntKube held a later day for it |
| The control plane, left running | Kept the day it had |

The test passed on its first run, in a little over two minutes. It cannot show the advisor going
quiet after a restart: a certificate made today runs out only minutes after the one it replaces.
That the warning follows the stored day is decided in unit tests.

Because nothing was seen to stop, the advisor's finding is a warning and stays one after the day
has passed, and its text says what was and was not seen to break.

A machine installed to disk and really rebooted was looked at later, for the restart button: it
has a new certificate when it is back. Not looked at: a cluster where the kubelet is
set to ask the cluster for its serving certificate (`serverTLSBootstrap`; then it is a different
certificate, renewed by the kubelet), and whether Talos renews the API server's own certificates
in time on a machine that is never restarted.

## What restarting a Talos machine showed

Tried on Talos 1.14.7 with Kubernetes 1.37.1, on virtual machines that boot the Talos image,
install to an empty disk and restart for real (the container rig cannot: `talosctl reboot` is
refused there).

First by hand, a control plane and a worker, looked at every two seconds:

| What was looked at | What was seen |
| --- | --- |
| The worker, told `talosctl reboot --wait=false` | Kept answering for some seconds as "rebooting", was silent for about ten, answered again with a new start, and was running with its node Ready about twenty seconds after the order |
| The only control plane, told the same | Silent for about forty seconds; running and Ready about a hundred seconds after the order; etcd whole afterwards |
| The kubelet's certificate | A new one on both machines when they were back |
| The pods on the worker | Talos did not mark the node unschedulable and moved nothing away before going down. (The list of pods on the worker had the same names before and after. That was first read as "the pods stayed"; it was wrong. The later test showed the old pods are ended and stay listed, and replacements start elsewhere.) |
| Which start this is (`/proc/sys/kernel/random/boot_id`) | Another value after the restart, the same value while the machine was still winding down |

Two things in how the button works follow from that. A machine told to restart goes on answering
for a while, so "it answers" does not mean "it is back": EntKube notes which start it is before
giving the order and waits for another one. And Talos does not drain, so EntKube does it; see
"What moving the work before a restart showed".

Then through `TalosMachineRestartLiveTests`, three control planes and a worker:

| Step | What happened |
| --- | --- |
| The worker restarted from EntKube | Back and running after 12 seconds, with a later last day on its kubelet's certificate |
| The second control plane | Back after 20 seconds; etcd had three healthy voting members again when EntKube returned |
| The first control plane, the one the cluster's address names | Back after 1 minute 51 seconds; EntKube watched etcd through the other two meanwhile |
| The third control plane, never restarted | Kept the certificate it had |
| The third switched off, then a restart of the second asked for | Refused: it "would leave 1 of 3 control planes answering". The machine was not touched |
| A restart of the machine that was switched off | Refused at once: it does not answer, so it cannot be asked |

The test passed on its first run, in eight and a half minutes including building the cluster.

## What moving the work before a restart showed

On the same kind of virtual machines, a control plane and two workers, through
`TalosRestartDrainLiveTests`, with the application's own way to Kubernetes (the node service and
the real `kubectl`). One small workload of one pod was put in the cluster.

| Step | What happened |
| --- | --- |
| The worker the pod ran on, restarted from EntKube | Back after about 15 seconds. The workload was then running as another pod on the other worker, and the restarted machine's node was open to new work |
| The workload given a disruption budget that never lets its one pod be interrupted, and its machine asked to restart | Refused after five minutes and one second, with kubectl's reason. Same pod on the same machine, the node open again, the machine not restarted (it kept its kubelet certificate) |
| The same machine restarted with "move first" unticked | Restarted in 12 seconds, budget or not. The pod was ended by the machine going down (it stays listed as "Succeeded") and Kubernetes started another on the other worker |

So the difference the step makes is not "moved or not moved". Without it the work is cut off when
the machine goes down and replaced afterwards, and a disruption budget is not asked. With it the
work is moved while the machine is still up, only as far as each workload allows, and a machine
whose work may not be moved stays up.

The test passed on its fifth run and again on a sixth, and each failed one taught something the unit tests had wrong:

- **The reason is printed as an error, the progress is not.** EntKube's drain kept only the
  ordinary output when there was any, so a blocked drain came back with no reason at all ("kubectl
  did not say why"). A failed drain now keeps both. This also mends the Drain button on the
  Nodes tab, which had the same blind spot.
- **kubectl says the reason every five seconds and ends on a bare timeout.** The last lines of a
  blocked drain are "There are pending nodes to be drained" and "global timeout reached: 5m0s";
  the disruption budget is named sixty lines further up. A repeated line is now told once, and
  the lines kubectl marks as errors are told from the first one, so the cause and the timeout
  both reach the operator. Getting that right took two of the runs.
- **A pod does not "stop and start again with its machine".** That is what EntKube's text said
  for a restart without moving, from the by-hand look above. The test expected the same pod on
  the same machine and found it ended, with a new one elsewhere. The texts were corrected.

Not looked at: a workload with a volume that can only be attached to one machine at a time (the
pod is moved, whether its volume follows is the storage's business), a node with hundreds of pods,
a cluster too full to take the moved work (the pods then wait, and come back when the node is
opened), and a control plane with ordinary work on it.

## What restarting all machines showed

On the same kind of virtual machines, three control planes and a worker, through
`TalosRollingRestartLiveTests`, with the application's own way to Kubernetes for moving the work.
The test calls the background task's pass itself, again and again, the way the timer does.

| Step | What happened |
| --- | --- |
| All four asked to restart, with the work moved first | Done in 3 minutes 15 seconds. The order was the worker, then the three control planes by address. Every machine had started anew and had a later last day on its kubelet's certificate; etcd had three healthy voting members at the end |
| The third control plane switched off, then all asked again, this time without moving the work | The worker was restarted. The run then stopped at the first control plane after 42 seconds in all: restarting it "would leave 1 of 3 control planes answering". The note named the three control planes as not restarted, and none of them had started anew |

The test passed on its first run, in ten and a half minutes including building the cluster.

One thing follows from the second step and is meant: the machine that is down stays in the line
with the others. The run never reaches it, because the control plane before it is refused first.
Had the machine that was off been a worker, the run would have stopped at that worker, before any
control plane.

## What restarting a kubeadm machine showed

On four virtual machines running Ubuntu 24.04 with Kubernetes 1.37.3, three control planes that
share the API address and a worker, through `KubeadmMachineRestartLiveTests`: real SSH, machines
that really go down and come up, and the application's own way to Kubernetes for moving the work.
While each control plane restarted, the cluster's shared address was asked for its nodes once a
second.

| Step | What happened |
| --- | --- |
| The worker restarted from EntKube, its work moved first | Back after 1 minute 25 seconds: another start than before, its node ready and open to new work |
| The second control plane | Back after 2 minutes 20 seconds. The cluster's address answered all 128 questions meanwhile. etcd had three healthy voting members when EntKube returned |
| The first control plane, the one the cluster was made on | Back after 1 minute 3 seconds. Of 56 questions one went unanswered, a silence of 4 seconds |
| The third control plane's kubelet and etcd stopped by hand, then a restart of the second asked for | Refused: it "would leave 1 of 3 control planes answering". The machine was not touched (the same start afterwards) |
| The third itself restarted, without moving anything | Allowed, because restarting the one that is down takes nothing from the two that agree. Back after 2 minutes 27 seconds with its kubelet and its etcd running: the restart was the repair |

The test passed on its first run, in eighteen minutes, nine and a half of them building the
cluster.

The times are longer than for a Talos machine (seconds for most of them, see above) for two
reasons that are meant. A general-purpose Linux takes longer to start. And EntKube waits for more
here: not only for the machine, but until Kubernetes calls its node ready, which needs the pod
network to start on it.

The last step was done without moving the work on purpose. A machine whose kubelet is stopped
cannot end its pods in an orderly way, so asking Kubernetes to move them first would wait its
five minutes and then refuse. That path was not run here; the refusal itself and its hint were
run for Talos, through the same code.


## What restarting all machines of a kubeadm cluster showed

On the same kind of virtual machines, Ubuntu 24.04 with Kubernetes 1.37.3, three control planes
that share the API address and a worker, through `KubeadmRollingRestartLiveTests`: real SSH,
machines that really go down and come up, and the application's own way to Kubernetes for moving
the work. The test calls the background task's pass itself, again and again, the way the timer
does, and after each pass asks every machine which start it is on. During the first run the
cluster's shared address was asked for its nodes once a second.

| Step | What happened |
| --- | --- |
| All four asked to restart, with the work moved first | Asking restarted nothing. Then done in 7 minutes 23 seconds. Each pass restarted one machine, in the order worker, then the three control planes by address. Every machine had started anew; etcd had three healthy voting members, and all four nodes were ready and open to new work at the end |
| The cluster's address during that run | Answered 376 of 383 questions. The longest silence was 17 seconds |
| The last control plane's kubelet and etcd stopped by hand, then all asked again, this time without moving the work | The worker was restarted. The run then stopped at the first control plane after one minute in all: restarting it "would leave 1 of 3 control planes answering". The note named the three control planes as not restarted, none of them had started anew, and nobody was left in line |
| The control plane that was down, restarted by its own button afterwards | Back and running: the restart was the repair, as in the test for one machine |

The test passed on its first run, in twenty-one and a half minutes, nine of them building the
cluster.

The silence is longer than when one control plane was restarted by its button (4 seconds, see
above), and that is worth knowing before pressing the button on a cluster people are using: in a
run the three control planes go down one after the other, and each time the shared address has to
move if that machine held it. Seventeen seconds is the longest of those moments, not their sum.

## What upgrading Talos showed

First by hand, with `talosctl` v1.14.7 against two virtual machines installed with v1.14.6, to see
what the command does before building on it:

| Asked | What happened |
| --- | --- |
| `talosctl upgrade` with an image tag that does not exist | Failed within a second: "error pulling upgrade image ... NotFound". The machine was untouched |
| A worker whose node had been closed by hand, upgraded with `--drain=false` | Back on v1.14.7 after 35 seconds, started anew. The node was still closed afterwards |
| The only control plane, with the defaults (drain on) | Back after 116 seconds. `talosctl` closed the node, and opened it again afterwards by itself |
| The release the machine already runs | Installed again, and the machine restarted |

The machine configuration's `install.image` still named the old tag after an upgrade. Since Talos
1.14 the installer images are `factory.talos.dev/metal-installer/<schematic>:<release>`.

Then through `TalosUpgradeLiveTests`: three control planes and a worker installed with v1.14.6
from the stock image, upgraded to v1.14.7 by the service, with the application's own way to
Kubernetes for moving the work. The test calls the background task's pass itself.

| Step | What happened |
| --- | --- |
| The four machines asked which release they run | All four said v1.14.6 |
| The worker upgraded while the cluster named an installer image that does not exist | Refused after 2 seconds with what the machine said ("error pulling image ... not found"). The worker still ran v1.14.6 and the cluster was free for the next change |
| The worker upgraded by hand, with the work moved first | Done in 26 seconds: "upgraded from Talos v1.14.6 to v1.14.7 and is running again". The cluster's installer image now carried the tag v1.14.7 |
| The same worker asked again | Refused: it already runs v1.14.7. Its kubelet's certificate was the same one afterwards, so it was not restarted |
| All four asked to upgrade | Done in 3 minutes 56 seconds. The worker was passed over; the three control planes were taken one at a time. All four said v1.14.7, the control planes had started anew, and etcd had three healthy voting members at the end |

The test passed on its first run, in ten and a half minutes including building the cluster.

Talos v1.14.8 existed when this was run. EntKube upgrades to v1.14.7 because that is the release
its `talosctl` belongs to; a newer Talos comes with a newer EntKube.

## What upgrading Kubernetes showed

On kubeadm, through `KubeadmKubernetesUpgradeLiveTests`: three control planes that share the API
address and a worker, four Ubuntu 24.04 machines, built with Kubernetes 1.37.3 and taken to
1.37.4 by the service, with the application's own way to Kubernetes for moving the work. The
test calls the background task's pass itself, and asks the cluster's address for its nodes once
a second meanwhile.

| Step | What happened |
| --- | --- |
| Asked for 1.36.0 | Refused: older than what the cluster runs |
| Asked for 1.37.4 | Taken, and worked through in 11 minutes 39 seconds. The first control plane took 3:35, the second 3:46, the third 3:25, the worker 33 seconds |
| The order | The three control planes by address, then the worker. One machine changed its kubelet in each pass |
| Which machine upgraded the cluster as a whole | Only the first: `kubeadm upgrade apply` ran there, `kubeadm upgrade node` on the others. `kubeadm upgrade node` worked on the worker with the administrator's kubeconfig the script exports |
| The cluster's address meanwhile | Asked 594 times, 10 unanswered, at most 20 seconds without an answer |
| Afterwards | All four nodes ready, on 1.37.4 and open for work. No machine had started anew |
| Asked for 1.37.4 again | Refused: the cluster already runs it |
| The worker taken out and added again | Joined, with a 1.37.4 kubelet: a machine added later gets the new release |

That was the fourth run, and the first on a build machine with nothing else to do. The three
before it ran while the machine that hosts the test machines was at twenty to fifty times the
load it has processors for, and they are worth keeping for what they showed about a cluster
that is slow:

| Run | What happened |
| --- | --- |
| 1 | The first control plane was upgraded in 3:02. On the second, `kubeadm upgrade node` waited its five minutes for the new etcd pod and gave up; kubeadm put the old etcd back and said so. EntKube stopped the upgrade there with kubeadm's last lines as the reason, and opened nothing it had not closed. The cluster's address had been silent for 285 seconds. The machine's own log stood still for four minutes at that time |
| 2 | The first control plane took 10:28. On the second, etcd was upgraded and the API server's pod was not seen within five minutes; kubeadm rolled that back too. Stopped with the reason. Silent for 418 seconds |
| 3 | All four upgraded, in 15:03; the second control plane took 7:24. Silent for 175 seconds at one point: kube-vip's logs on the three control planes show every one of them failing to reach its own API server for about two minutes while the second machine's etcd was restarted, and the address moving three times |

So on a cluster whose machines are starved, an upgrade can stop at a control plane with
kubeadm's "did not change after 5m0s". kubeadm restores what it replaced, the cluster keeps the
release it had with one or more control planes already on the new one, and asking again goes on
from that machine. That asking again goes on was not run on real machines after a failure of
this kind: both failed runs were taken down by the test.

In all four runs kube-vip logged, right after a control plane's API server came back, that the
administrator may not read its lease ("forbidden"), for a few seconds. It took the lease again
afterwards each time.

On Talos, through `TalosKubernetesUpgradeLiveTests`: three control planes and a worker on Talos
v1.14.7, built with Kubernetes 1.37.0 and taken to 1.37.1. The test calls the background task's
pass itself.

| Step | What happened |
| --- | --- |
| Asked for 1.36.0 | Refused by EntKube's own rule: older than what the cluster runs |
| Asked for 1.37.99 | Refused with what `talosctl` said in its dry run: "version of Kubernetes 1.37.99 is too new to be used with Talos 1.14.7". Nothing was written down as running |
| Asked for 1.37.1 | Taken after the dry run, which took 1 minute 8 seconds. Every kubelet was still on 1.37.0 afterwards: asking only looks |
| The background task's pass | One `talosctl upgrade-k8s --to 1.37.1`, done in 6 minutes 20 seconds |
| Afterwards | All four nodes reported a 1.37.1 kubelet, the cluster's record said 1.37.1, the cluster was free for the next change, and etcd had three healthy voting members |
| Asked for 1.37.1 again | Refused: the cluster already runs it |

The test passed on its first run, in twelve minutes including building the cluster.

## What asking the machines about their patches showed

First by hand, on an Ubuntu 24.04.5 machine that had been a kubeadm control plane, built from a
cloud image some weeks old.

| Asked | What the machine said |
| --- | --- |
| `apt-get -s -o Debug::NoLocking=true dist-upgrade` | Answered in 3.2 seconds. 134 lines beginning with "Inst": 128 packages to upgrade and 6 new ones, a new kernel among them. 110 of the lines named `noble-security` as a source |
| `apt list --upgradable` | 128: it does not count the new packages a full upgrade brings in |
| The held kubelet, kubeadm and kubectl | Not among the "Inst" lines |
| `/var/run/reboot-required` | Absent, and the only kernel in `/boot` was the one running: no restart waited |
| `/var/lib/apt/periodic/update-success-stamp` | Present, an hour old. It moved when `apt-get update` was run by hand, and so did the folder `/var/lib/apt/lists/partial`, which the script falls back on |
| What the rehearsal changed | apt rewrote its own cache file (`/var/cache/apt/pkgcache.bin`). Nothing else: the list of installed packages was the same before and after |
| The machine's own timers | `apt-daily`, `apt-daily-upgrade` and unattended upgrades were all on, as the cloud image ships them: this machine refreshes its lists and installs security patches by itself |

Then through `KubeadmOsPatchLiveTests`, on two of those machines as a control plane and a worker.
The test calls the watch itself.

| Step | What happened |
| --- | --- |
| The watch came by | Both machines answered, asked at the same time, in 5.7 seconds together. Each: "134 updates wait, 110 of them security patches", with package lists from that hour. The count of security patches was the one apt gave when asked by hand over a separate connection |
| What was installed, before and after | The same on both machines |
| `/var/run/reboot-required` left on the worker, and "ask the machines again" | "2 of 2 machines answered." The worker: "…, waits for a restart" |
| The worker restarted with its button, the work moved first | Back in 43 seconds |
| The watch came by half an hour later (by its own clock) | It asked the worker again, because a person had been told about it, and the worker no longer waited for a restart |

Both machines went on saying that 110 security patches wait: nothing in the test installs them,
and the machines' own nightly run had not come yet. A new cluster on an image that is some weeks
old starts with this warning.

A machine that had been in a cluster on Kubernetes 1.37.4 could not be used for a new cluster on
1.37.3: apt refused to take the packages back ("Packages were downgraded and -y was used without
--allow-downgrades"), and EntKube said so and stopped.

## What a machine that announces itself showed

First by hand, before anything was built: one virtual machine started straight from the Talos
v1.14.7 kernel with `talos.config=` pointing at a small server that wrote down each question and
answered what it was told to.

| The server answered | What the machine did |
| --- | --- |
| (the address asked for `${serial}`, `${uuid}`, `${mac}` and `${hostname}`) | Waited minutes for a hostname, then asked with `${hostname}` still in the address, and went on doing so. The other three it filled in at once. The line EntKube gives out therefore does not ask for the hostname |
| 404 | Asked again after a pause that doubled each time: 1, 1, 4, 8, 15, 31, 64, 127, 256, 512 seconds |
| 200 with nothing in it | "config not found", and asked again every 60 to 75 seconds |
| 204 | The same as an empty 200. This is what EntKube answers a machine that waits |
| Asked from outside meanwhile, the way a machine added by address is asked (`talosctl … --insecure`, three times over three minutes), and handed a configuration with `apply-config --insecure` | Refused every time: nothing listens on port 50000. A machine that was started with a configuration address takes its configuration from that address only. This is why EntKube answers the machine and does not send to it |
| 200 with a worker's configuration | Fetched once. Installed to its disk in 18 seconds, restarted, answered with its own certificate, and did not ask again in the 50 minutes it was watched |

Then through `TalosEnrolmentLiveTests`, three times, with the real `talosctl`: one machine added by
address as the control plane, and a second started from the kernel with the line EntKube gave
out. The machines' questions reached the test through a relay that said where each came from.

| Step | What happened |
| --- | --- |
| The machine started with the line | On the list 9, 10 and 9 seconds later, with the serial number, UUID and network card it was given, and the address it asked from |
| Nobody had accepted it | It asked again every one to three seconds, was answered 204 each time, and was not part of the cluster. Asked the way a machine added by address is asked, it refused the connection |
| Accepted. A question in its name from another address | "Nothing yet" |
| The machine's own next question | Answered with the worker configuration, 3 seconds after the acceptance (2,986 bytes) |
| A question in its name right afterwards from another address, and one from its own address dated later than the two minutes in which a lost copy is made good (third run; the first two runs were before that rule, and there a second question from its own address was answered "nothing yet" at once) | "Nothing yet" both times |
| The follow-up, every five seconds | The machine answered as one of the cluster's 61, 70 and 50 seconds after it fetched its configuration, 1:17, 1:26 and 1:07 after it was started. Kubernetes had it as a ready worker node at that moment |
| The 100 seconds after | It did not ask again |
| The cluster given up, both machines wiped | The machine started anew and asked the address again by itself (seen once, in the relay's log, after the test had ended; nothing answered it) |

How often a waiting machine asks is Talos' own doing and differs between the two: every second
or two in the first seconds after it starts, and about once a minute once it has waited for
some minutes. An acceptance is therefore taken up within seconds or within a minute or so.

A configuration can be handed out and never arrive. This was seen afterwards, when a program
accepted a machine within a second or two of its first question (the rig for autoscaling). In
its first four seconds the machine asked four times and logged nothing about the answers: not
"config not found" for the empty ones, which it logs for every later one, and nothing for the
configuration that was among them. It asked again 1.5 seconds later as if nothing had been
said. Seen twice. In the second of those runs the configuration happened to be one the machine
refuses, and the machine logged its refusal for every copy it was handed from about three
seconds on, and for neither of the first two. So the answers to a machine's first questions are
thrown away. This is why a machine that asks again from its own address within two minutes of
the hand-out is handed its configuration once more. In the three runs above the acceptance came
by hand, some seconds later, and the first copy arrived.

## What a cluster that scales by itself showed

Through `AutoscalingLiveTests`, with the real `talosctl`, the upstream autoscaler installed from
its own chart (9.61.0, autoscaler 1.37.0) with the Secret EntKube produced, and EntKube's
listener reached over TLS through a relay that only carried bytes. One machine added by address
as the control plane; the others started from the kernel with the line. The autoscaler was told
to look every ten seconds and to call a machine idle after one minute instead of ten.

Three things came out before the run that passed:

| What was tried | What happened |
| --- | --- |
| The name for the node given to the kubelet the old way, under `.machine.kubelet` in the machine's configuration | `talosctl` made the configuration without a word. The machine refused it, every time it fetched it: "kubelet config is already set in v1alpha1 config (.machine.kubelet)". Talos 1.14 writes the kubelet's settings in a document of their own (`KubeletConfig`), and the name goes there |
| A machine accepted within a second or two of its first question | The configuration was handed out and never arrived. See "What a machine that announces itself showed" |
| The upstream chart installed with only the provider and the Secret named | "STATUS: deployed" after one second, and nothing in the cluster: the chart makes no Deployment unless it is given a cluster name. The instructions EntKube shows now give it one |

The run that passed:

| Step | What happened |
| --- | --- |
| The first worker started with the line and was accepted by hand | It joined, and its node carried `entkube://<id>` as `spec.providerID`. The control plane's node carried none |
| "Let the cluster scale by itself", between 1 and 3; the Secret applied and the chart installed | Its pod was ready 11 seconds later. 21 seconds after the install the autoscaler's own status listed the group `announced-workers` with one ready node, smallest 1, largest 1: nothing waited, so there was nothing to grow by |
| A second machine started with the line | It was on the list and waited. After a minute nobody had accepted it: no pod needed a machine |
| Two pods that will not share a machine | The second machine was accepted, without a person, 12 seconds after the pods were created. It was a member of the cluster after 1:30, and both pods ran after 1:36, one on each worker |
| The pods deleted | The autoscaler asked for a machine to be taken out 7:51 later. It named the first worker, the one a person had accepted. Three seconds later one worker was left |
| The machine that was taken out | Wiped; it started anew and was on the list again, waiting, 9 seconds after the autoscaler asked |
| Three minutes more | The last worker was still there (the smallest size is 1), and the machine that waited had not been accepted |
| Turned off | The autoscaler's next call was answered "No cluster of this EntKube was given the certificate this call was made with", and it logged that |

The autoscaler made four connections in the eighteen minutes. Why it took nearly
eight minutes to give the idle machine back, with one minute configured, was not looked into;
its own defaults would make that longer still.

## What switching machines on and off showed

Through `PowerControlLiveTests`, with the real `talosctl` and the upstream autoscaler as in the
section above, and a management controller that was not written here: `sushy-emulator` 2.2.0,
the Redfish emulator the OpenStack project tests its own bare-metal service against, answering
over TLS with a certificate it made itself and a user name and password, in front of libvirt
10.7 with two virtual machines defined and switched off. Switching one on through Redfish
started a real machine from the Talos kernel with the cluster's line; switching it off stopped
it. What libvirt said about a machine was read apart from what EntKube believed. One control
plane added by its address. The autoscaler was told to look every ten seconds and to call a
machine idle after one minute.

| Step | What happened |
| --- | --- |
| The controller added without saying which of its machines | Refused: "The controller looks after 2 machines (…). Say which one this is. Nothing was kept." |
| Added with a wrong password | Refused: "The controller did not accept the user name and password. Nothing was kept." Nothing was on the list after the two |
| Each machine added with its path | Both read as switched off, each with the UUID libvirt gave it. The fingerprint EntKube showed was the one `openssl` computed from the controller's certificate file |
| "Switch on" for the first machine | libvirt said it was running. It announced itself 13 seconds later, with the same UUID the controller had said, and was accepted by hand |
| "Switch off" for that machine once it was a worker | Refused: "machine 1 is the machine at 10.9.0.41, which is part of the cluster. … Remove it from the cluster first." It kept running |
| "Let the cluster scale by itself", between 1 and 3 | EntKube told the autoscaler "1 workers that announced themselves, 0 more waiting, 1 switched off", and the autoscaler's own status listed the group with `maxSize: 2` |
| Two pods that will not share a machine | The second machine was switched on 15 seconds after the pods were created (libvirt: running), announced itself after 21 seconds, was accepted without a person, was a member after 1:33, and both pods ran after 1:49 |
| The pods deleted | The autoscaler had a machine taken out 6:34 later: the first, the one a person had switched on. Fifteen seconds after that it had been wiped, had started anew and announced itself, and was switched off (libvirt: shut off). It was off the list of machines that wait, no longer said to be any machine of the cluster, and the autoscaler was told "1 switched off" and a largest size of 2 again |
| The two pods once more | The machine that had been wiped and switched off was switched on 15 seconds after the pods were created, announced itself after 21 seconds, was a member after 1:31, and both pods ran after 1:50 |
| The controller given another certificate | "Check" answered: "What answers at the controller's address shows another certificate than the one it showed when it was added. Nothing was sent to it. If the controller's certificate was replaced, forget the controller here and add it again." The fingerprint on the row stayed the old one |

It passed the first time it was run. The emulator and the machine it switched agreed about the
UUID letter for letter, so the reading with the first three groups backwards was not needed
here; it is in unit tests only.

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

A control plane needs one address that outlives any single machine. The wizard asks for the address
and for who answers on it:

- **The control planes share it.** The operator gives a free IPv4 address on the machines' own
  network, written with port 6443. One control plane holds the address at a time, and another
  takes it over when that one goes. Nothing else is needed: no load balancer, no DNS record.
- **Something of the site's own answers on it**: a load balancer, a DNS name with every control
  plane behind it, or simply the first machine. EntKube then announces nothing.

Left alone, the wizard chooses the first when the address is a plain IPv4 address on port 6443 that
is not the first machine's own, and the second otherwise. The choice is stored with the cluster
(`BareMetalCluster.SharedApiAddress`) and every later control plane is told the same.

How the address is shared differs, and the operator does not have to know:

- **Talos** has it built in. Each control plane gets one more document in its configuration
  (`Layer2VIPConfig`: the address, and the network card to put it on). The control planes agree
  through etcd who holds it. EntKube asks each machine, while it waits for a configuration, which
  card holds the address it is reached at, and names that card: cards are named differently from
  machine to machine, so this cannot be in the configuration all control planes share.
- **kubeadm** has nothing built in. Each control plane's kubelet runs kube-vip, pinned by version
  (`BareMetalPlan.KubeVipImage`), which announces the address by ARP and agrees through a lease in
  the cluster's own API who holds it. kube-vip writes its own pod description, so the description
  always fits the version. Two things in the order of the steps are not obvious:
  - *The first control plane holds the address by hand while kubeadm runs.* kubeadm reaches the
    new cluster through its API address while it sets it up, and kube-vip cannot start before the
    cluster exists. So the script puts the address on the machine, runs `kubeadm init`, starts
    kube-vip, and reports success only when kube-vip holds the lease and the API answers.
  - *A joining control plane gets kube-vip after it has joined.* kubeadm refuses to join a machine
    whose folder of static pods is not empty.

Rules, all checked before the first machine is touched:

- A shared address is an IPv4 address, not a name, and not the first machine's own.
- It is written with port 6443: whichever control plane holds it answers with its own API server.
- **It must be free.** EntKube tries to connect to it first. If anything answers (the site's own
  load balancer, another cluster), the request is refused: two things announcing one address take
  turns being reached. A site that wants its own load balancer chooses the second way.
- No machine may be added at the shared address itself.
- The addresses for Services may not include it (it was already counted as in use).

A machine that leaves a kubeadm cluster has the address taken off it explicitly: what announced it
is killed with everything else and may not have tidied up. EntKube's own talk to Talos machines
never goes through the shared address; that address only exists while etcd works, which is when it
is least needed.

Inside the cluster, Talos nodes do not depend on that address: each runs a local balancer over the
control planes (KubePrism). kubeadm nodes do depend on it.

This is separate from handing out load-balancer addresses to Services, which MetalLB does (see
"What makes a cluster usable").

## Adding machines

**Phase 1, by address.** The operator boots a machine from the Talos image (USB, virtual media or
PXE; EntKube shows which image to use). The machine waits in maintenance mode. The operator enters
its address and role. EntKube reads its disks and network cards, generates the configuration and
applies it. Maintenance mode accepts a configuration from anyone who can reach the machine, so this
step belongs on a trusted network and EntKube pins the machine's identity once it has joined.

**Phase 3, at boot.** Built for workers; see "What is built" and "What a machine that announces
itself showed". The Talos image carries a `talos.config` address that points at EntKube, with the
cluster's key in it, and the machine adds its serial number, UUID and MAC. A machine that boots
appears under the cluster as waiting. Nothing is handed to it until an operator accepts it; an
unknown machine gets no configuration, because a configuration contains the cluster's join
secrets. The key decides the cluster, so an image belongs to one cluster. EntKube shows the line
for the kernel command line and leaves building the image (with the image factory, or a PXE
server's configuration) to the operator.

## Scaling a cluster by itself

Talos makes joining cheap: a worker is a machine that booted with a worker configuration. It does
not make machines appear. On bare metal there are two honest sources:

- **A standby pool.** Machines that are enrolled and powered off. Scaling up powers one on, through
  its management controller (Redfish or IPMI), and hands it a worker configuration. Scaling down
  drains the node, resets the machine and powers it off.
- **Virtual machines** running Talos on OpenStack or KubeVirt, where a machine can be created.

The decision when to scale stays with the upstream cluster autoscaler. It has an external provider
mode in which it calls a gRPC service for "which groups exist", "grow this group by N" and "delete
these nodes". EntKube is that service, so the scaling logic is not rewritten. **Built, for the
first of the two sources:** the pool is the machines that are switched on and wait on the list
of those that announced themselves, and the machines that are off and whose management
controller was added. See "What is built", "What a cluster that scales by itself showed" and
"What switching machines on and off showed".

What reading the autoscaler's `externalgrpc.proto` and its client settled before building:

- The autoscaler's settings for an outside provider are an address and three certificate files,
  nothing else. There is no token and no path, so a certificate on each side is the only way to
  say who calls, and with no certificate configured the autoscaler dials in the clear. That is
  why EntKube has a listener of its own for this and makes a certificate per cluster.
- It tells machines apart by `spec.providerID` on the node, and the ids the provider lists must
  be those. A node without one cannot be matched to a machine.
- A group with no machine in it can only grow if the provider can describe what a machine of the
  group would look like (`NodeGroupTemplateNodeInfo`, a serialized Kubernetes node). EntKube
  leaves that call unanswered, as the interface allows. So **the first worker that announces
  itself is accepted by a person**; from one machine on, the autoscaler takes that machine as
  the pattern.
- It waits five seconds for each answer by default, so nothing slow may happen inside a call.
- Prices, per-group options and graphics-card types are optional or empty, and are.

Still design: virtual machines. A machine without a management controller on the list is, as
before, wiped and left running when it is taken out, and waits.

## kubeadm over SSH

For machines that keep their operating system. Built; see "What is built › kubeadm over SSH".
What Talos does by construction has to be done and kept true here. Certificates are renewed (see
"What renewing certificates showed"). One part is still open: operating-system patching and drift
are not yet reported. Whether EntKube should also apply patches is an open question.

## Phases

1. **A Talos cluster from machines added by address.** Secrets in the vault, configuration
   generation, apply, bootstrap, registration, the six rules, add and remove a worker.
2. **Day two.** Scheduled and pre-change snapshots, guided restore, replace a control plane, Talos
   and Kubernetes upgrades one machine at a time, advisor findings.
3. **Enrolment at boot** and the pool of waiting machines. Built for workers.
4. **Autoscaling**: the provider service (built), the standby pool with its power switch
   (built, over Redfish), then virtual machines.
5. **kubeadm over SSH.** Built ahead of phases 3 and 4, together with the load balancer and
   volumes, because a cluster nobody can expose a Service on or claim a volume in is not usable.

## Not verified

- Talos on real hardware. Installing to a disk and wiping it were run on virtual machines (UEFI,
  a virtio disk).
- Asking once, beyond what the table above shows: local volumes chosen in the wizard, a cluster
  whose control planes run workloads, a site that cannot reach `factory.talos.dev` and gives its
  own image, and the background runner picking the queued install up (the test installed the
  queued steps itself, the way the runner does).
- A load-balancer address taking over when the machine answering for it is lost.
- The pages themselves: the wizard path and the Machines panel compile and their permission checks
  are covered, but nobody has clicked through them.
- kubeadm on Ubuntu 22.04 and on Debian 12 and 13: only Ubuntu 24.04 was run. Also not run on
  kubeadm machines: registry mirrors, a host key given beforehand, a machine reached as root, the
  hourly schedule (a snapshot asked for by hand was), and the local-path volume driver.
- The shared API address, beyond the table in "What sharing the API address showed": on real
  switches (some refuse a machine announcing an address that is not its own), with machines that
  have several network cards or a bond, a restore of a cluster that shares its address, a site
  with registry mirrors (kube-vip's image is pulled with `ctr`), and the wizard's own choice
  between the two ways. The knock on the address before creation was run for real; an address
  that is in use by a machine that drops every connection would look free to it.
- Renewing certificates, beyond the table in "What renewing certificates showed": a cluster whose
  certificates had really run out (only "the API server is stopped" was tried, by hand), a renewal
  with one control plane already down (three then lose etcd's majority for the seconds the second
  one restarts; decided in unit tests only), a cluster with one control plane through the service
  (by hand it was back in about a minute), a control plane that does not come back (unit tests
  only), and the hourly timer itself (the test called the schedule's pass directly). The advisor
  finding's rule is tested; the finding as the advisor lists it, and the block in the Machines
  panel, were not looked at. The kubelet's own serving certificate is self-signed, lasts a year and
  is not renewed by this; the API server does not check it.
- Renewing a Talos cluster's kubeconfig, beyond the table in "What renewing a Talos cluster's
  kubeconfig showed": the machines were containers, not installed to disk; a control plane with a
  wrong clock (refusing a kubeconfig that runs out no later is decided in unit tests only); a
  cluster whose kubeconfig had already run out when EntKube renewed it (it should work, because
  the fetch goes through the Talos API and not through Kubernetes, but it was not tried through
  the service); and the hourly timer itself. The advisor finding and the block in the Machines
  panel were not looked at. A cluster whose kubeconfig an operator replaced with one that carries
  no certificate is left alone by the schedule, but the advisor still goes by the cluster's age
  for it and will warn a year after it was made.
- The watch over the kubelet's certificate, beyond the table in "What the kubelet's yearly restart
  on Talos is about": machines installed to disk and really rebooted (the test restarted a
  container), a machine that stays silent for days (decided in unit tests only), a cluster with
  many machines (they are read one after the other, up to thirty seconds for each that does not
  answer), and the hourly timer itself. The advisor finding as the advisor lists it, and the
  column in the Machines panel, were not looked at.
- Restarting a Talos machine, beyond the tables in "What restarting a Talos machine showed": the
  button and its question in the Machines panel (the service behind it was run, the page was not
  opened), a machine that takes the order and never comes back (unit tests only; EntKube then
  asks it 120 times, which is ten minutes and more when each question itself goes unanswered, then
  says so and lets go of the cluster), a control plane whose etcd does not
  come back (unit tests only), a cluster of one control plane through the service (by hand it
  was back in about a hundred seconds), real hardware, where a restart takes minutes of firmware
  and not seconds, and a machine with workloads that keep state on its disks. The checkbox for
  moving the work first was not looked at on the page either. During a restart
  the browser waits on the page; closing the page was not tried.
- Restarting all machines, beyond the table in "What restarting all machines showed": the timer
  itself (the test called its pass directly), the box on the Machines panel with its progress and
  its Stop button (the page was not opened), EntKube restarted in the middle of a run, and two
  copies of EntKube working on the same run (the mark that lets only one of them change a cluster
  is the same one as before, and a machine taken by one copy is skipped by the other in unit
  tests only). The machines carried no workloads of their own, and the test did not look at
  whether each node was open to work again afterwards (the test for one machine did). If EntKube itself goes down between giving a machine the order and seeing it back,
  that machine is still in line and is restarted a second time when the run picks up. A cluster
  of one or two control planes loses its API for the minutes each of them restarts, in a run as
  with the single button; the question before the run says so only in general words. A big
  cluster was not tried: the machines are taken strictly one after the other, so fifty machines
  take fifty times one machine, and five minutes more for each whose work cannot be moved before
  the run stops there.
- Restarting a kubeadm machine, beyond the table in "What restarting a kubeadm machine showed":
  Ubuntu 22.04 and Debian 12 and 13 (only Ubuntu 24.04 was run; the order relies on `systemd-run`,
  which all four have), a machine reached as root, a cluster whose API address is one control
  plane's own (restarting that machine takes the API away until it is back; the node is then
  opened again by asking for up to a minute, in unit tests only), a cluster of one control plane,
  a machine that takes the order and never comes back or whose node never becomes ready (unit
  tests only; EntKube asks 120 times, five seconds apart, then says so and lets go of the
  cluster), a workload that may not be moved (run for Talos through the same code, not here), and
  machines with workloads of their own. The button on the Machines panel was not looked at: the
  service behind it was run, the page was not opened. During a restart the browser waits on the
  page, for minutes here; closing the page was not tried. Real hardware takes minutes of firmware
  more.
- Restarting all machines of a kubeadm cluster, beyond the table in "What restarting all machines
  of a kubeadm cluster showed": everything listed above for the Talos run and for one kubeadm
  machine applies here too (the timer itself, the box on the Machines panel, EntKube restarted in
  the middle of a run, two copies of EntKube on one run, other distributions, one control plane,
  real hardware). That the box is now shown for a kubeadm cluster was not looked at in a browser.
  Which control plane held the shared address when it went down was not written down, so the
  seventeen seconds cannot be laid at one cause. A run that fails outright at a machine (keys gone
  from the vault) ends with the reason in unit tests only. A machine that needs no restart is
  restarted like the others: the report of which machines wait for one is not consulted.
- Upgrading Talos, beyond the tables in "What upgrading Talos showed": an upgrade across a minor
  release (only v1.14.6 to v1.14.7 was run), a cluster with an installer image of its own and
  system extensions, a machine that goes back to the old release because the new one does not
  start (unit tests only, with a pretended machine), an upgrade of all that stops at a machine,
  `talosctl` giving up after its twenty minutes, real hardware. Whether the cluster stayed
  reachable during the upgrade of the control planes was not measured. The release column and
  the upgrade buttons on the Machines panel were not looked at in a browser. The machine
  configuration EntKube would generate for a machine added later was not compared with the
  upgraded machines' own.
- Upgrading Kubernetes, beyond the tables in "What upgrading Kubernetes showed": a step to the
  next minor release on either kind of cluster (only patch releases of 1.37 were run, so the
  change of package source on kubeadm was never needed), a cluster with one control plane, an
  upgrade asked for again after kubeadm rolled a control plane back (the two runs that failed
  that way were taken down by the test), "Stop" in the middle, EntKube restarted in the middle,
  two copies of EntKube on one upgrade, a machine that does not answer when its turn comes, work
  that may not be moved (unit tests only), Debian and Ubuntu 22.04, real hardware. On Talos it
  was not measured whether the cluster's address answered throughout, nor checked that no machine
  started anew; that the work on the machines stays where it is was not looked at either. The
  fifteen-second timer was not exercised. The box on the Machines panel was not looked at in a
  browser. Whether the pod network and the other add-ons EntKube installs support the newer
  Kubernetes is not checked by anything.
- Whether Talos refuses to shrink a healthy three-member control plane to one by repeated graceful
  leaves. Rule 4 does not depend on the answer.
- The snapshot interval and keeping time as settings: no cluster was run with them. The rules,
  the schedule taking a snapshot only when a cluster's own interval has passed, and old snapshots
  going when the keeping time is shortened are in unit tests, with pretended machines and a
  pretended store. The fields on the Machines panel were not looked at in a browser. That the
  advisor waits two of a cluster's own intervals before it calls a snapshot stale is tested as a
  rule (`SnapshotPlan.StaleAfter`); that the advisor asks the rule is not.
- The report of operating-system patches, beyond the tables in "What asking the machines about
  their patches showed": Debian (only Ubuntu 24.04 was asked), Ubuntu 22.04, a machine whose
  restart is due to a newer kernel in `/boot` and not to the file (the comparison of kernels is
  in the script and was only seen to say "no"), a machine with no stamp of its last look at the
  package lists, a machine whose apt is broken or locked for long, a mirror that names its
  security source otherwise than with the word "security" (those patches would be counted as
  ordinary updates), and many machines at once. That a machine which patches itself at night
  stops being warned about the next day was reasoned, not watched. The column and "Ask the
  machines again" on the Machines panel were not looked at in a browser. The advisor's finding
  is built from the tested rule (`OsPatchWatch.MachinesThatNeedAPerson`); the finding itself has
  no test. The hourly timer was not exercised. Whether unattended upgrades on a machine may
  restart containerd under running workloads was not looked into.
- Enrolment at boot, beyond the tables in "What a machine that announces itself showed": a real
  image built with the line in it (the machines were started straight from the kernel with the
  line on its command line; the image factory was not used), PXE, real hardware and what real
  boards say their UUID and serial number are, HTTPS (the rig spoke plain HTTP to a relay) and a
  certificate from a private authority that the machine must be made to trust, EntKube behind
  its own reverse proxy with its forwarded-headers setting deciding which address a question
  came from (the test took the relay at its word; if every question seems to come from the
  proxy, every machine has the same address and the rule about addresses protects nothing),
  two machines behind one translated address, more than one machine at a time, a machine with
  an installer image of its own and extensions, and a cluster with a shared API address. The
  background timer was not exercised: the test called the follow-up itself. A machine that takes
  its configuration and never comes up, the fifteen minutes of an acceptance, the hundred
  machines, closing, and making a new key are in unit tests only, with pretended machines. The
  list on the Machines panel and its buttons were not looked at in a browser. What "the load
  balancer and the volumes wait for the first worker" does when that worker comes in this way is
  wired (`MachineJoined`) and its call is unit-tested; the install itself was not run from here.
  Nothing limits how often the address may be asked.
- Scaling a cluster by itself, beyond the tables in "What a cluster that scales by itself
  showed": the listener behind a real name with a certificate from an authority (the rig used
  one that signed itself and an IP address), the certificate files being read again when they
  change (tested against the listener with a test client, not with the autoscaler), the `Autoscaling` section being read from the configuration and the
  listener started by the application itself (the test built both by hand), a port that passes
  through a proxy, a group that grows by more than one machine at a time, a machine that is
  accepted for the autoscaler and never comes up (the autoscaler then asks for it to be given
  up; unit tests only), a machine named for removal while the cluster is being changed in
  another way, the autoscaler's own default timings, a certificate that has run out, two
  clusters' autoscalers at once, more than one copy of EntKube, and what happens to pods with
  local storage or a disruption budget on the machine that is taken out (the machine is
  removed the way the "Remove" button removes a worker; in the run nothing ran on it).
  The background timer was not exercised: the test ran the pass itself every fifteen seconds.
  The section on the Machines panel and its buttons were not looked at in a browser.
- Switching machines on and off, beyond the table in "What switching machines on and off
  showed": **a real server's controller.** Everything was run against `sushy-emulator` in
  front of virtual machines. iDRAC, iLO, XClarity, Supermicro's and OpenBMC differ in ways the
  standard allows and the emulator does not show: an order answered with "accepted, ask
  later" and a task, a machine that is "powering on" for a minute, a controller that locks an
  account or runs out of sessions when it is asked every five minutes, one that says no UUID
  or says it with the first groups backwards (unit tests only), one that names several
  systems of which only one is the server. What a real server starts from when it is switched
  on was not part of this: the rig's machines always started from the kernel with the line,
  and EntKube sets nothing about that. Not run against anything real or emulated, unit tests
  with pretended controllers only: a machine that is switched on and does not announce itself
  (ten minutes, switched off, set aside), the autoscaler giving up on such a machine, a
  machine that never announces itself after a wipe, a controller that does not answer when a
  machine is to be switched off (tried again every pass, for an hour), more than one machine
  switched on at a time, a hundred controllers, and a password with letters outside ASCII
  (sent the way the standard says; whether a given controller takes it is its own matter).
  Whether switching a machine off ten minutes after a wipe was asked for can catch a slow
  wipe half done was not tried. Two copies of EntKube both running the pass were not tried:
  each asks how the machine is before it orders, and a machine that is accepted already is not accepted again, but nothing
  claims a controller for one copy. The background timer was not exercised: the test ran the
  pass itself every fifteen seconds. The section on the Machines panel and its buttons were
  not looked at in a browser. Restoring a backup that holds controllers was not run; the
  backup's own test that every table is carried passes.

## Open decisions

- Should a machine that EntKube switches on also be told what to start from (the network, for
  one start), through its controller? Today that is the machine's own setting.
- May EntKube require a route to port 50000 on every machine, or is a tunnel opened from the
  machine's side needed from the start?
- Where do snapshots go by default on a site with no storage link: the management plane's own
  object store?
