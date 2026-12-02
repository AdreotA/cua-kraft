// Config is static: test classes of different features must not access it in parallel.
[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]
