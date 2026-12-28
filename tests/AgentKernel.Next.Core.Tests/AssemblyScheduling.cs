// Long-running process, clock and SQLite integration fixtures share machine resources.
// Only collection scheduling is serialized. Contention inside each test is preserved.
[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]
