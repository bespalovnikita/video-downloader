namespace VideoDownloader.Native;

// A confirmation grants permission for the captured rows and settings only.
internal sealed class QueueStartPlan
{
    private sealed record RowSnapshot(string Url,DownloadSelection? Selection,DownloadResumeState? ResumeState,
        string Status,string StageDir,string RunDir,bool RequeueRequested)
    {
        internal static RowSnapshot Capture(DownloadItem row)=>new(row.Url,row.Selection,row.ResumeState,
            row.Status,row.StageDir,row.RunDir,row.RequeueRequested);
    }

    private readonly Dictionary<DownloadItem,RowSnapshot> _requested;
    internal List<DownloadItem> Pending { get; }

    internal QueueStartPlan(IEnumerable<DownloadItem> queue,IEnumerable<DownloadItem>? custom)
    {
        Pending=(custom??queue.Where(IsOrdinaryStartCandidate)).Where(row=>row.CanResume).Distinct().ToList();
        _requested=Pending.ToDictionary(row=>row,RowSnapshot.Capture);
    }

    internal static bool IsOrdinaryStartCandidate(DownloadItem row)=>
        row.Status is not ("Completed" or "Skipped") || row.RequeueRequested;

    internal bool IsCurrent(IReadOnlyCollection<DownloadItem> queue,IEnumerable<DownloadItem> rows)=>
        rows.All(row=>queue.Contains(row) && row.CanResume &&
            _requested.TryGetValue(row,out var original) && original==RowSnapshot.Capture(row));
}
