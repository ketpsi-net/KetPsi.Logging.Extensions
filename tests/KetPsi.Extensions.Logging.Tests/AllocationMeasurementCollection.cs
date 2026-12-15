/// <summary>
/// Tests that assert "no allocations" with <c>GC.GetAllocatedBytesForCurrentThread</c> run in this collection, alone
/// and after every other test. Running in parallel made them flaky: other tests' garbage collections trim the
/// ArrayPool's per-thread caches (so the next Rent allocates), and in-process EventListeners enabled by other tests
/// run their callbacks synchronously on the thread that writes the event.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AllocationMeasurementCollection
{
    public const string Name = "Allocation measurements";
}
