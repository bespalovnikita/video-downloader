using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;

namespace VideoDownloader.Native;

// The UI dispatcher owns this state. The download coordinator still owns
// workers, publication and cancellation; this controller owns their queue view.
internal sealed class QueueSessionController
{
    private readonly HashSet<string> _urls=new(StringComparer.Ordinal);
    private readonly Dictionary<string,string> _finalStates=new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;
    private int _lastActive;
    private long _startedTimestamp;
    private TimeSpan _elapsedAtStop;
    private bool _clockRunning;

    internal QueueSessionController(TimeProvider? timeProvider=null)=>_timeProvider=timeProvider??TimeProvider.System;

    internal ObservableCollection<DownloadItem> Queue { get; }=new();
    internal ObservableCollection<DownloadItem> Downloads { get; }=new();
    internal DownloadCoordinator? Coordinator { get; private set; }
    internal Task? RunningTask { get; private set; }
    internal DownloadOptions Options { get; private set; }=new();
    internal DateTime? StartedAt { get; private set; }
    internal TimeSpan Elapsed=>_elapsedAtStop+(_clockRunning
        ? _timeProvider.GetElapsedTime(_startedTimestamp) : TimeSpan.Zero);
    internal bool Stopping { get; private set; }
    internal long StopVersion { get; private set; }
    internal IReadOnlyCollection<string> Urls=>_urls;

    internal bool HasStartableRows=>Queue.Any(row=>QueueStartPlan.IsOrdinaryStartCandidate(row) && row.CanResume);
    internal bool HasFailedRows=>Queue.Any(row=>row.Status=="Failed");
    internal DownloadItem[] FailedRows()=>Queue.Where(row=>row.Status=="Failed").ToArray();
    internal QueueStartPlan PlanStart(IEnumerable<DownloadItem>? custom)=>new(Queue,custom);

    internal void RequireCurrentStart(QueueStartPlan plan,IEnumerable<DownloadItem> rows)
    {
        if(Coordinator?.IsRunning==true || !plan.IsCurrent(Queue,rows))
            throw new InvalidOperationException("Состав очереди или параметры задания изменились. Повторите Start.");
    }

    internal static void ValidateStartTools(string ytDlp,DownloadOptions options,IReadOnlyList<DownloadItem> rows)
    {
        AudioTrackSelection.Validate(options);
        foreach(var row in rows)row.Selection?.Validate(row.Url,row.ResumeState?.Plan.ToOptions()??options);
        DependencyCenter.ValidateDownloadTools(ytDlp);
        if(!string.IsNullOrWhiteSpace(options.Cookies) && !File.Exists(options.Cookies))
            throw new FileNotFoundException("Cookie file is missing.",options.Cookies);
        if(string.IsNullOrWhiteSpace(options.Output))throw new ArgumentException("Choose an output directory.");
        OwnedFiles.ValidateTemplate(options.FilenameTemplate);
    }

    internal static Task ValidateRetainedRowsAsync(IReadOnlyList<DownloadItem> rows)=>Task.Run(()=>
    {
        foreach(var row in rows.Where(row=>row.ResumeState is not null))DownloadResumeStore.ValidateForContinuation(row);
    });

    internal static IReadOnlyDictionary<DownloadItem,string> ResolveOutputRoots(DownloadOptions options,IReadOnlyList<DownloadItem> rows)
    {
        OwnedFiles.NoReparseAncestors(Path.Combine(options.OutputDirectory,"__validation__"));
        return rows.ToDictionary(row=>row,row=>
        {
            string output=row.ResumeState?.Plan.OutputRoot??SubscriptionNames.ResolveOutputDirectory(options.OutputDirectory,row.SubscriptionName);
            OwnedFiles.NoReparseAncestors(Path.Combine(output,"__validation__"));
            return output;
        });
    }

    internal void PrepareToRun(DownloadOptions options,IReadOnlyList<DownloadItem> rows,
        IReadOnlyDictionary<DownloadItem,string> outputRoots,bool serverOnly,Action checkpoint)
    {
        Directory.CreateDirectory(options.OutputDirectory);
        SetOptions(options);
        // Clear old owned stages before resetting any row or result ownership.
        foreach(var row in rows.Where(row=>row.StageDir.Length>0 && row.ResumeState is null))
        {
            try { OwnedFiles.DeleteStage(row.StageDir,row.RunDir);row.StageDir=""; }
            catch(Exception e) {DownloadCleanup.Failed(row,e.Message);checkpoint();throw;}
        }
        if(serverOnly)options.ServerOnlyRows=rows.ToHashSet();
        string? serverKey=serverOnly?RemoteDownloadJournal.ConnectionKey(options.RemoteConnection!):null;
        foreach(var row in rows)
        {
            row.ServerDownloadConnectionKey=serverKey;
            row.RequeueRequested=false;
            if(row.ResumeState is not null)
            {
                row.Status="Queued";row.State="Queued";row.RawError="";row.Speed="";row.ETA="";
                row.AttemptFinished=false;row.DeferredToNextStart=false;
                continue;
            }
            row.Status="Queued";row.State="Queued";row.RawError="";row.Progress=0;
            row.Speed="";row.Downloaded="";row.ETA="";row.TransferredBytes=0;
            // A retry starts new ownership while earlier results stay on disk.
            row.Path="";row.OwnedPaths.Clear();row.CleanupPaths.Clear();
            row.OutputRoot=outputRoots[row];row.RunDir="";
            row.AttemptFinished=false;row.DeferredToNextStart=false;
        }
    }

    internal async Task RunPreparedAsync(DownloadCoordinator coordinator,DownloadOptions options,IReadOnlyList<DownloadItem> rows,
        Action refresh,Action<string> log,Action<QueueSessionResult> finished)
    {
        Begin(coordinator,options,rows);
        refresh();
        log($"Started {rows.Count} URL(s), parallel={options.Parallel}, quality={options.Quality}.");
        var running=coordinator.RunAsync();
        TrackTask(running);
        try { await running; }
        finally
        {
            await coordinator.DisposeAsync();
            End(coordinator);
            refresh();
            var results=CurrentRows();
            int completed=results.Count(row=>row.Status=="Completed");
            int failed=results.Count(row=>row.Status=="Failed");
            log($"Session complete: {completed} OK, {failed} failed.");
            if(!Stopping)finished(new(completed,results.Length-completed-failed,failed));
        }
    }

    internal readonly record struct QueueSessionResult(int Completed,int Remaining,int Failed);

    internal void SetOptions(DownloadOptions options)=>Options=options;
    internal void AttachCoordinator(DownloadCoordinator? coordinator)=>Coordinator=coordinator;
    internal void TrackTask(Task task)=>RunningTask=task;
    internal void SetPresentation(DateTime? startedAt,IEnumerable<string> urls)
    {
        StartedAt=startedAt;
        _elapsedAtStop=startedAt.HasValue
            ? TimeSpan.FromTicks(Math.Max(0,(_timeProvider.GetLocalNow().DateTime-startedAt.Value).Ticks)) : TimeSpan.Zero;
        _startedTimestamp=_timeProvider.GetTimestamp();
        _clockRunning=startedAt.HasValue && Coordinator?.IsRunning==true;
        ReplaceUrls(urls);
    }
    internal void ReplaceUrls(IEnumerable<string> urls)
    {
        var snapshot=urls.ToArray();
        _urls.Clear();
        foreach(string url in snapshot)_urls.Add(url);
    }

    internal bool TryAdd(DownloadItem row)
    {
        return AddBatch([row],Options).Count!=0;
    }
    // AppPersistence has already validated the durable input and reconciled
    // legacy results. Recovery can expand it beyond today's writer budget;
    // retain those rows so the UI can expose ownership and explicit cleanup.
    internal void RestoreValidated(IReadOnlyList<DownloadItem> rows)
    {
        if(Queue.Count!=0)throw new InvalidOperationException("Recovery requires an empty queue.");
        foreach(var row in rows)Queue.Add(row);
    }
    // One persistence preflight per ingress batch, including a single live Add.
    // The dispatcher owns admission; workers still own their result fields.
    internal IReadOnlyList<DownloadItem> AddBatch(IEnumerable<DownloadItem> rows,DownloadOptions settings,
        IReadOnlyDictionary<DownloadItem,string>? titles=null,IReadOnlyCollection<DownloadItem>? requeues=null)
    {
        var seen=Queue.Select(row=>row.Url).ToHashSet(StringComparer.Ordinal);
        var added=new List<DownloadItem>();
        foreach(var row in rows)
        {
            if(!seen.Add(row.Url))continue;
            if(Queue.Count+added.Count>=AppPersistence.MaxQueueItems)
                throw new InvalidDataException("Очередь не помещается в сохранение: допустимо не более 100 000 ссылок. Перенеси её частями.");
            row.Order=Queue.Count+added.Count+1;
            added.Add(row);
        }
        var existingRows=requeues is {Count:>0}?Queue.ToHashSet():null;
        var changedRequeues=(requeues??Array.Empty<DownloadItem>())
            .Where(row=>existingRows?.Contains(row)==true && row.CanResume && row.Status is ("Completed" or "Skipped") &&
                (!row.RequeueRequested || !row.DeferredToNextStart)).ToHashSet();
        if(added.Count==0 && (titles==null || titles.Count==0) && changedRequeues.Count==0)return added;
        var proposed=new List<DownloadItem>(Queue.Count+added.Count);
        foreach(var row in Queue)
        {
            int order=proposed.Count+1;
            string? title=null;
            bool hasTitle=titles?.TryGetValue(row,out title)==true;
            bool requeue=changedRequeues.Contains(row);
            if(hasTitle || row.Order!=order || requeue)
            {
                var copy=JsonSerializer.Deserialize<DownloadItem>(JsonSerializer.SerializeToUtf8Bytes(row,AppPersistence.Json),AppPersistence.Json)!;
                if(hasTitle)copy.Title=title!;
                if(requeue){copy.DeferredToNextStart=true;copy.RequeueRequested=true;}
                copy.Order=order;proposed.Add(copy);
            }
            else proposed.Add(row);
        }
        proposed.AddRange(added);
        AppPersistence.ValidateCanSave(proposed,settings);
        // No live row, collection, preview or coordinator changes before this
        // point. In particular a rejected batch cannot poison the checkpoint.
        foreach(var row in Queue)
            if(titles?.TryGetValue(row,out string? title)==true)row.Title=title;
        for(int index=0;index<Queue.Count;index++)
            if(Queue[index].Order!=index+1)Queue[index].Order=index+1;
        foreach(var row in changedRequeues){row.DeferredToNextStart=true;row.RequeueRequested=true;}
        foreach(var row in added)Queue.Add(row);
        return added;
    }
    // Portable queues carry display data only. They never enter a live coordinator.
    internal IReadOnlyList<DownloadItem> ImportPortable(IReadOnlyList<PortableQueueEntry> entries,DownloadOptions settings)
    {
        var added=new List<DownloadItem>();
        var existing=Queue.ToDictionary(row=>row.Url,StringComparer.Ordinal);
        var titles=new Dictionary<DownloadItem,string>();
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var entry in entries)
        {
            if(!seen.Add(entry.Url))continue;
            if(existing.TryGetValue(entry.Url,out var known))
            {
                if((string.IsNullOrWhiteSpace(known.Title) || string.Equals(known.Title,known.Url,StringComparison.Ordinal)) &&
                    !string.IsNullOrWhiteSpace(entry.Title))titles.Add(known,entry.Title);
                continue;
            }
            if(Queue.Count+added.Count>=AppPersistence.MaxQueueItems)
                throw new InvalidDataException("Очередь не помещается в сохранение: допустимо не более 100 000 ссылок. Перенеси её частями.");
            var row=new DownloadItem{Url=entry.Url,Title=entry.Title,DeferredToNextStart=true,Order=Queue.Count+added.Count+1};
            existing.Add(row.Url,row);added.Add(row);
        }
        // Imported JSON is much smaller than the full persisted DownloadItem.
        // Check the complete resulting checkpoint, including enriched titles,
        // before changing any live row or its observable queue.
        var proposed=new List<DownloadItem>(Queue.Count+added.Count);
        foreach(var row in Queue)
        {
            int order=proposed.Count+1;
            if(titles.TryGetValue(row,out string? title) || row.Order!=order)
            {
                var copy=JsonSerializer.Deserialize<DownloadItem>(JsonSerializer.SerializeToUtf8Bytes(row,AppPersistence.Json),AppPersistence.Json)!;
                if(title!=null)copy.Title=title;
                copy.Order=order;proposed.Add(copy);
            }
            else proposed.Add(row);
        }
        proposed.AddRange(added);
        AppPersistence.ValidateCanSave(proposed,settings);
        foreach(var (row,title) in titles)row.Title=title;
        foreach(var row in added)Queue.Add(row);
        return added;
    }
    internal void Forget(DownloadItem row)
    {
        Queue.Remove(row);Downloads.Remove(row);_urls.Remove(row.Url);
    }
    internal void RejectQueueEntry(DownloadItem row)=>Queue.Remove(row);
    internal int Reindex()
    {
        int order=0;
        foreach(var row in Queue)row.Order=++order;
        return order;
    }
    internal bool Move(DownloadItem row,int index)
    {
        if(Coordinator?.IsRunning==true)return false;
        int previous=Queue.IndexOf(row);
        if(previous<0 || index<0 || index>=Queue.Count || previous==index)return false;
        Queue.Move(previous,index);
        return true;
    }
    internal bool TryJoinActive(DownloadCoordinator? expected,DownloadItem row)
    {
        if(expected!=null && ReferenceEquals(Coordinator,expected) && expected.IsRunning && expected.Add(row))
        {
            _urls.Add(row.Url);
            return true;
        }
        row.DeferredToNextStart=true;
        return false;
    }
    internal bool TryResumeActive(DownloadCoordinator expected,DownloadItem row)
    {
        if(!ReferenceEquals(Coordinator,expected) || !expected.IsRunning || !Queue.Contains(row) || !expected.Resume(row))return false;
        _urls.Add(row.Url);_finalStates.Remove(row.Url);row.DeferredToNextStart=false;row.RequeueRequested=false;
        return true;
    }
    internal bool TryStartLocalVpsRecovery(DownloadItem row,LocalVpsRecovery recovery)
    {
        if(Stopping || Coordinator is not { IsRunning: true } coordinator || !Queue.Contains(row) ||
            !coordinator.TryStartLocalVpsRecovery(row,recovery))return false;
        _urls.Add(row.Url);_finalStates.Remove(row.Url);
        row.DeferredToNextStart=false;row.RequeueRequested=false;
        return true;
    }

    internal bool TryStartRemotePickup(DownloadItem row,string jobId,RemoteDownloadConnection connection)
    {
        if(Stopping || Coordinator is not { IsRunning: true } coordinator || !Queue.Contains(row) ||
            !coordinator.TryStartRemotePickup(row,jobId,connection))return false;
        _urls.Add(row.Url);_finalStates.Remove(row.Url);
        row.DeferredToNextStart=false;row.RequeueRequested=false;
        return true;
    }

    internal bool TryStartOutOfOrderActive(DownloadCoordinator expected,DownloadItem row,
        DownloadCoordinator.OutOfOrderPreparation? preparation=null)
    {
        if(Stopping || !ReferenceEquals(Coordinator,expected) || !expected.IsRunning ||
            !Queue.Contains(row) || !expected.TryStartOutOfOrder(row,preparation))return false;
        _urls.Add(row.Url);_finalStates.Remove(row.Url);
        row.DeferredToNextStart=false;row.RequeueRequested=false;
        return true;
    }
    internal DownloadItem[] ClearCandidates()=>Queue.Any(row=>row.Status!="Skipped")
        ?Queue.Where(row=>row.Status!="Skipped").ToArray():Queue.ToArray();
    internal bool TryRestartActive(DownloadCoordinator expected,DownloadItem row)
    {
        if(!ReferenceEquals(Coordinator,expected) || !expected.IsRunning || !Queue.Contains(row))return false;
        if(!expected.Restart(row) && !expected.Add(row))return false;
        _urls.Add(row.Url);_finalStates.Remove(row.Url);row.DeferredToNextStart=false;row.RequeueRequested=false;
        return true;
    }
    internal void Begin(DownloadCoordinator coordinator,DownloadOptions options,IReadOnlyList<DownloadItem> rows)
    {
        Options=options;Coordinator=coordinator;StartedAt=_timeProvider.GetLocalNow().DateTime;Stopping=false;
        _elapsedAtStop=TimeSpan.Zero;_startedTimestamp=_timeProvider.GetTimestamp();_clockRunning=true;
        _finalStates.Clear();Downloads.Clear();ReplaceUrls(rows.Select(row=>row.Url));
        foreach(var row in rows)coordinator.Add(row);
    }
    internal void End(DownloadCoordinator expected)
    {
        if(!ReferenceEquals(Coordinator,expected))return;
        _elapsedAtStop=Elapsed;_clockRunning=false;
        Coordinator=null;
    }
    internal void MarkStopping(){Stopping=true;StopVersion++;}
    internal void Stop()
    {
        MarkStopping();CancelWorkers();
    }

    internal void CancelWorkers(bool preserveRemoteAssignments=false)=>Coordinator?.Stop(preserveRemoteAssignments);

    internal async Task JoinAfterExitRequestAsync()
    {
        CancelWorkers(preserveRemoteAssignments:true);
        if(RunningTask is {} running)await running;
    }

    internal void Pause()=>Coordinator?.Pause(!Coordinator.IsPaused);

    // Reports a final transition once; repeated worker notifications still
    // refresh the row without repeating a checkpoint or cleanup warning.
    internal bool RecordRowChanged(DownloadItem row)
    {
        if(!Queue.Contains(row))return false;
        if(!Downloads.Contains(row))Downloads.Add(row);
        if(row.Status is not ("Completed" or "Failed" or "Interrupted" or "Skipped"))return false;
        string final=row.Status+":"+row.CleanupError;
        if(_finalStates.TryGetValue(row.Url,out string? before) && before==final)return false;
        _finalStates[row.Url]=final;
        return true;
    }
    internal DownloadItem[] CurrentRows()=>StartedAt.HasValue
        ? Queue.Where(row=>_urls.Contains(row.Url)).ToArray() : Queue.ToArray();
    internal QueueSessionMetrics ReadMetrics()
    {
        var rows=CurrentRows();
        int active=rows.Count(row=>row.Status=="Running");
        bool activeChanged=active!=_lastActive;_lastActive=active;
        bool running=Coordinator?.IsRunning==true;
        var participating=rows.Where(row=>row.Status!="Skipped").ToArray();
        return new QueueSessionMetrics(active,rows.Count(row=>row.Status is not ("Completed" or "Failed" or "Skipped")),
            rows.Count(row=>row.Status=="Completed"),rows.Count(row=>row.Status=="Failed"),rows.Length,
            rows.Where(row=>row.Status=="Running").Sum(row=>DownloadCoordinator.ParseSize(row.Speed)),
            rows.Sum(row=>row.TransferredBytes),participating.Length==0?0:participating.Sum(row=>
                row.Status is "Completed" or "Failed"?100:row.Progress)/(double)participating.Length,
            running,running && Coordinator!.IsPaused,activeChanged,rows.Length-participating.Length);
    }
}

internal sealed record QueueSessionMetrics(int Active,int Left,int Successful,int Failed,int Total,
    double Speed,long Transferred,double Progress,bool Running,bool Paused,bool ActiveChanged,int Skipped=0);
