using VideoDownloader.Native;

internal static class QueueStartPlanTests
{
    internal static void Run()
    {
        var queued=new DownloadItem{Url="https://example.test/Video"};
        var skipped=new DownloadItem{Url="https://example.test/skipped",Status="Skipped"};
        var completed=new DownloadItem{Url="https://example.test/complete",Status="Completed"};
        var cleanup=new DownloadItem{Url="https://example.test/cleanup",PendingRemoval=true};
        var queue=new List<DownloadItem>{queued,skipped,completed,cleanup};

        var ordinary=new QueueStartPlan(queue,custom:null);
        Require(ordinary.Pending.SequenceEqual(new[]{queued}),"Ordinary Start must skip completed, skipped and cleanup rows.");
        var explicitRetry=new QueueStartPlan(queue,[completed,queued,completed,cleanup]);
        Require(explicitRetry.Pending.SequenceEqual(new[]{completed,queued}),"Explicit Retry must preserve order and admit each eligible row once.");
        completed.RequeueRequested=true;
        Require(new QueueStartPlan(queue,custom:null).Pending.SequenceEqual(new[]{queued,completed}),
            "A previously approved retry must be selectable from ordinary Start.");
        Require(!explicitRetry.IsCurrent(queue,[completed]),"A change to retry intent invalidates the captured consent.");

        queue.Add(new DownloadItem{Url=queued.Url});
        Require(ordinary.IsCurrent(queue,[queued]) && !ordinary.IsCurrent(queue,[queue[^1]]),
            "A late row must never borrow an approval, even with the same URL.");
        queued.Url="https://example.test/video";
        Require(!ordinary.IsCurrent(queue,[queued]),"A case change in the URL is a different task.");
        queued.Url="https://example.test/Video";
        queued.Status="Failed";
        Require(!ordinary.IsCurrent(queue,[queued]),"A state change invalidates the captured plan.");
        queued.Status="Queued";
        queued.StageDir="added-stage";
        Require(!ordinary.IsCurrent(queue,[queued]),"New stage ownership cannot borrow an old approval.");
        queued.StageDir="";
        queue.Remove(queued);
        Require(!ordinary.IsCurrent(queue,[queued]),"A removed row is never current.");
        Console.WriteLine("PASS: captured Start/Retry plan selects eligible rows and rechecks identity, state and ownership");
    }

    private static void Require(bool condition,string message)
    {
        if(!condition)throw new InvalidOperationException(message);
    }
}
