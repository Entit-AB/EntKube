namespace EntKube.Web.Services;

/// <summary>
/// The alert rules EntKube adds to every kube-prometheus-stack it installs.
///
/// <para><b>Why these exist.</b> On 2026-11-30 two scale-from-zero Deployments sat at zero pods for
/// six hours. KEDA had asked for replicas; the deployment controller, fresh from a
/// controller-manager failover, never acted. The stack's own rollout alert
/// (<c>KubeDeploymentRolloutStuck</c>) did not fire, queues filled with no consumers, and nobody
/// was told. Each rule below is one of the signals that were there to be read that morning.</para>
///
/// <para><b>How they are delivered.</b> As one entry, <see cref="MapKey"/>, in the chart's
/// <c>additionalPrometheusRulesMap</c>. The chart turns it into a PrometheusRule with the right
/// labels for its own Prometheus, so nothing here has to guess a selector. That one entry is
/// EntKube's and is rewritten from this text on every apply; an operator's own rules belong in
/// other entries of the same map, which are never touched.</para>
/// </summary>
public static class PlatformAlertRules
{
    /// <summary>The name of EntKube's entry in <c>additionalPrometheusRulesMap</c>.</summary>
    public const string MapKey = "entkube-platform";

    /// <summary>
    /// The rules, as kube-prometheus-stack Helm values. Appended to the catalog's defaults for the
    /// stack, so a new install and <see cref="YamlFormMerger.EnsurePlatformAlertRules"/> read the
    /// same text.
    /// </summary>
    public const string HelmValues = """

        # ── EntKube platform alerts ──
        # Written by EntKube and replaced on every apply. Put rules of your own in another entry
        # of this map; only "entkube-platform" is managed.
        additionalPrometheusRulesMap:
          entkube-platform:
            groups:
              - name: entkube-deployments
                rules:
                  # The controller's record of what it last looked at is older than the
                  # Deployment itself. This is the incident, exactly.
                  - alert: DeploymentGenerationMismatch
                    expr: kube_deployment_metadata_generation != kube_deployment_status_observed_generation
                    for: 5m
                    labels:
                      severity: critical
                    annotations:
                      summary: "Deployment {{ $labels.namespace }}/{{ $labels.deployment }} has a change the deployment controller has not acted on"
                      description: "The deployment controller has not observed the latest change to this Deployment for 5 minutes. This is usually the kube-controller-manager, not the workload. The self-heal watchdog restarts watched Deployments automatically; if this is still firing, check the controller-manager and run: kubectl rollout restart deployment/{{ $labels.deployment }} -n {{ $labels.namespace }}"

                  # Replicas are wanted and none is available. Scale-to-zero is not this: there
                  # spec.replicas is 0 and the alert stays quiet.
                  - alert: DeploymentReplicasUnavailable
                    expr: kube_deployment_spec_replicas > 0 and kube_deployment_status_replicas_available == 0
                    for: 5m
                    labels:
                      severity: critical
                    annotations:
                      summary: "Deployment {{ $labels.namespace }}/{{ $labels.deployment }} wants replicas and has none available"
                      description: "{{ $value }} replica(s) have been wanted for 5 minutes and none is available. Check the pods first (kubectl get pods -n {{ $labels.namespace }}); if there are none at all, the deployment controller is not acting and a restart usually clears it: kubectl rollout restart deployment/{{ $labels.deployment }} -n {{ $labels.namespace }}"

              - name: entkube-selfheal
                rules:
                  # Not a page: the watchdog already fixed it. This is how we find out that it
                  # had to, which is the early sign of an unhealthy control plane.
                  - alert: SelfHealRestart
                    expr: increase(entkube_selfheal_restarts_total[10m]) > 0
                    labels:
                      severity: warning
                    annotations:
                      summary: "The self-heal watchdog restarted {{ $labels.namespace }}/{{ $labels.deployment }}"
                      description: "The deployment controller had stopped acting on this Deployment for more than 3 minutes, and the EntKube self-heal watchdog restarted it. No action is needed if it recovered; look at the kube-controller-manager if this keeps happening."

                  # The incident began with a controller-manager failover. The watchdog reads
                  # the leader lease; on a cluster where the lease cannot be seen the metric is
                  # absent and this never fires.
                  - alert: ControllerManagerLeaderFlapping
                    expr: (max_over_time(entkube_selfheal_controller_manager_leader_transitions[15m]) - min_over_time(entkube_selfheal_controller_manager_leader_transitions[15m])) > 3
                    labels:
                      severity: warning
                    annotations:
                      summary: "The kube-controller-manager changed leader {{ $value }} times in 15 minutes"
                      description: "Leadership of the kube-controller-manager is changing hands repeatedly. Controllers restart their work after every change, and Deployments, scaling and garbage collection can stall in between."

              - name: entkube-queues
                rules:
                  # Work is waiting and nothing is taking it. Needs the broker's per-queue
                  # metrics, which EntKube's RabbitMQ monitor scrapes from /metrics/detailed.
                  - alert: RabbitMQQueueNoConsumers
                    expr: |-
                      max by (namespace, vhost, queue) (rabbitmq_detailed_queue_messages_ready{vhost="/flow", queue=~"activity\\..*"}) > 0
                      and
                      max by (namespace, vhost, queue) (rabbitmq_detailed_queue_consumers{vhost="/flow", queue=~"activity\\..*"}) == 0
                    for: 5m
                    labels:
                      severity: critical
                    annotations:
                      summary: "Queue {{ $labels.queue }} in vhost {{ $labels.vhost }} has messages and no consumers"
                      description: "{{ $value }} message(s) have been ready on this queue for 5 minutes with nothing consuming them. The worker that reads it is most likely scaled to zero and failing to start: check its Deployment and KEDA ScaledObject. (The broker is in namespace {{ $labels.namespace }}.)"
        """;
}
