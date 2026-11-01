using Xunit;

// The suite is heavy on FileSystemWatchers (AccessRuleStore, RoutingSettings, PortForwardStore and every
// DesktopApp/web-server fixture, plus ASP.NET's own config watchers), and this sandbox shares the kernel's
// per-USER inotify-instance budget (fs.inotify.max_user_instances = 128, not raisable without root) with
// unrelated platform daemons that permanently hold ~60% of it. Unbounded collection parallelism stacks dozens
// of live watchers and exhausts the budget mid-run — unrelated fixtures then die with "inotify instances has
// been reached" inside ClientWebServer's ctor, and stores silently start without a watcher (hot-reload tests
// then time out). 2-way keeps the live-watcher peak small at a small wall-clock cost.
[assembly: CollectionBehavior(MaxParallelThreads = 2)]
