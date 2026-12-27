// The suite's collection parallelism is HOST-ADAPTIVE: there is no compile-time MaxParallelThreads cap, so xunit
// runs test collections up to its default bound — Environment.ProcessorCount, the host's core count. The old hard
// cap (2, then 8 for #617) existed because unbounded parallelism exhausted the per-user inotify budget on the old
// ubuntu-dev host (fs.inotify.max_user_instances = 128, unrelated daemons holding ~60% of it): "inotify instances
// has been reached" inside ClientWebServer's ctor, and stores silently started without a watcher. The current fleet
// does not carry that constraint (github-runner-1 reports 65536 instances; the dev host 1024), so ProcessorCount
// parallelism is inotify-safe there, and it removes the manual step-0 host gate — the cap simply tracks the host.
//
// What makes a host-adaptive cap safe at any core count is the suite's load-tolerance, not a ceiling: the timing
// families, SessionSoak and the SSE-keepalive test assert outcomes under load-safe budgets (TimingBudget + the
// load floor measured by scripts/tests/load-verify.sh) rather than sampled wall-clock windows, so contention delays
// them instead of failing them. If a low-inotify host ever joins the fleet, bound it there via xunit.runner.json
// (maxParallelThreads) rather than reintroducing a compile-time ceiling for every host.
