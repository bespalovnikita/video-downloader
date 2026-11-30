using System.IO;
using VideoDownloader.Native;

internal static class QueueSessionControllerTests
{
    internal static async Task RunAsync()
    {
        QueueStartPlanTests.Run();
        string root=Path.Combine(Path.GetTempPath(),"vd-queue-session-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var data=new AppPersistence(Path.Combine(root,"profile"));
        var options=new DownloadOptions{Output=Path.Combine(root,"output"),Threads="1",Archive=true};
        var owner=new QueueSessionController();
        await using var first=new DownloadCoordinator("must-not-launch",data,options,_=>{},_=>{});
        await using var replacement=new DownloadCoordinator("must-not-launch",data,
            new DownloadOptions{Output=Path.Combine(root,"replacement")},_=>{},_=>{});
        try
        {
            await TestElapsedClock(root);
            TestPortablePersistenceBounds(root,options);
            TestOrdinaryPersistenceBounds(root,options);
            TestExpandedRecovery(root);
            var old=new DownloadItem{Url="https://queue-owner.invalid/old",Status="Completed"};
            var current=new DownloadItem{Url="https://queue-owner.invalid/Video"};
            var differentCase=new DownloadItem{Url="https://queue-owner.invalid/video"};
            Require(owner.TryAdd(old) && owner.TryAdd(current) && owner.TryAdd(differentCase) &&
                !owner.TryAdd(new DownloadItem{Url=current.Url}),"Queue admission must preserve exact URL identity and reject its duplicate");
            Require(owner.Move(differentCase,1) && owner.Reindex()==3 && differentCase.Order==2,
                "Idle queue moves must preserve a contiguous persisted order");
            owner.Begin(first,options,[current]);
            Require(ReferenceEquals(owner.Options,options) && options.OutputDirectory!=options.Output &&
                owner.StartedAt.HasValue && first.Outstanding==1 && owner.CurrentRows().SequenceEqual(new[]{current}),
                "Beginning a session must retain pinned options and exclude previous successes and deferred queue rows");
            Require(!owner.Move(differentCase,0),"An active coordinator must block queue reordering");
            current.Status="Running";current.Speed="1 MiB/s";current.Progress=50;current.TransferredBytes=123;
            var metrics=owner.ReadMetrics();
            Require(metrics.Active==1 && metrics.Left==1 && metrics.Successful==0 && metrics.Total==1 &&
                metrics.Speed==1024*1024 && metrics.Transferred==123 && metrics.Progress==50 && metrics.ActiveChanged,
                "Current-session metrics must come from its actual rows and count transferred bytes once");
            Require(!owner.ReadMetrics().ActiveChanged,"Unchanged worker counts must not request another grid refresh");
            Require(!owner.RecordRowChanged(current) && owner.Downloads.SequenceEqual(new[]{current}),
                "A running notification must expose one download row without reporting a final transition");
            current.Status="Failed";
            Require(owner.RecordRowChanged(current) && !owner.RecordRowChanged(current),
                "A repeated final callback must checkpoint and warn only once");
            current.CleanupError="Locked file";
            Require(owner.RecordRowChanged(current),"A changed cleanup failure must remain visible as a new final transition");

            var deferred=new DownloadItem{Url="https://queue-owner.invalid/deferred"};
            owner.AttachCoordinator(replacement);
            Require(!owner.TryJoinActive(first,deferred) && deferred.DeferredToNextStart && replacement.Outstanding==0,
                "An accepted URL after a modal session replacement must remain for the next Start");
            owner.End(first);
            Require(ReferenceEquals(owner.Coordinator,replacement),"Completion of the previous coordinator must not clear its replacement");
            owner.AttachCoordinator(first);
            var live=new DownloadItem{Url="https://queue-owner.invalid/live"};
            Require(owner.TryAdd(live) && owner.TryJoinActive(first,live) && first.Outstanding==2 &&
                owner.CurrentRows().Contains(live),"Live acceptance must enter the expected coordinator and its statistics subset together");
            owner.Pause();Require(owner.ReadMetrics().Paused,"Pause state must be read from the owned coordinator");
            owner.Pause();Require(!owner.ReadMetrics().Paused,"Resume must target the same owned coordinator");
            owner.Forget(current);
            Require(!owner.Queue.Contains(current) && !owner.Downloads.Contains(current) && !owner.Urls.Contains(current.Url),
                "Forgetting an acknowledged row must remove it from both views and session counts");
            Require(!owner.RecordRowChanged(current) && !owner.Downloads.Contains(current),
                "A late callback must never recreate a forgotten row");
            owner.RecordRowChanged(live);
            owner.RejectQueueEntry(live);
            Require(!owner.Queue.Contains(live) && owner.Downloads.Contains(live),
                "Duplicate-dialog rejection must preserve the separate download view");
            owner.Stop();
            var task=first.RunAsync();owner.TrackTask(task);await task;
            Require(owner.Stopping && ReferenceEquals(owner.RunningTask,task),"Stop must retain its final worker task for orderly window shutdown");
            owner.End(first);
            Require(owner.Coordinator==null && owner.CurrentRows().Length==0 && !File.Exists(data.HistoryPath),
                "Ending this session must retain its queue subset without counting old successes or recording cancelled downloads");
            Console.WriteLine("PASS: queue/session owner exact identity, live admission, metrics, final dedup, pause and cancelled shutdown");
        }
        finally
        {
            first.Stop();replacement.Stop();
            await first.RunAsync();await replacement.RunAsync();
            Directory.Delete(root,true);
        }
    }

    private static async Task TestElapsedClock(string root)
    {
        var time=new SessionTestTimeProvider();
        var owner=new QueueSessionController(time);
        var data=new AppPersistence(Path.Combine(root,"clock-profile"));
        var options=new DownloadOptions{Output=Path.Combine(root,"clock-output"),Threads="1"};
        await using var first=new DownloadCoordinator("must-not-launch",data,options,_=>{},_=>{});
        await using var second=new DownloadCoordinator("must-not-launch",data,options,_=>{},_=>{});
        var firstRow=new DownloadItem{Url="https://queue-owner.invalid/clock-first"};
        var pending=new DownloadItem{Url="https://queue-owner.invalid/clock-pending"};
        owner.TryAdd(firstRow);owner.TryAdd(pending);
        time.Advance(TimeSpan.FromHours(2));
        Require(owner.Elapsed==TimeSpan.Zero,"Idle metadata and queued URLs must not start a session clock");
        owner.Begin(first,options,[firstRow,pending]);
        time.Advance(TimeSpan.FromSeconds(4));
        firstRow.Status="Completed";pending.Status="Running";
        Require(owner.Elapsed==TimeSpan.FromSeconds(4) && owner.ReadMetrics().Running,
            "One completed row must not stop time while other session work remains");
        owner.Pause();time.Advance(TimeSpan.FromSeconds(3));owner.Pause();
        Require(owner.Elapsed==TimeSpan.FromSeconds(7),"A session keeps its existing elapsed-time semantics across pause/resume");
        first.Stop();await first.RunAsync();owner.End(first);
        var frozen=owner.Elapsed;
        time.Advance(TimeSpan.FromDays(1));
        Require(owner.Elapsed==frozen && frozen==TimeSpan.FromSeconds(7),
            "After workers and cancelled cleanup finish, idle time must never change the completed duration");
        owner.Begin(second,options,[]);
        Require(owner.Elapsed==TimeSpan.Zero,"A new Start/Retry must reset the elapsed clock");
        time.Advance(TimeSpan.FromSeconds(2));owner.End(first);time.Advance(TimeSpan.FromSeconds(1));
        Require(owner.Elapsed==TimeSpan.FromSeconds(3),"A stale previous session must not freeze its replacement's clock");
        second.Stop();await second.RunAsync();owner.End(second);
        time.Advance(TimeSpan.FromHours(1));
        Require(owner.Elapsed==TimeSpan.FromSeconds(3),"The replacement freezes only when its own workers finish");
        Console.WriteLine("PASS: deterministic session clock idle/start, multiple rows, pause, cancellation, frozen finish and replacement reset");
    }

    private sealed class SessionTestTimeProvider:TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
        public override long GetTimestamp()=>_ticks;
        public override DateTimeOffset GetUtcNow()=>new DateTimeOffset(2026,10,30,0,0,0,TimeSpan.Zero).AddTicks(_ticks);
        internal void Advance(TimeSpan elapsed)=>_ticks+=elapsed.Ticks;
    }

    private static void TestPortablePersistenceBounds(string root,DownloadOptions options)
    {
        var data=new AppPersistence(Path.Combine(root,"portable-bounds"));
        var owner=new QueueSessionController();
        var existing=new DownloadItem{Url="https://queue-owner.invalid/existing",Status="Completed",Progress=100,Order=1};
        owner.TryAdd(existing);
        data.Save(owner.Queue,options);
        byte[] previous=File.ReadAllBytes(data.SessionPath);
        // Cyrillic is valid in a compact portable packet, but session JSON
        // escapes each character and can exceed the persisted 16 MiB limit.
        string title=new('Ж',3_000_000);
        var packet=PortableQueueCodec.Encode([new PortableQueueEntry(existing.Url,"Новое название"),new PortableQueueEntry("https://queue-owner.invalid/too-large",title)]);
        var entries=PortableQueueCodec.Decode(packet);
        Refuses(()=>owner.ImportPortable(entries,options),"A valid transfer must be rejected before exceeding the complete persisted checkpoint byte limit");
        Require(owner.Queue.Count==1 && ReferenceEquals(owner.Queue[0],existing) && existing.Title=="" &&
            existing.Status=="Completed" && existing.Progress==100 && File.ReadAllBytes(data.SessionPath).SequenceEqual(previous),
            "A rejected portable import must not partially enrich titles, append rows or overwrite the prior checkpoint");
        Refuses(()=>data.Save([new DownloadItem{Url="https://queue-owner.invalid/too-large",Title=title}],options),
            "Save must not overwrite a recoverable checkpoint with a snapshot Restore would reject");
        Refuses(()=>data.Save(Enumerable.Repeat(existing,AppPersistence.MaxQueueItems+1).ToArray(),options),
            "The saved queue count limit applies before serialization");
        Require(File.ReadAllBytes(data.SessionPath).SequenceEqual(previous) && data.Restore()!.Queue.Count==1,
            "Rejected byte and count boundaries leave the existing session readable and unchanged");
        Console.WriteLine("PASS: portable queue preflight bounds the full checkpoint before any title, queue or disk mutation");
    }

    private static void TestOrdinaryPersistenceBounds(string root,DownloadOptions options)
    {
        var data=new AppPersistence(Path.Combine(root,"ordinary-bounds"));
        var owner=new QueueSessionController();owner.SetOptions(options);
        string media=Path.Combine(root,"publication-sentinel.mp4");File.WriteAllText(media,"owned media");
        var existing=new DownloadItem{Url="https://capacity.invalid/Video?x=%2f",Status="Completed",State="Done",Progress=100,
            Order=7,Path=media,OwnedPaths=[media],OutputRoot=root,AttemptFinished=true,
            Selection=new DownloadSelection("https://capacity.invalid/Video?x=%2f",new DownloadSection(1,2))};
        owner.TryAdd(existing);existing.Order=7;
        data.Save(owner.Queue,options);data.AppendSuccess(existing.Url);
        byte[] previous=File.ReadAllBytes(data.SessionPath),history=File.ReadAllBytes(data.HistoryPath);
        int notifications=0;owner.Queue.CollectionChanged+=(_,_)=>notifications++;
        var batch=Enumerable.Range(0,35_000).Select(index=>new DownloadItem{Url=$"https://capacity.invalid/{index:D6}"}).ToArray();
        Refuses(()=>owner.AddBatch(batch,options),"A short-ASCII ordinary batch must fail before adding an unsavable queue");
        Require(owner.Queue.Count==1 && ReferenceEquals(owner.Queue[0],existing) && existing.Order==7 && notifications==0 &&
            existing.Status=="Completed" && existing.Selection!.Section!.StartSeconds==1 && existing.OwnedPaths.SequenceEqual(new[]{media}) &&
            File.ReadAllText(media)=="owned media" && File.ReadAllBytes(data.SessionPath).SequenceEqual(previous) &&
            File.ReadAllBytes(data.HistoryPath).SequenceEqual(history),
            "Rejected ordinary batch must preserve live order, selection, ownership, history, checkpoint bytes and every collection notification");

        string title=new('Ж',3_000_000);
        Refuses(()=>owner.TryAdd(new DownloadItem{Url="https://capacity.invalid/unicode",Title=title}),
            "A single Add must guard escaped UTF-8 title bytes too");
        var oversizedOptions=options.Snapshot();oversizedOptions.FilenameTemplate=title;
        Refuses(()=>owner.AddBatch([new DownloadItem{Url="https://capacity.invalid/options"}],oversizedOptions),
            "Prospective admission must include the supplied current UI options");
        Refuses(()=>owner.AddBatch([],options,new Dictionary<DownloadItem,string>{{existing,title}}),
            "Title enrichment must be rejected without changing a known live row");
        Require(existing.Title=="" && existing.Order==7 && notifications==0 && owner.Queue.Count==1 &&
            File.ReadAllBytes(data.SessionPath).SequenceEqual(previous),"All byte failures must remain atomic");

        // This is deliberately one batch: no full serialization per URL. It
        // verifies the real large-input path and its final persisted ordering.
        var clock=System.Diagnostics.Stopwatch.StartNew();
        var accepted=owner.AddBatch(batch.Take(20_000),options);clock.Stop();
        Require(accepted.Count==20_000 && owner.Queue.Count==20_001 && owner.Queue[0].Order==1 && owner.Queue[^1].Order==20_001,
            "A savable large ordinary batch commits once after checking its final contiguous Order");
        var exact=owner.AddBatch([new DownloadItem{Url=existing.Url},new DownloadItem{Url="https://capacity.invalid/video?x=%2F"}],options);
        Require(exact.Count==1 && exact[0].Url=="https://capacity.invalid/video?x=%2F",
            "Batch admission must deduplicate exact URLs and preserve case/percent spelling");
        data.Save(owner.Queue,options);
        Require(data.Restore()!.Queue.Count==20_002 && File.ReadAllBytes(data.HistoryPath).SequenceEqual(history),
            "Accepted ordinary batch must remain restorable without changing successful history");
        Console.WriteLine($"PASS: ordinary batch and single Add preflight complete UTF-8 persistence bytes before any queue, title, order or disk mutation; 20000-row batch {clock.Elapsed.TotalMilliseconds:F1} ms (one run, no WPF)");
    }

    private static void TestExpandedRecovery(string root)
    {
        foreach(bool legacy in new[]{false,true})
        {
            var fixture=QueueCapacityRecoveryFixture.Create(Path.Combine(root,"expanded-"+legacy),legacy);
            var data=fixture.Storage;
            Require(fixture.Checkpoint.Length==AppPersistence.MaxCheckpointBytes-128,"The old-format fixture is a valid input within 128 bytes of the reader limit");
            var recovered=data.Restore()!;
            var owner=new QueueSessionController();owner.RestoreValidated(recovered.Queue);
            Require(owner.Queue.SequenceEqual(recovered.Queue) && owner.Queue.Any(row=>row.Url==fixture.PaddedUrl &&
                row.Status=="Queued" && row.OutputRoot==Path.GetFullPath(recovered.Settings.Output) && row.AttemptFinished),
                "Validated old rows remain visible with recovered output roots and attempts even when their expanded writer snapshot does not fit");
            Refuses(()=>AppPersistence.ValidateCanSave(owner.Queue,recovered.Settings),"The near-cap old input must expand beyond the current writer budget");
            Refuses(()=>data.Save(owner.Queue,recovered.Settings),"An expanded recovery cannot overwrite its original durable checkpoint");
            Require(File.ReadAllBytes(data.SessionPath).SequenceEqual(fixture.Checkpoint),"Recovery admission preserves every original checkpoint byte");
            if(legacy)
            {
                var cleanup=owner.Queue.Single(row=>row.Url=="https://legacy.example/cleanup-event");
                Require(cleanup.PendingRemoval && cleanup.AttemptFinished && cleanup.CleanupError=="Locked file from Result" &&
                    cleanup.OutputRoot==fixture.OriginalOutput && cleanup.OwnedPaths.SequenceEqual(new[]{fixture.EventMedia}) &&
                    cleanup.CleanupPaths.SequenceEqual(new[]{fixture.EventMedia}),"Legacy Result ownership and cleanup remain accessible after over-cap recovery");
                var unowned=owner.Queue.Single(row=>row.Url=="https://legacy.example/unowned-result");
                bool refused=false;
                try{DownloadCleanup.Retry(unowned);}catch(IOException){refused=true;}
                Require(refused && File.Exists(fixture.UnownedMedia),"A legacy Path alone must not gain ownership during recovery");
                DownloadCleanup.Retry(cleanup);owner.Forget(cleanup);
                Require(!File.Exists(fixture.EventMedia) && File.Exists(fixture.SavedMedia) && File.Exists(fixture.FinishedMedia) &&
                    File.ReadAllBytes(data.SessionPath).SequenceEqual(fixture.Checkpoint) && File.ReadAllBytes(fixture.EventsPath).SequenceEqual(fixture.Events),
                    "Explicit cleanup removes only proven owned files and keeps the oversized original checkpoint and legacy events");
            }
            owner.Forget(owner.Queue.Single(row=>row.Url==fixture.PaddedUrl));
            data.Save(owner.Queue,recovered.Settings);
            Require(data.Restore()!.Queue.Count==owner.Queue.Count && File.Exists(fixture.UnownedMedia) && !File.Exists(data.HistoryPath),
                "Explicit reduction makes the remaining recovered snapshot durable without adding history or touching unowned media");
        }
        Console.WriteLine("PASS: near-cap old queued/legacy Result recovery retains expanded rows, ownership and cleanup before explicit reduction/save");
    }

    private static void Refuses(Action action,string error)
    {
        try{action();}
        catch(InvalidDataException){return;}
        throw new InvalidOperationException(error);
    }

    private static void Require(bool condition,string error)
    {
        if(!condition)throw new InvalidOperationException("Queue/session controller test failed: "+error);
    }
}
