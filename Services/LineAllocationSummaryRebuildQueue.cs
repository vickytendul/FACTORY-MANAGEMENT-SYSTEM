namespace FactoryManagementSystem.Services;

// Runs the allocation-summary rebuild AFTER the write that triggered it
// has already answered its caller.
//
// Every layout write used to await RebuildAllBestEffortAsync inline, and
// that rebuild is six whole-collection Firestore reads across the entire
// factory - every Line, every active LayoutTransaction, the MAIN and
// OTHERS master counts, the CC numbers, and the masters behind the
// transactions. A Layout Master save of one line therefore recomputed
// all nineteen before the browser heard anything back, and often long
// enough for the connection to be dropped first: the save had committed,
// the summary had been rebuilt, and the screen still said "Failed to
// fetch" because no response ever arrived.
//
// The rebuild never belonged inside the request. It is best-effort by
// construction - its own callers' comments say the source write has
// ALREADY committed by the time it runs, and a failure leaves the
// summary stale until the next write repairs it - so holding a response
// open for it bought nothing and cost the thing the user was waiting on.
//
// What this does NOT change: the rebuild is still a full recompute and
// overwrite of the one aggregate document, never a partial patch, and
// RebuildAllAsync is still the only writer. See the design rule at the
// top of LineAllocationSummaryService.
public class LineAllocationSummaryRebuildQueue : BackgroundService
{
    private readonly LineAllocationSummaryService _summaries;
    private readonly ILogger<LineAllocationSummaryRebuildQueue> _log;

    // One slot, not a queue of jobs. Ten saves in a row need ONE rebuild
    // of the finished state, not ten of the states along the way: each
    // recomputes everything from the source collections, so the last one
    // would have written exactly what the first nine did. Signalling an
    // already-signalled semaphore is a no-op, which is precisely the
    // coalescing wanted - and it makes a burst of saves cheaper than it
    // is today rather than merely later.
    private readonly SemaphoreSlim _requested = new(0, 1);

    public LineAllocationSummaryRebuildQueue(
        LineAllocationSummaryService summaries,
        ILogger<LineAllocationSummaryRebuildQueue> log)
    {
        _summaries = summaries;
        _log = log;
    }

    /// Ask for a rebuild and return immediately. Never throws: a write
    /// path that has already committed must not fail because the summary
    /// could not be queued.
    public void Request()
    {
        try
        {
            _requested.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already asked for and not yet started. That pending rebuild
            // will read the state as it is when it runs, which includes
            // the write this call is about - so it already covers us.
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _requested.WaitAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            // Best-effort already swallows and logs its own failures; this
            // guard is for anything it cannot reach, because an escaping
            // exception here would take the whole background service down
            // and with it every rebuild after this one.
            try
            {
                await _summaries.RebuildAllBestEffortAsync();
            }
            catch (Exception ex)
            {
                _log.LogError(ex,
                    "Allocation summary rebuild threw outside its own handler; "
                    + "the summary is stale until the next write repairs it");
            }
        }
    }
}
