using Xunit;

// The suite is heavy on FileSystemWatchers (RoutingSettings and every
// DesktopApp/web-server fixture, plus ASP.NET's own config watchers), and this sandbox shares the kernel's
// per-USER inotify-instance budget (fs.inotify.max_user_instances = 128, not raisable without root) with
// unrelated platform daemons that permanently hold ~60% of it. Unbounded collection parallelism stacks dozens
// of live watchers and exhausts the budget mid-run — unrelated fixtures then die with "inotify instances has
// been reached" inside ClientWebServer's ctor, and stores silently start without a watcher (hot-reload tests
// then time out). 2-way kept the live-watcher peak small at a small wall-clock cost.
//
// Spec #617 step 5 raises the cap 2 → 8 (the step-0 target) now that the timing families are load-deterministic
// and the engine-session chain is split, so the wall clock is no longer wait-bound at 2 threads. The raise is
// GATED on the step-0 host verification — on each github-runner-*: `cat /proc/sys/fs/inotify/max_user_instances`
// and `nproc`, with the step-0 decision rule (budget ≥ 8× peak watcher need and cores ≥ 8 → 8; else raise the
// host sysctl or shrink the fixture watcher count; else cap 4). That verification needs the fleet hosts and was
// NOT performed by the implement run — confirm it on the fleet before this branch's first CI run, and apply the
// decision rule's fallbacks if the hosts bind.
[assembly: CollectionBehavior(MaxParallelThreads = 8)]
