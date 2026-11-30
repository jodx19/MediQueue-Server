using Xunit;

// Each test class starts its own application host, and the API's Program sets the
// static Serilog Log.Logger. Running classes in parallel makes hosts race on it
// ("The logger is already frozen"), so run the integration tests serially.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
